using System.Diagnostics;

namespace DSHLauncher;

/// <summary>
/// Coordinates a launch: SearXNG, the selected inference engine, and DSH. It owns no engine-specific logic (see
/// <see cref="IInferenceEngine"/>), delegates process lifecycle to <see cref="ProcessSupervisor"/>, runs the launch as a staged
/// transaction (<see cref="StartupPipeline"/>), and tears everything down through <see cref="ShutdownCoordinator"/>.
/// </summary>
internal sealed class LauncherOrchestrator : ISessionController
{
    private static readonly Logger Log = LogService.For("orchestrator");

    private readonly LauncherOptions _options;
    private readonly Action<string> _status;
    private readonly CancellationToken _cancellationToken;
    private readonly SecretStore? _secrets;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly DshService _dshService;

    private IInferenceEngine? _engine;
    private EngineContext? _engineContext;
    private EngineStartResult? _result;
    private RunningSession? _session;
    private HealthMonitor? _health;
    private SearxngResult? _searxng;
    private Dictionary<string, string> _dshEnvironment = new(StringComparer.OrdinalIgnoreCase);
    private string _dshExecutable = "";
    private string _workingDirectory = "";
    private int _restarts;
    private string _endReason = "closed";
    private LaunchRequest? _request;

    public ProcessSupervisor Supervisor { get; }
    public ShutdownCoordinator Shutdown { get; } = new();
    public HardwareMonitor Hardware { get; } = new();
    public LauncherOptions Options => _options;
    public HealthMonitor Health => _health ?? throw new InvalidOperationException("The session has not started yet.");
    public event Action<string>? Notice;

    public LauncherOrchestrator(LauncherOptions options, Action<string> status, CancellationToken cancellationToken, SecretStore? secrets = null)
    {
        _options = options;
        _status = status;
        _cancellationToken = cancellationToken;
        _secrets = secrets;
        _dshService = new DshService(options, status);
        Supervisor = new ProcessSupervisor(TimeSpan.FromSeconds(options.ProcessTerminationTimeoutSeconds), options.Paths.ActiveSessionFile);
        Supervisor.ProcessExited += OnProcessExited;
        ConfigureShutdown();
    }

    // =====================================================================================================
    //  Launch
    // =====================================================================================================

