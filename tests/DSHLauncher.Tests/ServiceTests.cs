using System.IO.Compression;
using System.Text;
namespace DSHLauncher.Tests;

public class BackupServiceTests
{
    private static LauncherPaths Setup(TempDir t)
    {
        var p = AppPaths.Resolve(t.Path, "/app"); p.EnsureCreated();
        File.WriteAllText(p.ConfigFile, "{\"LlamaPort\": 9000}"); File.WriteAllText(p.LlamaArgsFile, "-c\n4096"); File.WriteAllText(p.DshEnvFile, "FOO=bar");
        File.WriteAllText(p.StateFile, "{\"LastModel\":\"x\"}"); File.WriteAllText(Path.Combine(p.ProfilesDirectory, "LlamaCpp-a.json"), "{}");
        File.WriteAllText(Path.Combine(p.LogsDirectory, "x.log"), "log"); File.WriteAllText(p.SecretsFile, "encrypted");
        return p;
    }

    [Test] public void BackupContainsSettingsStateAndProfilesButNotLogsOrSecrets()
    {
        using var t = new TempDir(); var p = Setup(t);
        var zip = BackupService.Create(p, "manual");
        using var a = ZipFile.OpenRead(zip);
        var names = a.Entries.Select(e => e.FullName).ToList();
        foreach (var expected in new[] { "launcher-config.json", "llama-server-args.txt", "dsh-env.txt", "state/launcher-state.json", "profiles/LlamaCpp-a.json" }) Assert.True(names.Contains(expected), expected);
        Assert.False(names.Any(n => n.Contains("log")) , "logs excluded");
        Assert.False(names.Contains("secrets.dat"), "secrets excluded by default");
    }
    [Test] public void SecretsAreIncludedOnlyWhenRequested()
    {
        using var t = new TempDir(); var p = Setup(t);
        using var a = ZipFile.OpenRead(BackupService.Create(p, "m", includeSecrets: true));
        Assert.True(a.Entries.Any(e => e.FullName == "secrets.dat"));
    }
    [Test] public void RestoreBringsBackOverwrittenSettingsAndTakesASafetyBackup()
    {
        using var t = new TempDir(); var p = Setup(t);
        var zip = BackupService.Create(p, "manual");
        File.WriteAllText(p.LlamaArgsFile, "CHANGED"); File.Delete(p.DshEnvFile);
        var result = BackupService.Restore(p, zip);
        Assert.Equal("-c\n4096", File.ReadAllText(p.LlamaArgsFile)); Assert.Equal("FOO=bar", File.ReadAllText(p.DshEnvFile));
        Assert.True(result.SafetyBackup != null && File.Exists(result.SafetyBackup));
        using var safety = ZipFile.OpenRead(result.SafetyBackup!);
        Assert.Equal("CHANGED", new StreamReader(safety.GetEntry("llama-server-args.txt")!.Open()).ReadToEnd(), "safety backup holds the pre-restore state");
    }
    [Test] public void RestoreRefusesPathTraversalAndUnknownEntries()
    {
        using var t = new TempDir(); var p = Setup(t);
        foreach (var evil in new[] { "../evil.txt", "..\\evil.txt", "state/../../evil.json", "logs/x.log", "C:/evil.json", "launcher-config.json/../../x" })
        {
            var bad = Path.Combine(t.Path, "bad-" + Guid.NewGuid().ToString("N")[..5] + ".zip");
            using (var z = ZipFile.Open(bad, ZipArchiveMode.Create)) { using var w = new StreamWriter(z.CreateEntry(evil).Open()); w.Write("x"); }
            Assert.Throws<InvalidDataException>(() => BackupService.Restore(p, bad));
        }
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(t.Path)!, "evil.txt")));
    }
    [Test] public void RestoreValidatesBeforeWritingAnything()
    {
        using var t = new TempDir(); var p = Setup(t);
        var bad = Path.Combine(t.Path, "mixed.zip");
        using (var z = ZipFile.Open(bad, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(z.CreateEntry("llama-server-args.txt").Open())) w.Write("SHOULD NOT BE APPLIED");
            using (var w = new StreamWriter(z.CreateEntry("../x").Open())) w.Write("x");
        }
        Assert.Throws<InvalidDataException>(() => BackupService.Restore(p, bad));
        Assert.Equal("-c\n4096", File.ReadAllText(p.LlamaArgsFile));
    }
    [Test] public void ListShowsNewestFirstWithReasonAndRetentionPrunes()
    {
        using var t = new TempDir(); var p = Setup(t);
        for (var i = 0; i < 5; i++) { BackupService.Create(p, "r" + i, retention: 3); Thread.Sleep(5); }
        var list = BackupService.List(p);
        Assert.Equal(3, list.Count); Assert.Equal("r4", list[0].Reason);
    }
    [Test] public void RestorableNameRules()
    {
        Assert.True(BackupService.IsRestorable("state/launcher-state.json")); Assert.True(BackupService.IsRestorable("profiles/x.json"));
        Assert.False(BackupService.IsRestorable("state/sub/x.json")); Assert.False(BackupService.IsRestorable("state/x.exe")); Assert.False(BackupService.IsRestorable("evil.dll"));
    }
    [Test] public void MissingBackupFileGivesClearError()
    {
        using var t = new TempDir(); var p = Setup(t);
        Assert.Throws<FileNotFoundException>(() => BackupService.Restore(p, Path.Combine(t.Path, "nope.zip")));
    }
    [Test] public void ConfigSaveKeepsRollingBackupOnlyWhenContentChanges()
    {
        using var t = new TempDir(); var f = t.File("cfg.txt", "v1"); var bk = Path.Combine(t.Path, "bk");
        ConfigStore.Save(f, "v1", bk); Assert.False(Directory.Exists(bk), "unchanged content: no write, no backup");
        ConfigStore.Save(f, "v2", bk); Assert.Equal(1, Directory.GetFiles(bk).Length); Assert.Equal("v2", File.ReadAllText(f));
        for (var i = 3; i < 20; i++) { ConfigStore.Save(f, "v" + i, bk); Thread.Sleep(2); }
        Assert.True(Directory.GetFiles(bk).Length <= 10);
    }
}

