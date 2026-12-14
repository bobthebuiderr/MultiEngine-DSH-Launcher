namespace DSHLauncher;

/// <summary>Where the launcher's data root came from.</summary>
internal enum PathSource
{
    /// <summary>DSH_LAUNCHER_HOME was set.</summary>
    EnvironmentOverride,
    /// <summary>Default: a "data" folder next to the executable.</summary>
    ExecutableDirectory
}

/// <summary>
/// The single authoritative description of every directory and file the launcher owns.
/// It is resolved exactly once at startup (see <see cref="AppPaths.Resolve"/>) and then passed to the components
/// that need it. No component may rebuild one of these paths on its own (for example from
/// <c>AppContext.BaseDirectory</c> or from the log directory).
/// </summary>
internal sealed class LauncherPaths
{
    public const string HomeEnvironmentVariable = "DSH_LAUNCHER_HOME";

    /// <summary>The resolved data root (absolute, no trailing separator).</summary>
    public string Root { get; }
    public PathSource Source { get; }

    /// <summary>Application configuration: launcher-config.json, argument files, DSH environment file.</summary>
    public string SettingsDirectory { get; }
    /// <summary>Persistent launcher state: last selections, session history, benchmarks.</summary>
    public string StateDirectory { get; }
    /// <summary>All application logs. Defaults to Root\logs but can be redirected with LogDirectory in launcher-config.json.</summary>
    public string LogsDirectory { get; private set; }
    /// <summary>Temporary and cached data (model metadata cache). Safe to delete.</summary>
    public string CacheDirectory { get; }
    /// <summary>Launcher-specific launch profiles (not Strata profiles; those stay native to Strata).</summary>
    public string ProfilesDirectory { get; }
    /// <summary>Configuration backups and restore points.</summary>
    public string BackupDirectory { get; }

    public string ConfigFile => Path.Combine(SettingsDirectory, "launcher-config.json");
    public string LlamaArgsFile => Path.Combine(SettingsDirectory, "llama-server-args.txt");
    public string StrataArgsFile => Path.Combine(SettingsDirectory, "strata-serve-args.txt");
    public string DshEnvFile => Path.Combine(SettingsDirectory, "dsh-env.txt");
    public string SecretsFile => Path.Combine(SettingsDirectory, "secrets.dat");
    public string StateFile => Path.Combine(StateDirectory, "launcher-state.json");
    public string SessionHistoryFile => Path.Combine(StateDirectory, "session-history.jsonl");
    public string BenchmarkFile => Path.Combine(StateDirectory, "benchmarks.jsonl");
    public string ActiveSessionFile => Path.Combine(StateDirectory, "active-session.json");
    public string ModelUsageFile => Path.Combine(StateDirectory, "model-usage.json");
    public string ModelCacheFile => Path.Combine(CacheDirectory, "model-metadata.json");

    public LauncherPaths(string root, PathSource source)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("The launcher data root cannot be empty.", nameof(root));
        Root = TrimSeparators(Path.GetFullPath(root));
        Source = source;
        SettingsDirectory = Root;
        StateDirectory = Path.Combine(Root, "state");
        LogsDirectory = Path.Combine(Root, "logs");
        CacheDirectory = Path.Combine(Root, "cache");
        ProfilesDirectory = Path.Combine(Root, "profiles");
        BackupDirectory = Path.Combine(Root, "backups");
    }

    /// <summary>Every directory the launcher owns, in creation order.</summary>
    public IEnumerable<string> ManagedDirectories =>
        new[] { Root, SettingsDirectory, StateDirectory, LogsDirectory, CacheDirectory, ProfilesDirectory, BackupDirectory }.Distinct(StringComparer.OrdinalIgnoreCase);

    public void EnsureCreated()
    {
        foreach (var directory in ManagedDirectories) Directory.CreateDirectory(directory);
    }

    /// <summary>
    /// Applies the optional LogDirectory setting from launcher-config.json. An empty value means "use Root\logs".
    /// Relative values are resolved against the data root (never against the process working directory) and
    /// environment variables such as %LOCALAPPDATA% are expanded.
    /// </summary>
    public void ApplyConfiguredLogDirectory(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) { LogsDirectory = Path.Combine(Root, "logs"); return; }
        var expanded = Environment.ExpandEnvironmentVariables(configured.Trim());
        LogsDirectory = TrimSeparators(Path.GetFullPath(expanded, Root));
    }

    /// <summary>True when the log directory is not under the data root (so "Open Data Folder" does not show the logs).</summary>
    public bool LogsAreOutsideRoot =>
        !LogsDirectory.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
        !LogsDirectory.Equals(Root, StringComparison.OrdinalIgnoreCase);

    public string Describe() =>
        $"Data root       : {Root} ({(Source == PathSource.EnvironmentOverride ? HomeEnvironmentVariable : "next to executable")}){Environment.NewLine}" +
        $"Settings        : {SettingsDirectory}{Environment.NewLine}" +
        $"State           : {StateDirectory}{Environment.NewLine}" +
        $"Logs            : {LogsDirectory}{Environment.NewLine}" +
        $"Cache           : {CacheDirectory}{Environment.NewLine}" +
        $"Launch profiles : {ProfilesDirectory}{Environment.NewLine}" +
        $"Backups         : {BackupDirectory}";

    internal static string TrimSeparators(string path)
    {
        var root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root) && path.Equals(root, StringComparison.OrdinalIgnoreCase)) return path;
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
