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
close the window with a model loaded and confirm the GPU is released; kill the launcher in Task Manager and confirm the
llama-server exits (Job Object) and that nothing is left on the next start; resize the window and test at 150% / 200% display scaling.
