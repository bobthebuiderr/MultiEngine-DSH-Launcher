using System.Diagnostics;

namespace DSHLauncher;

/// <summary>The ordered phases of a launch. A failure always names the phase it happened in.</summary>
internal enum StartupStage
{
    Initialising,
    Validating,
    StartingDependencies,
    StartingInference,
    VerifyingInference,
    StartingDsh,
    VerifyingDsh,
    Ready
}

internal static class StartupStageNames
{
    public static string Display(StartupStage stage) => stage switch
    {
        StartupStage.Initialising => "INITIALISING",
        StartupStage.Validating => "VALIDATING",
        StartupStage.StartingDependencies => "STARTING_DEPENDENCIES",
        StartupStage.StartingInference => "STARTING_INFERENCE",
        StartupStage.VerifyingInference => "VERIFYING_INFERENCE",
        StartupStage.StartingDsh => "STARTING_DSH",
        StartupStage.VerifyingDsh => "VERIFYING_DSH",
        _ => "READY"
    };
}

/// <summary>One phase: what must be true to enter it, what it does, how long it may take, and how to tell it worked.</summary>
internal sealed class StageDefinition
{
    public required StartupStage Stage { get; init; }
    /// <summary>Returns null when the stage may start, otherwise the reason it may not.</summary>
    public Func<string?>? EntryCondition { get; init; }
    public required Func<CancellationToken, Task> Run { get; init; }
    /// <summary>Returns null when the stage achieved its goal, otherwise what is missing.</summary>
    public Func<string?>? SuccessCondition { get; init; }
    public TimeSpan? Timeout { get; init; }
}

internal sealed record StageRecord(StartupStage Stage, TimeSpan Elapsed, bool Succeeded, string? Failure);

internal sealed class StartupFailedException : Exception
{
    public StartupStage Stage { get; }
    public TimeSpan Elapsed { get; }
    public string Diagnostics { get; }
    public IReadOnlyList<string> RollbackReport { get; }

    public StartupFailedException(StartupStage stage, TimeSpan elapsed, string message, string diagnostics, IReadOnlyList<string> rollbackReport, Exception inner)
        : base(message, inner)
    {
        Stage = stage; Elapsed = elapsed; Diagnostics = diagnostics; RollbackReport = rollbackReport;
    }
}

/// <summary>
/// Runs launch phases in order as one transaction. If any phase fails, times out, or the user cancels, every compensating action
/// registered so far is executed in reverse order, so a half-started system is returned to the state it was in before the attempt.
/// </summary>
internal sealed class StartupPipeline
{
    private static readonly Logger Log = LogService.For("startup");
    private readonly List<StageDefinition> _stages = [];
    private readonly Stack<(string Name, Func<Task> Compensate)> _rollback = new();
    private readonly List<StageRecord> _history = [];
    private readonly Func<StartupStage, string>? _diagnostics;
    private readonly TimeSpan _rollbackTimeout;

    public IReadOnlyList<StageRecord> History => _history;
    public StartupStage? Current { get; private set; }
    public event Action<StartupStage>? StageStarted;

    public StartupPipeline(Func<StartupStage, string>? diagnostics = null, TimeSpan? rollbackTimeout = null)
    {
        _diagnostics = diagnostics;
        _rollbackTimeout = rollbackTimeout ?? TimeSpan.FromSeconds(60);
    }

    public StartupPipeline Add(StageDefinition stage) { _stages.Add(stage); return this; }

    /// <summary>Registers an undo step. Steps run newest-first when the launch fails or is cancelled.</summary>
    public void RegisterRollback(string name, Func<Task> compensate) => _rollback.Push((name, compensate));

    public async Task RunAsync(CancellationToken ct)
    {
        foreach (var definition in _stages)
        {
            Current = definition.Stage;
            var name = StartupStageNames.Display(definition.Stage);
            var started = Stopwatch.StartNew();
            Log.Info($"Stage {name}: entering.");
            StageStarted?.Invoke(definition.Stage);
            try
            {
                ct.ThrowIfCancellationRequested();
                var blocked = definition.EntryCondition?.Invoke();
                if (blocked != null) throw new InvalidOperationException($"Entry condition not met: {blocked}");

                using var stageCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (definition.Timeout.HasValue) stageCts.CancelAfter(definition.Timeout.Value);
                try { await definition.Run(stageCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && stageCts.IsCancellationRequested)
                {
                    throw new TimeoutException($"Stage did not complete within {definition.Timeout!.Value.TotalSeconds:0} seconds.");
                }

                var missing = definition.SuccessCondition?.Invoke();
                if (missing != null) throw new InvalidOperationException($"Success condition not met: {missing}");

                _history.Add(new StageRecord(definition.Stage, started.Elapsed, true, null));
                Log.Info($"Stage {name}: completed in {started.Elapsed.TotalSeconds:0.0}s.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _history.Add(new StageRecord(definition.Stage, started.Elapsed, false, "cancelled"));
                Log.Info($"Stage {name}: cancelled by user; rolling back.");
                await RollbackAsync().ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                _history.Add(new StageRecord(definition.Stage, started.Elapsed, false, ex.Message));
                Log.Error($"Stage {name} failed after {started.Elapsed.TotalSeconds:0.0}s.", ex);
                var diagnostics = SafeDiagnostics(definition.Stage);
                var report = await RollbackAsync().ConfigureAwait(false);
                throw new StartupFailedException(definition.Stage, started.Elapsed,
                    $"Startup failed during {name}: {ex.Message}", diagnostics, report, ex);
            }
        }
        Current = StartupStage.Ready;
        _rollback.Clear();      // success: nothing to undo
    }

    private string SafeDiagnostics(StartupStage stage)
    {
        try { return _diagnostics?.Invoke(stage) ?? ""; } catch (Exception ex) { return $"(diagnostics unavailable: {ex.Message})"; }
    }

    /// <summary>Runs every registered compensation, newest first. One failing step never prevents the others from running.</summary>
    public async Task<IReadOnlyList<string>> RollbackAsync()
    {
        var report = new List<string>();
        while (_rollback.Count > 0)
        {
            var (name, compensate) = _rollback.Pop();
            try
            {
                using var cts = new CancellationTokenSource(_rollbackTimeout);
                var task = compensate();
                var finished = await Task.WhenAny(task, Task.Delay(Timeout.Infinite, cts.Token)).ConfigureAwait(false);
                if (finished != task) { report.Add($"{name}: timed out"); Log.Error($"Rollback step '{name}' timed out."); continue; }
                await task.ConfigureAwait(false);
                report.Add($"{name}: done");
                Log.Info($"Rollback step '{name}' completed.");
            }
            catch (Exception ex)
            {
                report.Add($"{name}: failed ({ex.Message})");
                Log.Error($"Rollback step '{name}' failed.", ex);
            }
        }
        return report;
    }
}
