using System.Net;
using System.Text;
namespace DSHLauncher.Tests;

public class NetworkPolicyTests
{
    private static LauncherOptions Options(string host, bool allow = false, bool allowUnauth = false) =>
        new() { LlamaHostAddress = host, AllowNetworkExposure = allow, AllowUnauthenticatedNetworkExposure = allowUnauth };

    [Test] public void LoopbackAddressesAreLoopback()
    {
        foreach (var h in new[] { "127.0.0.1", "127.5.5.5", "::1", "[::1]", "localhost", "LOCALHOST", "::ffff:127.0.0.1", "127.1" })
            Assert.Equal(ExposureKind.Loopback, NetworkPolicy.Assess(h).Kind, h);
    }
    [Test] public void WildcardAddressesAreWildcard()
    {
        foreach (var h in new[] { "0.0.0.0", "::", "[::]", "0", "::ffff:0.0.0.0" })
            Assert.Equal(ExposureKind.Wildcard, NetworkPolicy.Assess(h).Kind, h);
    }
    [Test] public void LanAddressesAreNetwork()
    {
        foreach (var h in new[] { "192.168.1.20", "10.0.0.5", "fe80::1", "2001:db8::1" })
            Assert.Equal(ExposureKind.Network, NetworkPolicy.Assess(h).Kind, h);
    }
    [Test] public void HostnamesAreResolvedBeforeClassification()
    {
        Assert.Equal(ExposureKind.Loopback, NetworkPolicy.Assess("myalias", _ => [IPAddress.Loopback, IPAddress.IPv6Loopback]).Kind);
        Assert.Equal(ExposureKind.Network, NetworkPolicy.Assess("myalias", _ => [IPAddress.Loopback, IPAddress.Parse("10.1.1.1")]).Kind);
        Assert.Equal(ExposureKind.Wildcard, NetworkPolicy.Assess("myalias", _ => [IPAddress.Any]).Kind);
    }
    [Test] public void UnresolvableHostnameIsTreatedAsExposed()
    {
        Assert.Equal(ExposureKind.Unknown, NetworkPolicy.Assess("nope.invalid", _ => throw new Exception("dns")).Kind);
        Assert.Equal(ExposureKind.Unknown, NetworkPolicy.Assess("", null).Kind);
    }
    [Test] public void WildcardBindUsesLoopbackForClientConnections()
    {
        Assert.Equal("127.0.0.1", NetworkPolicy.ClientHostFor("0.0.0.0"));
        Assert.Equal("::1", NetworkPolicy.ClientHostFor("::"));
        Assert.Equal("192.168.1.5", NetworkPolicy.ClientHostFor("192.168.1.5"));
        Assert.Equal("http://127.0.0.1:8080", Options("0.0.0.0").LlamaBaseUrl);
        Assert.Equal("http://[::1]:8080", Options("::").LlamaBaseUrl);
    }

    [Test] public void LoopbackLaunchIsAlwaysAllowed() =>
        Assert.Equal(0, NetworkPolicy.EvaluateLlamaLaunch(Options("127.0.0.1"), [], null).Count);

