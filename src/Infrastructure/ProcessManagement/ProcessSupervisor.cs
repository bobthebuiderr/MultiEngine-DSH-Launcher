using System.Diagnostics;
using System.Text.Json;

namespace DSHLauncher;

/// <summary>Who is responsible for a process.</summary>
internal enum ProcessOwnership
{
    /// <summary>Started by this launcher: the launcher may stop it.</summary>
    Owned,
    /// <summary>Started by something else (a Strata Desktop runtime, a llama-server run by hand...): observed only, NEVER terminated.</summary>
    External
}

internal enum ProcessLifetime
{
    /// <summary>Stopped when the launcher shuts down.</summary>
    StopOnLauncherExit,
    /// <summary>Intentionally outlives the launcher (DSH, SearXNG).</summary>
    SurviveLauncherExit
}

internal enum ManagedStatus { Starting, Running, Stopping, Exited, Failed }

/// <summary>One entry in the process table. The launcher's complete picture of a process it started or borrowed.</summary>
internal sealed class ManagedProcess
{
    public required string Role { get; init; }
    public int Pid { get; set; }
    public string Executable { get; init; } = "";
    public int ParentPid { get; init; } = Environment.ProcessId;
    public DateTime StartTime { get; set; } = DateTime.Now;
    public ProcessOwnership Ownership { get; init; }
    public ProcessLifetime Lifetime { get; init; }
    /// <summary>Stop this process if startup fails after it was started (DSH and the inference server).</summary>
    public bool StopOnStartupFailure { get; init; }
    public ManagedStatus Status { get; set; } = ManagedStatus.Starting;
    public int? ExitCode { get; set; }
    public IReadOnlyList<string> LogFiles { get; init; } = [];
    /// <summary>Cancelled when the process is asked to stop, so work coordinated with it can unwind.</summary>
    public CancellationTokenSource Cancellation { get; } = new();
    /// <summary>True if the root is a console program started directly, so Ctrl+C is a valid graceful request.</summary>
    public bool SupportsCtrlC { get; init; }

    internal Process? Process { get; set; }
    internal LoggedProcess? Logged { get; set; }
    internal JobObject? Job { get; set; }
    internal List<ProcessIdentity> Descendants { get; } = [];
    internal ProcessIdentity? Identity { get; set; }

    public bool IsOwned => Ownership == ProcessOwnership.Owned;
    public bool HasExited
    {
        get
        {
            if (Process == null) return Status is ManagedStatus.Exited or ManagedStatus.Failed;
            try { Process.Refresh(); return Process.HasExited; } catch { return true; }
        }
    }

    public string Describe() =>
        $"{Role,-14} PID {(Pid > 0 ? Pid.ToString() : "-"),-6} {Ownership,-8} {Status,-8}{(ExitCode.HasValue ? $" exit={ExitCode}" : "")}  {Executable}";
}

/// <summary>
/// The single owner of process lifecycle decisions. Orchestrator, engines and UI ask the supervisor to start/stop/observe;
/// nothing else terminates processes. The supervisor enforces the ownership rules:
///  * External processes are never terminated;
///  * Owned processes that must survive the launcher (DSH) are never killed on exit;
///  * Owned processes that must not outlive the launcher run inside a kill-on-close Job Object, so even a crash cleans up.
/// </summary>
internal sealed class ProcessSupervisor : IDisposable
{
    private static readonly Logger Log = LogService.For("supervisor");
    private readonly object _gate = new();
    private readonly List<ManagedProcess> _processes = [];
    private readonly string? _activeSessionFile;
    private readonly TimeSpan _terminationTimeout;
    private bool _disposed;

    public event Action<ManagedProcess>? ProcessExited;

    public ProcessSupervisor(TimeSpan terminationTimeout, string? activeSessionFile = null)
    {
        _terminationTimeout = terminationTimeout;
        _activeSessionFile = activeSessionFile;
    }

    // ------------------------------------------------------------ registration

