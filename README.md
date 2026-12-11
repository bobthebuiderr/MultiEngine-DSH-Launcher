# DSH Multi-Engine Launcher (v1.1.1)

A native Windows desktop launcher (C# / WinForms, .NET 10) for running **DSH** with either **llama.cpp** or **Strata Terminal** profiles. Publishes to a single, self-contained portable `DSHLauncher.exe` that can be placed anywhere on Windows 10/11 x64.

## Key Features

- **Multi-Engine Support**: Switch between direct **llama.cpp** GGUF launches and saved **Strata Terminal** serving profiles.
- **Embedded Interactive Strata Monitor**: Native Windows **ConPTY** + VT100/24-bit TrueColor terminal embedded directly inside the Supervisor window (`1`–`7` views, arrow keys, `Tab`, `Space` freeze, `r` refresh, `t` theme, `q` detach, plus one-click **Restart Monitor**).
- **Live Streaming Logs**: Real-time log tabs for **Strata / llama.cpp**, **DSH**, and **Launcher** logs with auto-scroll, copy, and clear controls.
- **Collapsible Startup Log Drawer**: Click **Show more** during model loading to watch live launcher, engine, and DSH startup output in real time.
- **Direct Settings Editor**: Edit inference arguments and DSH environment variables directly inside the launcher (with automatic validation and saving) or open them in Notepad.
- **Modern Dark UI**: Windows 11 dark chrome, rounded custom controls, status pills, smooth uptime counter, and zero external NuGet dependencies.

- **Optional SearXNG**: Check **Skip SearXNG (run without local search server)** in the launch window to run without Docker or a local SearXNG instance (your choice is saved automatically).

## Build a Portable Standalone EXE

Requirements: Windows 10/11 x64 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
.\publish.ps1
```

The script compiles a compressed, self-contained, single-file executable and places the ready-to-use portable binary at:

```text
dist\DSHLauncher.exe
```

You can copy `dist\DSHLauncher.exe` to any folder and run it directly—no `.dll` files or separately installed .NET runtime are required.

## Configuration Files

On first run, `DSHLauncher.exe` creates and stores all of its configuration, state, argument, and log files inside a `data\` folder next to the executable (or in `DSH_LAUNCHER_HOME` if set):

- `launcher-config.json` — Machine-specific paths, ports, endpoints, and timeouts (see `launcher-config.example.json`).
- `launcher-state.json` — Last used model/profile and recent workspace folders.
- `llama-server-args.txt` — Persistent `llama-server` CLI arguments (one per line).
- `strata-serve-args.txt` — Optional `strata serve` overrides (one per line).
- `dsh-env.txt` — Extra `KEY=VALUE` environment variables passed to DSH.
- `logs\` — Rotating launcher, inference engine, and DSH log files.

## Security Notes

- Strata connections are restricted to loopback hosts (`127.0.0.1`, `::1`, `localhost`).
- Closing the Supervisor window stops only the inference server started by the launcher; externally managed Strata runtimes, SearXNG, and DSH are not terminated.

## Credits

This is an unofficial community launcher built to work alongside the following projects:

- [Strata](https://github.com/Niko1221/Strata) — Local LLM serving engine, profiles, and terminal monitor.
- [llama.cpp](https://github.com/ggml-org/llama.cpp) — High-performance local GGUF inference server.
- **DSH** — DeepSeek Harness web interface and agent runtime.
- [SearXNG](https://github.com/searxng/searxng) — Self-hosted metasearch engine.