    [Test] public void WildcardWithoutOptInIsRejected()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => NetworkPolicy.EvaluateLlamaLaunch(Options("0.0.0.0"), ["--api-key", "k"], null));
        Assert.Contains("AllowNetworkExposure", ex.Message);
    }
    [Test] public void ExposureWithoutAuthenticationIsRejectedEvenWhenOptedIn()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => NetworkPolicy.EvaluateLlamaLaunch(Options("0.0.0.0", allow: true), ["-c", "4096"], null));
        Assert.Contains("NO authentication", ex.Message);
        Assert.Contains("AllowUnauthenticatedNetworkExposure", ex.Message);
    }
    [Test] public void ExposureWithApiKeyArgumentIsAllowedWithWarning()
    {
        var w = NetworkPolicy.EvaluateLlamaLaunch(Options("0.0.0.0", allow: true), ["--api-key", "abc"], null);
        Assert.Equal(1, w.Count);
        Assert.DoesNotContain("abc", w[0]);
    }
    [Test] public void ApiKeyFileAndEqualsFormsCountAsAuthentication()
    {
        Assert.True(NetworkPolicy.HasLlamaAuthentication(["--api-key=abc"], null));
        Assert.True(NetworkPolicy.HasLlamaAuthentication(["--api-key-file", "k.txt"], null));
        Assert.False(NetworkPolicy.HasLlamaAuthentication(["--api-keys", "x"], null));
    }
    [Test] public void LlamaApiKeyEnvironmentCountsButDshKeyVariableDoesNot()
    {
        Assert.True(NetworkPolicy.HasLlamaAuthentication([], new Dictionary<string, string> { ["LLAMA_API_KEY"] = "x" }));
        // LLAMA_CPP_API_KEY is what DSH *sends*; llama-server does not read it, so it does not protect the server.
        Assert.False(NetworkPolicy.HasLlamaAuthentication([], new Dictionary<string, string> { ["LLAMA_CPP_API_KEY"] = "x" }));
    }
    [Test] public void ExplicitUnauthenticatedOptInProducesSecurityWarning()
    {
        var w = NetworkPolicy.EvaluateLlamaLaunch(Options("0.0.0.0", true, true), [], null);
        Assert.Contains("SECURITY", w[0]);
    }
    [Test] public void ApiKeyIsExtractedForLauncherHealthChecks()
    {
        Assert.Equal("one", NetworkPolicy.ExtractLlamaApiKey(["--api-key", "one,two"], null));
        Assert.Equal("k", NetworkPolicy.ExtractLlamaApiKey(["--api-key=k"], null));
        Assert.Equal("envkey", NetworkPolicy.ExtractLlamaApiKey([], new Dictionary<string, string> { ["LLAMA_API_KEY"] = "envkey" }));
        Assert.Equal(null, NetworkPolicy.ExtractLlamaApiKey(["-c", "1"], null));
    }
    [Test] public void KeyFileFirstLineIsUsed()
    {
        using var t = new TempDir();
        var f = t.File("k.txt", "\nsecretvalue\nother");
        Assert.Equal("secretvalue", NetworkPolicy.ExtractLlamaApiKey(["--api-key-file", f], null));
    }
}

public class OptionsValidatorTests
{
    [Test] public void DefaultsAreValid() => OptionsValidator.Validate(new LauncherOptions());
    [Test] public void NonLoopbackLlamaHostRequiresOptIn()
    {
        Assert.Throws<InvalidDataException>(() => OptionsValidator.Validate(new LauncherOptions { LlamaHostAddress = "0.0.0.0" }));
        OptionsValidator.Validate(new LauncherOptions { LlamaHostAddress = "0.0.0.0", AllowNetworkExposure = true });
    }
    [Test] public void NonLoopbackStrataHostIsRejectedAlways() =>
        Assert.Throws<InvalidDataException>(() => OptionsValidator.Validate(new LauncherOptions { StrataHostAddress = "192.168.1.5", AllowNetworkExposure = true }));
    [Test] public void BadPolicyAndLogLevelAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => OptionsValidator.Validate(new LauncherOptions { PowerShellExecutionPolicy = "Nonsense" }));
        Assert.Throws<InvalidDataException>(() => OptionsValidator.Validate(new LauncherOptions { LogLevel = "Loud" }));
        OptionsValidator.Validate(new LauncherOptions { PowerShellExecutionPolicy = "remotesigned", LogLevel = "debug" });
    }
    [Test] public void RangesAreEnforced()
    {
        Assert.Throws<InvalidDataException>(() => OptionsValidator.Validate(new LauncherOptions { LlamaPort = 0 }));
        Assert.Throws<InvalidDataException>(() => OptionsValidator.Validate(new LauncherOptions { LlamaPort = 70000 }));
        Assert.Throws<InvalidDataException>(() => OptionsValidator.Validate(new LauncherOptions { StartupTimeoutSeconds = 1 }));
        Assert.Throws<InvalidDataException>(() => OptionsValidator.Validate(new LauncherOptions { HealthPollMilliseconds = 5 }));
    }
    [Test] public void HostWithSchemeOrPortIsRejected()
    {
        Assert.Throws<InvalidDataException>(() => OptionsValidator.Validate(new LauncherOptions { LlamaHostAddress = "http://127.0.0.1" }));
        Assert.Throws<InvalidDataException>(() => OptionsValidator.Validate(new LauncherOptions { LlamaHostAddress = " 127.0.0.1" }));
    }
    [Test] public void EmptyLogDirectoryIsValid() => OptionsValidator.Validate(new LauncherOptions { LogDirectory = "" });
}

