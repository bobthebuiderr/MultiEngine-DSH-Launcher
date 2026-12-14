# Changelog

## 1.3.0-preview.1 — Lifecycle stages 1–2 (development preview)

### Stage 1: process supervision and UI lifetime
- Closing the Supervisor window now minimizes the existing form instance and removes its taskbar button instead of initiating inference shutdown. It deliberately does not call `Hide()` because the Supervisor is hosted by `ShowDialog()`; hiding a modal form can return from the modal loop and cause the launcher to dispose/recreate the Supervisor. The same launcher process, form, orchestrator, process registry and Job Object handles remain alive.
- **Stop & Exit** is the explicit normal-shutdown action. Unexpected non-user close requests remain blocked. Windows shutdown now enters the same coordinated cleanup path rather than bypassing it.
- Managed processes expose Job Object creation/assignment diagnostics (`Active`, `Assignment failed`, `Unavailable`, or `Not required`).
- PID termination now revalidates PID plus process start time immediately before killing, reducing PID-reuse risk.

### Stage 2: shutdown and recovery correctness
- Process stop operations are serialized per managed process. Concurrent stop requests no longer report success merely because another stop is in progress.
- A process is marked terminated only after exit is observed. Failed termination remains tracked as `TerminationFailed` and can be retried.
- Shutdown checks the root process and recorded descendants; incomplete termination is reported as a failed shutdown step.
- Active-session recovery bookkeeping is retained when an owned process identity is still alive after handle release.
- Shutdown exposes explicit state/current phase and reports completion with or without errors.
- `RunBlocking` no longer returns after its diagnostic timeout while cleanup is still running; it logs the overrun and waits for a consistent terminal state.

### Validation caveats
- This is a development preview, not a validated stable release. Compilation and Windows runtime tests have not been run in this environment.
- Job Object assignment still occurs immediately after `Process.Start`; this preview adds visibility and failure tracking but does not eliminate the very short pre-assignment child-spawn race. Suspended process creation is deferred until it can be implemented and tested with the existing redirected logging/process planner.
- The process manager remains hosted in the launcher process (not a separate Windows service). The UI is decoupled from process lifetime by remaining hidden/alive in the notification area; launcher-process crash resilience continues to rely on Job Objects and stale-session recovery.

## 1.2.2 — Emergency lifecycle fix

The supplied source tree was identified by the user as v1.2.1. This release carries the emergency supervisor-lifetime correction on top of that source.

### Fixed
- An unexpected WinForms close request (for example, an application-exit request) is cancelled instead of silently allowing the modal Supervisor to close and unwind the launcher session. Windows shutdown remains an allowed close reason.
- The launcher now checks whether the Supervisor completed its coordinated shutdown. If the dialog returns unexpectedly while Windows is not shutting down, it logs the event and reopens the Supervisor while retaining the inference session.
- The outer cleanup path no longer unconditionally stops inference just because the modal Supervisor returned. Cleanup is invoked there only when shutdown has already been initiated; the coordinated shutdown remains responsible for stopping owned processes.
- Supervisor close diagnostics now record the WinForms close reason and relevant shutdown state.

### Documentation and validation
- README, project assembly version, changelog and testing guidance now identify this source as v1.2.2 and document the v1.2.1 baseline correction.
- Added shutdown/lifetime documentation and a regression-test checklist for unexpected dialog closure.
- Runtime validation on Windows is still required; see `docs/TESTING.md`.

## 1.2.1 — Supplied baseline

The source archive supplied for this work was identified as v1.2.1. Its README and project assembly metadata still said 1.2.0; this mismatch is corrected in the current 1.2.2 tree. No detailed 1.2.1 change notes were present in the supplied archive, so changes for that release are not reconstructed here.

## 1.2.0

Implements the findings of the full code audit.

### Fixed
- **Open Data Folder** now opens the resolved launcher data root (previously derived from the log directory's parent) and shows the exact path on failure. It also launched `explorer.exe` from `System32`, where it does not exist; it is now located in the Windows directory.
- `DSH_LAUNCHER_HOME` is honoured everywhere: logs follow the data root; the unused `AppContext.BaseDirectory`-based path properties were removed; a `LogDirectory` that only repeats the old default no longer overrides a relocated home.
- A wildcard bind address (`0.0.0.0`) no longer produces an unusable health-check URL.
- Health checks present the llama-server API key when one is configured.

### Security
- llama.cpp: loopback by default; network exposure needs explicit opt-in and authentication (or a second explicit opt-in).
- Central process planner: executable validation, `cmd.exe`-safe quoting/rejection, UNC script refusal, audit log, configurable PowerShell execution policy.
- DPAPI-encrypted secret store with `secret:NAME` references; plaintext keys can be migrated.
- Structured logging with automatic secret redaction (logs, viewers, dialogs, diagnostics).
- Paste into the terminal can no longer end a bracketed paste early.

### Reliability
- `ProcessSupervisor` with ownership rules, Job Objects (kill-on-close), descendant tracking, graceful-then-forced stop and crash-leftover recovery.
- Staged startup (INITIALISING → READY) as a transaction with rollback (including SearXNG started by the attempt) and diagnostics.
- Idempotent, phase-ordered shutdown coordinator.
- DSH startup is verified over HTTP; optional automatic recovery of the inference server.

### Features
- Live dashboard, readiness vs. liveness, GPU telemetry, generation probe and benchmarks.
- Model library with GGUF metadata, async scan, filtering and cache; launch profiles; quick settings tab.
- Backup/restore, diagnostics bundle, session history, resource preflight.
- Engine abstraction (`IInferenceEngine`, `EngineRegistry`) and focused services replacing the monolithic files.

### Terminal
- VT parser extracted into a pure, tested `VtScreen`; added DEC line drawing, DCS/APC handling, correct private-mode parsing, wide characters/emoji/combining marks, surrogate pairs, tab stops, device reports and soft reset.
- ConPTY host rewritten with SafeHandles, precise failure diagnostics, exit-code reporting and non-blocking close; debounced resize, dirty-row repainting, full keyboard encoding.

### Other
- DPI-aware layouts (PerMonitorV2), layout containers in the Supervisor.
- Added `tests/DSHLauncher.Tests` (about 290 tests).

## 1.3.0-preview.2 — Tray lifetime correction

- Fixed the modal Supervisor lifecycle: close-to-tray and minimize-to-tray no longer call `Hide()`. The same form instance remains minimized with its taskbar button removed, preventing `ShowDialog()` from returning and the launcher from constructing a replacement Supervisor.
- Tray restore brings the existing form instance back; it does not create another form or launcher process.
- Updated shutdown and manual regression documentation to distinguish minimized-to-tray from hidden/disposed forms.
