using System.Text.Json;

namespace DSHLauncher;

/// <summary>Resolves <see cref="LauncherPaths"/> once, migrates data from older layouts, and loads launcher-config.json.</summary>
internal static class AppPaths
{
    private static readonly Logger Log = LogService.For("paths");
    private static LauncherPaths? _current;
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The paths resolved at startup. Throws if <see cref="Initialize"/> has not been called.</summary>
    public static LauncherPaths Current => _current ?? throw new InvalidOperationException("AppPaths.Initialize has not been called.");

    /// <summary>Resolves, creates and migrates the launcher directories. Call once from Main.</summary>
    public static LauncherPaths Initialize()
    {
        var paths = Resolve(Environment.GetEnvironmentVariable(LauncherPaths.HomeEnvironmentVariable), AppContext.BaseDirectory);
        paths.EnsureCreated();
        _current = paths;
        return paths;
    }

    /// <summary>Test hook.</summary>
    internal static void SetCurrentForTests(LauncherPaths? paths) => _current = paths;

    /// <summary>Pure resolution: DSH_LAUNCHER_HOME wins, otherwise "data" beside the executable.</summary>
    public static LauncherPaths Resolve(string? environmentOverride, string baseDirectory)
    {
        if (!string.IsNullOrWhiteSpace(environmentOverride))
            return new LauncherPaths(Environment.ExpandEnvironmentVariables(environmentOverride.Trim()), PathSource.EnvironmentOverride);
        return new LauncherPaths(Path.Combine(LauncherPaths.TrimSeparators(baseDirectory), "data"), PathSource.ExecutableDirectory);
    }

    /// <summary>Kept for callers that only need the settings folder.</summary>
    public static string ResolveSettingsDirectory() => Current.SettingsDirectory;

    // ---- Legacy layout detection (previously unused helpers, now driving migration) ----

    /// <summary>True when <paramref name="path"/> contains files written by any earlier launcher version.</summary>
    internal static bool HasLauncherFiles(string path) =>
        Directory.Exists(path) && LegacyFileNames.Any(name => File.Exists(Path.Combine(path, name)));