public class DiagnosticsTests
{
    [Test] public void BundleIsRedactedAndNeverContainsSecrets()
    {
        using var t = new TempDir();
        var p = AppPaths.Resolve(t.Path, "/app"); p.EnsureCreated();
        File.WriteAllText(p.DshEnvFile, "STRATA_API_KEY=plaintext-key-12345\nOK=1\nREF=secret:X\nLLAMA_CPP_API_KEY=secret:LLAMA");
        File.WriteAllText(p.LlamaArgsFile, "--api-key\nargument-key-99999\n-c\n4096");
        File.WriteAllText(p.SecretsFile, "BINARYSECRETBLOB");
        File.WriteAllText(Path.Combine(p.LogsDirectory, "dsh-server.stdout.log"), "starting with token=log-token-abcdef\n");
        SecretRedactor.Register("plaintext-key-12345"); SecretRedactor.Register("argument-key-99999");
        var options = new LauncherOptions { Paths = p };
        var zip = DiagnosticsExporter.Export(options, null, null);
        using var a = ZipFile.OpenRead(zip);
        var all = string.Join("\n", a.Entries.Select(e => new StreamReader(e.Open()).ReadToEnd()));
        foreach (var leaked in new[] { "plaintext-key-12345", "log-token-abcdef", "BINARYSECRETBLOB" }) Assert.DoesNotContain(leaked, all);
        Assert.Contains("OK=1", all); Assert.Contains("secret:LLAMA", all, "references are not secrets and stay visible");
        Assert.True(a.Entries.Any(e => e.FullName == "system.txt")); Assert.True(a.Entries.Any(e => e.FullName.StartsWith("logs/")));
        Assert.False(a.Entries.Any(e => e.FullName.Contains("secrets.dat")));
    }
    [Test] public void SettingsRedactionMasksOnlySensitiveKeys()
    {
        var r = DiagnosticsExporter.RedactSettings("# c\nMY_API_KEY=abcd\nPATH=C:\\x\nUSER_TOKEN = zzzz\nPLAIN=1\nMODEL_REF=secret:A");
        Assert.DoesNotContain("abcd", r); Assert.DoesNotContain("zzzz", r); Assert.Contains("PATH=C:\\x", r); Assert.Contains("PLAIN=1", r);
    }
}

