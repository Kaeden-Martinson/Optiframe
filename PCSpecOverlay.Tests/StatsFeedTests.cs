using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PCSpecOverlay.Core;
using PCSpecOverlay.Monitors;
using PCSpecOverlay.Optimizer;

namespace PCSpecOverlay.Tests;

public class StatsFeedTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 18, 0, 0, DateTimeKind.Utc);

    private static Telemetry Sample(double? cpuTemp = 61, FpsSample? fps = null) => new()
    {
        Fps = fps,
        Gpu = new GpuSample(GpuStatus.Ok, 12, 48, 2UL << 30, 12UL << 30, 1800, 80),
        CpuLoad = 37.5,
        CpuTempC = cpuTemp,
        CpuClockGhz = 4.2,
        Ram = (14.2, 32),
    };

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void ToJson_has_documented_shape()
    {
        var apps = new List<AppUsage> { new("msedge", 40.1, 3, 2100, 24) };
        var r = Parse(StatsFeed.ToJson(Sample(), new Settings(), apps, "2.2.0", Now, "NVIDIA GeForce RTX 4070"));

        Assert.Equal("Optiframe", r.GetProperty("app").GetString());
        Assert.Equal("2.2.0", r.GetProperty("version").GetString());
        Assert.Equal(1, r.GetProperty("feed").GetInt32());
        Assert.Equal("2026-12-07T18:00:00Z", r.GetProperty("time").GetString());
        Assert.Equal(37.5, r.GetProperty("cpu").GetProperty("loadPct").GetDouble());
        Assert.Equal(61, r.GetProperty("cpu").GetProperty("tempC").GetDouble());
        Assert.Equal(4.2, r.GetProperty("cpu").GetProperty("clockGhz").GetDouble());
        Assert.Equal("ok", r.GetProperty("gpu").GetProperty("status").GetString());
        Assert.Equal("NVIDIA GeForce RTX 4070", r.GetProperty("gpu").GetProperty("name").GetString());
        Assert.Equal(12, r.GetProperty("gpu").GetProperty("vramTotalGb").GetDouble());
        Assert.Equal(14.2, r.GetProperty("ram").GetProperty("usedGb").GetDouble());
        Assert.Equal(85, r.GetProperty("limits").GetProperty("gpuTempHot").GetInt32());
        Assert.Equal(JsonValueKind.Null, r.GetProperty("fps").ValueKind);
        Assert.Equal(24, r.GetProperty("apps")[0].GetProperty("processes").GetInt32());
        Assert.Equal("msedge", r.GetProperty("apps")[0].GetProperty("name").GetString());
    }

    [Fact]
    public void Fps_object_when_presenting()
    {
        var t = Sample(fps: new FpsSample(144, 6.9, 110)) with { FpsSource = "DXGI" };
        var r = Parse(StatsFeed.ToJson(t, new Settings(), null, "2.2.0", Now));
        Assert.Equal(144, r.GetProperty("fps").GetProperty("value").GetDouble());
        Assert.Equal(110, r.GetProperty("fps").GetProperty("onePercentLow").GetDouble());
        Assert.Equal(6.9, r.GetProperty("fps").GetProperty("frameTimeMs").GetDouble());
        Assert.Equal(0, r.GetProperty("apps").GetArrayLength());
    }

    [Fact]
    public void Fps_app_is_the_game_label_when_known()
    {
        var t = Sample(fps: new FpsSample(144, 6.9, 110));
        var named = Parse(StatsFeed.ToJson(t, new Settings(), null, "2.2.0", Now, null, "Cyberpunk 2077"));
        Assert.Equal("Cyberpunk 2077", named.GetProperty("fps").GetProperty("app").GetString());
        var unknown = Parse(StatsFeed.ToJson(t, new Settings(), null, "2.2.0", Now));
        Assert.Equal(JsonValueKind.Null, unknown.GetProperty("fps").GetProperty("app").ValueKind);
    }

    [Theory]
    [InlineData(GpuStatus.Ok)]
    [InlineData(GpuStatus.Sleeping)]
    [InlineData(GpuStatus.Unavailable)]
    public void Gpu_name_is_written_whenever_known(GpuStatus status)
    {
        var t = new Telemetry { Gpu = GpuSample.Of(status) };
        var r = Parse(StatsFeed.ToJson(t, new Settings(), null, "2.2.0", Now, "NVIDIA GeForce RTX 4070"));
        Assert.Equal("NVIDIA GeForce RTX 4070", r.GetProperty("gpu").GetProperty("name").GetString());
        var none = Parse(StatsFeed.ToJson(t, new Settings(), null, "2.2.0", Now));
        Assert.Equal(JsonValueKind.Null, none.GetProperty("gpu").GetProperty("name").ValueKind);
    }

    [Theory]
    [InlineData(GpuStatus.Ok, "ok")]
    [InlineData(GpuStatus.NotPresent, "notPresent")]
    [InlineData(GpuStatus.Sleeping, "sleeping")]
    [InlineData(GpuStatus.Unavailable, "unavailable")]
    public void Gpu_status_is_camel_case(GpuStatus status, string expected)
    {
        var t = new Telemetry { Gpu = GpuSample.Of(status) };
        var r = Parse(StatsFeed.ToJson(t, new Settings(), null, "2.2.0", Now));
        Assert.Equal(expected, r.GetProperty("gpu").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, r.GetProperty("gpu").GetProperty("loadPct").ValueKind);
    }

    [Fact]
    public void Null_readings_serialize_as_null()
    {
        var r = Parse(StatsFeed.ToJson(Sample(cpuTemp: null) with { Ram = null, CpuLoad = null }, new Settings(), null, "2.2.0", Now));
        Assert.Equal(JsonValueKind.Null, r.GetProperty("cpu").GetProperty("tempC").ValueKind);
        Assert.Equal(JsonValueKind.Null, r.GetProperty("cpu").GetProperty("loadPct").ValueKind);
        Assert.Equal(JsonValueKind.Null, r.GetProperty("ram").GetProperty("usedGb").ValueKind);
        Assert.Equal(JsonValueKind.Null, r.GetProperty("ram").GetProperty("totalGb").ValueKind);
    }

    [Fact]
    public void TopApps_is_union_of_cpu_gpu_ram_tops_without_duplicates()
    {
        var all = Enumerable.Range(0, 40)
            .Select(i => new AppUsage($"app{i}", i, 39 - i, i % 2 == 0 ? i : 100 + i, 1)).ToList();
        all.Add(new AppUsage("ramhog", 0, 0, 99999, 3)); // top by RAM only
        var top = StatsFeed.TopApps(all);

        Assert.Contains(top, a => a.Name == "ramhog");
        Assert.True(top.Count <= 30);
        Assert.Equal(top.Count, top.Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(top, a => a.Name == "app39"); // top CPU
        Assert.Contains(top, a => a.Name == "app0");  // top GPU
    }

    [Fact]
    public void TopApps_cpu_and_gpu_rankings_skip_zero_use_rows()
    {
        var all = new List<AppUsage>
        {
            new("idle_low_ram", 0, 0, 5, 1), // first in the list, so a zero-padded ranking would pick it
            new("busy", 12, 0, 10, 1),
            new("gpuonly", 0, 30, 20, 1),
            new("idle_big_ram_a", 0, 0, 500, 1),
            new("idle_big_ram_b", 0, 0, 400, 1),
        };
        var names = StatsFeed.TopApps(all, perKind: 3).Select(a => a.Name).ToList();
        Assert.DoesNotContain("idle_low_ram", names);
        Assert.Contains("busy", names);
        Assert.Contains("gpuonly", names);
        Assert.Contains("idle_big_ram_a", names); // still listed by the RAM ranking
    }

    [Fact]
    public void TopApps_ram_ranking_keeps_zero_cpu_rows()
    {
        var top = StatsFeed.TopApps([new AppUsage("a", 0, 0, 500, 1), new AppUsage("b", 0, 0, 400, 1)], perKind: 10);
        Assert.Equal(2, top.Count);
    }

    // ---- server ----

    private static async Task<(string Head, string Body)> Request(int port, string request)
    {
        using var c = new TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, port);
        var s = c.GetStream();
        await s.WriteAsync(Encoding.ASCII.GetBytes(request));
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms); // Connection: close ends the response
        var text = Encoding.UTF8.GetString(ms.ToArray());
        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return (text[..split], text[(split + 4)..]);
    }

    private static StatsFeedServer Started(string snapshot = "{\"ok\":true}")
    {
        var server = new StatsFeedServer(0, () => snapshot);
        Assert.True(server.Start(out var error), error);
        return server;
    }

    private static string Get(string path, string host) => $"GET {path} HTTP/1.1\r\nHost: {host}\r\n\r\n";

    [Fact]
    public async Task Server_answers_stats()
    {
        using var server = Started("{\"hello\":1}");
        var before = server.LastRead;
        var (head, body) = await Request(server.BoundPort, Get("/stats", $"127.0.0.1:{server.BoundPort}"));
        Assert.StartsWith("HTTP/1.1 200", head);
        Assert.Contains("Content-Type: application/json", head, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Connection: close", head, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("{\"hello\":1}", body);
        Assert.True(server.LastRead > before);
        Assert.DoesNotContain("Access-Control", head, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Server_accepts_localhost_host()
    {
        using var server = Started();
        var (head, _) = await Request(server.BoundPort, Get("/stats", $"localhost:{server.BoundPort}"));
        Assert.StartsWith("HTTP/1.1 200", head);
    }

    [Fact]
    public async Task Server_rejects_foreign_host()
    {
        using var server = Started();
        var before = server.LastRead;
        foreach (var host in new[] { "evil.example", $"evil.example:{server.BoundPort}", "127.0.0.1:1", "127.0.0.1" })
        {
            var (head, body) = await Request(server.BoundPort, Get("/stats", host));
            Assert.StartsWith("HTTP/1.1 403", head);
            Assert.DoesNotContain("Access-Control", head, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("Forbidden", body);
        }
        Assert.Equal(before, server.LastRead);
    }

    [Fact]
    public async Task Server_rejects_post()
    {
        using var server = Started();
        var (head, _) = await Request(server.BoundPort,
            $"POST /stats HTTP/1.1\r\nHost: 127.0.0.1:{server.BoundPort}\r\nContent-Length: 0\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 405", head);
        Assert.Contains("Allow: GET", head);
        Assert.DoesNotContain("Access-Control", head, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Server_unknown_path()
    {
        using var server = Started();
        var (head, _) = await Request(server.BoundPort, Get("/other", $"127.0.0.1:{server.BoundPort}"));
        Assert.StartsWith("HTTP/1.1 404", head);
        Assert.DoesNotContain("Access-Control", head, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Server_survives_garbage_and_keeps_serving()
    {
        using var server = Started();
        var (head, _) = await Request(server.BoundPort, "\x01\x02 nonsense\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", head);
        var (ok, _) = await Request(server.BoundPort, Get("/stats", $"127.0.0.1:{server.BoundPort}"));
        Assert.StartsWith("HTTP/1.1 200", ok);
    }

    [Fact]
    public void Server_reports_busy_port()
    {
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        try
        {
            var port = ((IPEndPoint)blocker.LocalEndpoint).Port;
            using var server = new StatsFeedServer(port, () => "{}");
            Assert.False(server.Start(out var error));
            Assert.Equal($"Port {port} is in use", error);
        }
        finally { blocker.Stop(); }
    }

    [Fact]
    public void Port_is_47401_for_dev_builds()
    {
        Assert.Equal(AppIdentity.Suffix == "-Dev" ? 47401 : 47400, StatsFeed.Port);
        Assert.Equal(47400, StatsFeed.DefaultPort);
    }

    [Fact]
    public void StatsFeed_setting_is_off_by_default()
    {
        Assert.False(new Settings().StatsFeed);
    }
}
