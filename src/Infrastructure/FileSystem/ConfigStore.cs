using System.Text;
using System.Text.Json;

namespace DSHLauncher;

/// <summary>Reads and writes the launcher's text/JSON settings atomically, keeping a rolling backup of whatever it replaces.</summary>
internal static class ConfigStore
{
    private static readonly Logger Log = LogService.For("config");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private const int BackupsPerFile = 10;

    public static string ReadOrCreate(string path, string defaultText)
    {
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, defaultText, new UTF8Encoding(false));
            Log.Info($"Created settings file with defaults: {path}");
        }
        return File.ReadAllText(path, Encoding.UTF8);
    }

    /// <summary>Saves <paramref name="text"/> to <paramref name="path"/>. Unchanged content is not rewritten; replaced content is backed up first.</summary>
    public static void Save(string path, string text, string? backupDirectory = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            try
            {
                if (File.ReadAllText(path, Encoding.UTF8) == text) { Log.Debug($"Settings unchanged, not rewritten: {path}"); return; }
            }
            catch (Exception ex) { Log.Debug($"Could not compare existing settings file {path}: {ex.Message}"); }
            BackupBeforeOverwrite(path, backupDirectory);
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        if (File.Exists(path))
        {
            try { File.Replace(temp, path, null, true); }
            catch { File.Copy(temp, path, true); File.Delete(temp); }
        }
        else File.Move(temp, path);
        Log.Info($"Settings saved: {path}");
    }

    private static void BackupBeforeOverwrite(string path, string? backupDirectory)
    {
        try
        {
            backupDirectory ??= TryGetDefaultBackupDirectory();
            if (backupDirectory == null) return;
            Directory.CreateDirectory(backupDirectory);
            var name = Path.GetFileName(path);
            var target = Path.Combine(backupDirectory, $"{name}.{DateTime.Now:yyyyMMdd-HHmmss-fff}.bak");
            File.Copy(path, target, overwrite: false);
            var old = new DirectoryInfo(backupDirectory).GetFiles(name + ".*.bak").OrderByDescending(f => f.Name, StringComparer.Ordinal).Skip(BackupsPerFile);
            foreach (var file in old) try { file.Delete(); } catch { }
        }
        catch (Exception ex) { Log.Warn($"Could not back up {path} before overwriting it: {ex.Message}"); }
    }

    private static string? TryGetDefaultBackupDirectory()
    {
        try { return AppPaths.Current.BackupDirectory; }
        catch (InvalidOperationException) { return null; }
    }

    public static LauncherState LoadState(string path)
    {
        try
        {
            if (!File.Exists(path)) return new LauncherState();
            return JsonSerializer.Deserialize<LauncherState>(File.ReadAllText(path), JsonOptions) ?? new LauncherState();
        }
        catch (Exception ex) { Log.Error($"Could not load launcher state; defaults will be used. {ex.Message}"); return new LauncherState(); }
    }

    public static void SaveState(string path, LauncherState state) => Save(path, JsonSerializer.Serialize(state, JsonOptions));

    public static string UpgradeLegacyStrataArguments(string path)
    {
        var current = ReadOrCreate(path, LauncherOptions.DefaultStrataArguments);
        var legacy = current.Replace("\r\n", "\n").Trim();
        const string old = "# Strata `serve` arguments, one argument per line.\n# Model, host and API key are managed by this launcher.\n# Context is controlled by the context field in the launcher.\n--ctx\n262144";
        if (legacy == old)
        {
            Save(path, LauncherOptions.DefaultStrataArguments);
            return LauncherOptions.DefaultStrataArguments;
        }
        return current;
    }

    public static string UpgradeLegacyLlamaArguments(string path)
    {
        var current = ReadOrCreate(path, LauncherOptions.DefaultLlamaArguments);
        var legacy = current.Replace("\r\n", "\n").Trim();
        const string old = "--device\nROCm0\n-ngl\n99\n-c\n65536\n--parallel\n1\n--flash-attn\non\n--cache-type-k\nq4_0\n--cache-type-v\nq4_0\n--jinja";
        if (legacy == old)
        {
            Save(path, LauncherOptions.DefaultLlamaArguments);
            return LauncherOptions.DefaultLlamaArguments;
        }
        return current;
    }
}
