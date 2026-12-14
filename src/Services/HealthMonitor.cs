using System.Diagnostics;

namespace DSHLauncher;

/// <summary>What the monitor needs to know about the running session.</summary>
internal sealed record HealthTarget(
    InferenceEngine Engine,
    string BaseUrl,
    string ApiKey,
    string ModelId,
    string DshUrl,
    bool SkipSearxng,
    string SearxngUrl);

/// <summary>
/// Periodically measures liveness, readiness, resource use and GPU telemetry. A check never overlaps another one
/// (slow endpoints cannot pile up requests), and every network call is bounded by the HTTP client timeout.
/// </summary>
internal sealed class HealthMonitor
{
    private readonly HealthTarget _target;
    private readonly ProcessSupervisor _supervisor;
    private readonly HardwareMonitor _hardware;
    private readonly SemaphoreSlim _checking = new(1, 1);
    private readonly Dictionary<int, (DateTime At, TimeSpan Cpu)> _cpuHistory = new();
    private GenerationProbeResult? _lastProbe;
    private DateTime? _lastProbeTime;

    public HealthSnapshot Last { get; private set; } = HealthSnapshot.Empty;
    public event Action<HealthSnapshot>? Updated;

    public HealthMonitor(HealthTarget target, ProcessSupervisor supervisor, HardwareMonitor hardware)
    {
        _target = target; _supervisor = supervisor; _hardware = hardware;
    }

    public async Task<HealthSnapshot> CheckAsync(CancellationToken ct = default)
    {
        if (!await _checking.WaitAsync(0, ct).ConfigureAwait(false)) return Last;       // a check is already running
        try
        {
            _supervisor.Refresh();
            var inferenceProcess = _supervisor.Find("inference");
            var dshProcess = _supervisor.Find("dsh");

            var healthTask = NetworkChecks.ProbeHttpAsync(_target.BaseUrl.TrimEnd('/') + "/health", ct);
            var readyTask = CheckReadinessAsync(ct);
            var dshTask = NetworkChecks.ProbeHttpAsync(_target.DshUrl, ct);
            var searxTask = _target.SkipSearxng ? Task.FromResult((Healthy: false, Error: "")) : NetworkChecks.IsSearxngHealthyAsync(_target.SearxngUrl, ct);
            _hardware.RequestRefresh(ct);                 // GPU tools can take seconds: refresh in the background, show the latest sample
            await Task.WhenAll(healthTask, readyTask, dshTask, searxTask).ConfigureAwait(false);

            var snapshot = new HealthSnapshot(
                DateTime.Now,
                Liveness(inferenceProcess, await healthTask.ConfigureAwait(false)),
                await readyTask.ConfigureAwait(false),
                DshHttp(await dshTask.ConfigureAwait(false)),
                DshProc(dshProcess),
                Searxng(await searxTask.ConfigureAwait(false)),
                SampleProcesses(),
                _hardware.Latest,
                _lastProbe, _lastProbeTime);
            Last = snapshot;
            Updated?.Invoke(snapshot);
            return snapshot;
        }
        finally { _checking.Release(); }
    }

    private ComponentHealth Liveness(ManagedProcess? process, HttpProbeResult http)
    {
        const string name = "Inference (liveness)";
        if (process != null && process.HasExited)
            return new ComponentHealth(name, HealthState.Stopped, $"process exited{(process.ExitCode.HasValue ? $" (code {process.ExitCode})" : "")}");
        if (!http.Reachable) return new ComponentHealth(name, HealthState.Unhealthy, "not answering HTTP: " + http.Error, http.LatencyMs);
        return new ComponentHealth(name, HealthState.Healthy, $"alive, HTTP {http.StatusCode}", http.LatencyMs);
    }

