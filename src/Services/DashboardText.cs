using System.Text;

namespace DSHLauncher;

/// <summary>Formats the supervisor dashboard as aligned monospace text. Pure, so the layout is testable.</summary>
internal static class DashboardText
{
    public static string Symbol(HealthState state) => state switch
    {
        HealthState.Healthy => "OK",
        HealthState.Degraded => "WARN",
        HealthState.Unhealthy => "FAIL",
        HealthState.Stopped => "STOPPED",
        HealthState.Skipped => "SKIP",
        _ => "..."
    };

    public static string Format(HealthSnapshot h, string endpoint, ExposureAssessment exposure, bool authenticated,
        IReadOnlyList<ManagedProcess> processes, IReadOnlyList<BenchmarkRecord> benchmarks, TimeSpan uptime, string modelId, string engineName)
    {
        var sb = new StringBuilder();
        sb.AppendLine("SESSION");
        sb.AppendLine($"  Engine       {engineName}");
        sb.AppendLine($"  Model        {modelId}");
        sb.AppendLine($"  Uptime       {uptime:hh\\:mm\\:ss}");
        sb.AppendLine();
        sb.AppendLine("INFERENCE API");
        sb.AppendLine($"  Endpoint     {endpoint}");
        sb.AppendLine($"  Exposure     {exposure.Summary}");
        sb.AppendLine($"  Auth         {(authenticated ? "API key required" : "none configured")}");
        Row(sb, h.InferenceLiveness, "Liveness");
        Row(sb, h.InferenceReadiness, "Readiness");
        if (h.LastProbe != null && h.LastProbeTime.HasValue)
            sb.AppendLine($"  Last probe   {h.LastProbeTime:HH:mm:ss}  {(h.LastProbe.Ok ? $"OK, {h.LastProbe.LatencyMs} ms{(h.LastProbe.TokensPerSecond.HasValue ? $", {h.LastProbe.TokensPerSecond:0.0} tok/s" : "")}" : "FAILED: " + h.LastProbe.Error)}");
        sb.AppendLine();
        sb.AppendLine("DSH");
        Row(sb, h.Dsh, "Web");
        Row(sb, h.DshProcess, "Process");
        sb.AppendLine();
        sb.AppendLine("SEARXNG");
        Row(sb, h.Searxng, "Search");
        sb.AppendLine();

        sb.AppendLine("PROCESSES");
        if (processes.Count == 0) sb.AppendLine("  (none)");
        foreach (var p in processes)
        {
            var sample = h.Processes.FirstOrDefault(s => s.Pid == p.Pid && p.Pid > 0);
            var usage = sample is { Alive: true } ? $"RAM {sample.WorkingSetBytes / 1073741824.0:0.0} GB  CPU {sample.CpuPercent:0.0}%" : "";
            sb.AppendLine($"  {p.Role,-10} PID {(p.Pid > 0 ? p.Pid.ToString() : "-"),-7} {p.Ownership,-8} {p.Status,-8} {usage}");
        }
        sb.AppendLine();

        sb.AppendLine("GPU");
        if (h.Gpus.Count == 0) sb.AppendLine("  (no GPU telemetry available: install the vendor tool (nvidia-smi / rocm-smi) or use a WDDM driver with GPU counters)");
        foreach (var g in h.Gpus)
        {
            var parts = new List<string>();
            if (g.UtilizationPercent.HasValue) parts.Add($"util {g.UtilizationPercent:0}%");
            if (g.VramUsedMb.HasValue && g.VramTotalMb is > 100) parts.Add($"VRAM {g.VramUsedMb:0}/{g.VramTotalMb:0} MB ({g.VramPercent:0}%)");
            else if (g.VramUsedMb.HasValue) parts.Add(g.VramTotalMb == 100 ? $"VRAM {g.VramUsedMb:0}%" : $"VRAM {g.VramUsedMb:0} MB");
            if (g.TemperatureC.HasValue) parts.Add($"temp {g.TemperatureC:0}°C");
            sb.AppendLine($"  {g.Name,-28} {string.Join("   ", parts)}   [{g.Source}]");
        }
        sb.AppendLine();

        sb.AppendLine("RECENT BENCHMARKS");
        if (benchmarks.Count == 0) sb.AppendLine("  (none yet: use 'Run benchmark')");
        foreach (var b in benchmarks) sb.AppendLine("  " + b.Summary);
        sb.AppendLine();
        sb.AppendLine(h.Time == DateTime.MinValue ? "Last check: pending..." : $"Last check: {h.Time:HH:mm:ss}");
        return sb.ToString();
    }

    private static void Row(StringBuilder sb, ComponentHealth c, string label) =>
        sb.AppendLine($"  {label,-12} [{Symbol(c.State),-7}] {c.Detail}{(c.LatencyMs.HasValue ? $" ({c.LatencyMs} ms)" : "")}");
}
