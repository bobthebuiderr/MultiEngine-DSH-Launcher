using System.IO.Compression;
using System.Text.Json;

namespace DSHLauncher;

internal sealed record BackupInfo(string Path, DateTime Created, long SizeBytes, string Reason)
{
    public string Display => $"{Created:yyyy-MM-dd HH:mm:ss}  ·  {Reason}  ·  {SizeBytes / 1024.0:0} KB";
}

internal sealed record RestoreResult(IReadOnlyList<string> RestoredFiles, string? SafetyBackup);

/// <summary>
/// Zip backups of everything the launcher persists (settings, argument files, DSH environment, state, launch profiles).
/// Logs and caches are excluded. The encrypted secrets file is excluded unless asked for, because it only opens for the same Windows user.
/// Restoring first takes a safety backup and refuses archive entries that would write outside the data folder.
/// </summary>
internal static class BackupService
{
    private static readonly Logger Log = LogService.For("backup");
    private static readonly string[] SettingsFiles = ["launcher-config.json", "llama-server-args.txt", "strata-serve-args.txt", "dsh-env.txt"];
    private const string Manifest = "backup-manifest.json";

    public static string Create(LauncherPaths paths, string reason, bool includeSecrets = false, int retention = 10)
    {
        Directory.CreateDirectory(paths.BackupDirectory);
        var safeReason = new string(reason.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        var target = Path.Combine(paths.BackupDirectory, $"backup-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{(safeReason.Length == 0 ? "manual" : safeReason)}.zip");
        var included = new List<string>();
        using (var zip = ZipFile.Open(target, ZipArchiveMode.Create))
        {
            foreach (var file in SettingsFiles) Add(zip, paths.SettingsDirectory, file, included);
            if (includeSecrets) Add(zip, paths.SettingsDirectory, "secrets.dat", included);
            AddDirectory(zip, paths.Root, paths.StateDirectory, "*.json", included);
            AddDirectory(zip, paths.Root, paths.StateDirectory, "*.jsonl", included);
            AddDirectory(zip, paths.Root, paths.ProfilesDirectory, "*.json", included);
            var manifest = zip.CreateEntry(Manifest);
            using var writer = new StreamWriter(manifest.Open());
            writer.Write(JsonSerializer.Serialize(new { Created = DateTime.Now, Reason = reason, Files = included, IncludesSecrets = includeSecrets }));
        }
        Prune(paths, retention);
        Log.Info($"Backup created: {target} ({included.Count} files).");
        return target;
    }

    public static IReadOnlyList<BackupInfo> List(LauncherPaths paths)
    {
        if (!Directory.Exists(paths.BackupDirectory)) return [];
        var result = new List<BackupInfo>();
        foreach (var file in new DirectoryInfo(paths.BackupDirectory).GetFiles("backup-*.zip").OrderByDescending(f => f.Name, StringComparer.Ordinal))
        {
            var reason = "manual";
            try
            {
                using var zip = ZipFile.OpenRead(file.FullName);
                var entry = zip.GetEntry(Manifest);
                if (entry != null)
                {
                    using var doc = JsonDocument.Parse(new StreamReader(entry.Open()).ReadToEnd());
                    if (doc.RootElement.TryGetProperty("Reason", out var r) && r.GetString() is { Length: > 0 } text) reason = text;
                }
            }
            catch { reason = "unreadable"; }
            result.Add(new BackupInfo(file.FullName, file.CreationTime, file.Length, reason));
        }
        return result;
    }

    public static RestoreResult Restore(LauncherPaths paths, string zipPath)
    {
        if (!File.Exists(zipPath)) throw new FileNotFoundException("The backup file was not found.", zipPath);
        var root = Path.GetFullPath(paths.Root) + Path.DirectorySeparatorChar;

        // Validate the whole archive before touching anything.
        var plan = new List<(ZipArchiveEntry Entry, string Destination)>();
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName == Manifest || entry.FullName.EndsWith('/')) continue;
            var name = entry.FullName.Replace('\\', '/');
            if (!IsRestorable(name)) throw new InvalidDataException($"The backup contains an unexpected entry and will not be restored: '{entry.FullName}'.");
            var destination = Path.GetFullPath(Path.Combine(paths.Root, name));
            if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The backup contains an entry that would write outside the launcher folder: '{entry.FullName}'.");
            plan.Add((entry, destination));
        }
        if (plan.Count == 0) throw new InvalidDataException("The backup does not contain any restorable files.");

        var safety = Create(paths, "before-restore", includeSecrets: File.Exists(paths.SecretsFile), retention: 200);
        var restored = new List<string>();
        foreach (var (entry, destination) in plan)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, overwrite: true);
            restored.Add(Path.GetRelativePath(paths.Root, destination));
        }
        Log.Info($"Restored {restored.Count} files from {zipPath}; safety backup: {safety}.");
        return new RestoreResult(restored, safety);
    }

    internal static bool IsRestorable(string name)
    {
        if (SettingsFiles.Contains(name, StringComparer.OrdinalIgnoreCase) || name.Equals("secrets.dat", StringComparison.OrdinalIgnoreCase)) return true;
        var parts = name.Split('/');
        return parts.Length == 2 && parts[0] is "state" or "profiles" && !parts[1].StartsWith('.') && (parts[1].EndsWith(".json") || parts[1].EndsWith(".jsonl"));
    }

    private static void Add(ZipArchive zip, string baseDirectory, string relative, List<string> included)
    {
        var path = Path.Combine(baseDirectory, relative);
        if (!File.Exists(path)) return;
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = zip.CreateEntry(relative.Replace('\\', '/'), CompressionLevel.Optimal).Open();
        source.CopyTo(target);
        included.Add(relative);
    }

    private static void AddDirectory(ZipArchive zip, string root, string directory, string pattern, List<string> included)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.GetFiles(directory, pattern)) Add(zip, root, Path.GetRelativePath(root, file), included);
    }

    private static void Prune(LauncherPaths paths, int retention)
    {
        try
        {
            foreach (var old in new DirectoryInfo(paths.BackupDirectory).GetFiles("backup-*.zip").OrderByDescending(f => f.Name, StringComparer.Ordinal).Skip(Math.Max(1, retention)))
                try { old.Delete(); } catch { }
        }
        catch (Exception ex) { Log.Debug("Backup pruning skipped: " + ex.Message); }
    }
}