public class RedactorTests
{
    [Test] public void RegisteredSecretsAreMaskedAnywhere()
    {
        SecretRedactor.Register("hunter2-secret");
        Assert.Equal("key is *** ok", SecretRedactor.Redact("key is hunter2-secret ok"));
    }
    [Test] public void ShortValuesAreNotRegistered()
    {
        SecretRedactor.Register("ab");
        Assert.Equal("abc", SecretRedactor.Redact("abc"));
    }
    [Test] public void ApiKeyArgumentsAreMasked()
    {
        Assert.Equal("llama-server --api-key ***", SecretRedactor.Redact("llama-server --api-key sk-abc123"));
        Assert.Equal("--api-key=***", SecretRedactor.Redact("--api-key=hunter2"));
        Assert.Equal("--api-key ***", SecretRedactor.Redact("--api-key \"two words\""));
    }
    [Test] public void BearerTokensAndAuthorizationHeadersAreMasked()
    {
        Assert.DoesNotContain("abcdefgh12345", SecretRedactor.Redact("Authorization: Bearer abcdefgh12345"));
        Assert.DoesNotContain("abcdefgh12345", SecretRedactor.Redact("sent bearer abcdefgh12345 to server"));
    }
    [Test] public void SensitiveEnvironmentAssignmentsAreMasked()
    {
        foreach (var line in new[] { "STRATA_API_KEY=abcd1234", "LLAMA_CPP_API_KEY: abcd1234", "MY_TOKEN=\"abcd 1234\"", "db_password=abcd1234", "AWS_SECRET_ACCESS_KEY=abcd1234" })
            Assert.DoesNotContain("1234", SecretRedactor.Redact(line), line);
    }
    [Test] public void JsonSecretFieldsAreMasked()
    {
        var r = SecretRedactor.Redact("{\"api_key\": \"abcd1234\", \"model\": \"qwen\"}");
        Assert.DoesNotContain("abcd1234", r);
        Assert.Contains("qwen", r);
    }
    [Test] public void OrdinaryTextIsUntouched()
    {
        foreach (var s in new[] { "Loading model qwen-35b Q4_K_M", @"C:\AI\models\x.gguf", "port 8080 healthy", "tokenizer loaded: 151936 tokens", "--ctx-size 4096" })
            Assert.Equal(s, SecretRedactor.Redact(s));
    }
    [Test] public void SecretReferencesAreNotMasked()
    {
        Assert.Equal("LLAMA_CPP_API_KEY=secret:LLAMA", SecretRedactor.Redact("LLAMA_CPP_API_KEY=secret:LLAMA"));
        Assert.Equal("using secret:MY_KEY here", SecretRedactor.Redact("using secret:MY_KEY here"));
        Assert.Equal("API_KEY=***", SecretRedactor.Redact("API_KEY=literalvalue"));
    }
    [Test] public void OpenAiStyleKeysAreMasked() =>
        Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz", SecretRedactor.Redact("using sk-abcdefghijklmnopqrstuvwxyz now"));
    [Test] public void ArgumentListRedactionMasksFlagValues()
    {
        Assert.Equal("-m model.gguf --api-key ***", SecretRedactor.RedactArguments(["-m", "model.gguf", "--api-key", "topsecret"]));
        Assert.Equal("--api-key=***", SecretRedactor.RedactArguments(["--api-key=topsecret"]));
        Assert.Equal("--alias \"a b\"", SecretRedactor.RedactArguments(["--alias", "a b"]));
    }
    [Test] public void SensitiveNameDetection()
    {
        Assert.True(SecretRedactor.IsSensitiveName("STRATA_API_KEY"));
        Assert.True(SecretRedactor.IsSensitiveName("github-token"));
        Assert.True(SecretRedactor.IsSensitiveName("DB_PASSWORD"));
        Assert.False(SecretRedactor.IsSensitiveName("PATH"));
        Assert.False(SecretRedactor.IsSensitiveName(""));
    }
    [Test] public void ExceptionFormattingRedactsAndFlattens()
    {
        SecretRedactor.Register("supersecretvalue");
        var ex = new InvalidOperationException("failed with supersecretvalue\r\nsecond line", new IOException("inner"));
        var text = ExceptionFormatter.Format(ex);
        Assert.DoesNotContain("supersecretvalue", text);
        Assert.DoesNotContain("\n", text);
        Assert.Contains("IOException", text);
    }
}

