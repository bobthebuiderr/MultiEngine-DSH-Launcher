# Process ownership and shutdown (v1.3.0-preview.1)

## Ownership and lifetime

`LauncherOrchestrator` owns the `ProcessSupervisor` and `ShutdownCoordinator` for the complete launched session. `Program.RunLauncher` retains the orchestrator while the modal Supervisor form is open. Hiding the form does not unwind `ShowDialog`, dispose the orchestrator, release process handles, or close Job Object handles. The Supervisor is therefore a presentation surface; it is not the owner of inference lifetime.

The process registry distinguishes launcher-owned and external processes, and also distinguishes processes that stop with the launcher from intentional survivors (such as DSH). External processes are never terminated by the launcher. Owned processes with `StopOnLauncherExit` are assigned to a kill-on-close Job Object where Windows permits it. Each managed record exposes Job Object status.

**Important limitation:** Job Object assignment currently happens immediately after `Process.Start`. This narrows but does not eliminate the interval in which a very fast child process could spawn descendants before assignment. If creation or assignment fails, the launcher logs the condition and uses explicit process-tree/descendant termination as a fallback. A future hardening pass should use suspended process creation compatible with the existing stdout/stderr redirection.

## Supervisor visibility

- Clicking the window close button minimizes the existing Supervisor form and removes its taskbar button. The form is not hidden or disposed: it remains in the modal message loop with its tray icon available. This is important because `Hide()` on a modal form can cause `ShowDialog()` to return, unwinding the owning scope and constructing a replacement form. Closing the window does not stop inference or other services.
- Use the tray icon's **Show Supervisor** command to restore the same form instance.
- Use **Stop & Exit** from the tray menu or the Supervisor to request normal shutdown.
- Unexpected programmatic close requests are cancelled.
- Windows shutdown is treated as a legitimate shutdown request and enters the same coordinator.

The tray icon is therefore required to restore a hidden window or explicitly exit.

## Process stop semantics

A stop request is not evidence of termination. `ProcessSupervisor.StopAsync` serializes requests per process and follows this sequence:

1. Reject externally owned processes.
2. Mark the owned process as stopping and cancel its coordinated work.
3. Request graceful termination (Ctrl+C for supported console processes, otherwise close the main window).
4. Wait for the configured grace period.
5. Request process-tree termination and verify exit.
6. If needed, terminate the associated Job Object and verify again.
7. Terminate recorded descendants only when their PID and creation-time identity still match; verify that they are no longer alive.
8. Mark the record `Exited`/`Failed` only when the root and recorded descendants are confirmed gone. Otherwise retain it as `TerminationFailed`, preserve its identity, and report the shutdown step as failed.

`ProcessIdentity.TryKill` reopens the PID and rechecks its start time immediately before calling `Kill`, protecting against a PID being recycled between observation and termination.

## Shutdown coordinator

The coordinator is idempotent: concurrent/repeated requests share one completion task. It records `Requested`, `Executing`, `Completed`, or `CompletedWithErrors`, plus the current phase and a per-step report. A failed step does not prevent later cleanup steps (for example, log flushing and handle release).

The blocking wrapper treats its timeout as a diagnostic threshold, not permission to return while cleanup is still active. It logs an overrun and continues waiting for a consistent terminal state. This deliberately favours process-lifecycle correctness over returning from shutdown after a fixed timeout.

## Crash recovery

The active-session file records launcher PID/start time and identities for owned processes that should not outlive the launcher. Records are retained if an identity remains alive after explicit handle release. On the next launch, stale records are checked against PID plus process start time before the user is offered cleanup. A declined cleanup offer discards the record; it does not kill the process.

Job Objects with `KILL_ON_JOB_CLOSE` remain the primary OS-level crash boundary where assignment succeeded. The active-session file is a secondary recovery mechanism, not a substitute for Job Objects.

## Known boundaries

- The process manager is not a separate Windows service. A hard launcher crash relies on Job Object closure and next-launch stale-session recovery.
- Job Object assignment is post-start in this preview; see the limitation above.
- The launcher can verify the root process and descendants it has recorded. Descendants spawned and detached before they can be observed cannot be guaranteed to be tracked without pre-start Job Object assignment.
- The Windows-specific UI, Job Object and system-shutdown paths still require runtime testing on Windows 10/11.
