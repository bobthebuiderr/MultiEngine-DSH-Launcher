using System.Diagnostics;

namespace DSHLauncher;

/// <summary>What happened when SearXNG was requested, including how to undo it.</summary>
internal sealed record SearxngResult(bool AlreadyHealthy, bool StartedByLauncher, Func<Task>? Rollback);

/// <summary>Starts the local SearXNG container (via Docker Compose or docker start) when it is not already answering.</summary>
internal sealed class SearxngService
{
    private static readonly Logger Log = LogService.For("searxng");
    private readonly LauncherOptions _options;
    private readonly Action<string> _status;

    public SearxngService(LauncherOptions options, Action<string> status) { _options = options; _status = status; }

    public async Task<SearxngResult> EnsureRunningAsync(CancellationToken ct)
    {
        var check = await NetworkChecks.IsSearxngHealthyAsync(_options.SearxngBaseUrl, ct).ConfigureAwait(false);
        if (check.Healthy) { Log.Info($"SearXNG is already healthy at {_options.SearxngBaseUrl}."); return new SearxngResult(true, false, null); }

        _status("SearXNG is unavailable; checking Docker...");
        var docker = DockerService.ResolveExecutable();
        var dockerService = new DockerService(_options, _status);
        if (!await dockerService.IsEngineRunningAsync(docker, ct).ConfigureAwait(false)) await dockerService.StartDesktopAsync(docker, ct).ConfigureAwait(false);

        var composeFile = Directory.Exists(_options.SearxngComposeDirectory)
            ? new[] { "compose.yaml", "compose.yml", "docker-compose.yaml", "docker-compose.yml" }
                .Select(n => Path.Combine(_options.SearxngComposeDirectory, n)).FirstOrDefault(File.Exists)
            : null;
        string[] startCommand, stopCommand;
        string working, label;
        if (composeFile != null)
        {
            startCommand = ["compose", "up", "-d"]; stopCommand = ["compose", "stop"];
            working = _options.SearxngComposeDirectory; label = "Docker Compose";
        }
        else if (!string.IsNullOrWhiteSpace(_options.SearxngContainerName))
        {
            startCommand = ["start", _options.SearxngContainerName]; stopCommand = ["stop", _options.SearxngContainerName];
            working = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); label = "docker start";
        }
        else
        {
            throw new InvalidOperationException($"Could not find a way to start SearXNG. No compose.yaml/compose.yml/docker-compose.yaml/docker-compose.yml was found in '{_options.SearxngComposeDirectory}', and no container name is configured.");
        }

        var stdout = Path.Combine(_options.Paths.LogsDirectory, "searxng-compose.log");
        var stderr = Path.Combine(_options.Paths.LogsDirectory, "searxng-compose.err.log");
        // These filenames are stable (unlike timestamped inference logs), so truncate them before each invocation.
        foreach (var file in new[] { stdout, stderr })
            try { if (File.Exists(file)) File.Delete(file); } catch (Exception ex) { Log.Info($"Could not clear prior SearXNG log {file}: {ex.Message}"); }

        _status($"Starting SearXNG using {label}...");
        using (var start = ProcessTools.StartLoggedExternal(docker, startCommand, working, null, stdout, stderr))
        {
            if (!await ProcessTools.WaitForProcessAsync(start.Process, TimeSpan.FromSeconds(_options.SearxngComposeTimeoutSeconds), ct).ConfigureAwait(false))
            {
                ProcessTools.StopTree(start.Process, label);
                throw new TimeoutException($"{label} did not finish within {_options.SearxngComposeTimeoutSeconds} seconds.");
            }
            if (start.Process.ExitCode != 0)
                throw new InvalidOperationException($"{label} failed with exit code {start.Process.ExitCode}.\r\nstdout:\r\n{LogService.Tail(stdout)}\r\nstderr:\r\n{LogService.Tail(stderr)}");
        }

