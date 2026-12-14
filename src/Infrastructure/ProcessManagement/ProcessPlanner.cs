using System.Text;

namespace DSHLauncher;

internal enum InvocationMode { Direct, CmdWrapper, PowerShellScript }

/// <summary>
/// A fully decided way to start something. <see cref="FileName"/> is always an executable (never a script);
/// scripts are wrapped by cmd.exe or powershell.exe according to <see cref="Mode"/>.
/// </summary>
internal sealed record ProcessInvocation(
    string FileName,
    IReadOnlyList<string> ArgumentList,
    string? RawArguments,
    InvocationMode Mode,
    string Target)
{
    public string DisplayCommandLine =>
        Mode == InvocationMode.CmdWrapper
            ? $"{FileName} {SecretRedactor.Redact(RawArguments)}"
            : $"{FileName} {SecretRedactor.RedactArguments(ArgumentList)}".TrimEnd();
}

/// <summary>Process-launch policy taken from launcher-config.json.</summary>
internal sealed class ProcessPolicy
{
    public string PowerShellExecutionPolicy { get; init; } = "Bypass";
    public static ProcessPolicy FromOptions(LauncherOptions options) => new() { PowerShellExecutionPolicy = options.PowerShellExecutionPolicy };
}

/// <summary>Validates executables and decides how each one is started.</summary>
internal static class ProcessPlanner
{
    private static readonly Logger Log = LogService.For("process");
    private static readonly string[] AllowedExtensions = [".exe", ".com", ".cmd", ".bat", ".ps1"];
    private static readonly string[] ScriptExtensions = [".cmd", ".bat", ".ps1"];

    public static ProcessPolicy Policy { get; set; } = new();

    /// <summary>Test seam only: the unit tests run real processes on non-Windows hosts, which have no .exe files.</summary>
    internal static bool EnforceExtensionWhitelist { get; set; } = true;

    public static string WindowsPowerShellPath =>
        Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    public static string CmdPath => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    /// <summary>
    /// Checks that <paramref name="executable"/> is something the launcher may run and returns its canonical path.
    /// Throws <see cref="UnsafeCommandException"/> / <see cref="FileNotFoundException"/> otherwise.
    /// </summary>
    public static string ValidateExecutable(string executable, bool mustExist = true)
    {
        if (string.IsNullOrWhiteSpace(executable)) throw new UnsafeCommandException("No executable was specified.");
        foreach (var ch in executable)
            if (ch < 0x20 || ch == '"') throw new UnsafeCommandException($"The executable path contains an invalid character: '{SecretRedactor.Redact(executable)}'.");

        var extension = Path.GetExtension(executable);
        if (EnforceExtensionWhitelist && !AllowedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw new UnsafeCommandException($"'{executable}' is not a supported executable type. Supported types: {string.Join(", ", AllowedExtensions)}.");
        if (!Path.IsPathRooted(executable))
            throw new UnsafeCommandException($"'{executable}' is not an absolute path. Resolve the command (for example with PATH lookup) before launching it.");
        if (IsUncPath(executable) && ScriptExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw new UnsafeCommandException($"Refusing to run the script '{executable}' from a network share. Copy it to a local folder first.");

        var full = Path.GetFullPath(executable);
        if (mustExist && !File.Exists(full)) throw new FileNotFoundException($"The executable was not found: {full}", full);
        return full;
    }

    internal static bool IsUncPath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);

    /// <summary>Plans a start whose stdout/stderr are captured through pipes.</summary>
    public static ProcessInvocation Plan(string executable, IEnumerable<string> arguments, bool validate = true)
    {
        var args = arguments.ToList();
        foreach (var arg in args)
            if (arg.Contains('\0')) throw new UnsafeCommandException("An argument contains a NUL character.");
        var full = validate ? ValidateExecutable(executable) : executable;
        var extension = Path.GetExtension(full);

        if (extension.Equals(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            var psArgs = new List<string> { "-NoProfile" };
            var policy = Policy.PowerShellExecutionPolicy;
            if (!string.IsNullOrWhiteSpace(policy) && !policy.Equals("Default", StringComparison.OrdinalIgnoreCase))
                psArgs.AddRange(["-ExecutionPolicy", policy]);
            psArgs.AddRange(["-File", full]);
            psArgs.AddRange(args);
            return new ProcessInvocation(WindowsPowerShellPath, psArgs, null, InvocationMode.PowerShellScript, full);
        }

        if (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            // Throws UnsafeCommandException for values cmd.exe cannot carry faithfully.
            var raw = CommandLine.BuildCmdArguments(full, args);
            return new ProcessInvocation(CmdPath, [], raw, InvocationMode.CmdWrapper, full);
        }

        return new ProcessInvocation(full, args, null, InvocationMode.Direct, full);
    }

    /// <summary>
    /// Plans a start whose output is written to files by cmd.exe itself (used for DSH, which must keep logging
    /// after the launcher exits). Always goes through cmd.exe; the executable and both log paths are validated.
    /// </summary>
    public static ProcessInvocation PlanRedirectedToFiles(string executable, IEnumerable<string> arguments, string stdoutPath, string stderrPath)
    {
        var argumentList = arguments.ToList();
        var inner = Plan(executable, argumentList);
        string target;
        IReadOnlyList<string> targetArgs;
        if (inner.Mode == InvocationMode.CmdWrapper)
        {
            // Run the batch file directly under this cmd instance; avoid a cmd-inside-cmd chain.
            target = inner.Target;
            targetArgs = argumentList;
        }
        else { target = inner.FileName; targetArgs = inner.ArgumentList; }
        var raw = CommandLine.BuildCmdArguments(target, targetArgs, stdoutPath, stderrPath);
        return new ProcessInvocation(CmdPath, [], raw, InvocationMode.CmdWrapper, inner.Target);
    }

    /// <summary>Writes the audit line for a launch. PowerShell policy overrides are called out as security-relevant.</summary>
    public static void Audit(ProcessInvocation plan, string workingDirectory, int? pid = null)
    {
        if (plan.Mode == InvocationMode.PowerShellScript)
        {
            var policy = Policy.PowerShellExecutionPolicy;
            Log.Warn(policy.Equals("Bypass", StringComparison.OrdinalIgnoreCase)
                ? $"SECURITY: running PowerShell script '{plan.Target}' with ExecutionPolicy Bypass (set PowerShellExecutionPolicy in launcher-config.json to change this)."
                : $"Running PowerShell script '{plan.Target}' with ExecutionPolicy {policy}.");
        }
        Log.Info($"EXEC [{plan.Mode}] {plan.DisplayCommandLine} (cwd: {workingDirectory}){(pid.HasValue ? $" -> PID {pid}" : "")}");
    }
}
