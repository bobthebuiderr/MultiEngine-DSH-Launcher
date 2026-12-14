# DSH Multi-Engine Launcher (v1.3.0-preview.2 — lifecycle stages 1–2 + tray lifetime correction)

A native Windows desktop launcher (C# / WinForms, .NET 10) for running **DSH** with either **llama.cpp** or **Strata Terminal** profiles. Publishes to a single, self-contained portable `DSHLauncher.exe` that can be placed anywhere on Windows 10/11 x64.

## Key Features

- **Multi-Engine Support**: Switch between direct **llama.cpp** GGUF launches and saved **Strata Terminal** serving profiles. Engines implement a common `IInferenceEngine` interface and are listed from an `EngineRegistry`.
- **Embedded Interactive Strata Monitor**: Native Windows **ConPTY** terminal with a unit-tested VT100/xterm screen model (256-colour, TrueColor, alternate screen, scroll regions, DEC line drawing, wide characters and emoji, bracketed paste, full keyboard encoding), plus one-click **Restart Monitor** and exit-code reporting.
- **Live Dashboard**: Liveness vs. readiness of the inference API, DSH, SearXNG, per-process memory/CPU, GPU utilisation / VRAM / temperature (NVIDIA `nvidia-smi`, AMD `rocm-smi`, or Windows GPU counters), a real-generation probe and a tokens-per-second benchmark.
- **Model Library**: Asynchronous, cancellable model scan with progress, GGUF metadata (architecture, quantisation, context, size), filtering, split-model grouping and a metadata cache.
- **Launch Profiles**: Save and re-apply model + arguments + options per engine (Strata profiles are only referenced by name, never rewritten).
- **Quick Settings**: Labelled fields for context size, GPU layers, devices, tensor split, flash attention, KV cache types, parallel sequences, host and port — kept in sync with the raw arguments editor.
- **Safe Lifecycle**: Staged startup with automatic rollback, explicit process ownership, serialized termination, verified process/descendant exit, Job Object diagnostics, crash-leftover recovery, and a Supervisor that can be hidden to the notification area without stopping inference. Only **Stop & Exit** requests normal shutdown.
- **Live Streaming Logs**: Incremental, redacted log tabs (rotation/truncation aware) and a collapsible startup log drawer.
- **Backups & Diagnostics**: One-click backup/restore of all settings, session history, and a redacted diagnostics bundle for support.
- **Optional SearXNG**: Tick **Skip SearXNG** to run without Docker or a local SearXNG instance.
- **Modern Dark UI**: Windows 11 dark chrome, DPI-aware layout, and **zero external NuGet dependencies**.

## Build a Portable Standalone EXE

Requirements: Windows 10/11 x64 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
.\publish.ps1
```

The script compiles a compressed, self-contained, single-file executable and places the ready-to-use portable binary at `dist\DSHLauncher.exe`. Copy it to any folder and run it — no `.dll` files or separately installed .NET runtime are required.

## Tests

The logic that does not need a window (paths, security policy, process planning, supervisor, startup/shutdown, VT parser, model library, backups, ...) is covered by a dependency-free test runner that also runs on non-Windows hosts:

```powershell
dotnet run --project tests\DSHLauncher.Tests
```

See [docs/TESTING.md](docs/TESTING.md) for what is and is not covered, [docs/SHUTDOWN.md](docs/SHUTDOWN.md) for process ownership and shutdown behaviour, and [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the lifecycle implementation notes.

## Supervisor window lifetime

Closing the Supervisor window minimizes the same form instance and removes its taskbar button; it remains alive in the notification area and does **not** stop inference, DSH or SearXNG. The modal form is deliberately not hidden or disposed, so the launcher does not recreate the Supervisor. Use the tray icon → **Show Supervisor** to restore that same window. Use tray icon → **Stop & Exit** to run the coordinated shutdown. Windows shutdown also runs the coordinated cleanup path.

## Data Folder and Configuration

The launcher resolves **one** data root at startup (`DSH_LAUNCHER_HOME` if set, otherwise a `data\` folder next to the executable) and derives every other path from it. **Data folder** in the Supervisor opens exactly this folder; **Logs folder** opens the log directory.

```text
<data root>\
  launcher-config.json     machine-specific paths, ports, policies (see launcher-config.example.json)
  llama-server-args.txt    llama-server arguments, one per line
  strata-serve-args.txt    optional strata serve overrides
  dsh-env.txt              extra KEY=VALUE environment for DSH (use secret:NAME for keys)
  secrets.dat              encrypted secrets (Windows DPAPI, current user only)
  state\                   launcher-state.json, session-history.jsonl, benchmarks.jsonl, model-usage.json
  logs\                    launcher, engine and DSH logs (or LogDirectory if you set one)
  cache\                   model metadata cache (safe to delete)
  profiles\                saved launch profiles
  backups\                 backups and diagnostics bundles
```

`LogDirectory` is optional. Empty (the default) means `<data root>\logs`; a relative value is relative to the data root. Older installs are migrated automatically (your files are copied, never deleted).

### Selected settings

| Setting | Default | Meaning |
| --- | --- | --- |
| `LlamaHostAddress` | `127.0.0.1` | Where llama-server listens. Anything other than loopback needs `AllowNetworkExposure`. |
| `AllowNetworkExposure` | `false` | Explicit opt-in to serve other machines. |
| `AllowUnauthenticatedNetworkExposure` | `false` | Also required to expose the server **without** `--api-key` / `--api-key-file` / `LLAMA_API_KEY`. |
| `PowerShellExecutionPolicy` | `Bypass` | Policy passed to `powershell.exe` when a `.ps1` command must run (`Default` passes none). Bypass launches are logged as security events. |
| `LogLevel` | `Info` | `Debug`, `Info`, `Warn`, `Error`. |
| `ProcessTerminationTimeoutSeconds` | `10` | Grace period before a stopping process is force-terminated. |
| `VerifyDshHttp` / `DshStartupTimeoutSeconds` | `true` / `60` | Wait for DSH Web to answer before reporting ready. |
| `RollbackSearxngOnFailedStartup` | `true` | Stop SearXNG again if this launch attempt started it and then failed. |
| `AutoRestartInference` / `MaxAutoRestarts` | `false` / `3` | Restart an owned inference server that exits unexpectedly. |
| `GenerationProbeIntervalSeconds` | `0` | Run a real one-token generation every N seconds as a readiness probe (0 = off; the dashboard also has a manual button). |
| `CheckResourcesBeforeLaunch` / `GpuMemoryWarningPercent` | `true` / `70` | Warn about competing GPU workloads before launching. |

## Security Notes

- **Network exposure**: both engines are loopback-only by default. llama.cpp can listen on the network only with `AllowNetworkExposure`, and an unauthenticated exposed server additionally needs `AllowUnauthenticatedNetworkExposure`. The Supervisor always shows the real exposure and authentication state. Strata connections are restricted to loopback hosts.
- **Secrets**: keep API keys on the **Secrets** tab. They are stored with Windows DPAPI and referenced as `secret:NAME` from `dsh-env.txt` or the llama-server arguments. The launcher offers to move plaintext keys it finds. Secret values are masked in logs, log viewers, error dialogs and diagnostics.
- **Process execution**: every child process is planned by one component that validates the executable, uses argument lists instead of command strings where possible, refuses values `cmd.exe` cannot carry safely (`%`, quotes, line breaks), refuses scripts on network shares, and writes an audit line for each launch.
- **Process ownership**: an explicitly confirmed Supervisor exit stops only the inference server this launcher started. Externally managed Strata runtimes, SearXNG and DSH are never terminated by normal shutdown; the Supervisor refuses to restart processes it does not own. An unexpected modal-window return is logged and the Supervisor is reopened rather than allowing the launcher scope to unwind and dispose the inference process Job Object.
- **Known limitations**: DSH's own stdout/stderr files are written by `cmd.exe` so DSH can outlive the launcher; those files on disk are therefore not redacted (the launcher's log viewers and diagnostics bundle are). The Supervisor and inference process still share the launcher process; this is not a separate Windows service. A Windows shutdown can terminate the launcher and its kill-on-close Job Objects.

## Credits

This is an unofficial community launcher built to work alongside the following projects:

- [Strata](https://github.com/Niko1221/Strata) — Local LLM serving engine, profiles, and terminal monitor.
- [llama.cpp](https://github.com/ggml-org/llama.cpp) — High-performance local GGUF inference server.
- **DSH** — DeepSeek Harness web interface and agent runtime.
- [SearXNG](https://github.com/searxng/searxng) — Self-hosted metasearch engine.
