using System.Text.RegularExpressions;

namespace DSHLauncher;

/// <summary>Locating, updating, launching and verifying the DSH web interface.</summary>
internal sealed class DshService
{
    private static readonly Logger Log = LogService.For("dsh");
    private readonly LauncherOptions _options;
    private readonly Action<string> _status;

    public DshService(LauncherOptions options, Action<string> status) { _options = options; _status = status; }

    /// <summary>Native executables are preferred over batch shims, and shims over PowerShell scripts.</summary>
    public string ResolveCommand()
    {
        if (!string.IsNullOrWhiteSpace(_options.DshCommandPath))
        {
            if (!File.Exists(_options.DshCommandPath)) throw new FileNotFoundException("Configured DSH command was not found.", _options.DshCommandPath);
            return ProcessPlanner.ValidateExecutable(Path.GetFullPath(_options.DshCommandPath));
        }
        foreach (var name in new[] { "dsh.exe", "dsh.cmd", "dsh.ps1" })
        {
            var found = ProcessTools.FindOnPath(Path.GetFileNameWithoutExtension(name), Path.GetExtension(name));
            if (found != null) return ProcessPlanner.ValidateExecutable(found);
        }
        throw new FileNotFoundException("Could not find dsh.exe, dsh.cmd or dsh.ps1 on PATH. Install DSH globally or configure its command path.");
    }

    public (ManagedProcess Process, string Stdout, string Stderr) Start(ProcessSupervisor supervisor, string executable, string workingDirectory, IDictionary<string, string> environment)
    {
        var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var stdout = Path.Combine(_options.Paths.LogsDirectory, $"dsh-server-{timestamp}.stdout.log");
        var stderr = Path.Combine(_options.Paths.LogsDirectory, $"dsh-server-{timestamp}.stderr.log");
        LogService.Rotate(_options, "dsh-server-*.log");
        Log.Info($"Starting DSH Web from '{workingDirectory}' via '{executable}'.");
        var process = ProcessTools.StartRedirectedExternalToFiles(executable, ["web"], workingDirectory, environment, stdout, stderr);
        // DSH must outlive the launcher, so it gets no Job Object; it is stopped on a failed startup only.
        var managed = supervisor.RegisterOwned("dsh", process, executable, ProcessLifetime.SurviveLauncherExit, stopOnStartupFailure: true, logFiles: [stdout, stderr]);
        return (managed, stdout, stderr);
    }

