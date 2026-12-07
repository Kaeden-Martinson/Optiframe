using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PCSpecOverlay.Core;

/// <summary>
/// A minimal read-only HTTP/1.1 server on 127.0.0.1 for <c>GET /stats</c> (a TcpListener, because HttpListener
/// needs a URL reservation that requires admin). One request per connection, then the connection is closed.
/// Requests whose Host header isn't 127.0.0.1:port or localhost:port are refused (DNS-rebinding guard). No CORS
/// headers are ever sent. A request never blocks on sampling: it is answered from the latest snapshot.
/// </summary>
public sealed class StatsFeedServer : IDisposable
{
    private const int MaxHeaderBytes = 8192;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(2);

    private readonly int _port;
    private readonly Func<string> _snapshot;
    private readonly CancellationTokenSource _stop = new();
    private TcpListener? _listener;
    private long _lastReadTicks;

    public StatsFeedServer(int port, Func<string> snapshot)
    {
        _port = port;
        _snapshot = snapshot;
    }

    /// <summary>When a client last fetched /stats successfully (UTC); DateTime.MinValue before the first read.</summary>
    public DateTime LastRead => new(Interlocked.Read(ref _lastReadTicks), DateTimeKind.Utc);

    /// <summary>The port actually bound (differs from the requested one when that was 0).</summary>
    public int BoundPort { get; private set; }

    public bool Start(out string? error)
    {
        error = null;
        if (_listener != null) return true;
        var listener = new TcpListener(IPAddress.Loopback, _port) { ExclusiveAddressUse = true };
        try { listener.Start(); }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            error = $"Port {_port} is in use";
            return false;
        }
        catch (Exception e)
        {
            error = $"Port {_port} couldn't be opened: {e.Message}";
            return false;
        }
        _listener = listener;
        BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(() => AcceptLoop(listener));
        return true;
    }

    private async Task AcceptLoop(TcpListener listener)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception) when (_stop.IsCancellationRequested) { return; }
            catch (ObjectDisposedException) { return; }
            catch { continue; } // a connection that died while being accepted
            _ = Task.Run(() => Serve(client));
        }
    }

    private async Task Serve(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(ReadTimeout);
                var stream = client.GetStream();
                var head = await ReadHead(stream, timeout.Token);
                var (status, body) = Respond(head);
                var bytes = Encoding.UTF8.GetBytes(body);
                var reason = status switch { 200 => "OK", 400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed", _ => "Internal Server Error" };
                var sb = new StringBuilder()
                    .Append($"HTTP/1.1 {status} {reason}\r\n")
                    .Append("Content-Type: ").Append(status == 200 ? "application/json; charset=utf-8" : "text/plain; charset=utf-8").Append("\r\n")
                    .Append($"Content-Length: {bytes.Length}\r\n")
                    .Append("Cache-Control: no-store\r\n");
                if (status == 405) sb.Append("Allow: GET\r\n");
                sb.Append("Connection: close\r\n\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), _stop.Token);
                await stream.WriteAsync(bytes, _stop.Token);
                await stream.FlushAsync(_stop.Token);
            }
            catch { /* client went away, timed out or sent too much: nothing to do */ }
        }
    }

    /// <summary>Reads up to the blank line ending the request headers (null if too large or closed early).</summary>
    private static async Task<string?> ReadHead(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes];
        var len = 0;
        while (len < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(len), ct);
            if (n == 0) break;
            len += n;
            var text = Encoding.ASCII.GetString(buffer, 0, len);
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal)) return text;
        }
        return null;
    }

    private (int Status, string Body) Respond(string? head)
    {
        if (head is null) return (400, "Bad request");
        var lines = head.Split("\r\n");
        var request = lines[0].Split(' ');
        if (request.Length != 3 || !request[2].StartsWith("HTTP/1.", StringComparison.Ordinal) || request[0].Length == 0
            || request[0].Any(c => c is < 'A' or > 'Z'))
            return (400, "Bad request");

        string? host = null;
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals("Host", StringComparison.OrdinalIgnoreCase)) { host = line[(colon + 1)..].Trim(); break; }
        }
        if (host is null || !(host.Equals($"127.0.0.1:{BoundPort}", StringComparison.OrdinalIgnoreCase)
                              || host.Equals($"localhost:{BoundPort}", StringComparison.OrdinalIgnoreCase)))
            return (403, "Forbidden");

        if (request[0] != "GET") return (405, "Method not allowed");
        var path = request[1].Split('?')[0];
        if (path != "/stats") return (404, "Not found");

        try
        {
            var json = _snapshot();
            Interlocked.Exchange(ref _lastReadTicks, DateTime.UtcNow.Ticks);
            return (200, json);
        }
        catch { return (500, "Error"); }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener?.Stop(); } catch { /* already closed */ }
        _stop.Dispose();
    }
}