        // From here on the launcher changed the machine's state, so it must be able to put it back.
        Func<Task> rollback = async () =>
        {
            if (!_options.RollbackSearxngOnFailedStartup) { Log.Info("SearXNG was started by this attempt but rollback is disabled; leaving it running."); return; }
            _status("Stopping SearXNG that this attempt started...");
            var logOut = Path.Combine(_options.Paths.LogsDirectory, "searxng-rollback.log");
            var logErr = Path.Combine(_options.Paths.LogsDirectory, "searxng-rollback.err.log");
            using var stop = ProcessTools.StartLoggedExternal(docker, stopCommand, working, null, logOut, logErr);
            await ProcessTools.WaitForProcessAsync(stop.Process, TimeSpan.FromSeconds(_options.SearxngComposeTimeoutSeconds), CancellationToken.None).ConfigureAwait(false);
            Log.Info($"SearXNG rollback finished with exit code {(stop.Process.HasExited ? stop.Process.ExitCode : -1)}.");
        };

        _status("Waiting for SearXNG to become healthy...");
        var deadline = DateTime.UtcNow.AddSeconds(_options.SearxngStartupTimeoutSeconds);
        var lastError = check.Error;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            check = await NetworkChecks.IsSearxngHealthyAsync(_options.SearxngBaseUrl, ct).ConfigureAwait(false);
            if (check.Healthy) { Log.Info($"SearXNG became healthy at {_options.SearxngBaseUrl}."); return new SearxngResult(false, true, rollback); }
            lastError = check.Error;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        // Register the rollback with the caller even on timeout: the containers are up but unhealthy.
        throw new SearxngStartupException(
            $"SearXNG did not become healthy within {_options.SearxngStartupTimeoutSeconds} seconds.\r\nLast health check: {lastError}\r\nDocker stdout:\r\n{LogService.Tail(stdout)}\r\nDocker stderr:\r\n{LogService.Tail(stderr)}", rollback);
    }
}

/// <summary>SearXNG was started but never became healthy; carries the undo action so the caller can still roll back.</summary>
internal sealed class SearxngStartupException : TimeoutException
{
    public Func<Task> Rollback { get; }
    public SearxngStartupException(string message, Func<Task> rollback) : base(message) { Rollback = rollback; }
}

internal sealed class DockerService
{
    private static readonly Logger Log = LogService.For("docker");
    private readonly LauncherOptions _options;
    private readonly Action<string> _status;

    public DockerService(LauncherOptions options, Action<string> status) { _options = options; _status = status; }

    public static string ResolveExecutable()
    {
        var found = ProcessTools.FindOnPath("docker", ".exe", ".cmd", ".bat");
        if (found != null) return found;
        throw new FileNotFoundException("Docker was not found on PATH. Start Docker Desktop and verify 'docker --version' works in a terminal.");
    }

    public async Task<bool> IsEngineRunningAsync(string docker, CancellationToken ct)
    {
        try
        {
            var r = await ProcessTools.RunCaptureExternalAsync(docker, ["info", "--format", "{{.ServerVersion}}"], timeout: TimeSpan.FromSeconds(20), ct: ct).ConfigureAwait(false);
            return r.ExitCode == 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    public async Task StartDesktopAsync(string docker, CancellationToken ct)
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Docker", "Docker", "Docker Desktop.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Docker", "Docker", "Docker Desktop.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Docker", "Docker", "Docker Desktop.exe")
        };
        var desktop = candidates.FirstOrDefault(File.Exists);
        if (desktop == null) throw new InvalidOperationException("Docker engine is not running and Docker Desktop could not be found. Start Docker Desktop manually, wait until it reports 'Engine running', then retry.");

        if (!Process.GetProcessesByName("Docker Desktop").Any()) { _status("Starting Docker Desktop..."); ProcessTools.StartGui(desktop); }
        else _status("Waiting for Docker engine...");

        var deadline = DateTime.UtcNow.AddSeconds(_options.DockerStartupTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(3000, ct).ConfigureAwait(false);
            if (await IsEngineRunningAsync(docker, ct).ConfigureAwait(false)) { Log.Info("Docker engine became ready."); return; }
        }
        throw new TimeoutException($"Docker Desktop was started, but the Docker engine did not become ready within {_options.DockerStartupTimeoutSeconds} seconds. Check Docker Desktop for WSL or startup errors.");
    }
}
