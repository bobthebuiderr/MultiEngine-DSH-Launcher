using System.Net;
namespace DSHLauncher.Tests;

public class PathTests
{
    [Test]
    public void EnvironmentOverrideWinsOverExecutableDirectory()
    {
        using var t = new TempDir();
        var home = Path.Combine(t.Path, "custom home");
        var paths = AppPaths.Resolve(home, Path.Combine(t.Path, "app"));
        Assert.Equal(PathSource.EnvironmentOverride, paths.Source);
        Assert.Equal(home, paths.Root);
    }

    [Test]
    public void DefaultRootIsDataBesideExecutable()
    {
        using var t = new TempDir();
        var paths = AppPaths.Resolve(null, t.Path + Path.DirectorySeparatorChar);
        Assert.Equal(Path.Combine(t.Path, "data"), paths.Root);
        Assert.Equal(PathSource.ExecutableDirectory, paths.Source);
    }

    [Test]
    public void BlankOverrideFallsBackToDefault()
    {
        using var t = new TempDir();
        Assert.Equal(PathSource.ExecutableDirectory, AppPaths.Resolve("   ", t.Path).Source);
    }

    [Test]
    public void EveryManagedDirectoryLivesUnderRootByDefault()
    {
        using var t = new TempDir();
        var paths = AppPaths.Resolve(t.Path, "/unused");
        foreach (var d in new[] { paths.SettingsDirectory, paths.StateDirectory, paths.LogsDirectory, paths.CacheDirectory, paths.ProfilesDirectory, paths.BackupDirectory })
            Assert.True(d.StartsWith(paths.Root), $"{d} is not under {paths.Root}");
        Assert.False(paths.LogsAreOutsideRoot);
    }

    [Test]
    public void ConfiguredLogDirectoryIsHonouredAndDetectedAsOutsideRoot()
    {
        using var t = new TempDir();
        using var logs = new TempDir();
        var paths = AppPaths.Resolve(t.Path, "/unused");
        paths.ApplyConfiguredLogDirectory(logs.Path);
        Assert.Equal(logs.Path, paths.LogsDirectory);
        Assert.True(paths.LogsAreOutsideRoot);
    }

    [Test]
    public void RelativeLogDirectoryIsRelativeToRootNotWorkingDirectory()
    {
        using var t = new TempDir();
        var paths = AppPaths.Resolve(t.Path, "/unused");
        paths.ApplyConfiguredLogDirectory("my-logs");
        Assert.Equal(Path.Combine(t.Path, "my-logs"), paths.LogsDirectory);
    }

    [Test]
    public void EmptyLogDirectoryMeansRootLogs()
    {
        using var t = new TempDir();
        var paths = AppPaths.Resolve(t.Path, "/unused");
        paths.ApplyConfiguredLogDirectory("");
        Assert.Equal(Path.Combine(t.Path, "logs"), paths.LogsDirectory);
    }

    [Test]
    public void EnsureCreatedMakesAllDirectories()
    {
        using var t = new TempDir();
        var paths = AppPaths.Resolve(Path.Combine(t.Path, "x"), "/unused");
        paths.EnsureCreated();
        foreach (var d in paths.ManagedDirectories) Assert.True(Directory.Exists(d), d);
    }

    [Test]
    public void OldLogDirectoryDefaultDoesNotOverrideRelocatedHome()
    {
        // Regression: with DSH_LAUNCHER_HOME set, a config carrying the old exe-relative default sent logs elsewhere.
        using var t = new TempDir();
        var app = Path.Combine(t.Path, "app");
        var home = Path.Combine(t.Path, "home");
        var paths = AppPaths.Resolve(home, app); paths.EnsureCreated();
        File.WriteAllText(paths.ConfigFile, $"{{ \"LogDirectory\": {System.Text.Json.JsonSerializer.Serialize(AppPaths.LegacyDefaultLogDirectory(app))} }}");
        var options = AppPaths.LoadOptions(paths, app);
        Assert.Equal(Path.Combine(home, "logs"), options.Paths.LogsDirectory);
    }

    [Test]
    public void ExplicitLogDirectoryIsKept()
    {
        using var t = new TempDir();
        using var logs = new TempDir();
        var paths = AppPaths.Resolve(t.Path, "/app"); paths.EnsureCreated();
        File.WriteAllText(paths.ConfigFile, "{ \"LogDirectory\": " + System.Text.Json.JsonSerializer.Serialize(logs.Path) + " }");
        var options = AppPaths.LoadOptions(paths, "/app");
        Assert.Equal(logs.Path, options.Paths.LogsDirectory);
    }

    [Test]
    public void FirstRunWritesDefaultConfigWithEmptyLogDirectory()
    {
        using var t = new TempDir();
        var paths = AppPaths.Resolve(t.Path, "/app"); paths.EnsureCreated();
        var options = AppPaths.LoadOptions(paths, "/app");
        Assert.True(File.Exists(paths.ConfigFile));
        Assert.Equal("", options.LogDirectory);
        Assert.Contains("\"LogDirectory\": \"\"", File.ReadAllText(paths.ConfigFile));
    }

    [Test]
    public void PathsAreNeverSerialisedIntoConfig()
    {
        using var t = new TempDir();
        var paths = AppPaths.Resolve(t.Path, "/app"); paths.EnsureCreated();
        AppPaths.LoadOptions(paths, "/app");
        Assert.DoesNotContain("\"Paths\"", File.ReadAllText(paths.ConfigFile));
    }

