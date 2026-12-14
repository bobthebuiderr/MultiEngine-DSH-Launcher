using System.Text.Json;
using System.Text.RegularExpressions;

namespace DSHLauncher;

internal sealed class ModelEntry
{
    public required string FullPath { get; init; }
    public required string RelativePath { get; init; }
    public long SizeBytes { get; set; }
    public DateTime ModifiedUtc { get; init; }
    public GgufMetadata? Metadata { get; set; }
    /// <summary>Number of files when this is a split model (name-00001-of-00004.gguf); 1 otherwise.</summary>
    public int ShardCount { get; set; } = 1;
    public bool IsProjector { get; set; }
    public string LastUsedEngine { get; set; } = "";

    /// <summary>Engines able to serve this file. GGUF models are served by llama.cpp; Strata serves its own saved profiles.</summary>
    public IReadOnlyList<string> SupportedEngines => IsProjector ? [] : ["llama.cpp"];

    public string SizeText => FormatSize(SizeBytes);

    public string DisplayText
    {
        get
        {
            var parts = new List<string>();
            if (Metadata is { IsValid: true } m)
            {
                if (m.Quantization.Length > 0) parts.Add(m.Quantization);
                if (m.Architecture.Length > 0) parts.Add(m.Architecture);
                if (m.SizeLabel.Length > 0) parts.Add(m.SizeLabel);
                if (m.ContextLength is > 0) parts.Add(FormatContext(m.ContextLength.Value) + " ctx");
            }
            else
            {
                var guess = GgufReader.GuessQuantFromName(FullPath);
                if (guess.Length > 0) parts.Add(guess);
            }
            parts.Add(SizeText);
            if (ShardCount > 1) parts.Add($"{ShardCount} parts");
            return $"{RelativePath}   [{string.Join(" · ", parts)}]";
        }
    }

    public static string FormatSize(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0} MB";

    public static string FormatContext(long ctx) => ctx >= 1024 && ctx % 1024 == 0 ? $"{ctx / 1024}k" : ctx.ToString();
}

internal sealed record ModelScanProgress(int DirectoriesScanned, int FilesFound, int MetadataDone, int MetadataTotal, string Phase);

internal sealed record ModelScanResult(IReadOnlyList<ModelEntry> Models, int SkippedDirectories, IReadOnlyList<string> Warnings);

/// <summary>
/// Discovers GGUF models without blocking the UI: cancellable, reports progress, survives unreadable folders, keeps a metadata
/// cache keyed by (path, size, modified time) so a large library is only parsed once, and groups split models.
/// </summary>
internal sealed class ModelLibrary
{
    private static readonly Logger Log = LogService.For("models");
    private static readonly Regex ShardPattern = new(@"^(?<stem>.+)-(?<index>\d{5})-of-(?<total>\d{5})$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private readonly string _cacheFile;
    private readonly object _cacheGate = new();
    private Dictionary<string, CacheRecord> _cache = new(StringComparer.OrdinalIgnoreCase);
    private bool _cacheLoaded;

    // IgnoreInaccessible defaults to true for this overload; it is turned off so unreadable folders are counted and reported.
    private static readonly EnumerationOptions CaseInsensitiveNoSwallow = new() { MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = false, RecurseSubdirectories = false };

    public ModelLibrary(string cacheFile) { _cacheFile = cacheFile; }

    private sealed record CacheRecord(long Size, long ModifiedTicks, GgufMetadata Metadata);

    /// <summary>Phase 1 (fast): enumerate files. Cached metadata is attached immediately; nothing is parsed yet.</summary>
    public Task<ModelScanResult> DiscoverAsync(string root, IProgress<ModelScanProgress>? progress, CancellationToken ct) =>
        Task.Run(() => Discover(root, progress, ct), ct);

    internal ModelScanResult Discover(string root, IProgress<ModelScanProgress>? progress, CancellationToken ct)
    {
        LoadCache();
        var warnings = new List<string>();
        var files = new List<FileInfo>();
        var skipped = 0; var scanned = 0;
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            scanned++;
            try
            {
                var info = new DirectoryInfo(dir);
                foreach (var file in info.EnumerateFiles("*.gguf", CaseInsensitiveNoSwallow)) files.Add(file);
                foreach (var sub in info.EnumerateDirectories("*", CaseInsensitiveNoSwallow))
                {
                    // Junctions/symlinks can loop back into the tree; they are not followed.
                    if (sub.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    pending.Push(sub.FullName);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                skipped++;
                Log.Warn($"Skipped inaccessible folder '{dir}': {ex.Message}");
            }
            progress?.Report(new ModelScanProgress(scanned, files.Count, 0, 0, "Scanning folders"));
        }
        if (skipped > 0) warnings.Add($"{skipped} folder(s) could not be read and were skipped (see the launcher log).");

        var entries = Group(files.OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase), root, warnings);
        lock (_cacheGate)
            foreach (var e in entries)
                if (_cache.TryGetValue(e.FullPath, out var rec) && rec.Size == FirstFileSize(e) && rec.ModifiedTicks == e.ModifiedUtc.Ticks) e.Metadata = rec.Metadata;
        foreach (var e in entries) if (e.Metadata?.Architecture.Equals("clip", StringComparison.OrdinalIgnoreCase) == true) e.IsProjector = true;
        var visible = entries.Where(e => !e.IsProjector).ToList();
        var hidden = entries.Count - visible.Count;
        if (hidden > 0) warnings.Add($"{hidden} multimodal projector file(s) (mmproj) are hidden: they cannot be loaded as the main model.");
        progress?.Report(new ModelScanProgress(scanned, visible.Count, 0, 0, "Folders scanned"));
        return new ModelScanResult(visible, skipped, warnings);
    }

    private static long FirstFileSize(ModelEntry e) => ShardSizes.TryGetValue(e.FullPath, out var s) ? s : e.SizeBytes;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> ShardSizes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Phase 2 (slower): read headers of entries that are not cached, updating the cache. Cancellable and reports progress.</summary>
    public Task LoadMetadataAsync(IReadOnlyList<ModelEntry> entries, IProgress<ModelScanProgress>? progress, CancellationToken ct) =>
        Task.Run(() => LoadMetadata(entries, progress, ct), ct);

    internal void LoadMetadata(IReadOnlyList<ModelEntry> entries, IProgress<ModelScanProgress>? progress, CancellationToken ct)
    {
        var todo = entries.Where(e => e.Metadata == null).ToList();
        var done = 0;
        foreach (var entry in todo)
        {
            ct.ThrowIfCancellationRequested();
            entry.Metadata = GgufReader.Read(entry.FullPath);
            if (entry.Metadata.IsValid)
            {
                lock (_cacheGate) _cache[entry.FullPath] = new CacheRecord(FirstFileSize(entry), entry.ModifiedUtc.Ticks, entry.Metadata);
            }
            progress?.Report(new ModelScanProgress(0, entries.Count, ++done, todo.Count, "Reading model headers"));
        }
        if (todo.Count > 0) SaveCache();
    }

    /// <summary>Case-insensitive match of every whitespace-separated term against the path and the metadata text.</summary>
    public static IReadOnlyList<ModelEntry> Filter(IEnumerable<ModelEntry> models, string? text)
    {
        var terms = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0) return models.ToList();
        return models.Where(m =>
        {
            var haystack = m.RelativePath + " " + m.DisplayText + " " + m.Metadata?.Name;
            return terms.All(t => haystack.Contains(t, StringComparison.OrdinalIgnoreCase));
        }).ToList();
    }