    /// <summary>The process must stay alive and, unless disabled, the web UI must answer HTTP.</summary>
    public async Task VerifyAsync(ManagedProcess dsh, string stderrLog, CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        ThrowIfExited(dsh, stderrLog);
        if (!_options.VerifyDshHttp) return;

        var started = DateTime.UtcNow;
        var deadline = started.AddSeconds(_options.DshStartupTimeoutSeconds);
        HttpProbeResult last = new(false, 0, 0, "no attempt yet");
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            ThrowIfExited(dsh, stderrLog);
            _status($"Waiting for DSH Web at {_options.DshWebUrl}... {(int)(DateTime.UtcNow - started).TotalSeconds}s elapsed");
            last = await NetworkChecks.ProbeHttpAsync(_options.DshWebUrl, ct).ConfigureAwait(false);
            if (last.Reachable && last.StatusCode < 500) { Log.Info($"DSH Web answered HTTP {last.StatusCode} after {(DateTime.UtcNow - started).TotalSeconds:0.0}s."); return; }
            await Task.Delay(_options.HealthPollMilliseconds, ct).ConfigureAwait(false);
        }
        throw new TimeoutException($"DSH started (PID {dsh.Pid}) but {_options.DshWebUrl} did not answer within {_options.DshStartupTimeoutSeconds} seconds ({last.Error}). If DSH listens on a different address, correct DshWebUrl in launcher-config.json (or set VerifyDshHttp to false).\r\n\r\n{LogService.Tail(stderrLog)}");
    }

    private static void ThrowIfExited(ManagedProcess dsh, string stderrLog)
    {
        if (!dsh.HasExited) return;
        throw new InvalidOperationException($"DSH exited immediately after launch (exit code {(dsh.Process != null ? SafeExit(dsh.Process) : "unknown")}).\r\n\r\n{LogService.Tail(stderrLog)}");
    }

    private static string SafeExit(System.Diagnostics.Process p) { try { return p.ExitCode.ToString(); } catch { return "unknown"; } }

    // ------------------------------------------------------------------ Strata provider consistency

    public void ValidateStrataProvider(string modelId, string baseUrl)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dshHome = Environment.GetEnvironmentVariable("DSH_HOME");
        if (string.IsNullOrWhiteSpace(dshHome)) dshHome = Path.Combine(userProfile, ".dsh");
        var patch = Path.Combine(dshHome, "profiles", "web", "cordis.patch.yml");
        if (!File.Exists(patch))
        {
            Log.Warn($"DSH patch file not found at usual path '{patch}'. Verify its custom provider points to {baseUrl}/v1 and its model ID is '{modelId}'.");
            return;
        }
        var text = File.ReadAllText(patch);
        if (!text.Contains(modelId, StringComparison.Ordinal))
            throw new InvalidOperationException($"Selected Strata model ID '{modelId}' is not present in DSH's cordis.patch.yml. Update the DSH model entry to this exact ID. File: {patch}");
        var expectedUrl = baseUrl.TrimEnd('/') + "/v1";
        if (!text.Contains(expectedUrl, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"DSH's cordis.patch.yml does not point to {expectedUrl}. Update the provider baseURL before launching Strata. File: {patch}");
        Log.Info($"Validated DSH provider model ID and endpoint in {patch}.");
    }

    // ------------------------------------------------------------------ update

    public async Task UpdateAsync(string dshExecutable, IDictionary<string, string> environment, CancellationToken ct)
    {
        var npmPrefix = await TryCommandLineAsync("npm", ["prefix", "-g"], environment, ct).ConfigureAwait(false);
        var npmRoot = await TryCommandLineAsync("npm", ["root", "-g"], environment, ct).ConfigureAwait(false);
        var pnpmBin = await TryCommandLineAsync("pnpm", ["bin", "-g"], environment, ct).ConfigureAwait(false);
        var pnpmRoot = await TryCommandLineAsync("pnpm", ["root", "-g"], environment, ct).ConfigureAwait(false);
        var exeFull = Path.GetFullPath(dshExecutable);
        var matches = new List<string>();
        if (npmPrefix != null && npmRoot != null && File.Exists(Path.Combine(npmRoot, "@deepseek-ai", "dsh", "package.json")) && ProcessInfo.SamePath(exeFull, Path.Combine(npmPrefix, "dsh.cmd"))) matches.Add("npm");
        if (pnpmBin != null && pnpmRoot != null && File.Exists(Path.Combine(pnpmRoot, "@deepseek-ai", "dsh", "package.json")) && ProcessInfo.SamePath(exeFull, Path.Combine(pnpmBin, "dsh.cmd"))) matches.Add("pnpm");
        if (matches.Count == 0 && pnpmBin != null && ProcessInfo.SamePath(exeFull, Path.Combine(pnpmBin, "dsh.cmd")))
            throw new InvalidOperationException("DSH appears to be in pnpm's global bin, but its package root could not be verified. Refusing to guess the update target.");
        if (matches.Count == 0)
            throw new InvalidOperationException($"DSH installation method could not be identified safely. Update supports verified global npm or pnpm installs only. Detected executable: {dshExecutable}");

        string method;
        if (matches.Count == 1) method = matches[0];
        else
        {
            // Both package managers resolve to the same shim: inspect the shim target instead of assuming npm.
            var shimText = File.ReadAllText(exeFull);
            method = Regex.IsMatch(shimText, @"(?i)\\pnpm\\global\\|\.pnpm\\") ? "pnpm" : "npm";
        }
        _status($"Updating DSH using {method}...");
        var updater = method;
        var searchPath = environment.TryGetValue("PATH", out var configuredPath) ? configuredPath : Environment.GetEnvironmentVariable("PATH");
        var updaterExecutable = ProcessTools.FindOnPathInPath(updater, searchPath, ".exe", ".cmd", ".bat");
        if (updaterExecutable == null) throw new FileNotFoundException($"The verified {method} package manager executable was not found on PATH.");
        var updateArgs = method == "npm" ? new[] { "install", "--global", "@deepseek-ai/dsh@latest" } : new[] { "update", "--global", "--latest", "@deepseek-ai/dsh" };
        var update = await ProcessTools.RunCaptureExternalAsync(updaterExecutable, updateArgs, timeout: TimeSpan.FromMinutes(10), ct: ct, environment: environment).ConfigureAwait(false);
        if (update.ExitCode != 0) throw new InvalidOperationException($"DSH update failed using {method} (exit code {update.ExitCode}).\r\n{update.Stdout}\r\n{update.Stderr}");
        Log.Info($"DSH update completed successfully using {method}.");
    }

    private static async Task<string?> TryCommandLineAsync(string command, string[] args, IDictionary<string, string> environment, CancellationToken ct)
    {
        try
        {
            var searchPath = environment.TryGetValue("PATH", out var configuredPath) ? configuredPath : Environment.GetEnvironmentVariable("PATH");
            var executable = ProcessTools.FindOnPathInPath(command, searchPath, ".exe", ".cmd", ".bat");
            if (executable == null) return null;
            var r = await ProcessTools.RunCaptureExternalAsync(executable, args, timeout: TimeSpan.FromSeconds(15), ct: ct, environment: environment).ConfigureAwait(false);
            return r.ExitCode == 0 ? r.Stdout.Trim().Split('\n').LastOrDefault()?.Trim() : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }
}