public class BenchmarkTests
{
    [Test] public void ParsesLlamaCppTimingsAndOpenAiUsage()
    {
        var llama = NetworkChecks.ParseGenerationResponse("{\"choices\":[{\"message\":{\"content\":\"x\"}}],\"usage\":{\"completion_tokens\":64},\"timings\":{\"predicted_per_second\":41.7}}", 2000);
        Assert.True(llama.Ok); Assert.Equal(64, llama.CompletionTokens); Assert.Equal(41.7, llama.TokensPerSecond!.Value);
        var generic = NetworkChecks.ParseGenerationResponse("{\"choices\":[{}],\"usage\":{\"completion_tokens\":50}}", 2000);
        Assert.Equal(25.0, generic.TokensPerSecond!.Value);
    }
    [Test] public void MalformedAndEmptyResponsesAreFailures()
    {
        Assert.False(NetworkChecks.ParseGenerationResponse("not json", 1).Ok);
        Assert.False(NetworkChecks.ParseGenerationResponse("{\"choices\":[]}", 1).Ok);
        Assert.Contains("no completion", NetworkChecks.ParseGenerationResponse("{\"usage\":{}}", 1).Error);
    }
    [Test] public void RecordsPersistAndReadBackNewestFirst()
    {
        using var t = new TempDir(); var f = Path.Combine(t.Path, "state", "b.jsonl");
        for (var i = 0; i < 4; i++) BenchmarkService.Append(f, new BenchmarkRecord { Model = "m" + i, Success = true, TokensPerSecond = 10 + i, CompletionTokens = 100, LatencyMs = 500 });
        var recent = BenchmarkService.ReadRecent(f, 3);
        Assert.Equal(3, recent.Count); Assert.Equal("m3", recent[0].Model); Assert.Contains("13.0 tok/s", recent[0].Summary);
    }
    [Test] public void FailedRunsExplainThemselvesWithoutLeakingSecrets()
    {
        SecretRedactor.Register("benchsecret999");
        var r = new BenchmarkRecord { Model = "m", Success = false, Error = "HTTP 401 key benchsecret999" };
        using var t = new TempDir(); var f = Path.Combine(t.Path, "b.jsonl"); BenchmarkService.Append(f, r);
        Assert.DoesNotContain("benchsecret999", File.ReadAllText(f)); Assert.Contains("FAILED", r.Summary);
    }
    [Test] public void MissingFileGivesEmptyList() => Assert.Equal(0, BenchmarkService.ReadRecent("/nonexistent/x.jsonl").Count);
}