    /// <summary>
    /// Registers a process the launcher started. For StopOnLauncherExit processes a kill-on-close Job Object is created and
    /// the process is assigned to it.
    /// </summary>
    public ManagedProcess RegisterOwned(string role, Process process, string executable, ProcessLifetime lifetime,
        bool stopOnStartupFailure, LoggedProcess? logged = null, IEnumerable<string>? logFiles = null, bool supportsCtrlC = false)
    {
        var managed = new ManagedProcess
        {
            Role = role,
            Pid = process.Id,
            Executable = executable,
            Ownership = ProcessOwnership.Owned,
            Lifetime = lifetime,
            StopOnStartupFailure = stopOnStartupFailure,
            LogFiles = (logFiles ?? []).ToList(),
            SupportsCtrlC = supportsCtrlC,
            Process = process,
            Logged = logged,
            Status = ManagedStatus.Running
        };
        try { managed.StartTime = process.StartTime; } catch { }
        managed.Identity = ProcessIdentity.TryCapture(process.Id);

        if (lifetime == ProcessLifetime.StopOnLauncherExit)
        {
            managed.Job = JobObject.TryCreate(role);
            if (managed.Job != null && !managed.Job.TryAssign(process)) { managed.Job.Dispose(); managed.Job = null; }
            Log.Info(managed.Job != null
                ? $"{role} PID {process.Id} placed in a kill-on-close Job Object (it cannot outlive the launcher)."
                : $"{role} PID {process.Id} is not in a Job Object; it will be stopped by process-tree termination only.");
        }

        lock (_gate) _processes.Add(managed);
        PersistActiveSession();
        Log.Info($"Registered {managed.Describe()}");
        return managed;
    }

    /// <summary>Records a process owned by someone else, so the UI can show it and the launcher knows not to touch it.</summary>
    public ManagedProcess RegisterExternal(string role, int pid, string executable, IEnumerable<string>? logFiles = null)
    {
        var managed = new ManagedProcess
        {
            Role = role, Pid = pid, Executable = executable,
            ParentPid = 0, Ownership = ProcessOwnership.External,
            Lifetime = ProcessLifetime.SurviveLauncherExit,
            LogFiles = (logFiles ?? []).ToList(), Status = ManagedStatus.Running
        };
        if (pid > 0) managed.Identity = ProcessIdentity.TryCapture(pid);
        lock (_gate) _processes.Add(managed);
        Log.Info($"Registered {managed.Describe()} (external; will not be terminated)");
        return managed;
    }

    public IReadOnlyList<ManagedProcess> Snapshot() { lock (_gate) return _processes.ToList(); }
    public ManagedProcess? Find(string role) { lock (_gate) return _processes.LastOrDefault(p => p.Role == role); }

    // ------------------------------------------------------------ observation

    /// <summary>Updates status/exit codes and remembers descendants of owned processes. Safe to call from a timer.</summary>
    public void Refresh()
    {
        List<ManagedProcess> list;
        lock (_gate) list = _processes.ToList();
        foreach (var managed in list)
        {
            if (managed.Status is ManagedStatus.Exited or ManagedStatus.Failed or ManagedStatus.Stopping) continue;
            if (managed.Process == null)
            {
                if (managed.Pid > 0 && managed.Identity is { } identity && !identity.IsAlive()) MarkExited(managed, null);
                continue;
            }
            if (managed.HasExited) { MarkExited(managed, ReadExitCode(managed.Process)); continue; }
            if (managed.IsOwned) TrackDescendants(managed);
        }
    }

    private void MarkExited(ManagedProcess managed, int? exitCode)
    {
        managed.ExitCode = exitCode;
        managed.Status = exitCode is null or 0 ? ManagedStatus.Exited : ManagedStatus.Failed;
        Log.Warn($"{managed.Role} PID {managed.Pid} exited{(exitCode.HasValue ? $" with code {exitCode}" : "")}.");
        if (managed.IsOwned)
        {
            var orphans = FindOrphans(managed);
            if (orphans.Count > 0)
                Log.Warn($"{managed.Role} left {orphans.Count} descendant process(es) running: {string.Join(", ", orphans.Select(o => $"{o.Name}({o.Pid})"))}.");
        }
        try { ProcessExited?.Invoke(managed); } catch (Exception ex) { Log.Error("ProcessExited handler failed", ex); }
    }

    private static int? ReadExitCode(Process process) { try { return process.ExitCode; } catch { return null; } }