public class LogServiceTests
{
    [Test] public void LinesAreStructuredAndRedacted()
    {
        using var t = new TempDir();
        SecretRedactor.Register("topsecret-123");
        LogService.Initialize(t.Path, LogLevel.Info);
        LogService.For("orchestrator").Info("starting with topsecret-123");
        var text = File.ReadAllText(Path.Combine(t.Path, "dsh-supervisor.log"));
        Assert.Contains("[INFO ] [orchestrator] starting with ***", text);
        Assert.DoesNotContain("topsecret-123", text);
    }
    [Test] public void LevelFilterSuppressesDebug()
    {
        using var t = new TempDir();
        LogService.Initialize(t.Path, LogLevel.Warn);
        var log = LogService.For("x"); log.Info("hidden-info"); log.Debug("hidden-debug"); log.Warn("shown-warn"); log.Error("shown-error");
        var text = File.ReadAllText(Path.Combine(t.Path, "dsh-supervisor.log"));
        Assert.DoesNotContain("hidden", text);
        Assert.Contains("shown-warn", text); Assert.Contains("shown-error", text);
    }
    [Test] public void MessagesBeforeInitialisationAreBufferedNotLost()
    {
        using var t = new TempDir();
        LogService.For("paths").Info("early message");
        LogService.Initialize(t.Path, LogLevel.Info);
        Assert.Contains("early message", File.ReadAllText(Path.Combine(t.Path, "dsh-supervisor.log")));
    }
    [Test] public void TailIsRedacted()
    {
        using var t = new TempDir();
        SecretRedactor.Register("tailsecret99");
        var f = t.File("x.log", "a\nline with tailsecret99\nb\n");
        Assert.DoesNotContain("tailsecret99", LogService.Tail(f));
    }
    [Test] public void TailReturnsOnlyRequestedLines()
    {
        using var t = new TempDir();
        var f = t.File("x.log", string.Join("\n", Enumerable.Range(1, 100).Select(i => "line" + i)));
        var tail = LogService.Tail(f, 3).Split(Environment.NewLine);
        Assert.Equal(3, tail.Length); Assert.Equal("line100", tail[^1]);
    }
    [Test] public void LevelParsingFallsBackToInfo()
    {
        Assert.Equal(LogLevel.Debug, LogService.ParseLevel("DEBUG"));
        Assert.Equal(LogLevel.Info, LogService.ParseLevel("garbage"));
    }
    [Test] public void RotationKeepsNewestGroups()
    {
        using var t = new TempDir();
        var paths = AppPaths.Resolve(t.Path, "/app"); paths.EnsureCreated();
        var options = new LauncherOptions { Paths = paths, LogRetentionCount = 2 };
        for (var i = 1; i <= 4; i++)
        {
            foreach (var kind in new[] { "stdout", "stderr" })
            {
                var f = Path.Combine(paths.LogsDirectory, $"dsh-server-{i}.{kind}.log"); File.WriteAllText(f, "x");
                File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(i));
            }
        }
        LogService.Rotate(options, "dsh-server-*.log");
        var left = Directory.GetFiles(paths.LogsDirectory).Select(Path.GetFileName).OrderBy(x => x).ToList();
        Assert.Equal(4, left.Count);
        Assert.True(left.All(n => n!.Contains("-3.") || n.Contains("-4.")));
    }
}

public class FakeProtector : ISecretProtector
{
    public byte[] Protect(byte[] plain) => plain.Select(b => (byte)(b ^ 0x5A)).Reverse().ToArray();
    public byte[] Unprotect(byte[] data) => data.Reverse().Select(b => (byte)(b ^ 0x5A)).ToArray();
}