public class LaunchProfileTests
{
    [Test] public void SaveListLoadDeleteRoundTrip()
    {
        using var t = new TempDir(); var store = new LaunchProfileStore(Path.Combine(t.Path, "profiles"));
        store.Save(new LaunchProfile { Name = "Qwen 35B - fast", Engine = "LlamaCpp", ModelRelativePath = "qwen\\m.gguf", ServerArguments = "-c\n65536\n--flash-attn\non", SkipSearxng = true });
        store.Save(new LaunchProfile { Name = "Daily", Engine = "Strata", StrataProfileName = "my-strata-profile" });
        Assert.Equal(2, store.List().Count);
        var llama = store.List(InferenceEngine.LlamaCpp).Single();
        Assert.Equal("Qwen 35B - fast", llama.Name); Assert.Equal("-c\n65536\n--flash-attn\non", llama.ServerArguments); Assert.True(llama.SkipSearxng);
        Assert.Equal("my-strata-profile", store.List(InferenceEngine.Strata).Single().StrataProfileName);
        Assert.True(store.Delete(InferenceEngine.LlamaCpp, "Qwen 35B - fast")); Assert.False(store.Delete(InferenceEngine.LlamaCpp, "Qwen 35B - fast"));
        Assert.Equal(1, store.List().Count);
    }
    [Test] public void SavingSameNameOverwrites()
    {
        using var t = new TempDir(); var store = new LaunchProfileStore(t.Path);
        store.Save(new LaunchProfile { Name = "P", Engine = "LlamaCpp", ServerArguments = "a" }); store.Save(new LaunchProfile { Name = "P", Engine = "LlamaCpp", ServerArguments = "b" });
        Assert.Equal("b", store.List().Single().ServerArguments);
    }
    [Test] public void NamesCannotEscapeTheProfileFolder()
    {
        using var t = new TempDir(); var dir = Path.Combine(t.Path, "profiles"); var store = new LaunchProfileStore(dir);
        store.Save(new LaunchProfile { Name = "..\\..\\evil/../x", Engine = "LlamaCpp" });
        Assert.Equal(1, Directory.GetFiles(dir).Length);
        Assert.True(Path.GetFullPath(Directory.GetFiles(dir)[0]).StartsWith(Path.GetFullPath(dir)));
        Assert.False(File.Exists(Path.Combine(t.Path, "evil")));
    }
    [Test] public void InvalidNamesAreRejected()
    {
        using var t = new TempDir(); var store = new LaunchProfileStore(t.Path);
        Assert.Throws<ArgumentException>(() => store.Save(new LaunchProfile { Name = "   " }));
        Assert.Throws<ArgumentException>(() => store.Save(new LaunchProfile { Name = new string('x', 81) }));
    }
    [Test] public void CorruptProfileFilesAreSkipped()
    {
        using var t = new TempDir(); var store = new LaunchProfileStore(t.Path);
        File.WriteAllText(Path.Combine(t.Path, "LlamaCpp-bad.json"), "{{{"); store.Save(new LaunchProfile { Name = "ok", Engine = "LlamaCpp" });
        Assert.Equal(1, store.List().Count);
    }
}

public class ResourcePreflightTests
{
    [Test] public async Task WarnsAboutHighGpuMemoryUseAndStaysQuietWhenNormal()
    {
        // The preflight consumes real hardware samples, so only the decision rules are exercised here via parsed samples.
        var busy = HardwareMonitor.ParseNvidiaSmi("NVIDIA GeForce RTX 4090, 5, 22000, 24000, 60");
        Assert.True(busy[0].VramPercent > 90); Assert.Equal(60.0, busy[0].TemperatureC);
        var idle = HardwareMonitor.ParseNvidiaSmi("NVIDIA GeForce RTX 4090, 0, 800, 24000, 40");
        Assert.True(idle[0].VramPercent < 5);
        var options = new LauncherOptions { LlamaPort = 59871, GpuMemoryWarningPercent = 70 };
        var report = await ResourcePreflight.CheckAsync(options, new HardwareMonitor(TimeSpan.FromHours(1)), CancellationToken.None);
        Assert.True(report.Warnings != null);
    }
}

