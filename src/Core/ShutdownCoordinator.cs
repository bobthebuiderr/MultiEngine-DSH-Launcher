namespace DSHLauncher;

/// <summary>The fixed order of a shutdown. Steps registered for an earlier phase always run first.</summary>
internal enum ShutdownState { Running, Requested, Executing, Completed, CompletedWithErrors }

internal enum ShutdownPhase
{
    PreventNewOperations = 0,
    StopMonitoring = 1,
    DetachUiHandlers = 2,
    RequestGracefulTermination = 3,
    ForceTermination = 4,
    FlushLogs = 5,
    ReleaseHandles = 6,
    CloseApplication = 7
}

/// <summary>
/// Runs the launcher's shutdown sequence exactly once, in order, no matter how many times or from how many places
/// (window close, Stop &amp; Exit, tray menu, process exit) it is requested. Later requests await the first one's completion,
/// so repeated shutdown can never leave the application half-closed or terminate processes twice.
/// </summary>
internal sealed class ShutdownCoordinator
{
    private static readonly Logger Log = LogService.For("shutdown");
    private readonly List<(ShutdownPhase Phase, string Name, Func<CancellationToken, Task> Step)> _steps = [];
    private readonly object _gate = new();
    private Task? _run;
    private volatile bool _preventNewOperations;
    private volatile ShutdownState _state = ShutdownState.Running;
    private ShutdownPhase? _currentPhase;

    /// <summary>Becomes true as the first thing a shutdown does. Operations (restart buttons, auto-recovery) must check it.</summary>
    public bool IsShuttingDown => _preventNewOperations;
    public ShutdownState State => _state;
    public ShutdownPhase? CurrentPhase => _currentPhase;
    public Task Completion => _run ?? Task.CompletedTask;
    public IReadOnlyList<string> Report { get; private set; } = [];
    public bool HasFailures => Report.Any(x => x.Contains(": FAILED", StringComparison.Ordinal));

    /// <summary>Steps execute by phase; within a phase, in the order they were added.</summary>
    public ShutdownCoordinator AddStep(ShutdownPhase phase, string name, Func<CancellationToken, Task> step)
    {
        lock (_gate) { if (_run == null) _steps.Add((phase, name, step)); else Log.Warn($"Shutdown step '{name}' registered after shutdown started; it will not run."); }
        return this;
    }
    public ShutdownCoordinator AddStep(ShutdownPhase phase, string name, Action step) => AddStep(phase, name, _ => { step(); return Task.CompletedTask; });

    public Task RunAsync(string reason, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_run != null) { Log.Debug($"Shutdown already {(_run.IsCompleted ? "completed" : "in progress")}; ignoring request ({reason})."); return _run; }
            _preventNewOperations = true;
            _state = ShutdownState.Requested;
            _run = ExecuteAsync(reason, ct);
            return _run;
        }
    }

    private async Task ExecuteAsync(string reason, CancellationToken ct)
    {
        _state = ShutdownState.Executing;
        Log.Info($"Shutdown requested: {reason}.");
        var report = new List<string>();
        List<(ShutdownPhase Phase, string Name, Func<CancellationToken, Task> Step)> ordered;
        lock (_gate) ordered = _steps.Select((s, i) => (s, i)).OrderBy(x => x.s.Phase).ThenBy(x => x.i).Select(x => x.s).ToList();
        foreach (var (phase, name, step) in ordered)
        {
            _currentPhase = phase;
            try
            {
                await step(ct).ConfigureAwait(false);
                report.Add($"{phase}/{name}: ok");
                Log.Debug($"Shutdown step '{phase}/{name}' completed.");
            }
            catch (Exception ex)
            {
                // A failed step must not stop later steps: handles still have to be released.
                report.Add($"{phase}/{name}: FAILED ({ex.Message})");
                Log.Error($"Shutdown step '{phase}/{name}' failed.", ex);
            }
        }
        Report = report;
        _currentPhase = null;
        _state = report.Any(x => x.Contains(": FAILED", StringComparison.Ordinal))
            ? ShutdownState.CompletedWithErrors : ShutdownState.Completed;
        Log.Info($"Shutdown sequence finished with state {_state}.");
    }

    /// <summary>Synchronous convenience for UI threads that must not return before shutdown ends (FormClosed, process exit).</summary>
    public void RunBlocking(string reason, TimeSpan? maxWait = null)
    {
        var task = Task.Run(() => RunAsync(reason));
        try
        {
            var limit = maxWait ?? TimeSpan.FromSeconds(60);
            if (!task.Wait(limit))
            {
                // A timeout is diagnostic, not permission to return while cleanup is still
                // mutating process ownership or releasing native handles.
                Log.Error($"Shutdown exceeded {limit.TotalSeconds:0}s; continuing to wait for a consistent terminal state.");
                task.GetAwaiter().GetResult();
            }
            else task.GetAwaiter().GetResult();
        }
        catch (Exception ex) { Log.Error("Blocking shutdown wait failed", ex); }
    }
}
