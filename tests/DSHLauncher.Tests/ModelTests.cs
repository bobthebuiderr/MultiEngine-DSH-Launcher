using System.Text;
namespace DSHLauncher.Tests;

/// <summary>Builds minimal but spec-conformant GGUF v3 headers.</summary>
public sealed class GgufBuilder
{
    private readonly MemoryStream _body = new();
    private readonly BinaryWriter _w;
    private int _count;
    public GgufBuilder() { _w = new BinaryWriter(_body, Encoding.UTF8, true); }

    private void Key(string key) { _w.Write((ulong)Encoding.UTF8.GetByteCount(key)); _w.Write(Encoding.UTF8.GetBytes(key)); }
    public GgufBuilder Str(string key, string v) { Key(key); _w.Write(8u); _w.Write((ulong)Encoding.UTF8.GetByteCount(v)); _w.Write(Encoding.UTF8.GetBytes(v)); _count++; return this; }
    public GgufBuilder U32(string key, uint v) { Key(key); _w.Write(4u); _w.Write(v); _count++; return this; }
    public GgufBuilder U64(string key, ulong v) { Key(key); _w.Write(10u); _w.Write(v); _count++; return this; }
    public GgufBuilder F32(string key, float v) { Key(key); _w.Write(6u); _w.Write(v); _count++; return this; }
    public GgufBuilder StringArray(string key, int n) { Key(key); _w.Write(9u); _w.Write(8u); _w.Write((ulong)n); for (var i = 0; i < n; i++) { var s = "tok" + i; _w.Write((ulong)s.Length); _w.Write(Encoding.ASCII.GetBytes(s)); } _count++; return this; }
    public GgufBuilder IntArray(string key, int n) { Key(key); _w.Write(9u); _w.Write(5u); _w.Write((ulong)n); for (var i = 0; i < n; i++) _w.Write(i); _count++; return this; }

    public byte[] Build(uint version = 3, ulong? kvOverride = null)
    {
        var ms = new MemoryStream(); var w = new BinaryWriter(ms);
        w.Write(0x46554747u); w.Write(version); w.Write(0UL); w.Write(kvOverride ?? (ulong)_count); w.Write(_body.ToArray());
        return ms.ToArray();
    }

    public static GgufBuilder Typical(string arch = "qwen35moe", uint fileType = 15, ulong ctx = 262144) =>
        new GgufBuilder().Str("general.architecture", arch).Str("general.name", "Test Model").Str("general.size_label", "35B-A3B")
            .U32("general.file_type", fileType).U32("general.quantization_version", 2).U64($"{arch}.context_length", ctx).U32($"{arch}.block_count", 48)
            .F32($"{arch}.rope.freq_base", 10000f).StringArray("tokenizer.ggml.tokens", 1000).U64("tokenizer.ggml.bos_token_id", 1);
}

public class GgufReaderTests
{
    private static GgufMetadata Parse(byte[] bytes, string path = "model.gguf") => GgufReader.Read(new MemoryStream(bytes), path);