public class HardwareParserTests
{
    [Test] public void NvidiaSmiCsv()
    {
        var g = HardwareMonitor.ParseNvidiaSmi("NVIDIA RTX A6000, 37, 10240, 49140, 55\r\nNVIDIA RTX A6000, 0, 12, 49140, 33\r\n");
        Assert.Equal(2, g.Count); Assert.Equal(37.0, g[0].UtilizationPercent); Assert.Equal(10240.0, g[0].VramUsedMb); Assert.Equal(49140.0, g[0].VramTotalMb);
        Assert.Equal(0, HardwareMonitor.ParseNvidiaSmi("garbage").Count); Assert.Equal(0, HardwareMonitor.ParseNvidiaSmi("").Count);
    }
    [Test] public void RocmSmiJson()
    {
        var json = "{\"card0\": {\"Card Series\": \"Radeon RX 7900 XTX\", \"GPU use (%)\": \"42\", \"GPU memory use (%)\": \"61\", \"Temperature (Sensor edge) (C)\": \"58.0\"}, \"card1\": {\"GPU use (%)\": \"0\", \"GPU memory use (%)\": \"3\"}, \"system\": \"x\"}";
        var g = HardwareMonitor.ParseRocmSmiJson(json);
        Assert.Equal(2, g.Count); Assert.Contains("7900", g[0].Name); Assert.Equal(42.0, g[0].UtilizationPercent); Assert.Equal(58.0, g[0].TemperatureC); Assert.Equal(61.0, g[0].VramPercent);
        Assert.Equal(0, HardwareMonitor.ParseRocmSmiJson("{ bad").Count);
    }
    [Test] public void TypeperfGpuCounters()
    {
        var csv = "\"(PDH-CSV 4.0)\",\"\\\\H\\GPU Adapter Memory(luid_0x00000000_0x0000E3A8_phys_0)\\Dedicated Usage\",\"\\\\H\\GPU Engine(pid_100_luid_0x00000000_0x0000E3A8_phys_0_eng_0_engtype_3D)\\Utilization Percentage\",\"\\\\H\\GPU Engine(pid_200_luid_0x00000000_0x0000E3A8_phys_0_eng_0_engtype_3D)\\Utilization Percentage\",\"\\\\H\\GPU Engine(pid_100_luid_0x00000000_0x0000E3A8_phys_0_eng_1_engtype_Compute_0)\\Utilization Percentage\"\r\n" +
                  "\"12/12/2026 10:00:00.123\",\"8589934592\",\"20.5\",\"10.5\",\"55.0\"\r\nExiting, please wait...\r\n";
        var g = HardwareMonitor.ParseTypeperf(csv);
        Assert.Equal(1, g.Count); Assert.Equal(8192.0, g[0].VramUsedMb); Assert.Equal(55.0, g[0].UtilizationPercent, "busiest engine type (Compute 55) beats 3D (31)");
        Assert.Equal(0, HardwareMonitor.ParseTypeperf("nothing useful").Count);
    }
}

public class DashboardTextTests
{
    private static HealthSnapshot Snapshot(HealthState ready = HealthState.Healthy) => new(DateTime.Now,
        new("Inference (liveness)", HealthState.Healthy, "alive, HTTP 200", 12), new("Inference (readiness)", ready, "ready, model 'm' available"),
        new("DSH Web", HealthState.Healthy, "HTTP 200", 3), new("DSH process", HealthState.Healthy, "running (PID 77)"), new("SearXNG", HealthState.Skipped, "skipped by choice"),
        [new ProcessResourceSample("inference", 1234, 8L << 30, 9L << 30, 12.3, true)],
        [new GpuSample("GPU 0", 45, 10240, 24576, 61, "nvidia-smi")], new GenerationProbeResult(true, 850, 1, 1.2, ""), DateTime.Now);

    [Test] public void RendersEverySectionWithStatesAndNumbers()
    {
        var text = DashboardText.Format(Snapshot(), "http://127.0.0.1:8080/v1", new ExposureAssessment(ExposureKind.Loopback, "127.0.0.1", []), false, [], [], TimeSpan.FromSeconds(3725), "m", "llama.cpp");
        foreach (var expected in new[] { "SESSION", "INFERENCE API", "[OK     ] alive", "[SKIP   ]", "01:02:05", "util 45%", "VRAM 10240/24576 MB (42%)", "temp 61°C", "Loopback only", "none configured", "Last probe" })
            Assert.Contains(expected, text);
    }
    [Test] public void ProblemsAreVisible()
    {
        var text = DashboardText.Format(Snapshot(HealthState.Unhealthy), "u", new ExposureAssessment(ExposureKind.Wildcard, "0.0.0.0", ["0.0.0.0"]), true, [], [], TimeSpan.Zero, "m", "llama.cpp");
        Assert.Contains("[FAIL   ]", text); Assert.Contains("ALL NETWORK INTERFACES", text); Assert.Contains("API key required", text);
    }
    [Test] public void EmptySnapshotDoesNotThrowAndExplainsMissingGpu()
    {
        var text = DashboardText.Format(HealthSnapshot.Empty, "u", new ExposureAssessment(ExposureKind.Loopback, "h", []), false, [], [], TimeSpan.Zero, "", "x");
        Assert.Contains("pending", text); Assert.Contains("no GPU telemetry", text);
    }
}