    private async Task<ComponentHealth> CheckReadinessAsync(CancellationToken ct)
    {
        const string name = "Inference (readiness)";
        var apiKey = string.IsNullOrWhiteSpace(_target.ApiKey) ? null : _target.ApiKey;
        var watch = Stopwatch.StartNew();
        var healthy = await NetworkChecks.IsInferenceHealthyAsync(_target.BaseUrl, apiKey, requireStatusOk: _target.Engine == InferenceEngine.LlamaCpp, ct: ct).ConfigureAwait(false);
        if (!healthy) return new ComponentHealth(name, HealthState.Unhealthy, "/health is not reporting ok (model may still be loading)", watch.ElapsedMilliseconds);
        var ids = await NetworkChecks.GetModelIdsAsync(_target.BaseUrl, apiKey, ct).ConfigureAwait(false);
        if (ids.Count == 0) return new ComponentHealth(name, HealthState.Degraded, "healthy, but /v1/models returned no models", watch.ElapsedMilliseconds);
        if (!string.IsNullOrWhiteSpace(_target.ModelId) && !ids.Contains(_target.ModelId, StringComparer.Ordinal))
            return new ComponentHealth(name, HealthState.Degraded, $"healthy, but '{_target.ModelId}' is not advertised (found: {string.Join(", ", ids)})", watch.ElapsedMilliseconds);
        if (_lastProbe is { Ok: false } failed)
            return new ComponentHealth(name, HealthState.Degraded, "model listed, but the last generation probe failed: " + failed.Error, watch.ElapsedMilliseconds);
        var probeNote = _lastProbe is { Ok: true } ok ? $", last generation {ok.LatencyMs} ms" : "";
        return new ComponentHealth(name, HealthState.Healthy, $"ready, model '{_target.ModelId}' available{probeNote}", watch.ElapsedMilliseconds);
    }

    private static ComponentHealth DshHttp(HttpProbeResult http) =>
        http.Reachable && http.StatusCode < 500
            ? new ComponentHealth("DSH Web", HealthState.Healthy, $"HTTP {http.StatusCode}", http.LatencyMs)
            : http.Reachable
                ? new ComponentHealth("DSH Web", HealthState.Degraded, $"HTTP {http.StatusCode}", http.LatencyMs)
                : new ComponentHealth("DSH Web", HealthState.Unhealthy, "not answering: " + http.Error, http.LatencyMs);

    private static ComponentHealth DshProc(ManagedProcess? process)
    {
        if (process == null) return new ComponentHealth("DSH process", HealthState.Unknown, "not tracked");
        return process.HasExited
            ? new ComponentHealth("DSH process", HealthState.Stopped, $"exited{(process.ExitCode.HasValue ? $" (code {process.ExitCode})" : "")}")
            : new ComponentHealth("DSH process", HealthState.Healthy, $"running (PID {process.Pid})");
    }

    private ComponentHealth Searxng((bool Healthy, string Error) check) =>
        _target.SkipSearxng
            ? new ComponentHealth("SearXNG", HealthState.Skipped, "skipped by choice")
            : check.Healthy ? new ComponentHealth("SearXNG", HealthState.Healthy, "answering search queries")
                            : new ComponentHealth("SearXNG", HealthState.Unhealthy, check.Error);

    private List<ProcessResourceSample> SampleProcesses()
    {
        var samples = new List<ProcessResourceSample>();
        var now = DateTime.UtcNow;
        foreach (var managed in _supervisor.Snapshot())
        {
            if (managed.Pid <= 0) continue;
            try
            {
                using var process = Process.GetProcessById(managed.Pid);
                if (process.HasExited) { samples.Add(new ProcessResourceSample(managed.Role, managed.Pid, 0, 0, 0, false)); continue; }
                process.Refresh();
                var cpu = process.TotalProcessorTime;
                var percent = 0.0;
                if (_cpuHistory.TryGetValue(managed.Pid, out var previous) && now > previous.At)
                    percent = Math.Clamp((cpu - previous.Cpu).TotalSeconds / (now - previous.At).TotalSeconds / Environment.ProcessorCount * 100.0, 0, 100);
                _cpuHistory[managed.Pid] = (now, cpu);
                samples.Add(new ProcessResourceSample(managed.Role, managed.Pid, process.WorkingSet64, process.PrivateMemorySize64, percent, true));
            }
            catch { samples.Add(new ProcessResourceSample(managed.Role, managed.Pid, 0, 0, 0, false)); }
        }
        return samples;
    }

    /// <summary>Runs one real generation and keeps the result so readiness reflects it.</summary>
    public async Task<GenerationProbeResult> RunGenerationProbeAsync(int maxTokens = 1, string prompt = "Reply with the single word: ok", CancellationToken ct = default)
    {
        var result = await NetworkChecks.GenerationProbeAsync(_target.BaseUrl, _target.ModelId,
            string.IsNullOrWhiteSpace(_target.ApiKey) ? null : _target.ApiKey, maxTokens, prompt, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        _lastProbe = result; _lastProbeTime = DateTime.Now;
        return result;
    }
}