    [Test]
    public void StateFileIsMovedIntoStateDirectory()
    {
        using var t = new TempDir();
        var paths = AppPaths.Resolve(t.Path, "/app"); paths.EnsureCreated();
        File.WriteAllText(Path.Combine(paths.Root, "launcher-state.json"), "{\"LastModel\":\"m\"}");
        var result = AppPaths.Migrate(paths, "/app");
        Assert.True(File.Exists(paths.StateFile));
        Assert.Equal("m", ConfigStore.LoadState(paths.StateFile).LastModel);
        Assert.True(result.Actions.Count > 0);
    }

    [Test]
    public void MigrationCopiesFromLegacyInstallWithoutOverwritingOrDeleting()
    {
        using var t = new TempDir();
        var legacy = Path.Combine(t.Path, "legacy-install"); Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "launcher-config.json"), "{\"ModelDirectory\":\"D:\\\\m\"}");
        File.WriteAllText(Path.Combine(legacy, "llama-server-args.txt"), "-c\n4096");
        var home = Path.Combine(t.Path, "home");
        var paths = AppPaths.Resolve(home, legacy); paths.EnsureCreated();
        var result = AppPaths.Migrate(paths, legacy);
        Assert.Equal(legacy, result.CopiedFrom);
        Assert.True(File.Exists(paths.ConfigFile));
        Assert.True(File.Exists(Path.Combine(legacy, "launcher-config.json")), "source must be preserved");
        // A second run must not overwrite what is now there.
        File.WriteAllText(paths.LlamaArgsFile, "edited");
        AppPaths.Migrate(paths, legacy);
        Assert.Equal("edited", File.ReadAllText(paths.LlamaArgsFile));
    }

    [Test]
    public void BuildOutputFoldersAreNeverTreatedAsLegacyInstalls()
    {
        Assert.True(AppPaths.IsUnderBuildOutput(@"C:\src\app\bin\Debug\net10.0-windows"));
        Assert.True(AppPaths.IsUnderBuildOutput(@"C:\src\app\bin\Release"));
        Assert.False(AppPaths.IsUnderBuildOutput(@"C:\Tools\DSHLauncher"));
        using var t = new TempDir();
        var build = Path.Combine(t.Path, "bin", "Debug", "net10.0-windows"); Directory.CreateDirectory(build);
        File.WriteAllText(Path.Combine(build, "launcher-config.json"), "{}");
        var paths = AppPaths.Resolve(Path.Combine(t.Path, "home"), build); paths.EnsureCreated();
        // Windows-style detection is separator based; on this OS only assert the helper-driven behaviour when it applies.
        if (Path.DirectorySeparatorChar == '\\') Assert.Equal(null, AppPaths.Migrate(paths, build).CopiedFrom);
    }

    [Test]
    public void HasLauncherFilesDetectsAnyKnownFile()
    {
        using var t = new TempDir();
        Assert.False(AppPaths.HasLauncherFiles(t.Path));
        t.File("Start-DSH-MultiEngine.ps1");
        Assert.True(AppPaths.HasLauncherFiles(t.Path));
        Assert.False(AppPaths.HasLauncherFiles(Path.Combine(t.Path, "missing")));
    }

    [Test]
    public void ConfigRoundTripsThroughSaveOptions()
    {
        using var t = new TempDir();
        var paths = AppPaths.Resolve(t.Path, "/app"); paths.EnsureCreated();
        var options = AppPaths.LoadOptions(paths, "/app");
        options.LlamaPort = 9191;
        AppPaths.SaveOptions(options);
        Assert.Equal(9191, AppPaths.LoadOptions(paths, "/app").LlamaPort);
    }

    [Test]
    public void InvalidJsonProducesActionableError()
    {
        using var t = new TempDir();
        var paths = AppPaths.Resolve(t.Path, "/app"); paths.EnsureCreated();
        File.WriteAllText(paths.ConfigFile, "{ not json");
        var ex = Assert.Throws<InvalidDataException>(() => AppPaths.LoadOptions(paths, "/app"));
        Assert.Contains(paths.ConfigFile, ex.Message);
    }

    [Test]
    public void UnconfiguredAppPathsCurrentThrows()
    {
        Assert.Throws<InvalidOperationException>(() => _ = AppPaths.Current);
    }
}

public class ShellHelperTests
{
    [Test]
    public void ExplorerIsLocatedInWindowsDirectoryNotSystem32()
    {
        // Regression: the launcher used Environment.SystemDirectory (System32), where explorer.exe does not exist.
        var path = ShellHelper.ExplorerPath;
        Assert.True(path.EndsWith("explorer.exe"));
        Assert.False(path.Contains(Path.Combine("System32", "explorer.exe")) || path.Contains("system32/explorer"), path);
    }

    [Test]
    public void MissingFolderReportsFullResolvedPath()
    {
        using var t = new TempDir();
        var missing = Path.Combine(t.Path, "does not exist");
        var result = ShellHelper.OpenFolder(missing);
        Assert.False(result.Success);
        Assert.Contains(missing, result.Message);
    }

    [Test]
    public void BlankFolderIsRejected() => Assert.False(ShellHelper.OpenFolder("  ").Success);

    [Test]
    public void FileInsteadOfFolderIsRejected()
    {
        using var t = new TempDir();
        var file = t.File("a.txt", "x");
        var result = ShellHelper.OpenFolder(file);
        Assert.False(result.Success);
        Assert.Contains("file, not a folder", result.Message);
    }

    [Test]
    public void NonHttpUrlsAreRefused()
    {
        Assert.False(ShellHelper.OpenUrl("file:///c:/windows/system32/cmd.exe").Success);
        Assert.False(ShellHelper.OpenUrl("not a url").Success);
    }
}