    public async Task<RunningSession> StartAsync(LaunchRequest request)
    {
        var clock = Stopwatch.StartNew();
        _request = request;
        _engine = EngineRegistry.Create(request.Engine);
        Log.Info(request.Engine == InferenceEngine.Strata
            ? $"Launch requested: Strata profile={request.StrataProfileName}."
            : $"Launch requested: {_engine.Name}, model={request.ModelId}.");

        var pipeline = new StartupPipeline(DiagnosticsFor);
        pipeline.StageStarted += stage => _status(StageStatus(stage));
        // Always available: anything this attempt started that is flagged "stop on startup failure" is stopped again.
        pipeline.RegisterRollback("stop processes started by this attempt", () => Supervisor.StopForFailedStartupAsync(CancellationToken.None));

        Dictionary<string, string> resolvedEnvironment = new(StringComparer.OrdinalIgnoreCase);
        string? dshExecutable = null;

        pipeline.Add(new StageDefinition
        {
            Stage = StartupStage.Initialising,
            Timeout = TimeSpan.FromSeconds(30),
            Run = _ =>
            {
                Directory.CreateDirectory(_options.Paths.LogsDirectory);
                if (!string.IsNullOrWhiteSpace(request.Workspace) && !Directory.Exists(request.Workspace))
                    throw new DirectoryNotFoundException($"The selected DSH workspace no longer exists: {request.Workspace}");
                // secret:NAME references become real values here, in memory only, and are registered for log redaction.
                resolvedEnvironment = _secrets != null
                    ? _secrets.ResolveEnvironment(request.ExtraEnvironment)
                    : new Dictionary<string, string>(request.ExtraEnvironment, StringComparer.OrdinalIgnoreCase);
                _engineContext = new EngineContext
                {
                    Options = _options, Request = request, Supervisor = Supervisor, Status = _status,
                    Environment = resolvedEnvironment, Secrets = _secrets
                };
                return Task.CompletedTask;
            },
            SuccessCondition = () => _engineContext == null ? "the engine context was not created" : null
        });

        pipeline.Add(new StageDefinition
        {
            Stage = StartupStage.Validating,
            Timeout = TimeSpan.FromMinutes(3),
            EntryCondition = () => _engineContext == null ? "initialisation did not complete" : null,
            // Validate everything BEFORE touching Docker or starting any process: a bad path must not trigger unrelated side effects.
            Run = async ct =>
            {
                dshExecutable = _dshService.ResolveCommand();
                await _engine!.ValidateAsync(_engineContext!, ct).ConfigureAwait(false);
            },
            SuccessCondition = () => dshExecutable == null ? "DSH command was not resolved" : null
        });

        pipeline.Add(new StageDefinition
        {
            Stage = StartupStage.StartingDependencies,
            Timeout = TimeSpan.FromSeconds(_options.SearxngStartupTimeoutSeconds + _options.DockerStartupTimeoutSeconds + _options.SearxngComposeTimeoutSeconds + 60),
            Run = async ct =>
            {
                if (request.SkipSearxng) { Log.Info("Skipping SearXNG startup (disabled by user)."); return; }
                _status("Checking SearXNG...");
                try { _searxng = await new SearxngService(_options, _status).EnsureRunningAsync(ct).ConfigureAwait(false); }
                catch (SearxngStartupException ex) { pipeline.RegisterRollback("stop SearXNG started by this attempt", ex.Rollback); throw; }
                if (_searxng.Rollback != null) pipeline.RegisterRollback("stop SearXNG started by this attempt", _searxng.Rollback);
            }
        });

        pipeline.Add(new StageDefinition
        {
            Stage = StartupStage.StartingInference,
            Timeout = TimeSpan.FromSeconds(_options.PortReleaseTimeoutSeconds + 180),
            EntryCondition = () => dshExecutable == null ? "DSH command not resolved" : null,
            Run = async ct => _result = await _engine!.StartAsync(_engineContext!, ct).ConfigureAwait(false),
            SuccessCondition = () => _result == null ? "the engine did not report a started server" : null
        });

        pipeline.Add(new StageDefinition
        {
            Stage = StartupStage.VerifyingInference,
            Timeout = TimeSpan.FromSeconds(_options.StartupTimeoutSeconds + 60),
            EntryCondition = () => _result == null ? "inference was not started" : null,
            Run = async ct => _result = await _engine!.VerifyAsync(_engineContext!, _result!, ct).ConfigureAwait(false),
            SuccessCondition = () => string.IsNullOrWhiteSpace(_result?.ServedModelId) ? "no served model ID was established" : null
        });

        DshLaunch? dsh = null;
        pipeline.Add(new StageDefinition
        {
            Stage = StartupStage.StartingDsh,
            Timeout = TimeSpan.FromMinutes(12),      // includes the optional DSH update
            EntryCondition = () => _result == null ? "inference is not verified" : null,
            Run = async ct =>
            {
                _status("Configuring DSH environment...");
                _dshEnvironment = BuildDshEnvironment(request, resolvedEnvironment, _result!);
                if (request.Engine == InferenceEngine.Strata) _dshService.ValidateStrataProvider(_result!.ServedModelId, _result.BaseUrl);
                if (request.UpdateDsh) await _dshService.UpdateAsync(dshExecutable!, _dshEnvironment, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                _status("Launching DSH Web...");
                _dshExecutable = dshExecutable!;
                _workingDirectory = string.IsNullOrWhiteSpace(request.Workspace) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : request.Workspace;
                var started = _dshService.Start(Supervisor, _dshExecutable, _workingDirectory, _dshEnvironment);
                dsh = new DshLaunch(started.Process, started.Stdout, started.Stderr);
            },
            SuccessCondition = () => dsh == null ? "DSH was not started" : null
        });

        pipeline.Add(new StageDefinition
        {
            Stage = StartupStage.VerifyingDsh,
            Timeout = TimeSpan.FromSeconds(_options.DshStartupTimeoutSeconds + 30),
            EntryCondition = () => dsh == null ? "DSH is not running" : null,
            Run = ct => _dshService.VerifyAsync(dsh!.Process, dsh.Stderr, ct),
            SuccessCondition = () => dsh!.Process.HasExited ? "DSH is no longer running" : null
        });

        pipeline.Add(new StageDefinition { Stage = StartupStage.Ready, Run = _ => Task.CompletedTask });

        try
        {
            await pipeline.RunAsync(_cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            RecordLaunch(request, clock, false, "cancelled", "cancelled by user");
            throw;
        }
        catch (StartupFailedException ex)
        {
            RecordLaunch(request, clock, false, StartupStageNames.Display(ex.Stage), ex.InnerException?.Message ?? ex.Message);
            // Surface the stage, the evidence and what was rolled back; the form shows this text verbatim.
            throw new InvalidOperationException(BuildFailureText(ex), ex);
        }

        _session = BuildSession(request, _result!, dsh!);
        _health = new HealthMonitor(new HealthTarget(request.Engine, _result!.BaseUrl, _result.ApiKey, _result.ServedModelId,
            _options.DshWebUrl, request.SkipSearxng, _options.SearxngBaseUrl), Supervisor, Hardware);
        RecordLaunch(request, clock, true, "", "");
        Log.Info($"DSH started with PID {dsh!.Process.Pid}; stdout={dsh.Stdout}; stderr={dsh.Stderr}.");
        _status("Ready.");
        return _session;
    }

    private Dictionary<string, string> BuildDshEnvironment(LaunchRequest request, Dictionary<string, string> resolved, EngineStartResult result)
    {
        var env = new Dictionary<string, string>(resolved, StringComparer.OrdinalIgnoreCase);
        if (!request.SkipSearxng) env["SEARXNG_BASE_URL"] = _options.SearxngBaseUrl;
        if (request.Engine == InferenceEngine.Strata)
        {
            // DSH's existing OpenAI-compatible provider may retain apiKeyEnv=LLAMA_CPP_API_KEY.
            env["LLAMA_CPP_API_KEY"] = result.ApiKey;
            env["STRATA_API_KEY"] = result.ApiKey;
            env["STRATA_HOST"] = result.HostAndPort;
        }
        else
        {
            // Preserve the llama.cpp directory on PATH for ROCm DLL resolution; an explicit PATH in dsh-env.txt wins.
            if (!resolved.ContainsKey("PATH"))
                env["PATH"] = _options.LlamaDirectory + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? "");
            // If the server demands a key, DSH must present it.
            if (!string.IsNullOrEmpty(result.ApiKey) && !env.ContainsKey("LLAMA_CPP_API_KEY")) env["LLAMA_CPP_API_KEY"] = result.ApiKey;
        }
        return env;
    }

    private sealed record DshLaunch(ManagedProcess Process, string Stdout, string Stderr);

    private RunningSession BuildSession(LaunchRequest request, EngineStartResult result, DshLaunch dsh)
    {
        var details = new List<string>
        {
            $"Inference engine : {_engine!.Name}",
            $"Model ID         : {result.ServedModelId}"
        };
        if (request.Engine == InferenceEngine.LlamaCpp) details.Add($"Model file       : {request.ModelPath}");
        else
        {
            details.Add($"Strata profile   : {request.StrataProfileName}");
            details.Add($"Strata CLI       : {result.StrataExecutable}");
        }
        details.Add($"API endpoint     : {result.BaseUrl}/v1");
        details.Add($"Network exposure : {result.Exposure.Summary}");
        details.Add($"Authentication   : {(string.IsNullOrEmpty(result.ApiKey) ? "none configured" : "API key required")}");
        details.Add($"SearXNG          : {(request.SkipSearxng ? "(skipped)" : _options.SearxngBaseUrl)}");
        details.Add($"DSH Web          : {_options.DshWebUrl}");
        details.Add($"Workspace        : {(string.IsNullOrWhiteSpace(request.Workspace) ? "(none)" : request.Workspace)}");
        details.Add($"Inference log    : {result.InferenceLog}");
        details.Add($"DSH stdout log   : {dsh.Stdout}");
        details.Add($"DSH stderr log   : {dsh.Stderr}");
        details.Add($"Data folder      : {_options.Paths.Root}");
        details.Add("");
        details.Add("The DSH custom OpenAI-compatible provider must point to the API endpoint above.");
        if (request.Engine == InferenceEngine.Strata) details.Add("For Strata, the DSH model ID must exactly match the ID returned by /v1/models.");
        details.Add("Closing the supervisor stops only an inference server started by this launcher.");
        details.Add(request.SkipSearxng ? "DSH is intentionally left running." : "SearXNG and DSH are intentionally left running.");
        foreach (var note in result.Notes) details.Add("Note: " + note);

        return new RunningSession
        {
            Engine = request.Engine,
            ModelId = result.ServedModelId,
            BaseUrl = result.BaseUrl,
            DshWebUrl = _options.DshWebUrl,
            Workspace = _workingDirectory,
            Details = string.Join(Environment.NewLine, details),
            InferenceLog = result.InferenceLog,
            InferenceStdoutLog = result.StdoutLog,
            InferenceStderrLog = result.StderrLog,
            ApiKey = result.ApiKey,
            DshStdoutLog = dsh.Stdout,
            DshStderrLog = dsh.Stderr,
            InferenceProcess = result.Process?.Process,
            DshProcess = dsh.Process.Process,
            InferenceStartedByLauncher = result.StartedByLauncher,
            SkipSearxng = request.SkipSearxng,
            Exposure = result.Exposure,
            StrataExecutable = result.StrataExecutable,
            StrataDirectory = result.StrataDirectory,
            StrataProfileDirectory = result.StrataProfileDirectory,
            StrataProfileName = request.StrataProfileName,
            ModelPath = request.ModelPath,
            Controller = this
        };
    }

    private static string StageStatus(StartupStage stage) => stage switch
    {
        StartupStage.Initialising => "Preparing launch...",
        StartupStage.Validating => "Validating configuration...",
        StartupStage.StartingDependencies => "Starting dependencies...",
        StartupStage.StartingInference => "Starting the inference engine...",
        StartupStage.VerifyingInference => "Verifying the inference engine...",
        StartupStage.StartingDsh => "Starting DSH...",
        StartupStage.VerifyingDsh => "Verifying DSH...",
        _ => "Ready."
    };

    private string DiagnosticsFor(StartupStage stage)
    {
        var lines = new List<string> { $"Stage: {StartupStageNames.Display(stage)}" };
        foreach (var managed in Supervisor.Snapshot())
        {
            lines.Add(managed.Describe());
            foreach (var log in managed.LogFiles.Where(l => l.EndsWith("stderr.log", StringComparison.OrdinalIgnoreCase)).Take(1))
                lines.Add($"--- tail of {Path.GetFileName(log)} ---{Environment.NewLine}{LogService.Tail(log, 15)}");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static string BuildFailureText(StartupFailedException ex)
    {
        var text = ex.InnerException?.Message ?? ex.Message;
        var rolled = ex.RollbackReport.Count == 0 ? "nothing needed to be rolled back" : string.Join("; ", ex.RollbackReport);
        return $"{text}{Environment.NewLine}{Environment.NewLine}[Failed during {StartupStageNames.Display(ex.Stage)} after {ex.Elapsed.TotalSeconds:0.0}s. Cleanup: {rolled}.]";
    }

    private void RecordLaunch(LaunchRequest request, Stopwatch clock, bool success, string stage, string error) =>
        SessionHistory.Append(_options.Paths.SessionHistoryFile, new SessionRecord
        {
            Kind = "launch",
            Engine = request.Engine.ToString(),
            Model = request.Engine == InferenceEngine.Strata ? request.StrataProfileName : request.ModelId,
            Success = success, FailedStage = stage, Error = error, DurationSeconds = Math.Round(clock.Elapsed.TotalSeconds, 1)
        });

    // =====================================================================================================
    //  Operations on a running session
    // =====================================================================================================

    public bool CanRestartInference(out string reason)
    {
        if (Shutdown.IsShuttingDown) { reason = "The launcher is shutting down."; return false; }
        if (_engine == null || _result == null || _session == null) { reason = "No session is running."; return false; }
        if (!_result.StartedByLauncher)
        {
            reason = "The inference server is externally managed (not started by this launcher), so it will not be stopped or restarted from here.";
            return false;
        }
        reason = "";
        return true;
    }

    public async Task RestartInferenceAsync(CancellationToken ct)
    {
        if (!CanRestartInference(out var reason)) throw new InvalidOperationException(reason);
        await _operationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Shutdown.IsShuttingDown) throw new InvalidOperationException("The launcher is shutting down.");
            Log.Info("Restarting the inference server.");
            Notice?.Invoke("Restarting the inference server...");
            await _engine!.StopAsync(_engineContext!, _result!, ct).ConfigureAwait(false);
            await WaitForPortFreeAsync(_result!.BaseUrl, ct).ConfigureAwait(false);

            var started = await _engine.StartAsync(_engineContext!, ct).ConfigureAwait(false);
            try { started = await _engine.VerifyAsync(_engineContext!, started, ct).ConfigureAwait(false); }
            catch { if (started.Process != null) await Supervisor.StopAsync(started.Process, "restart verification failed", CancellationToken.None).ConfigureAwait(false); throw; }

            _result = started;
            if (_session != null)
            {
                _session.InferenceProcess = started.Process?.Process;
                _session.InferenceLog = started.InferenceLog;
                _session.InferenceStdoutLog = started.StdoutLog;
                _session.InferenceStderrLog = started.StderrLog;
                _session.InferenceStartedByLauncher = started.StartedByLauncher;
            }
            Notice?.Invoke("The inference server was restarted and is ready.");
            Log.Info("Inference server restarted successfully.");
        }
        finally { _operationGate.Release(); }
    }

    public async Task RestartDshAsync(CancellationToken ct)
    {
        if (Shutdown.IsShuttingDown) throw new InvalidOperationException("The launcher is shutting down.");
        if (_session == null || string.IsNullOrEmpty(_dshExecutable)) throw new InvalidOperationException("No session is running.");
        await _operationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Log.Info("Restarting DSH.");
            Notice?.Invoke("Restarting DSH...");
            var old = Supervisor.Find("dsh");
            if (old != null && old.IsOwned) await Supervisor.StopAsync(old, "restart requested", ct).ConfigureAwait(false);
            else if (old != null && !old.HasExited)
                throw new InvalidOperationException("The running DSH was not started by this launcher session, so it will not be stopped from here.");
            var dsh = _dshService.Start(Supervisor, _dshExecutable, _workingDirectory, _dshEnvironment);
            try { await _dshService.VerifyAsync(dsh.Process, dsh.Stderr, ct).ConfigureAwait(false); }
            catch { await Supervisor.StopAsync(dsh.Process, "restart verification failed", CancellationToken.None).ConfigureAwait(false); throw; }
            _session.DshProcess = dsh.Process.Process;
            _session.DshStdoutLog = dsh.Stdout;
            _session.DshStderrLog = dsh.Stderr;
            Notice?.Invoke("DSH was restarted.");
        }
        finally { _operationGate.Release(); }
    }

