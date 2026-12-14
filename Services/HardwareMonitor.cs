using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DSHLauncher;

/// <summary>
/// Best-effort GPU telemetry without any vendor SDK dependency. Sources, in order of detail:
///  1. nvidia-smi (NVIDIA: utilisation, VRAM used/total, temperature)
///  2. rocm-smi / amd-smi style JSON (AMD with ROCm tooling installed)
///  3. Windows GPU performance counters via typeperf (any WDDM GPU incl. AMD: utilisation and dedicated VRAM in use)
/// Each provider fails quietly; a machine with none of them simply shows no GPU row.
/// </summary>
internal sealed class HardwareMonitor
{
    private static readonly Logger Log = LogService.For("hardware");
    private readonly SemaphoreSlim _busy = new(1, 1);
    private DateTime _lastSampleUtc = DateTime.MinValue;
    private IReadOnlyList<GpuSample> _cached = [];
    private readonly TimeSpan _minimumInterval;
    private bool _nvidiaMissing, _rocmMissing, _countersFailed;

    public HardwareMonitor(TimeSpan? minimumInterval = null) { _minimumInterval = minimumInterval ?? TimeSpan.FromSeconds(4); }

    /// <summary>The most recent sample (empty until the first one completes). Never blocks.</summary>
    public IReadOnlyList<GpuSample> Latest => _cached;

    /// <summary>Starts a refresh in the background if one is due and none is running.</summary>
    public void RequestRefresh(CancellationToken ct = default)
    {
        if (DateTime.UtcNow - _lastSampleUtc < _minimumInterval) return;
        _ = Task.Run(async () => { try { await SampleAsync(ct).ConfigureAwait(false); } catch (OperationCanceledException) { } catch (Exception ex) { Log.Debug("GPU refresh failed: " + ex.Message); } }, ct);
    }

    /// <summary>Returns a fresh sample, or the cached one if called again within the minimum interval or while a sample is running.</summary>
    public async Task<IReadOnlyList<GpuSample>> SampleAsync(CancellationToken ct = default)
    {
        if (DateTime.UtcNow - _lastSampleUtc < _minimumInterval) return _cached;
        if (!await _busy.WaitAsync(0, ct).ConfigureAwait(false)) return _cached;      // never overlap
        try
        {
            var result = new List<GpuSample>();
            if (!_nvidiaMissing) result.AddRange(await TryNvidiaAsync(ct).ConfigureAwait(false));
            if (result.Count == 0 && !_rocmMissing) result.AddRange(await TryRocmAsync(ct).ConfigureAwait(false));
            if (result.Count == 0 && !_countersFailed) result.AddRange(await TryCountersAsync(ct).ConfigureAwait(false));
            _cached = result;
            _lastSampleUtc = DateTime.UtcNow;
            return result;
        }
        finally { _busy.Release(); }
    }

    private async Task<IReadOnlyList<GpuSample>> TryNvidiaAsync(CancellationToken ct)
    {
        var exe = ProcessTools.FindOnPath("nvidia-smi", ".exe");
        if (exe == null) { _nvidiaMissing = true; return []; }
        try
        {
            var r = await ProcessTools.RunCaptureAsync(exe, ["--query-gpu=name,utilization.gpu,memory.used,memory.total,temperature.gpu", "--format=csv,noheader,nounits"],
                timeout: TimeSpan.FromSeconds(5), ct: ct).ConfigureAwait(false);
            return r.ExitCode == 0 ? ParseNvidiaSmi(r.Stdout) : [];
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Log.Debug("nvidia-smi failed: " + ex.Message); return []; }
    }

    private async Task<IReadOnlyList<GpuSample>> TryRocmAsync(CancellationToken ct)
    {
        var exe = ProcessTools.FindOnPath("rocm-smi", ".exe", ".cmd", ".bat") ?? ProcessTools.FindOnPath("amd-smi", ".exe", ".cmd", ".bat");
        if (exe == null) { _rocmMissing = true; return []; }
        try
        {
            var isAmdSmi = Path.GetFileNameWithoutExtension(exe).Equals("amd-smi", StringComparison.OrdinalIgnoreCase);
            string[] args = isAmdSmi ? ["metric", "--json"] : ["--showuse", "--showmemuse", "--showtemp", "--showproductname", "--json"];
            var r = await ProcessTools.RunCaptureExternalAsync(exe, args, timeout: TimeSpan.FromSeconds(8), ct: ct).ConfigureAwait(false);
            return r.ExitCode == 0 ? ParseRocmSmiJson(r.Stdout) : [];
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Log.Debug("rocm-smi failed: " + ex.Message); return []; }
    }