    // ------------------------------------------------------------------ grouping

    private static List<ModelEntry> Group(IEnumerable<FileInfo> files, string root, List<string> warnings)
    {
        var result = new List<ModelEntry>();
        var shardGroups = new Dictionary<string, List<(int Index, int Total, FileInfo File)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var m = ShardPattern.Match(Path.GetFileNameWithoutExtension(file.Name));
            if (!m.Success)
            {
                result.Add(Make(file, root, 1, file.Length));
                continue;
            }
            var key = Path.Combine(file.DirectoryName ?? "", m.Groups["stem"].Value) + "|" + m.Groups["total"].Value;
            if (!shardGroups.TryGetValue(key, out var list)) shardGroups[key] = list = [];
            list.Add((int.Parse(m.Groups["index"].Value), int.Parse(m.Groups["total"].Value), file));
        }
        foreach (var (_, parts) in shardGroups)
        {
            var ordered = parts.OrderBy(p => p.Index).ToList();
            var first = ordered[0];
            var total = ordered[0].Total;
            if (first.Index != 1 || ordered.Count != total)
                warnings.Add($"Split model '{Path.GetFileName(first.File.FullName)}' is incomplete ({ordered.Count} of {total} parts found).");
            // llama.cpp loads a split model by pointing at its first part; the other parts are not separate models.
            var entry = Make(first.File, root, ordered.Count, ordered.Sum(p => p.File.Length));
            ShardSizes[entry.FullPath] = first.File.Length;
            result.Add(entry);
        }
        return result.OrderBy(e => e.FullPath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static ModelEntry Make(FileInfo file, string root, int shards, long totalSize) => new()
    {
        FullPath = file.FullName,
        RelativePath = Path.GetRelativePath(root, file.FullName),
        SizeBytes = totalSize,
        ModifiedUtc = file.LastWriteTimeUtc,
        ShardCount = shards,
        IsProjector = Path.GetFileName(file.Name).StartsWith("mmproj", StringComparison.OrdinalIgnoreCase)
    };

    // ------------------------------------------------------------------ cache

    private void LoadCache()
    {
        lock (_cacheGate)
        {
            if (_cacheLoaded) return;
            _cacheLoaded = true;
            try
            {
                if (!File.Exists(_cacheFile)) return;
                var loaded = JsonSerializer.Deserialize<Dictionary<string, CacheRecord>>(File.ReadAllText(_cacheFile));
                if (loaded != null) _cache = new Dictionary<string, CacheRecord>(loaded, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) { Log.Warn($"Model metadata cache ignored ({ex.Message}); it will be rebuilt."); _cache = new(StringComparer.OrdinalIgnoreCase); }
        }
    }

    private void SaveCache()
    {
        try
        {
            lock (_cacheGate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
                // Drop entries whose file no longer exists so the cache cannot grow without bound.
                foreach (var gone in _cache.Keys.Where(k => !File.Exists(k)).ToList()) _cache.Remove(gone);
                var temp = _cacheFile + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(_cache));
                File.Move(temp, _cacheFile, overwrite: true);
            }
        }
        catch (Exception ex) { Log.Warn("Could not save the model metadata cache: " + ex.Message); }
    }
}

/// <summary>Remembers which engine last served each model (kept in the State directory, separate from the disposable cache).</summary>
internal static class ModelUsageStore
{
    private static readonly Logger Log = LogService.For("models");

    public static Dictionary<string, string> Load(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new() : new(); }
        catch (Exception ex) { Log.Debug("Model usage file ignored: " + ex.Message); return new(); }
    }

    public static void Record(string path, string modelPath, string engineName)
    {
        try
        {
            var usage = Load(path);
            usage[modelPath] = engineName;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(usage));
        }
        catch (Exception ex) { Log.Debug("Could not record model usage: " + ex.Message); }
    }
}
