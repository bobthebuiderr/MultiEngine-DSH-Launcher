using System.Diagnostics;

namespace DSHLauncher;

internal sealed record PreflightReport(IReadOnlyList<string> Warnings)
{
    public bool HasWarnings => Warnings.Count > 0;
}

/// <summary>
/// Looks for competing GPU workloads before a launch: other inference servers that are already running, and GPU memory
/// that is already heavily used. Two models fighting over VRAM usually end in a confusing out-of-memory failure minutes later.
/// </summary>
internal static class ResourcePreflight
{
    private static readonly string[] CompetingProcessNames =
        ["llama-server", "llama-cli", "ollama", "ollama_llama_server", "koboldcpp", "LM Studio", "lms", "text-generation-launcher", "vllm"];

    public static async Task<PreflightReport> CheckAsync(LauncherOptions options, HardwareMonitor hardware, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        // The launcher legitimately reuses or restarts the server on its own port; do not warn about that one.
        int? ownPortOwner = null;
        try { ownPortOwner = WindowsProcessLookup.GetPortOwner(options.LlamaHostAddress, options.LlamaPort); }
        catch (Exception ex) { LogService.For("preflight").Debug("Port owner lookup skipped: " + ex.Message); }   // advisory only: never block a launch
        foreach (var name in CompetingProcessNames)
        {
            Process[] found;
            try { found = Process.GetProcessesByName(name); } catch { continue; }
            foreach (var p in found)
            {
                using (p)
                {
                    if (ownPortOwner.HasValue && p.Id == ownPortOwner.Value) continue;
                    warnings.Add($"{p.ProcessName} (PID {p.Id}) is already running and may be using GPU memory.");
                }
            }
        }
        try
        {
            foreach (var gpu in await hardware.SampleAsync(ct).ConfigureAwait(false))
            {
                if (gpu.VramPercent is { } percent && gpu.VramTotalMb is > 100 && percent >= options.GpuMemoryWarningPercent)
                    warnings.Add($"{gpu.Name}: {percent:0}% of video memory is already in use ({gpu.VramUsedMb:0} of {gpu.VramTotalMb:0} MB).");
                else if (gpu.VramTotalMb == null && gpu.VramUsedMb is >= 2048)
                    warnings.Add($"{gpu.Name}: {gpu.VramUsedMb / 1024:0.0} GB of video memory is already in use.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { LogService.For("preflight").Debug("GPU preflight skipped: " + ex.Message); }
        return new PreflightReport(warnings.Distinct().ToList());
    }
}