public class SecretStoreTests
{
    [Test] public void SecretsAreNeverWrittenInPlaintext()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "secrets.dat");
        var store = new SecretStore(path, new FakeProtector());
        store.Set("STRATA_API_KEY", "plaintext-needle-123");
        store.Save();
        Assert.DoesNotContain("plaintext-needle-123", Encoding.Latin1.GetString(File.ReadAllBytes(path)));
    }
    [Test] public void SecretsRoundTrip()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "secrets.dat");
        var a = new SecretStore(path, new FakeProtector()); a.Set("K1", "v1"); a.Set("K2", "v 2"); a.Save();
        var b = new SecretStore(path, new FakeProtector());
        Assert.True(b.TryGet("K1", out var v1)); Assert.Equal("v1", v1);
        Assert.True(b.TryGet("k2", out var v2)); Assert.Equal("v 2", v2);
    }
    [Test] public void LoadingRegistersSecretsForRedaction()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "s.dat");
        var a = new SecretStore(path, new FakeProtector()); a.Set("K", "redact-me-please"); a.Save();
        SecretRedactor.Clear();
        _ = new SecretStore(path, new FakeProtector());
        Assert.Equal("***", SecretRedactor.Redact("redact-me-please"));
    }
    [Test] public void CorruptFileDoesNotThrowAndYieldsEmptyStore()
    {
        using var t = new TempDir();
        var path = t.File("s.dat", "garbage");
        Assert.Equal(0, new SecretStore(path, new FakeProtector()).Names.Count);
    }
    [Test] public void ReferencesResolveAndUnknownReferencesFailClearly()
    {
        using var t = new TempDir();
        var s = new SecretStore(Path.Combine(t.Path, "s.dat"), new FakeProtector()); s.Set("LLAMA", "abc12345");
        Assert.Equal("abc12345", s.Resolve("secret:LLAMA"));
        Assert.Equal("plain", s.Resolve("plain"));
        Assert.Contains("secret 'NOPE'", Assert.Throws<InvalidOperationException>(() => s.Resolve("secret:NOPE")).Message);
    }
    [Test] public void EnvironmentAndArgumentReferencesAreResolvedAndRedacted()
    {
        using var t = new TempDir();
        var s = new SecretStore(Path.Combine(t.Path, "s.dat"), new FakeProtector()); s.Set("LLAMA", "abc12345");
        var env = s.ResolveEnvironment(new Dictionary<string, string> { ["LLAMA_API_KEY"] = "secret:LLAMA", ["X"] = "1" });
        Assert.Equal("abc12345", env["LLAMA_API_KEY"]); Assert.Equal("1", env["X"]);
        var args = s.ResolveArguments(["--api-key", "secret:LLAMA", "--other=secret:LLAMA", "-c", "4096"]);
        Assert.Equal("abc12345", args[1]); Assert.Equal("--other=abc12345", args[2]);
        Assert.DoesNotContain("abc12345", SecretRedactor.Redact("cmd " + string.Join(" ", args)));
    }
    [Test] public void InvalidNamesAreRejected()
    {
        using var t = new TempDir();
        var s = new SecretStore(Path.Combine(t.Path, "s.dat"), new FakeProtector());
        Assert.Throws<FormatException>(() => s.Set("bad name", "x"));
        Assert.Throws<FormatException>(() => s.Set("a=b", "x"));
    }
    [Test] public void EditorTextMasksValuesAndKeepsThemWhenUnchanged()
    {
        using var t = new TempDir();
        var s = new SecretStore(Path.Combine(t.Path, "s.dat"), new FakeProtector()); s.Set("A", "alpha-value"); s.Save();
        var text = s.ToEditorText();
        Assert.DoesNotContain("alpha-value", text);
        s.ApplyEditorText(text + "B=beta-value\n");
        Assert.True(s.TryGet("A", out var a)); Assert.Equal("alpha-value", a);
        Assert.True(s.TryGet("B", out var b)); Assert.Equal("beta-value", b);
        s.ApplyEditorText("B=********\n");      // A removed
        Assert.False(s.TryGet("A", out _));
    }
    [Test] public void MaskedLineWithoutStoredValueIsRejected()
    {
        using var t = new TempDir();
        var s = new SecretStore(Path.Combine(t.Path, "s.dat"), new FakeProtector());
        Assert.Throws<FormatException>(() => s.ApplyEditorText("NEW=********"));
    }
    [Test] public void PlaintextSecretsInEnvironmentTextAreDetectedAndMoved()
    {
        using var t = new TempDir();
        var s = new SecretStore(Path.Combine(t.Path, "s.dat"), new FakeProtector());
        var text = "# c\nSTRATA_API_KEY=abcd1234\nFOO=bar\nOTHER_TOKEN=secret:OTHER_TOKEN\n";
        Assert.Equal(1, SecretStore.FindPlaintextSecrets(text).Count);
        var rewritten = s.MovePlaintextSecrets(text, out var moved);
        Assert.Equal(1, moved.Count);
        Assert.DoesNotContain("abcd1234", rewritten);
        Assert.Contains("STRATA_API_KEY=secret:STRATA_API_KEY", rewritten);
        Assert.Contains("FOO=bar", rewritten);
        Assert.True(s.TryGet("STRATA_API_KEY", out var v)); Assert.Equal("abcd1234", v);
    }
}