    [Test] public void ReadsTheFieldsTheLauncherShows()
    {
        var m = Parse(GgufBuilder.Typical().Build());
        Assert.True(m.IsValid, m.Error);
        Assert.Equal("qwen35moe", m.Architecture); Assert.Equal("Test Model", m.Name); Assert.Equal("Q4_K_M", m.Quantization);
        Assert.Equal(262144L, m.ContextLength); Assert.Equal(48, m.BlockCount); Assert.Equal("35B-A3B", m.SizeLabel); Assert.Equal(3u, m.Version);
    }
    [Test] public void SkipsArraysAndUnrelatedValuesBeforeTheKeysItNeeds()
    {
        var b = new GgufBuilder().IntArray("general.junk", 500).StringArray("general.other", 50).F32("x.y", 1f)
            .Str("general.architecture", "llama").U32("general.file_type", 7).U64("llama.context_length", 8192);
        var m = Parse(b.Build());
        Assert.Equal("llama", m.Architecture); Assert.Equal("Q8_0", m.Quantization); Assert.Equal(8192L, m.ContextLength);
    }
    [Test] public void FallsBackToTheFileNameForQuantisation()
    {
        var b = new GgufBuilder().Str("general.architecture", "llama").U32("general.file_type", 9999);
        Assert.Equal("Q4_K_XL", Parse(b.Build(), "Qwen3-35B-A3B-UD-Q4_K_XL.gguf").Quantization.Replace("UD-", ""));
        Assert.Equal("IQ2_XXS", GgufReader.GuessQuantFromName("m-IQ2_XXS.gguf"));
        Assert.Equal("BF16", GgufReader.GuessQuantFromName("m-bf16.gguf"));
        Assert.Equal("", GgufReader.GuessQuantFromName("plain-model.gguf"));
    }
    [Test] public void RejectsNonGgufAndUnsupportedVersions()
    {
        Assert.False(Parse(Encoding.ASCII.GetBytes("this is not a model file at all..")).IsValid);
        Assert.Contains("version", Parse(GgufBuilder.Typical().Build(version: 9)).Error);
        Assert.False(Parse(new byte[3]).IsValid);
    }
    [Test] public void TruncatedAndHostileHeadersFailSafely()
    {
        var good = GgufBuilder.Typical().Build();
        Assert.False(Parse(good[..60]).IsValid);                                    // cut mid-value
        Assert.Contains("implausible", Parse(GgufBuilder.Typical().Build(kvOverride: ulong.MaxValue)).Error);
        // A string claiming to be 3 GB long must not be allocated.
        var ms = new MemoryStream(); var w = new BinaryWriter(ms);
        w.Write(0x46554747u); w.Write(3u); w.Write(0UL); w.Write(1UL); w.Write(3_000_000_000UL); w.Write(new byte[64]);
        Assert.Contains("implausible", Parse(ms.ToArray()).Error);
        // An array claiming billions of strings must not loop forever.
        var ms2 = new MemoryStream(); var w2 = new BinaryWriter(ms2);
        w2.Write(0x46554747u); w2.Write(3u); w2.Write(0UL); w2.Write(1UL);
        w2.Write(1UL); w2.Write((byte)'k'); w2.Write(9u); w2.Write(8u); w2.Write(ulong.MaxValue / 2); w2.Write(new byte[64]);
        Assert.False(Parse(ms2.ToArray()).IsValid);
    }
    [Test] public void StopsAtTokenizerKeysSoHugeVocabulariesAreNotWalked()
    {
        var b = GgufBuilder.Typical(); var bytes = b.Build();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Parse(bytes);
        Assert.True(watch.ElapsedMilliseconds < 500);
    }
    [Test] public void ReadsFromARealFileOnDisk()
    {
        using var t = new TempDir(); var p = Path.Combine(t.Path, "m.gguf"); File.WriteAllBytes(p, GgufBuilder.Typical("llama", 18, 4096).Build());
        var m = GgufReader.Read(p); Assert.Equal("Q6_K", m.Quantization); Assert.Equal(4096L, m.ContextLength);
        Assert.False(GgufReader.Read(Path.Combine(t.Path, "missing.gguf")).IsValid);
    }
}

