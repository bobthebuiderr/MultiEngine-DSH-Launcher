# Testing

`tests/DSHLauncher.Tests` is a console test runner with no NuGet dependencies. It compiles every UI-free source file
(`Core`, `Infrastructure`, `Engines`, `Services`, and the pure parts of `Terminal`) and runs on any OS with the .NET 10 SDK:

```powershell
dotnet run --project tests\DSHLauncher.Tests            # all tests
dotnet run --project tests\DSHLauncher.Tests -- Vt      # tests whose name contains "Vt"
```

## What is covered

| Area | Examples |
| --- | --- |
| Paths | single resolution, `DSH_LAUNCHER_HOME`, relative/absolute `LogDirectory`, legacy migration, Explorer location |
| Security | loopback/wildcard/hostname classification, exposure + authentication rules, redaction, DPAPI-store format (with a fake protector), plaintext-key migration |
| Process execution | argv and `cmd.exe` quoting, injection attempts, executable validation, PowerShell policy, audit lines, real child processes |
| Lifecycle | staged startup and rollback order, timeouts, cancellation, idempotent concurrent shutdown, supervisor ownership rules, orphan detection, PID-reuse safety |
| Terminal | VT compatibility suite (colours, alternate screen, scroll regions, wide characters, resize, bursts, fuzzing), key encoding, paste safety |
| Models | GGUF header parsing incl. hostile files, async scan, cache invalidation, split models, filtering |
| Services | backup/restore (path traversal), diagnostics redaction, benchmarks, launch profiles, GPU output parsers, dashboard text |

## What is not covered (needs a Windows machine)

* WinForms forms and custom controls (layout, painting, DPI behaviour, tray, keyboard focus).
* The real ConPTY host, Job Objects, Toolhelp snapshots, `AttachConsole` Ctrl+C delivery, DPAPI and `CryptProtectData`.
* Real llama.cpp, Strata, DSH and Docker installations.

Suggested manual pass after a build: launch with each engine; use Data folder / Logs folder; restart inference and DSH;
explicitly confirm the close prompt with a model loaded and confirm the owned inference process exits and GPU memory is
released; decline the prompt and confirm the session remains active; kill the launcher in Task Manager and confirm the
owned process exits through its Job Object and that stale-session recovery works on the next start; resize the window and
test at 150% / 200% display scaling.

## Shutdown regression checks (v1.2.2)

These checks require Windows and a live inference session. They specifically cover the v1.2.1 failure mode where the
modal Supervisor could return without a coordinated shutdown and the enclosing `finally` block would then stop inference.

1. Start an owned inference server and wait until the Supervisor is visible. Record its PID and confirm it is running.
2. Close the Supervisor using the normal window close button. Choose **No** at the confirmation prompt. Confirm the window
   remains open and the inference PID remains running.
3. Confirm **Yes** at the prompt. Confirm the coordinated shutdown completes, the inference PID exits, and the GPU memory
   is released.
4. Exercise the tray **Stop & Exit** command and confirm it follows the same coordinated shutdown path.
5. In a development-only test harness, issue an application-level close request that produces a non-user close reason.
   Confirm the request is cancelled, a diagnostic entry records `CloseReason`, and the Supervisor remains available. Do not
   simulate this by terminating the process from Task Manager; that tests crash cleanup, not form-close handling.
6. Test Windows sign-out/shutdown separately. Confirm the launcher does not enter an endless Supervisor-reopen loop.
7. Repeat with an externally managed inference process. Confirm normal launcher shutdown does not terminate that external process.

The source archive does not include a dedicated automated WinForms integration test for these close events. The checks above
are manual regression tests, not a claim that the Windows UI path has been executed in CI.


## v1.3.0-preview.1 lifecycle additions

### Automated tests added
- Concurrent stop requests against one owned process are serialized and all callers observe confirmed termination.
- Shutdown state reaches `Completed` or `CompletedWithErrors`, and the current phase is cleared after completion.
- A failed shutdown step is reported while later handle-release steps still execute.

### Required Windows manual tests (not run in this environment)
1. Start inference and DSH, click the Supervisor close button, and verify the same window is minimized with no taskbar button (do not merely verify that it disappears) while inference PID, DSH PID and generation endpoint remain alive. Verify the launcher PID and Supervisor form lifetime remain unchanged.
2. Restore the Supervisor from its tray icon and verify the same form and launcher process are restored; there must be no second Supervisor or launcher process.
3. Use tray **Stop & Exit** and verify only launcher-owned `StopOnLauncherExit` processes are stopped; DSH/SearXNG survivor policy and external-process policy remain intact.
4. Trigger a programmatic `Application.Exit`/unexpected close and verify the Supervisor does not silently unwind the session.
5. Request Windows shutdown with an active session and verify the coordinated shutdown path is entered.
6. Force a process to resist or delay termination and verify it is not reported as `Exited` until exit is observed; a failed stop must appear in the shutdown report.
7. Inspect logs for Job Object creation/assignment status and verify `Active`, `Assignment failed` or `Unavailable` accurately reflects the host.
8. Terminate the launcher from Task Manager, relaunch it, and verify stale-session recovery checks PID plus process start time before offering cleanup.

The current test harness is dependency-free, but Windows UI/Job Object/system-shutdown tests require a Windows runner and are not covered by the cross-platform unit tests.

### Tray/modal lifetime regression (preview.2)

1. Record the launcher PID and inference PID before interacting with the window.
2. Click the Supervisor title-bar X. Confirm the taskbar button disappears, the tray icon remains, and the original launcher PID remains unchanged.
3. Restore through **Show Supervisor**. Confirm the same launcher PID and inference PID remain; no replacement Supervisor should be created.
4. Repeat using the minimize button. It must use the same minimized-to-tray behaviour without calling `Hide()`.
5. Use tray **Stop & Exit** and confirm this is the only tray action that begins coordinated shutdown.