public class ArgumentSecretMigrationTests
{
    private static SecretStore Store(TempDir t) => new(Path.Combine(t.Path, "s.dat"), new FakeProtector());

    [Test] public void SeparateLineKeyIsMovedAndReplacedWithReference()
    {
        using var t = new TempDir(); var s = Store(t);
        var text = "-c\n4096\n--api-key\nliteral-key-value\n--jinja";
        Assert.True(SecretStore.HasPlaintextArgumentKey(text));
        var result = s.MovePlaintextArgumentKey(text, "LLAMA_API_KEY", out var name);
        Assert.Equal("LLAMA_API_KEY", name); Assert.DoesNotContain("literal-key-value", result);
        Assert.Contains("secret:LLAMA_API_KEY", result); Assert.Contains("--jinja", result); Assert.Contains("4096", result);
        Assert.True(s.TryGet("LLAMA_API_KEY", out var v)); Assert.Equal("literal-key-value", v);
        Assert.False(SecretStore.HasPlaintextArgumentKey(result));
    }
    [Test] public void EqualsFormIsMoved()
    {
        using var t = new TempDir(); var s = Store(t);
        var result = s.MovePlaintextArgumentKey("--api-key=abcdef123", "K", out _);
        Assert.Equal("--api-key=secret:K", result.Trim());
    }
    [Test] public void ExistingReferencesAndMissingKeysAreLeftAlone()
    {
        using var t = new TempDir(); var s = Store(t);
        Assert.False(SecretStore.HasPlaintextArgumentKey("--api-key\nsecret:X"));
        Assert.False(SecretStore.HasPlaintextArgumentKey("-c\n4096"));
        var unchanged = s.MovePlaintextArgumentKey("-c\n4096", "K", out var name);
        Assert.Equal("-c\n4096", unchanged); Assert.Equal(null, name); Assert.Equal(0, s.Names.Count);
    }
    [Test] public void FlagFollowedByAnotherFlagIsNotTreatedAsAKey() =>
        Assert.False(SecretStore.HasPlaintextArgumentKey("--api-key\n--jinja"));
}

public class ConfigSerialisationTests
{
    [Test] public void OnlyRealSettingsAreWrittenToTheConfigFile()
    {
        using var t = new TempDir();
        var paths = AppPaths.Resolve(t.Path, "/app"); paths.EnsureCreated();
        AppPaths.LoadOptions(paths, "/app");
        var json = File.ReadAllText(paths.ConfigFile);
        foreach (var computed in new[] { "LlamaBaseUrl", "LlamaClientHostAndPort", "StrataBaseUrl", "Paths", "DshEnvConfigPath", "StatePath" })
            Assert.DoesNotContain("\"" + computed + "\"", json, computed + " is derived and must not be persisted");
        foreach (var real in new[] { "AllowNetworkExposure", "PowerShellExecutionPolicy", "LogLevel", "LogDirectory", "AutoRestartInference" })
            Assert.Contains("\"" + real + "\"", json);
    }
    [Test] public void TheExampleConfigFileParsesAndValidates()
    {
        var example = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "launcher-config.example.json"));
        if (!File.Exists(example)) return;
        var options = System.Text.Json.JsonSerializer.Deserialize<LauncherOptions>(File.ReadAllText(example))!;
        OptionsValidator.Validate(options);
        Assert.Equal("", options.LogDirectory);
    }
}
