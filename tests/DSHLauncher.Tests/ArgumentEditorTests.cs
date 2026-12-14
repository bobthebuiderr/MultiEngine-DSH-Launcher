namespace DSHLauncher.Tests;

public class LlamaArgumentEditorTests
{
    private const string Default = "# comment\r\n--device\r\nROCm0\r\n-ngl\r\n99\r\n-c\r\n65536\r\n--parallel\r\n1\r\n--flash-attn\r\non\r\n--cache-type-k\r\nq4_0\r\n--cache-type-v\r\nq4_0\r\n--jinja\r\n";

    [Test] public void ReadsEverySettingFromTheDefaultFile()
    {
        var v = LlamaArgumentEditor.Read(Default);
        Assert.Equal("ROCm0", v[LlamaSetting.Device]); Assert.Equal("99", v[LlamaSetting.GpuLayers]); Assert.Equal("65536", v[LlamaSetting.Context]);
        Assert.Equal("1", v[LlamaSetting.Parallel]); Assert.Equal("on", v[LlamaSetting.FlashAttention]);
        Assert.Equal("q4_0", v[LlamaSetting.CacheTypeK]); Assert.Equal("q4_0", v[LlamaSetting.CacheTypeV]);
        Assert.False(v.ContainsKey(LlamaSetting.TensorSplit));
    }
    [Test] public void ReadsOneLineEqualsAndAliasForms()
    {
        var v = LlamaArgumentEditor.Read("-c 4096 --n-gpu-layers=40\n-ctk q8_0\n-fa\n--jinja\n-np 2");
        Assert.Equal("4096", v[LlamaSetting.Context]); Assert.Equal("40", v[LlamaSetting.GpuLayers]); Assert.Equal("q8_0", v[LlamaSetting.CacheTypeK]);
        Assert.Equal("on", v[LlamaSetting.FlashAttention], "bare flag means on"); Assert.Equal("2", v[LlamaSetting.Parallel]);
    }
    [Test] public void EditingInPlacePreservesCommentsOrderAndUnrelatedFlags()
    {
        var edited = LlamaArgumentEditor.Apply(Default, new Dictionary<LlamaSetting, string?> { [LlamaSetting.Context] = "131072" });
        Assert.Contains("# comment", edited); Assert.Contains("--jinja", edited); Assert.Contains("131072", edited); Assert.DoesNotContain("65536", edited);
        Assert.True(edited.IndexOf("--device") < edited.IndexOf("131072") && edited.IndexOf("131072") < edited.IndexOf("--jinja"));
        Assert.Equal(Default.Replace("65536", "131072"), edited, "only the value line changes");
    }
    [Test] public void MissingSettingsAreAppendedAndRemovedOnEmpty()
    {
        var added = LlamaArgumentEditor.Apply("-c\n4096\n", new Dictionary<LlamaSetting, string?> { [LlamaSetting.TensorSplit] = "1,1" });
        Assert.Equal("-c\n4096\n--tensor-split\n1,1\n", added);
        var removed = LlamaArgumentEditor.Apply(added, new Dictionary<LlamaSetting, string?> { [LlamaSetting.TensorSplit] = "" });
        Assert.Equal("-c\n4096\n", removed);
    }
    [Test] public void DuplicatesAndAliasesAreCollapsed()
    {
        var edited = LlamaArgumentEditor.Apply("-c 1000\n--ctx-size=2000\n--jinja\n", new Dictionary<LlamaSetting, string?> { [LlamaSetting.Context] = "8192" });
        Assert.Equal(1, LlamaArgumentEditor.Read(edited).Count); Assert.Equal("8192", LlamaArgumentEditor.Read(edited)[LlamaSetting.Context]);
        Assert.Contains("--jinja", edited); Assert.DoesNotContain("1000", edited); Assert.DoesNotContain("2000", edited);
    }
    [Test] public void BareFlashFlagGetsAnExplicitValue()
    {
        var edited = LlamaArgumentEditor.Apply("-fa\n--jinja\n", new Dictionary<LlamaSetting, string?> { [LlamaSetting.FlashAttention] = "off" });
        Assert.Equal("off", LlamaArgumentEditor.Read(edited)[LlamaSetting.FlashAttention]); Assert.Contains("--jinja", edited);
    }
    [Test] public void NegativeNumbersAreValuesNotFlags()
    {
        Assert.Equal("-1", LlamaArgumentEditor.Read("-ngl\n-1\n")[LlamaSetting.GpuLayers]);
        Assert.Equal("-1", LlamaArgumentEditor.Read("-ngl -1")[LlamaSetting.GpuLayers]);
    }
    [Test] public void InvalidValuesAreRejectedBeforeAnythingIsChanged()
    {
        foreach (var (s, v) in new[] { (LlamaSetting.Context, "abc"), (LlamaSetting.Context, "5"), (LlamaSetting.Parallel, "0"), (LlamaSetting.FlashAttention, "maybe"),
                                       (LlamaSetting.CacheTypeK, "q9_9"), (LlamaSetting.TensorSplit, "a,b"), (LlamaSetting.Device, "bad device!"), (LlamaSetting.GpuLayers, "many") })
            Assert.Throws<FormatException>(() => LlamaArgumentEditor.Apply(Default, new Dictionary<LlamaSetting, string?> { [s] = v }));
        foreach (var (s, v) in new[] { (LlamaSetting.GpuLayers, "all"), (LlamaSetting.GpuLayers, "-1"), (LlamaSetting.TensorSplit, "3,1"), (LlamaSetting.Device, "ROCm0,ROCm1"), (LlamaSetting.CacheTypeV, "Q8_0") })
            Assert.Equal(null, LlamaArgumentEditor.Validate(s, v));
    }
    [Test] public void NewSettingIsWrittenOnTwoLines()
    {
        var edited = LlamaArgumentEditor.Apply("", new Dictionary<LlamaSetting, string?> { [LlamaSetting.Device] = "ROCm0" });
        Assert.Equal("--device\nROCm0\n".Replace("\n", Environment.NewLine), edited);
    }
    [Test] public void RoundTripThroughTheLauncherParserGivesTheSameTokens()
    {
        var edited = LlamaArgumentEditor.Apply(Default, new Dictionary<LlamaSetting, string?> { [LlamaSetting.GpuLayers] = "60", [LlamaSetting.Parallel] = "4", [LlamaSetting.CacheTypeK] = "q8_0" });
        var tokens = TextParsing.ParseArguments(edited);
        Assert.Equal("60", tokens[tokens.IndexOf("-ngl") + 1]); Assert.Equal("4", tokens[tokens.IndexOf("--parallel") + 1]); Assert.Equal("q8_0", tokens[tokens.IndexOf("--cache-type-k") + 1]);
        Assert.True(tokens.Contains("--jinja"));
    }
    [Test] public void EmptyInputAndLineEndingsAreHandled()
    {
        Assert.Equal(0, LlamaArgumentEditor.Read("").Count);
        Assert.Equal("", LlamaArgumentEditor.Apply("", new Dictionary<LlamaSetting, string?>()));
        var lf = LlamaArgumentEditor.Apply("-c\n1024\n", new Dictionary<LlamaSetting, string?> { [LlamaSetting.Context] = "2048" });
        Assert.DoesNotContain("\r", lf);
        var crlf = LlamaArgumentEditor.Apply("-c\r\n1024\r\n", new Dictionary<LlamaSetting, string?> { [LlamaSetting.Context] = "2048" });
        Assert.Contains("\r\n", crlf);
    }
}