public class ModelLibraryTests
{
    private static string Write(TempDir t, string rel, byte[]? bytes = null) { var p = Path.Combine(t.Path, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllBytes(p, bytes ?? GgufBuilder.Typical().Build()); return p; }

    [Test] public async Task FindsModelsRecursivelyAndSortsThem()
    {
        using var t = new TempDir(); Write(t, "b/two.gguf"); Write(t, "a/one.gguf"); Write(t, "deep/er/three.GGUF"); Write(t, "notes.txt");
        var lib = new ModelLibrary(Path.Combine(t.Path, "cache", "m.json"));
        var r = await lib.DiscoverAsync(t.Path, null, CancellationToken.None);
        Assert.Equal(3, r.Models.Count);
        Assert.True(r.Models[0].RelativePath.StartsWith("a"));
    }
    [Test] public async Task MetadataIsLoadedThenServedFromCacheWithoutReparsing()
    {
        using var t = new TempDir(); var path = Write(t, "m.gguf"); var cache = Path.Combine(t.Path, "cache", "m.json");
        var lib = new ModelLibrary(cache);
        var r = await lib.DiscoverAsync(t.Path, null, CancellationToken.None);
        Assert.Equal(null, r.Models[0].Metadata);
        await lib.LoadMetadataAsync(r.Models, null, CancellationToken.None);
        Assert.Equal("qwen35moe", r.Models[0].Metadata!.Architecture); Assert.True(File.Exists(cache));

        var fresh = new ModelLibrary(cache);                                // new instance: must load the cache from disk
        var again = await fresh.DiscoverAsync(t.Path, null, CancellationToken.None);
        Assert.Equal("qwen35moe", again.Models[0].Metadata?.Architecture, "served from cache at discovery time");
    }
    [Test] public async Task ChangedFilesInvalidateTheCache()
    {
        using var t = new TempDir(); var path = Write(t, "m.gguf"); var cache = Path.Combine(t.Path, "c.json");
        var lib = new ModelLibrary(cache);
        var first = await lib.DiscoverAsync(t.Path, null, CancellationToken.None); await lib.LoadMetadataAsync(first.Models, null, CancellationToken.None);
        File.WriteAllBytes(path, GgufBuilder.Typical("llama", 7, 2048).Build());
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        var second = await new ModelLibrary(cache).DiscoverAsync(t.Path, null, CancellationToken.None);
        Assert.Equal(null, second.Models[0].Metadata, "stale cache entry must not be used");
    }
    [Test] public async Task CorruptCacheIsIgnoredNotFatal()
    {
        using var t = new TempDir(); Write(t, "m.gguf"); var cache = t.File("c.json", "{{{ not json");
        var r = await new ModelLibrary(cache).DiscoverAsync(t.Path, null, CancellationToken.None);
        Assert.Equal(1, r.Models.Count);
    }
    [Test] public async Task CancellationStopsTheScan()
    {
        using var t = new TempDir(); for (var i = 0; i < 20; i++) Write(t, $"d{i}/m.gguf");
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => new ModelLibrary(Path.Combine(t.Path, "c.json")).DiscoverAsync(t.Path, null, cts.Token));
    }
    [Test] public async Task CancellationDuringMetadataLoadKeepsPartialResultsUsable()
    {
        using var t = new TempDir(); for (var i = 0; i < 5; i++) Write(t, $"m{i}.gguf");
        var lib = new ModelLibrary(Path.Combine(t.Path, "c.json"));
        var r = await lib.DiscoverAsync(t.Path, null, CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress<ModelScanProgress>(p => { if (p.MetadataDone >= 2) cts.Cancel(); });
        await Assert.ThrowsAsync<OperationCanceledException>(() => lib.LoadMetadataAsync(r.Models, progress, cts.Token));
        Assert.True(r.Models.Count(m => m.Metadata != null) >= 2);
    }
    [Test] public async Task ProgressIsReported()
    {
        using var t = new TempDir(); Write(t, "a/m.gguf"); Write(t, "b/m.gguf");
        var seen = new List<ModelScanProgress>();
        await new ModelLibrary(Path.Combine(t.Path, "c.json")).DiscoverAsync(t.Path, new SyncProgress<ModelScanProgress>(seen.Add), CancellationToken.None);
        Assert.True(seen.Count >= 3); Assert.Equal(2, seen[^1].FilesFound);
    }
    [Test] public async Task UnreadableFilesGetAnErrorNotACrash()
    {
        using var t = new TempDir(); Write(t, "bad.gguf", Encoding.ASCII.GetBytes("garbage garbage garbage garbage"));
        var lib = new ModelLibrary(Path.Combine(t.Path, "c.json"));
        var r = await lib.DiscoverAsync(t.Path, null, CancellationToken.None); await lib.LoadMetadataAsync(r.Models, null, CancellationToken.None);
        Assert.False(r.Models[0].Metadata!.IsValid);
        Assert.Contains("bad.gguf", r.Models[0].DisplayText);
    }
    [Test] public async Task InaccessibleDirectoriesAreSkippedAndCounted()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;       // root ignores permissions
        using var t = new TempDir(); Write(t, "ok/m.gguf"); var locked = Path.Combine(t.Path, "locked"); Directory.CreateDirectory(locked);
        File.WriteAllBytes(Path.Combine(locked, "x.gguf"), GgufBuilder.Typical().Build());
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            var r = await new ModelLibrary(Path.Combine(t.Path, "c.json")).DiscoverAsync(t.Path, null, CancellationToken.None);
            Assert.Equal(1, r.Models.Count); Assert.Equal(1, r.SkippedDirectories); Assert.True(r.Warnings.Any(w => w.Contains("could not be read")));
        }
        finally { File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }
    [Test] public async Task SplitModelsAppearOnceAtTheirFirstPartWithCombinedSize()
    {
        using var t = new TempDir();
        for (var i = 1; i <= 3; i++) Write(t, $"big/Model-0000{i}-of-00003.gguf", new byte[1000 * i]);
        Write(t, "single.gguf");
        var r = await new ModelLibrary(Path.Combine(t.Path, "c.json")).DiscoverAsync(t.Path, null, CancellationToken.None);
        Assert.Equal(2, r.Models.Count);
        var split = r.Models.Single(m => m.ShardCount > 1);
        Assert.Contains("00001-of-00003", split.FullPath); Assert.Equal(6000L, split.SizeBytes); Assert.Contains("3 parts", split.DisplayText);
    }
    [Test] public async Task IncompleteSplitSetsProduceAWarning()
    {
        using var t = new TempDir(); Write(t, "Model-00001-of-00004.gguf", new byte[10]); Write(t, "Model-00002-of-00004.gguf", new byte[10]);
        var r = await new ModelLibrary(Path.Combine(t.Path, "c.json")).DiscoverAsync(t.Path, null, CancellationToken.None);
        Assert.True(r.Warnings.Any(w => w.Contains("incomplete") && w.Contains("2 of 4")));
    }
    [Test] public async Task ProjectorFilesAreHiddenWithANote()
    {
        using var t = new TempDir(); Write(t, "model.gguf"); Write(t, "mmproj-model-f16.gguf");
        var r = await new ModelLibrary(Path.Combine(t.Path, "c.json")).DiscoverAsync(t.Path, null, CancellationToken.None);
        Assert.Equal(1, r.Models.Count); Assert.True(r.Warnings.Any(w => w.Contains("mmproj")));
    }
    [Test] public async Task FilterMatchesAllTermsAcrossPathAndMetadata()
    {
        using var t = new TempDir(); Write(t, "qwen/Qwen-35B-Q4.gguf"); Write(t, "llama/Llama-8B-Q8.gguf", GgufBuilder.Typical("llama", 7, 8192).Build());
        var lib = new ModelLibrary(Path.Combine(t.Path, "c.json")); var r = await lib.DiscoverAsync(t.Path, null, CancellationToken.None);
        await lib.LoadMetadataAsync(r.Models, null, CancellationToken.None);
        Assert.Equal(1, ModelLibrary.Filter(r.Models, "qwen q4").Count);
        Assert.Equal(1, ModelLibrary.Filter(r.Models, "q8_0").Count, "matches metadata quantisation");
        Assert.Equal(2, ModelLibrary.Filter(r.Models, "").Count);
        Assert.Equal(0, ModelLibrary.Filter(r.Models, "nothing-like-this").Count);
    }
    [Test] public async Task DisplayTextSummarisesMetadata()
    {
        using var t = new TempDir(); Write(t, "m.gguf");
        var lib = new ModelLibrary(Path.Combine(t.Path, "c.json")); var r = await lib.DiscoverAsync(t.Path, null, CancellationToken.None);
        await lib.LoadMetadataAsync(r.Models, null, CancellationToken.None);
        var text = r.Models[0].DisplayText; Assert.Contains("Q4_K_M", text); Assert.Contains("256k ctx", text); Assert.Contains("qwen35moe", text);
        Assert.Equal(1, r.Models[0].SupportedEngines.Count);
    }
    [Test] public void UsageStoreRemembersTheLastEngine()
    {
        using var t = new TempDir(); var f = Path.Combine(t.Path, "state", "usage.json");
        ModelUsageStore.Record(f, "C:\\m\\a.gguf", "llama.cpp"); ModelUsageStore.Record(f, "C:\\m\\b.gguf", "llama.cpp");
        var u = ModelUsageStore.Load(f); Assert.Equal("llama.cpp", u["C:\\m\\a.gguf"]); Assert.Equal(2, u.Count);
        Assert.Equal(0, ModelUsageStore.Load(Path.Combine(t.Path, "none.json")).Count);
    }
    [Test] public void SizeFormatting() { Assert.Equal("1.5 GB", ModelEntry.FormatSize(1610612736)); Assert.Equal("500 MB", ModelEntry.FormatSize(524288000)); Assert.Equal("128k", ModelEntry.FormatContext(131072)); Assert.Equal("1000", ModelEntry.FormatContext(1000)); }
}

/// <summary>IProgress that runs inline so tests are deterministic.</summary>
public sealed class SyncProgress<T>(Action<T> handler) : IProgress<T> { public void Report(T value) => handler(value); }