    private async Task<IReadOnlyList<GpuSample>> TryCountersAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return [];
        try
        {
            var typeperf = Path.Combine(Environment.SystemDirectory, "typeperf.exe");
            if (!File.Exists(typeperf)) { _countersFailed = true; return []; }
            var r = await ProcessTools.RunCaptureAsync(typeperf,
                [@"\GPU Adapter Memory(*)\Dedicated Usage", @"\GPU Engine(*)\Utilization Percentage", "-sc", "1"],
                timeout: TimeSpan.FromSeconds(10), ct: ct).ConfigureAwait(false);
            var samples = r.ExitCode == 0 ? ParseTypeperf(r.Stdout) : [];
            if (samples.Count == 0) _countersFailed = true;
            return samples;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Log.Debug("typeperf GPU counters failed: " + ex.Message); _countersFailed = true; return []; }
    }

    // ------------------------------------------------------------------ pure parsers (unit-tested)

    internal static IReadOnlyList<GpuSample> ParseNvidiaSmi(string csv)
    {
        var result = new List<GpuSample>();
        foreach (var raw in csv.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = raw.Split(',').Select(p => p.Trim()).ToArray();
            if (parts.Length < 5) continue;
            result.Add(new GpuSample(parts[0], Num(parts[1]), Num(parts[2]), Num(parts[3]), Num(parts[4]), "nvidia-smi"));
        }
        return result;
    }

    internal static IReadOnlyList<GpuSample> ParseRocmSmiJson(string json)
    {
        var result = new List<GpuSample>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            // amd-smi may wrap cards in an array; rocm-smi uses {"card0": {...}}.
            IEnumerable<(string Name, JsonElement Card)> cards = root.ValueKind == JsonValueKind.Array
                ? root.EnumerateArray().Select((e, i) => ($"GPU {i}", e))
                : root.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Object).Select(p => (p.Name, p.Value));
            foreach (var (name, card) in cards)
            {
                string label = name; double? use = null, memPct = null, temp = null;
                foreach (var prop in card.EnumerateObject())
                {
                    var key = prop.Name.ToLowerInvariant();
                    var text = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : prop.Value.ToString();
                    if (key.Contains("product name") || key.Contains("card series") || key == "card model") { if (!string.IsNullOrWhiteSpace(text)) label = $"{text} ({name})"; }
                    else if (key.Contains("memory use") || key.Contains("vram")) memPct ??= Num(text);
                    else if (key.Contains("gpu use") || key.Contains("gfx_activity")) use ??= Num(text);
                    else if (key.Contains("temperature") && key.Contains("edge")) temp ??= Num(text);
                    else if (key.Contains("temperature") && temp == null) temp = Num(text);
                }
                if (use.HasValue || memPct.HasValue || temp.HasValue)
                    result.Add(new GpuSample(label, use, null, null, temp, "rocm-smi") { });
                if (memPct.HasValue && result.Count > 0)
                {
                    // rocm-smi reports memory as a percentage only; express it against a nominal 100 so VramPercent works.
                    var last = result[^1];
                    result[^1] = last with { VramUsedMb = memPct, VramTotalMb = 100 };
                }
            }
        }
        catch (Exception ex) { Log.Debug("Could not parse rocm-smi output: " + ex.Message); }
        return result;
    }

    private static readonly Regex AdapterInstance = new(@"GPU Adapter Memory\(luid_0x([0-9A-Fa-f]+)_0x([0-9A-Fa-f]+)_phys_(\d+)\)", RegexOptions.Compiled);
    private static readonly Regex EngineInstance = new(@"GPU Engine\(pid_\d+_luid_0x([0-9A-Fa-f]+)_0x([0-9A-Fa-f]+)_phys_(\d+)_eng_\d+_engtype_([^)]+)\)", RegexOptions.Compiled);

    /// <summary>
    /// Parses "typeperf -sc 1" CSV for GPU Adapter Memory(*)\Dedicated Usage and GPU Engine(*)\Utilization Percentage.
    /// Utilisation per adapter = the busiest engine type (summed over processes), which matches how Task Manager reports it.
    /// </summary>
    internal static IReadOnlyList<GpuSample> ParseTypeperf(string csv)
    {
        var lines = csv.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Where(l => l.StartsWith('"')).ToList();
        if (lines.Count < 2) return [];
        var headers = SplitCsv(lines[0]);
        var values = SplitCsv(lines[1]);
        var memory = new Dictionary<string, double>();
        var engines = new Dictionary<string, Dictionary<string, double>>();
        for (var i = 1; i < headers.Count && i < values.Count; i++)
        {
            if (!double.TryParse(values[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) continue;
            var mem = AdapterInstance.Match(headers[i]);
            if (mem.Success && headers[i].EndsWith("Dedicated Usage", StringComparison.OrdinalIgnoreCase))
            {
                var key = $"{mem.Groups[1].Value}:{mem.Groups[2].Value}:{mem.Groups[3].Value}";
                memory[key] = memory.GetValueOrDefault(key) + value;
                continue;
            }
            var eng = EngineInstance.Match(headers[i]);
            if (eng.Success)
            {
                var key = $"{eng.Groups[1].Value}:{eng.Groups[2].Value}:{eng.Groups[3].Value}";
                if (!engines.TryGetValue(key, out var byType)) engines[key] = byType = new();
                var type = eng.Groups[4].Value;
                byType[type] = byType.GetValueOrDefault(type) + value;
            }
        }
        var keys = memory.Keys.Union(engines.Keys).OrderBy(k => k).ToList();
        var result = new List<GpuSample>();
        var index = 0;
        foreach (var key in keys)
        {
            double? util = engines.TryGetValue(key, out var t) && t.Count > 0 ? Math.Min(100, t.Values.Max()) : null;
            double? vram = memory.TryGetValue(key, out var bytes) ? bytes / (1024.0 * 1024.0) : null;
            // Adapters that report nothing at all (e.g. the Basic Render Driver) are noise.
            if ((vram ?? 0) < 1 && (util ?? 0) < 0.01 && keys.Count > 1) { index++; continue; }
            result.Add(new GpuSample($"GPU {index++}", util, vram, null, null, "Windows counters"));
        }
        return result;
    }

    private static List<string> SplitCsv(string line)
    {
        var fields = new List<string>();
        foreach (Match m in Regex.Matches(line, "\"((?:[^\"]|\"\")*)\"|([^,]+)"))
            fields.Add(m.Groups[1].Success ? m.Groups[1].Value.Replace("\"\"", "\"") : m.Groups[2].Value);
        return fields;
    }

    private static double? Num(string? text) =>
        double.TryParse(text?.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
}
