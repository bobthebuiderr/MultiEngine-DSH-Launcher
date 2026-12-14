using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace DSHLauncher;

/// <summary>
/// Builds a support bundle: versions, configuration, recent logs, process table and health, all redacted. The encrypted
/// secrets file and secret values are never included.
/// </summary>
internal static class DiagnosticsExporter
{
    private static readonly Logger Log = LogService.For("diagnostics");
    private const int LogTailLines = 2000;
    private const int MaxLogFiles = 12;

    public static string Export(LauncherOptions options, ISessionController? session, RunningSession? running)
    {
        var paths = options.Paths;
        Directory.CreateDirectory(paths.BackupDirectory);
        var target = Path.Combine(paths.BackupDirectory, $"diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        using (var zip = ZipFile.Open(target, ZipArchiveMode.Create))
        {
            WriteText(zip, "system.txt", Describe(options, running));
            WriteText(zip, "paths.txt", paths.Describe());
            foreach (var file in new[] { paths.ConfigFile, paths.LlamaArgsFile, paths.StrataArgsFile, paths.DshEnvFile })
                if (File.Exists(file)) WriteText(zip, "settings/" + Path.GetFileName(file), RedactSettings(File.ReadAllText(file)));
            if (File.Exists(paths.SecretsFile)) WriteText(zip, "settings/secrets.txt", "secrets.dat exists (encrypted, not included).");
            if (File.Exists(paths.SessionHistoryFile)) WriteText(zip, "state/session-history.jsonl", SecretRedactor.Redact(string.Join(Environment.NewLine, File.ReadLines(paths.SessionHistoryFile).TakeLast(100))));
            if (File.Exists(paths.BenchmarkFile)) WriteText(zip, "state/benchmarks.jsonl", string.Join(Environment.NewLine, File.ReadLines(paths.BenchmarkFile).TakeLast(100)));

            if (Directory.Exists(paths.LogsDirectory))
                foreach (var log in new DirectoryInfo(paths.LogsDirectory).GetFiles("*.log*").OrderByDescending(f => f.LastWriteTimeUtc).Take(MaxLogFiles))
                    WriteText(zip, "logs/" + log.Name, LogService.Tail(log.FullName, LogTailLines));

            if (session != null)
            {
                session.Supervisor.Refresh();
                WriteText(zip, "processes.txt", string.Join(Environment.NewLine, session.Supervisor.Snapshot().Select(p => p.Describe())));
                try { WriteText(zip, "health.txt", DescribeHealth(session.Health.Last)); } catch (InvalidOperationException) { }
            }
        }
        Log.Info($"Diagnostics bundle written: {target}");
        return target;
    }

    internal static string RedactSettings(string text)
    {
        var sb = new StringBuilder();
        foreach (var line in text.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var trimmed = line.TrimStart();
            var eq = trimmed.IndexOf('=');
            if (eq > 0 && !trimmed.StartsWith('#') && SecretRedactor.IsSensitiveName(trimmed[..eq].Trim()) && !SecretStore.IsReference(trimmed[(eq + 1)..].Trim()))
                sb.AppendLine(trimmed[..eq] + "=" + SecretRedactor.Mask);
            else sb.AppendLine(SecretRedactor.Redact(line));
        }
        return sb.ToString();
    }

    private static string Describe(LauncherOptions options, RunningSession? running)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Generated      : {DateTime.Now:O}");
        sb.AppendLine($"Launcher       : {typeof(LauncherOptions).Assembly.GetName().Version}");
        sb.AppendLine($"OS             : {RuntimeInformation.OSDescription}");
        sb.AppendLine($"Runtime        : {RuntimeInformation.FrameworkDescription} ({RuntimeInformation.ProcessArchitecture})");
        sb.AppendLine($"Processors     : {Environment.ProcessorCount}");
        sb.AppendLine($"Log level      : {options.LogLevel}");
        sb.AppendLine($"PowerShell policy : {options.PowerShellExecutionPolicy}");
        sb.AppendLine($"llama host     : {options.LlamaHostAddress}  => {NetworkPolicy.Assess(options.LlamaHostAddress).Summary}");
        sb.AppendLine($"Network exposure allowed: {options.AllowNetworkExposure}; unauthenticated allowed: {options.AllowUnauthenticatedNetworkExposure}");
        if (running != null)
        {
            sb.AppendLine($"Session engine : {running.Engine}");
            sb.AppendLine($"Session model  : {running.ModelId}");
            sb.AppendLine($"Session started: {running.StartedAt:O}");
            sb.AppendLine($"Exposure       : {running.Exposure.Summary}");
        }
        return SecretRedactor.Redact(sb.ToString());
    }

    internal static string DescribeHealth(HealthSnapshot h)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Time: {h.Time:O}");
        foreach (var c in new[] { h.InferenceLiveness, h.InferenceReadiness, h.Dsh, h.DshProcess, h.Searxng })
            sb.AppendLine($"{c.Name,-24} {c.State,-10} {c.Detail}{(c.LatencyMs.HasValue ? $" ({c.LatencyMs} ms)" : "")}");
        foreach (var p in h.Processes) sb.AppendLine($"process {p.Role} PID {p.Pid}: alive={p.Alive} ws={p.WorkingSetBytes / 1048576} MB cpu={p.CpuPercent:0.0}%");
        foreach (var g in h.Gpus) sb.AppendLine($"gpu {g.Name}: util={g.UtilizationPercent} vram={g.VramUsedMb}/{g.VramTotalMb} MB temp={g.TemperatureC} ({g.Source})");
        return SecretRedactor.Redact(sb.ToString());
    }

    private static void WriteText(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        writer.Write(SecretRedactor.Redact(text));
    }
}