    /// <summary>True for Visual Studio / dotnet build output folders. Those are never treated as an installation to migrate from.</summary>
    internal static bool IsUnderBuildOutput(string path)
    {
        var normalized = path.Replace('/', '\\');
        return normalized.Contains("\\bin\\Debug\\", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("\\bin\\Release\\", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("\\bin\\Debug", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("\\bin\\Release", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly string[] LegacyFileNames =
    [
        "launcher-config.json", "launcher-state.json", "llama-server-args.txt", "strata-serve-args.txt",
        "strata-model-id.txt", "dsh-env.txt", "Start-DSH-MultiEngine.ps1", "Start-DSH(3).ps1"
    ];

    // Files that can be carried forward into the new layout. The PowerShell-era scripts are deliberately not copied.
    private static readonly string[] MigratableFiles =
        ["launcher-config.json", "launcher-state.json", "llama-server-args.txt", "strata-serve-args.txt", "dsh-env.txt"];

    /// <summary>Result of a migration run; <see cref="Actions"/> is empty when nothing needed doing.</summary>
    internal sealed record MigrationResult(IReadOnlyList<string> Actions, string? CopiedFrom);

    /// <summary>
    /// Brings an existing installation up to the current layout without ever deleting the user's original files:
    ///  * copies settings from an older install location when the current data root has none (never overwrites);
    ///  * moves launcher-state.json into the State directory;
    ///  * clears a LogDirectory that merely repeats the old executable-relative default, so logs follow DSH_LAUNCHER_HOME.
    /// </summary>
    internal static MigrationResult Migrate(LauncherPaths paths, string baseDirectory)
    {
        var actions = new List<string>();
        string? copiedFrom = null;

        if (!File.Exists(paths.ConfigFile))
        {
            foreach (var candidate in LegacyCandidates(paths, baseDirectory))
            {
                if (!HasLauncherFiles(candidate)) continue;
                foreach (var name in MigratableFiles)
                {
                    var source = Path.Combine(candidate, name);
                    var destination = name == "launcher-state.json" ? paths.StateFile : Path.Combine(paths.SettingsDirectory, name);
                    if (!File.Exists(source) || File.Exists(destination)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(source, destination, overwrite: false);
                    actions.Add($"Copied {name} from {candidate}");
                }
                if (actions.Count > 0) { copiedFrom = candidate; break; }
            }
        }

        // State file moved from <root>\launcher-state.json to <root>\state\launcher-state.json.
        var oldState = Path.Combine(paths.Root, "launcher-state.json");
        if (File.Exists(oldState) && !File.Exists(paths.StateFile))
        {
            Directory.CreateDirectory(paths.StateDirectory);
            File.Copy(oldState, paths.StateFile, overwrite: false);
            File.Move(oldState, oldState + ".migrated", overwrite: true);
            actions.Add("Moved launcher-state.json into the state directory");
        }

        foreach (var action in actions) Log.Info("Migration: " + action);
        return new MigrationResult(actions, copiedFrom);
    }

    private static IEnumerable<string> LegacyCandidates(LauncherPaths paths, string baseDirectory)
    {
        var trimmed = LauncherPaths.TrimSeparators(baseDirectory);
        var candidates = new List<string> { trimmed };
        var parent = Path.GetDirectoryName(trimmed);
        if (!string.IsNullOrEmpty(parent)) candidates.Add(parent);
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (candidate.Equals(paths.Root, StringComparison.OrdinalIgnoreCase)) continue;
            if (IsUnderBuildOutput(candidate)) continue;
            yield return candidate;
        }
    }

    /// <summary>The LogDirectory the previous version wrote into every new config file (executable-relative).</summary>
    internal static string LegacyDefaultLogDirectory(string baseDirectory) =>
        Path.Combine(LauncherPaths.TrimSeparators(baseDirectory), "data", "logs");

    // ---- Configuration loading ----

    public static LauncherOptions LoadOptions(LauncherPaths paths) => LoadOptions(paths, AppContext.BaseDirectory);

    internal static LauncherOptions LoadOptions(LauncherPaths paths, string baseDirectory)
    {
        LauncherOptions options;
        if (!File.Exists(paths.ConfigFile))
        {
            options = new LauncherOptions();
            File.WriteAllText(paths.ConfigFile, JsonSerializer.Serialize(options, WriteOptions));
            Log.Info($"Created default configuration: {paths.ConfigFile}");
        }
        else
        {
            try
            {
                options = JsonSerializer.Deserialize<LauncherOptions>(File.ReadAllText(paths.ConfigFile), ReadOptions) ?? new LauncherOptions();
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"Could not read {paths.ConfigFile}. Correct the JSON or rename the file to regenerate defaults. {ex.Message}", ex);
            }
        }

        // A LogDirectory equal to the old executable-relative default is not a user choice. When the data root has
        // been relocated with DSH_LAUNCHER_HOME it would send logs somewhere other than the configuration.
        if (!string.IsNullOrWhiteSpace(options.LogDirectory) &&
            paths.Source == PathSource.EnvironmentOverride &&
            SamePath(options.LogDirectory, LegacyDefaultLogDirectory(baseDirectory)))
        {
            Log.Info("LogDirectory repeated the old executable-relative default; logs will follow the data root instead.");
            options.LogDirectory = "";
        }

        options.Paths = paths;
        paths.ApplyConfiguredLogDirectory(options.LogDirectory);
        OptionsValidator.Validate(options);
        return options;
    }

    public static void SaveOptions(LauncherOptions options)
    {
        ConfigStore.Save(options.Paths.ConfigFile, JsonSerializer.Serialize(options, WriteOptions));
    }

    private static bool SamePath(string a, string b)
    {
        try { return Path.GetFullPath(a).TrimEnd('\\', '/').Equals(Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }
}