    private static void TrackDescendants(ManagedProcess managed)
    {
        try
        {
            foreach (var identity in ProcessTree.CaptureDescendants(managed.Pid))
                if (!managed.Descendants.Any(d => d.Pid == identity.Pid && d.StartTimeUtc == identity.StartTimeUtc))
                    managed.Descendants.Add(identity);
        }
        catch (Exception ex) { Log.Debug($"Descendant tracking failed for {managed.Role}: {ex.Message}"); }
    }

    /// <summary>Descendants of an owned process that are still alive. After the root exits these are orphans.</summary>
    public IReadOnlyList<ProcessIdentity> FindOrphans(ManagedProcess managed) =>
        managed.IsOwned ? managed.Descendants.Where(d => d.IsAlive()).ToList() : [];

    // ------------------------------------------------------------ stopping

    /// <summary>
    /// Stops one process: graceful request, wait up to the configured timeout, then forced termination of the tree,
    /// then any recorded descendants that escaped. External processes are refused.
    /// </summary>
    public async Task<bool> StopAsync(ManagedProcess managed, string reason, CancellationToken ct = default)
    {
        if (!managed.IsOwned)
        {
            Log.Info($"Not stopping {managed.Role} PID {managed.Pid}: it is externally owned.");
            return false;
        }
        if (managed.Status is ManagedStatus.Stopping or ManagedStatus.Exited) return true;
        managed.Status = ManagedStatus.Stopping;
        Log.Info($"Stopping {managed.Role} PID {managed.Pid} ({reason}).");
        try { managed.Cancellation.Cancel(); } catch { }

        var process = managed.Process;
        try
        {
            if (process != null && !SafeHasExited(process))
            {
                TrackDescendants(managed);
                var requested = managed.SupportsCtrlC && GracefulStop.TrySendCtrlC(managed.Pid);
                if (!requested) requested = GracefulStop.TryCloseMainWindow(process);
                if (requested)
                {
                    Log.Info($"Graceful stop requested for {managed.Role}; waiting up to {_terminationTimeout.TotalSeconds:0}s.");
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(_terminationTimeout);
                    try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { Log.Warn($"{managed.Role} did not exit within the timeout; forcing termination."); }
                }
                if (!SafeHasExited(process))
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (Exception ex) { Log.Warn($"Kill failed for {managed.Role}: {ex.Message}"); }
                    using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    try { await process.WaitForExitAsync(wait.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { Log.Error($"Timed out waiting for {managed.Role} PID {managed.Pid} to exit."); }
                }
            }

            // Anything recorded as a descendant that is still alive escaped the tree kill: terminate it (owned processes only).
            foreach (var descendant in managed.Descendants.ToList())
                if (descendant.TryKill()) Log.Warn($"Terminated orphaned descendant {descendant.Name} (PID {descendant.Pid}) of {managed.Role}.");
            managed.Job?.Terminate();
        }
        finally
        {
            managed.ExitCode ??= process == null ? null : ReadExitCode(process);
            managed.Status = ManagedStatus.Exited;
            managed.Job?.Dispose();
            managed.Job = null;
            PersistActiveSession();
        }
        return true;
    }

    /// <summary>Stops owned processes that must not outlive the launcher, newest first. Survivors (DSH) and external processes are left alone.</summary>
    public async Task StopOwnedForShutdownAsync(CancellationToken ct = default)
    {
        foreach (var managed in Snapshot().Reverse<ManagedProcess>())
        {
            if (!managed.IsOwned) { Log.Info($"Leaving external {managed.Role} (PID {managed.Pid}) running."); continue; }
            if (managed.Lifetime == ProcessLifetime.SurviveLauncherExit) { Log.Info($"Leaving {managed.Role} (PID {managed.Pid}) running by design."); continue; }
            await StopAsync(managed, "launcher shutting down", ct).ConfigureAwait(false);
        }
    }

    /// <summary>Stops processes flagged StopOnStartupFailure after a failed launch.</summary>
    public async Task StopForFailedStartupAsync(CancellationToken ct = default)
    {
        foreach (var managed in Snapshot().Reverse<ManagedProcess>())
            if (managed.IsOwned && managed.StopOnStartupFailure)
                await StopAsync(managed, "startup failed", ct).ConfigureAwait(false);
    }

    /// <summary>Releases handles. Surviving processes keep running; their log files are closed on our side only.</summary>
    public void ReleaseHandles()
    {
        foreach (var managed in Snapshot())
        {
            // A surviving process's job must be dropped WITHOUT killing it (it never has one), and log pumps are closed.
            try { managed.Logged?.Dispose(); } catch { }
            if (managed.Logged == null) try { managed.Process?.Dispose(); } catch { }
            managed.Logged = null;
            managed.Process = null;
        }
        ClearActiveSession();
    }

    // ------------------------------------------------------------ crash-recovery bookkeeping

    private void PersistActiveSession()
    {
        if (_activeSessionFile == null) return;
        try
        {
            var records = Snapshot()
                .Where(p => p.IsOwned && p.Lifetime == ProcessLifetime.StopOnLauncherExit && p.Status is ManagedStatus.Running or ManagedStatus.Starting && p.Identity != null)
                .Select(p => new ActiveProcessRecord(p.Role, p.Pid, p.Identity!.Value.StartTimeUtc, p.Identity.Value.Name))
                .ToList();
            if (records.Count == 0) { ClearActiveSession(); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(_activeSessionFile)!);
            var self = ProcessIdentity.TryCapture(Environment.ProcessId);
            File.WriteAllText(_activeSessionFile, JsonSerializer.Serialize(
                new ActiveSessionRecord(Environment.ProcessId, self?.StartTimeUtc ?? DateTime.UtcNow, records)));
        }
        catch (Exception ex) { Log.Debug($"Could not persist active session: {ex.Message}"); }
    }

    private void ClearActiveSession()
    {
        if (_activeSessionFile == null) return;
        try { if (File.Exists(_activeSessionFile)) File.Delete(_activeSessionFile); } catch { }
    }

    private static bool SafeHasExited(Process p) { try { return p.HasExited; } catch { return true; } }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var managed in Snapshot()) { try { managed.Cancellation.Dispose(); } catch { } try { managed.Job?.Dispose(); } catch { } }
    }

    internal sealed record ActiveProcessRecord(string Role, int Pid, DateTime StartTimeUtc, string Name);
    internal sealed record ActiveSessionRecord(int LauncherPid, DateTime LauncherStartUtc, List<ActiveProcessRecord> Processes);
}