    private static async Task WaitForPortFreeAsync(string baseUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)) return;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (WindowsProcessLookup.GetPortOwner(uri.Host, uri.Port) == null) return;
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
    }

    // =====================================================================================================
    //  Automatic recovery
    // =====================================================================================================

    private void OnProcessExited(ManagedProcess managed)
    {
        if (Shutdown.IsShuttingDown) return;
        if (managed.Role == "dsh") { Notice?.Invoke($"DSH exited unexpectedly{(managed.ExitCode.HasValue ? $" (exit code {managed.ExitCode})" : "")}. See the DSH logs."); return; }
        if (managed.Role != "inference" || !managed.IsOwned) return;

        Notice?.Invoke($"The inference server exited unexpectedly{(managed.ExitCode.HasValue ? $" (exit code {managed.ExitCode})" : "")}.");
        if (!_options.AutoRestartInference) return;
        if (_restarts >= _options.MaxAutoRestarts)
        {
            Notice?.Invoke($"Automatic restart gave up after {_restarts} attempt(s). Use Restart inference once the cause is fixed.");
            return;
        }
        var attempt = ++_restarts;
        var delay = TimeSpan.FromSeconds(Math.Min(60, 2 << attempt));
        _ = Task.Run(async () =>
        {
            try
            {
                Notice?.Invoke($"Automatic recovery {attempt}/{_options.MaxAutoRestarts}: restarting in {delay.TotalSeconds:0}s...");
                await Task.Delay(delay, _lifetime.Token).ConfigureAwait(false);
                if (Shutdown.IsShuttingDown) return;
                await RestartInferenceAsync(_lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Error("Automatic recovery failed", ex);
                Notice?.Invoke($"Automatic recovery attempt {attempt} failed: {ex.Message.Split('\n')[0].Trim()}");
            }
        });
    }

    // =====================================================================================================
    //  Cleanup / shutdown
    // =====================================================================================================

    private void ConfigureShutdown()
    {
        Shutdown
            .AddStep(ShutdownPhase.PreventNewOperations, "block new operations", () => Log.Info("New operations are blocked."))
            .AddStep(ShutdownPhase.StopMonitoring, "stop recovery and polling", () =>
            {
                Supervisor.ProcessExited -= OnProcessExited;
                try { _lifetime.Cancel(); } catch { }
            })
            .AddStep(ShutdownPhase.RequestGracefulTermination, "stop owned processes (graceful, then forced)",
                ct => Supervisor.StopOwnedForShutdownAsync(ct))
            .AddStep(ShutdownPhase.FlushLogs, "record session end", () =>
            {
                if (_session != null)
                    SessionHistory.Append(_options.Paths.SessionHistoryFile, new SessionRecord
                    {
                        Kind = "ended", Engine = _session.Engine.ToString(), Model = _session.ModelId, Success = true, Reason = _endReason,
                        DurationSeconds = Math.Round((DateTime.Now - _session.StartedAt).TotalSeconds, 1), Restarts = _restarts
                    });
            })
            .AddStep(ShutdownPhase.ReleaseHandles, "release process handles", () => { Supervisor.ReleaseHandles(); Supervisor.Dispose(); });
    }

    /// <summary>Stops what a failed or cancelled launch started. Safe to call more than once.</summary>
    public void CleanupFailedStartup()
    {
        try { Task.Run(() => Supervisor.StopForFailedStartupAsync(CancellationToken.None)).Wait(TimeSpan.FromSeconds(90)); }
        catch (Exception ex) { Log.Error("Cleanup after failed startup failed", ex); }
        CleanupInference();
    }

    /// <summary>Runs the full, idempotent shutdown sequence (blocking). Name kept for existing call sites.</summary>
    public void CleanupInference(string reason = "closed") { _endReason = reason; Shutdown.RunBlocking(reason); }
}
