# Lifecycle architecture — v1.3.0-preview.1

## Stage 1: supervision and ownership

The long-lived session controller is `LauncherOrchestrator`, created in `Program.RunLauncher`. It owns the process registry (`ProcessSupervisor`), health monitor, recovery cancellation source and idempotent shutdown coordinator. `SupervisorForm` contributes UI-specific shutdown steps but does not own the process registry.

The Supervisor's close button now changes visibility only: the form is hidden and removed from the taskbar while its notification-area icon remains available. Because the modal form is hidden rather than closed, `Program.RunLauncher` retains the orchestrator and its native process/job handles. The only ordinary user action that closes the session is **Stop & Exit**.

Process ownership is explicit (`Owned` versus `External`) and process lifetime is explicit (`StopOnLauncherExit` versus `SurviveLauncherExit`). Job Object creation and assignment outcomes are available on each `ManagedProcess`.

## Stage 2: stop and shutdown invariants

The lifecycle invariants are:

1. External processes are never terminated.
2. A stop request does not imply a process has exited.
3. Only an observed exit changes a managed record to `Exited` or `Failed`.
4. Per-process stop requests are serialized.
5. A PID is not killed unless its captured start time still matches.
6. A failed stop remains visible and retryable as `TerminationFailed`.
7. Shutdown continues to log flushing and resource release even if a stop step fails, but the overall report records the failure.
8. A blocking shutdown wrapper does not return while its cleanup task is still running.

## Remaining work before stable v1.3

- Replace post-start Job Object assignment with suspended process creation while preserving argument handling, environment setup and redirected stdout/stderr.
- Add Windows integration tests for Job Object assignment, descendant termination, UI hide/restore, Windows shutdown and forced launcher termination.
- Consider a separate broker/service only if requirements demand inference to survive a launcher-process crash. That is a larger deployment/security change and is not part of this preview.