/// <summary>
/// If a previous launcher instance died without cleaning up (power loss, Task Manager kill), the Job Object normally takes its
/// children with it. This is the second line of defence: processes recorded in the active-session file that are still alive
/// and still the same process are offered for termination at the next start.
/// </summary>
internal static class OrphanRecovery
{
    private static readonly Logger Log = LogService.For("supervisor");

    internal static IReadOnlyList<ProcessIdentity> FindStaleProcesses(string activeSessionFile)
    {
        try
        {
            if (!File.Exists(activeSessionFile)) return [];
            var record = JsonSerializer.Deserialize<ProcessSupervisor.ActiveSessionRecord>(File.ReadAllText(activeSessionFile));
            if (record == null) return [];
            var launcher = new ProcessIdentity(record.LauncherPid, record.LauncherStartUtc, "");
            if (launcher.Pid == Environment.ProcessId || launcher.IsAlive()) return [];   // that launcher is still running
            return record.Processes
                .Select(p => new ProcessIdentity(p.Pid, p.StartTimeUtc, p.Name))
                .Where(i => i.IsAlive()).ToList();
        }
        catch (Exception ex) { Log.Debug($"Stale-session check failed: {ex.Message}"); return []; }
    }

    internal static int TerminateStale(IEnumerable<ProcessIdentity> stale, string activeSessionFile)
    {
        var count = 0;
        foreach (var identity in stale)
            if (identity.TryKill()) { count++; Log.Warn($"Terminated stale process {identity.Name} (PID {identity.Pid}) from a previous launcher session."); }
        try { File.Delete(activeSessionFile); } catch { }
        return count;
    }

    internal static void Discard(string activeSessionFile) { try { File.Delete(activeSessionFile); } catch { } }
}
