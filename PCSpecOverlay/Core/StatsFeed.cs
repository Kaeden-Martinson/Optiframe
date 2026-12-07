using System.IO;
using System.Text;
using System.Text.Json;
using PCSpecOverlay.Monitors;
using PCSpecOverlay.Optimizer;

namespace PCSpecOverlay.Core;

/// <summary>
/// Builds the JSON the read-only loopback stats feed serves (see <see cref="StatsFeedServer"/>).
/// Every reading that is unavailable is JSON null, never a fake zero.
/// </summary>
public static class StatsFeed
{
    public const int DefaultPort = 47400;
    public const int FeedVersion = 1;

    /// <summary>Dev builds use their own port so they can't clash with the installed copy.</summary>
    public static int Port => AppIdentity.Suffix == "-Dev" ? 47401 : DefaultPort;

    internal static string ToJson(Telemetry t, Settings s, IReadOnlyList<AppUsage>? apps, string version, DateTime now,
        string? gpuName = null, string? fpsApp = null)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("app", "Optiframe");
            w.WriteString("version", version);
            w.WriteNumber("feed", FeedVersion);
            w.WriteString("time", now.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));

            w.WriteStartObject("cpu");
            Num(w, "loadPct", t.CpuLoad, 1);
            Num(w, "tempC", t.CpuTempC, 0);
            Num(w, "clockGhz", t.CpuClockGhz, 2);
            w.WriteEndObject();

            var g = t.Gpu;
            w.WriteStartObject("gpu");
            w.WriteString("status", StatusName(g.Status));
            if (!string.IsNullOrEmpty(gpuName)) w.WriteString("name", gpuName); else w.WriteNull("name");
            Num(w, "loadPct", g.Load, 0);
            Num(w, "tempC", g.TempC, 0);
            Num(w, "vramUsedGb", g.VramUsed is { } u ? u / Gb : null, 2);
            Num(w, "vramTotalGb", g.VramTotal is { } tot ? tot / Gb : null, 2);
            w.WriteEndObject();

            w.WriteStartObject("ram");
            Num(w, "usedGb", t.Ram?.UsedGb, 2);
            Num(w, "totalGb", t.Ram?.TotalGb, 2);
            w.WriteEndObject();

            w.WriteStartObject("limits");
            w.WriteNumber("gpuTempWarn", s.GpuTempWarn);
            w.WriteNumber("gpuTempHot", s.GpuTempHot);
            w.WriteNumber("cpuTempWarn", s.CpuTempWarn);
            w.WriteNumber("cpuTempHot", s.CpuTempHot);
            w.WriteEndObject();

            if (t.Fps is { } f)
            {
                w.WriteStartObject("fps");
                Num(w, "value", f.Fps, 1);
                Num(w, "onePercentLow", f.OnePercentLow, 1);
                Num(w, "frameTimeMs", f.FrameTimeMs, 1);
                if (!string.IsNullOrEmpty(fpsApp)) w.WriteString("app", fpsApp); else w.WriteNull("app");
                w.WriteEndObject();
            }
            else w.WriteNull("fps");

            w.WriteStartArray("apps");
            foreach (var a in apps ?? [])
            {
                w.WriteStartObject();
                w.WriteString("name", a.Name);
                Num(w, "cpuPct", a.CpuPercent, 1);
                Num(w, "gpuPct", a.GpuPercent, 1);
                Num(w, "ramMb", a.RamMb, 0);
                w.WriteNumber("processes", a.ProcessCount);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>The union of the busiest apps by CPU, by GPU and by RAM (at most 3 x perKind rows, no duplicates). Apps using no CPU or GPU don't count in those two rankings.</summary>
    public static List<AppUsage> TopApps(IEnumerable<AppUsage> all, int perKind = 10)
    {
        var list = all.ToList();
        var picked = new Dictionary<string, AppUsage>(StringComparer.OrdinalIgnoreCase);
        foreach (var ranking in new[]
        {
            list.Where(a => a.CpuPercent > 0).OrderByDescending(a => a.CpuPercent), // zero-use rows would only pad the list
            list.Where(a => a.GpuPercent > 0).OrderByDescending(a => a.GpuPercent),
            list.OrderByDescending(a => a.RamMb),
        })
            foreach (var a in ranking.Take(perKind)) picked.TryAdd(a.Name, a);
        return picked.Values.ToList();
    }

    private const double Gb = 1024.0 * 1024 * 1024;

    private static string StatusName(GpuStatus s) => s switch
    {
        GpuStatus.Ok => "ok",
        GpuStatus.NotPresent => "notPresent",
        GpuStatus.Sleeping => "sleeping",
        _ => "unavailable",
    };

    private static void Num(Utf8JsonWriter w, string name, double? value, int digits)
    {
        if (value is { } v && double.IsFinite(v)) w.WriteNumber(name, Math.Round(v, digits));
        else w.WriteNull(name);
    }
}
