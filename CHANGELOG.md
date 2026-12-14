# Changelog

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
