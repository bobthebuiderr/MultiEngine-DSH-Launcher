using System.Diagnostics;

namespace DSHLauncher;

/// <summary>llama.cpp's llama-server, serving a single GGUF file.</summary>
internal sealed class LlamaEngine : IInferenceEngine
{
    private static readonly Logger Log = LogService.For("llama");
    private List<string> _tokens = [];
    private string _apiKey = "";
    private ExposureAssessment _exposure = new(ExposureKind.Loopback, "127.0.0.1", ["127.0.0.1"]);
    private string _llamaServer = "";

    public InferenceEngine Id => InferenceEngine.LlamaCpp;
    public string Name => "llama.cpp";
    public EngineCapabilities Capabilities { get; } = new("GGUF model file", false, true, true, true);

    public Task ValidateAsync(EngineContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var o = ctx.Options; var request = ctx.Request;
        _llamaServer = ProcessPlanner.ValidateExecutable(o.LlamaServer);
        if (!Directory.Exists(o.LlamaDirectory)) throw new DirectoryNotFoundException($"llama.cpp directory not found: {o.LlamaDirectory}");
        if (!File.Exists(request.ModelPath)) throw new FileNotFoundException("Selected GGUF model was not found.", request.ModelPath);

        var parsed = TextParsing.ParseArguments(request.ServerArgumentsText);
        foreach (var warning in TextParsing.ValidateLlamaArguments(parsed, o)) Log.Warn(warning);
        _tokens = ctx.Secrets != null ? ctx.Secrets.ResolveArguments(parsed) : parsed;

        // Network exposure policy: loopback by default, explicit opt-in for the network, authentication required when exposed.
        var environment = ctx.Environment.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var note in NetworkPolicy.EvaluateLlamaLaunch(o, _tokens, environment))
            Log.Warn(note);
        _exposure = NetworkPolicy.Assess(o.LlamaHostAddress);
        _apiKey = NetworkPolicy.ExtractLlamaApiKey(_tokens, environment) ?? "";
        SecretRedactor.Register(_apiKey);
        return Task.CompletedTask;
    }

    public async Task<EngineStartResult> StartAsync(EngineContext ctx, CancellationToken ct)
    {
        var o = ctx.Options; var request = ctx.Request;
        ctx.Status("Checking for an existing llama-server...");
        var notes = new List<string>();
        var ownerPid = WindowsProcessLookup.GetPortOwner(o.LlamaHostAddress, o.LlamaPort);
        if (ownerPid.HasValue)
        {
            using var owner = ProcessInfo.TryGetProcess(ownerPid.Value);
            if (owner == null) throw new InvalidOperationException($"Port {o.LlamaPort} is occupied by PID {ownerPid}, but its process could not be identified.");
            if (!owner.ProcessName.Equals("llama-server", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Port {o.LlamaPort} is occupied by {owner.ProcessName} (PID {ownerPid}), not llama-server.");
            var healthy = await NetworkChecks.IsInferenceHealthyAsync(o.LlamaBaseUrl, requireStatusOk: true, ct: ct).ConfigureAwait(false);
            var identity = await NetworkChecks.CheckModelIdentityAsync(o.LlamaBaseUrl, request.ModelAlias, NullIfEmpty(_apiKey), requireSingleModel: true, ct: ct).ConfigureAwait(false);
            if (!request.ForceRestart && healthy && identity.Match)
            {
                Log.Info($"Reusing existing healthy llama-server PID {ownerPid}.");
                var external = ctx.Supervisor.RegisterExternal("inference", ownerPid.Value, ProcessInfo.TryGetExecutablePath(ownerPid.Value) ?? "llama-server");
                return Result(o, request, external, reused: true, started: false, "(reused existing server; no launcher log file)", "", "", ["Reused an existing llama-server; it was not started by this launcher."]);
            }
            var ownerPath = ProcessInfo.TryGetExecutablePath(ownerPid.Value);
            if (ownerPath == null || !ProcessInfo.SamePath(ownerPath, _llamaServer))
                throw new InvalidOperationException(
                    $"Port {o.LlamaPort} belongs to a llama-server process from a different or unverifiable installation ('{ownerPath ?? "path unavailable"}'). The launcher will not terminate it. Stop it manually or configure the matching llama-server.exe path.");
            ctx.Status($"Stopping existing llama-server PID {ownerPid}...");
            ProcessTools.StopTree(owner, "existing llama-server");
            await WaitForPortReleaseAsync(o, ct).ConfigureAwait(false);
        }

        var args = new List<string> { "-m", request.ModelPath, "--alias", request.ModelAlias };
        args.AddRange(_tokens);
        args.AddRange(["--host", o.LlamaHostAddress, "--port", o.LlamaPort.ToString()]);

        LogService.Rotate(o, "llama-server-*.log");
        var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var stdout = Path.Combine(o.Paths.LogsDirectory, $"llama-server-{timestamp}.stdout.log");
        var stderr = Path.Combine(o.Paths.LogsDirectory, $"llama-server-{timestamp}.stderr.log");
        ctx.Status("Starting llama-server...");
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = o.LlamaDirectory + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? "")
        };
        if (ctx.Environment.TryGetValue("LLAMA_API_KEY", out var serverKey) && !string.IsNullOrWhiteSpace(serverKey))
            environment["LLAMA_API_KEY"] = serverKey;

        var logged = ProcessTools.StartLogged(_llamaServer, args, o.LlamaDirectory, environment, stdout, stderr);
        var managed = ctx.Supervisor.RegisterOwned("inference", logged.Process, _llamaServer, ProcessLifetime.StopOnLauncherExit,
            stopOnStartupFailure: true, logged, [stdout, stderr], supportsCtrlC: true);
        Log.Info($"llama-server started with PID {logged.Process.Id}.");
        return Result(o, request, managed, reused: false, started: true, stderr, stdout, stderr, notes);
    }

    private EngineStartResult Result(LauncherOptions o, LaunchRequest request, ManagedProcess process, bool reused, bool started,
        string log, string stdout, string stderr, IReadOnlyList<string> notes) => new()
    {
        ServedModelId = request.ModelAlias,
        BaseUrl = o.LlamaBaseUrl,
        HostAndPort = o.LlamaClientHostAndPort,
        ApiKey = _apiKey,
        StartedByLauncher = started,
        Reused = reused,
        InferenceLog = log, StdoutLog = stdout, StderrLog = stderr,
        Process = process,
        Exposure = _exposure,
        Notes = notes
    };

    public async Task<EngineStartResult> VerifyAsync(EngineContext ctx, EngineStartResult started, CancellationToken ct)
    {
        if (started.Reused) return started;
        var o = ctx.Options;
        var process = started.Process?.Process ?? throw new InvalidOperationException("The llama-server process handle is not available.");
        var apiKey = NullIfEmpty(_apiKey);
        var startedAt = DateTime.UtcNow;
        var deadline = startedAt.AddSeconds(o.StartupTimeoutSeconds);
        var healthy = false;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            process.Refresh();
            if (process.HasExited)
                throw new InvalidOperationException($"llama-server exited during startup (exit code {process.ExitCode}).\r\n\r\n{LogService.Tail(started.StderrLog)}");
            ctx.Status($"Loading model '{started.ServedModelId}'... {(int)(DateTime.UtcNow - startedAt).TotalSeconds}s elapsed");
            if (await NetworkChecks.IsInferenceHealthyAsync(started.BaseUrl, apiKey, requireStatusOk: true, ct: ct).ConfigureAwait(false)) { healthy = true; break; }
            await Task.Delay(o.HealthPollMilliseconds, ct).ConfigureAwait(false);
        }
        if (!healthy) throw new TimeoutException($"llama-server did not become healthy within {o.StartupTimeoutSeconds} seconds.\r\n\r\n{LogService.Tail(started.StderrLog)}");

        var identityDeadline = DateTime.UtcNow.AddSeconds(15);
        (bool Match, List<string> Ids) identity;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            identity = await NetworkChecks.CheckModelIdentityAsync(started.BaseUrl, started.ServedModelId, apiKey, requireSingleModel: true, ct: ct).ConfigureAwait(false);
            if (identity.Match) break;
            process.Refresh();
            if (process.HasExited)
                throw new InvalidOperationException($"llama-server exited while verifying its model identity (exit code {process.ExitCode}).\r\n\r\n{LogService.Tail(started.StderrLog)}");
            if (DateTime.UtcNow >= identityDeadline) break;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        if (!identity.Match)
            throw new InvalidOperationException($"llama-server is healthy but /v1/models does not expose the expected model ID '{started.ServedModelId}'. Reported IDs: {(identity.Ids.Count == 0 ? "(unavailable)" : string.Join(", ", identity.Ids))}.\r\n\r\n{LogService.Tail(started.StderrLog)}");
        Log.Info($"Verified llama-server model identity: {started.ServedModelId}.");
        return started;
    }

    public async Task<EngineHealth> GetHealthAsync(EngineStartResult started, CancellationToken ct)
    {
        var alive = started.Process == null || !started.Process.HasExited;
        if (!alive) return new EngineHealth(false, false, "process exited");
        var ready = await NetworkChecks.IsInferenceHealthyAsync(started.BaseUrl, NullIfEmpty(started.ApiKey), requireStatusOk: true, ct: ct).ConfigureAwait(false);
        return new EngineHealth(true, ready, ready ? "ready" : "not ready");
    }

    public async Task StopAsync(EngineContext ctx, EngineStartResult started, CancellationToken ct)
    {
        if (started.Process != null) await ctx.Supervisor.StopAsync(started.Process, "stop requested", ct).ConfigureAwait(false);
    }

    private static async Task WaitForPortReleaseAsync(LauncherOptions o, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(o.PortReleaseTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (WindowsProcessLookup.GetPortOwner(o.LlamaHostAddress, o.LlamaPort) == null) return;
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        throw new TimeoutException($"llama-server did not release port {o.LlamaPort} within {o.PortReleaseTimeoutSeconds} seconds.");
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
