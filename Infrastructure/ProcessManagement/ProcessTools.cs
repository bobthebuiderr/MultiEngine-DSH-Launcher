using System.Diagnostics;

namespace DSHLauncher;

/// <summary>
/// The single process-execution service. Every child process the launcher starts goes through
/// <see cref="ProcessPlanner"/> (validation, shell/PowerShell wrapping, audit logging) and is created here.
/// Callers never build command-line strings.
/// </summary>
internal static class ProcessTools
{
    private static readonly Logger Log = LogService.For("process");

    public static void ConfigurePolicy(LauncherOptions options) => ProcessPlanner.Policy = ProcessPolicy.FromOptions(options);

    // ---------------------------------------------------------------- starting

    /// <summary>Starts a process with stdout/stderr pumped into redacted log files.</summary>
    public static LoggedProcess StartLogged(string executable, IEnumerable<string> arguments, string workingDirectory,
        IDictionary<string, string>? environment, string stdoutPath, string stderrPath)
    {
        var plan = ProcessPlanner.Plan(executable, arguments);
        var psi = CreateStartInfo(plan, workingDirectory, environment, redirect: true);
        Directory.CreateDirectory(Path.GetDirectoryName(stdoutPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(stderrPath)!);
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        LoggedProcess? logged = null;
        try
        {
            logged = new LoggedProcess(process, stdoutPath, stderrPath);
            if (!process.Start()) throw new InvalidOperationException($"Could not start process: {executable}");
            ProcessPlanner.Audit(plan, psi.WorkingDirectory, process.Id);
            logged.BeginReading();
            return logged;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(true); } catch { }
            logged?.Dispose();
            process.Dispose();
            throw;
        }
    }

    /// <summary>Same as <see cref="StartLogged"/>; kept as a separate name for call sites that start scripts (.cmd/.ps1).</summary>
    public static LoggedProcess StartLoggedExternal(string executable, IEnumerable<string> arguments, string workingDirectory,
        IDictionary<string, string>? environment, string stdoutPath, string stderrPath) =>
        StartLogged(executable, arguments, workingDirectory, environment, stdoutPath, stderrPath);

    /// <summary>
    /// Starts a process that writes its own log files. cmd.exe opens the files and hands the handles to the child, so
    /// the child keeps logging after the launcher exits (DSH must survive the launcher).
    /// </summary>
    public static Process StartRedirectedExternalToFiles(string executable, IEnumerable<string> arguments, string workingDirectory,
        IDictionary<string, string>? environment, string stdoutPath, string stderrPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(stdoutPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(stderrPath)!);
        var plan = ProcessPlanner.PlanRedirectedToFiles(executable, arguments, stdoutPath, stderrPath);
        var psi = CreateStartInfo(plan, workingDirectory, environment, redirect: false);
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException($"Could not start command: {executable}");
        }
        ProcessPlanner.Audit(plan, psi.WorkingDirectory, process.Id);
        return process;
    }

    /// <summary>Launches a GUI program (such as Docker Desktop) through the shell. Only validated .exe paths are accepted.</summary>
    public static void StartGui(string executable)
    {
        var full = ProcessPlanner.ValidateExecutable(executable);
        if (!Path.GetExtension(full).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new UnsafeCommandException($"'{full}' is not an .exe and cannot be started as a GUI application.");
        Log.Info($"EXEC [Shell] {full}");
        using var process = Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
    }

    internal static ProcessStartInfo CreateStartInfo(ProcessInvocation plan, string? workingDirectory,
        IDictionary<string, string>? environment, bool redirect)
    {
        var psi = new ProcessStartInfo
        {
            FileName = plan.FileName,
            WorkingDirectory = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
                ? workingDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect
        };
        if (plan.RawArguments != null) psi.Arguments = plan.RawArguments;
        else foreach (var argument in plan.ArgumentList) psi.ArgumentList.Add(argument);
        if (environment != null) foreach (var kv in environment) psi.Environment[kv.Key] = kv.Value;
        return psi;
    }

    // ---------------------------------------------------------------- capturing

    public static Task<(int ExitCode, string Stdout, string Stderr)> RunCaptureAsync(
        string executable, IEnumerable<string> arguments, string? workingDirectory = null,
        IDictionary<string, string>? environment = null, TimeSpan? timeout = null, CancellationToken ct = default) =>
        RunPlannedAsync(ProcessPlanner.Plan(executable, arguments), workingDirectory, environment, timeout, ct);

    /// <summary>Runs scripts as well as executables (.cmd/.bat/.ps1 are wrapped safely) and captures their output.</summary>
    public static Task<(int ExitCode, string Stdout, string Stderr)> RunCaptureExternalAsync(
        string executable, IEnumerable<string> arguments, string? workingDirectory = null,
        TimeSpan? timeout = null, CancellationToken ct = default, IDictionary<string, string>? environment = null) =>
        RunPlannedAsync(ProcessPlanner.Plan(executable, arguments), workingDirectory, environment, timeout, ct);

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunPlannedAsync(
        ProcessInvocation plan, string? workingDirectory, IDictionary<string, string>? environment, TimeSpan? timeout, CancellationToken ct)
    {
        var psi = CreateStartInfo(plan, workingDirectory ?? Environment.CurrentDirectory, environment, redirect: true);
        using var process = new Process { StartInfo = psi };
        if (!process.Start()) throw new InvalidOperationException($"Could not start {plan.Target}.");
        Log.Debug($"EXEC (captured) [{plan.Mode}] {plan.DisplayCommandLine} -> PID {process.Id}");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout.HasValue) timeoutCts.CancelAfter(timeout.Value);
        try { await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(true); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); } catch { }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"Process did not exit within {timeout}: {plan.DisplayCommandLine}");
        }
        return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    public static async Task<bool> WaitForProcessAsync(Process process, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try { await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            StopTree(process, "cancelled external command");
            throw;
        }
        catch (OperationCanceledException) { return false; }
    }

    // ---------------------------------------------------------------- stopping (force)

    /// <summary>Immediately terminates a process and its descendants. For orderly shutdown use <see cref="ProcessSupervisor"/>.</summary>
    public static void StopTree(Process? process, string label)
    {
        if (process == null) return;
        try
        {
            if (process.HasExited) return;
            Log.Info($"Stopping {label} process tree PID {process.Id}.");
            process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(10000)) Log.Error($"Timed out waiting for {label} PID {process.Id} to exit.");
        }
        catch (Exception ex) { Log.Error($"Could not stop {label}: {ex.Message}"); }
    }

    // ---------------------------------------------------------------- lookup

    public static string? FindOnPath(string command, params string[] extensions) =>
        FindOnPathInPath(command, Environment.GetEnvironmentVariable("PATH"), extensions);

    public static string? FindOnPathInPath(string command, string? pathValue, params string[] extensions)
    {
        var path = pathValue ?? "";
        var pathExt = extensions.Length == 0
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';')
            : extensions;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in pathExt)
            {
                var name = Path.HasExtension(command) ? command : command + ext;
                string candidate;
                try { candidate = Path.Combine(dir.Trim('"'), name); }
                catch (ArgumentException) { continue; }
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
        }
        return null;
    }
}
