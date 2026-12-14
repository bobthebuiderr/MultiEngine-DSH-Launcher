namespace DSHLauncher.Tests;

public class CommandLineTests
{
    [Test] public void SimpleArgumentsAreNotQuoted() => Assert.Equal("serve --profile x", CommandLine.Join(["serve", "--profile", "x"]));
    [Test] public void WhitespaceAndQuotesAreQuotedPerArgvRules()
    {
        Assert.Equal("\"a b\"", CommandLine.QuoteArgument("a b"));
        Assert.Equal("\"say \\\"hi\\\"\"", CommandLine.QuoteArgument("say \"hi\""));
        Assert.Equal("\"C:\\My Dir\\\\\"", CommandLine.QuoteArgument(@"C:\My Dir\"));
        Assert.Equal("\"\"", CommandLine.QuoteArgument(""));
    }
    [Test] public void CmdQuotingProtectsMetacharacters()
    {
        Assert.Equal("\"C:\\Build&Run\\dsh.cmd\"", CommandLine.QuoteForCmd(@"C:\Build&Run\dsh.cmd"));
        Assert.Equal("\"a|b\"", CommandLine.QuoteForCmd("a|b"));
        Assert.Equal("\"a^b\"", CommandLine.QuoteForCmd("a^b"));
        Assert.Equal("\"(x)\"", CommandLine.QuoteForCmd("(x)"));
        Assert.Equal("plain-arg_1.0", CommandLine.QuoteForCmd("plain-arg_1.0"));
        Assert.Equal("\"C:\\Dir With Space\\\\\"", CommandLine.QuoteForCmd(@"C:\Dir With Space\"));
    }
    [Test] public void ValuesCmdCannotCarryAreRejected()
    {
        foreach (var bad in new[] { "%PATH%", "a\"b", "a\r\nb", "a\nb", "x\0y", "tab\u0007" })
            Assert.Throws<UnsafeCommandException>(() => CommandLine.QuoteForCmd(bad));
    }
    [Test] public void RejectionMessageDoesNotLeakSecrets()
    {
        SecretRedactor.Register("topsecretvalue%");
        var ex = Assert.Throws<UnsafeCommandException>(() => CommandLine.QuoteForCmd("topsecretvalue%"));
        Assert.DoesNotContain("topsecretvalue", ex.Message);
    }
    [Test] public void CmdArgumentsDisableDelayedExpansionAndWrapInOuterQuotes()
    {
        var a = CommandLine.BuildCmdArguments(@"C:\t\dsh.cmd", ["web"], @"C:\l\o.log", @"C:\l\e.log");
        Assert.Equal("/d /v:off /s /c \"C:\\t\\dsh.cmd web > C:\\l\\o.log 2> C:\\l\\e.log\"", a);
    }
    [Test] public void InjectionAttemptsInArgumentsAreLiteralOrRejected()
    {
        // &, | and > inside a quoted argument are literal to cmd.exe; a quote (which could end the quoting) is rejected.
        Assert.Equal("/d /v:off /s /c \"x.cmd \"a & calc\"\"", CommandLine.BuildCmdArguments("x.cmd", ["a & calc"]));
        Assert.Throws<UnsafeCommandException>(() => CommandLine.BuildCmdArguments("x.cmd", ["a\" & calc & \""]));
        Assert.Throws<UnsafeCommandException>(() => CommandLine.BuildCmdArguments("x.cmd", ["%COMSPEC%"]));
        Assert.Throws<UnsafeCommandException>(() => CommandLine.BuildCmdArguments("x.cmd", ["ok"], "out\".log"));
    }
    [Test] public void BuildProducesCreateProcessCommandLine() =>
        Assert.Equal("\"C:\\a b\\x.exe\" one \"two words\"", CommandLine.Build(@"C:\a b\x.exe", ["one", "two words"]));
}

public class ProcessPlannerTests
{
    private static string Script(TempDir t, string name) => t.File(name, "echo");

    [Test] public void NativeExecutablesRunDirectlyWithArgumentList()
    {
        using var t = new TempDir();
        var plan = ProcessPlanner.Plan(Script(t, "tool.exe"), ["-c", "4096", "a b"]);
        Assert.Equal(InvocationMode.Direct, plan.Mode);
        Assert.Equal(3, plan.ArgumentList.Count);
        Assert.Equal(null, plan.RawArguments);
    }
    [Test] public void BatchFilesAreWrappedInCmdWithValidatedArguments()
    {
        using var t = new TempDir();
        var plan = ProcessPlanner.Plan(Script(t, "dsh.cmd"), ["web"]);
        Assert.Equal(InvocationMode.CmdWrapper, plan.Mode);
        Assert.True(plan.RawArguments!.StartsWith("/d /v:off /s /c "));
        Assert.Throws<UnsafeCommandException>(() => ProcessPlanner.Plan(Script(t, "x.bat"), ["%OS%"]));
    }
    [Test] public void PowerShellScriptsUseConfiguredExecutionPolicy()
    {
        using var t = new TempDir();
        var script = Script(t, "s.ps1");
        ProcessPlanner.Policy = new ProcessPolicy { PowerShellExecutionPolicy = "RemoteSigned" };
        try
        {
            var plan = ProcessPlanner.Plan(script, ["x"]);
            Assert.Equal(InvocationMode.PowerShellScript, plan.Mode);
            Assert.Equal("RemoteSigned", plan.ArgumentList[plan.ArgumentList.ToList().IndexOf("-ExecutionPolicy") + 1]);
            Assert.Equal(script, plan.ArgumentList[plan.ArgumentList.ToList().IndexOf("-File") + 1]);
            ProcessPlanner.Policy = new ProcessPolicy { PowerShellExecutionPolicy = "Default" };
            Assert.False(ProcessPlanner.Plan(script, []).ArgumentList.Contains("-ExecutionPolicy"));
        }
        finally { ProcessPlanner.Policy = new ProcessPolicy(); }
    }
    [Test] public void BypassIsAuditedAsSecurityRelevant()
    {
        using var t = new TempDir(); using var logs = new TempDir();
        LogService.Initialize(logs.Path, LogLevel.Info);
        ProcessPlanner.Audit(ProcessPlanner.Plan(Script(t, "s.ps1"), []), t.Path);
        Assert.Contains("SECURITY: running PowerShell script", File.ReadAllText(Path.Combine(logs.Path, "dsh-supervisor.log")));
    }
    [Test] public void UnsupportedAndRelativeAndMissingExecutablesAreRefused()
    {
        using var t = new TempDir();
        Assert.Throws<UnsafeCommandException>(() => ProcessPlanner.Plan(t.File("x.vbs"), []));
        Assert.Throws<UnsafeCommandException>(() => ProcessPlanner.Plan("tool.exe", []));
        Assert.Throws<FileNotFoundException>(() => ProcessPlanner.Plan(Path.Combine(t.Path, "missing.exe"), []));
        Assert.Throws<UnsafeCommandException>(() => ProcessPlanner.Plan("", []));
    }
    [Test] public void ControlCharactersAndQuotesInExecutablePathAreRefused()
    {
        Assert.Throws<UnsafeCommandException>(() => ProcessPlanner.ValidateExecutable("/tmp/a\".exe"));
        Assert.Throws<UnsafeCommandException>(() => ProcessPlanner.ValidateExecutable("/tmp/a\n.exe"));
    }
    [Test] public void NulInArgumentsIsRefused()
    {
        using var t = new TempDir();
        Assert.Throws<UnsafeCommandException>(() => ProcessPlanner.Plan(Script(t, "a.exe"), ["a\0b"]));
    }
    [Test] public void ScriptsOnNetworkSharesAreRefused()
    {
        Assert.True(ProcessPlanner.IsUncPath(@"\\server\share\x.cmd"));
        Assert.False(ProcessPlanner.IsUncPath(@"C:\x.cmd"));
        Assert.Throws<UnsafeCommandException>(() => ProcessPlanner.ValidateExecutable(@"\\server\share\x.cmd"));
    }
    [Test] public void RedirectedLaunchGoesThroughCmdWithQuotedLogPaths()
    {
        using var t = new TempDir();
        var plan = ProcessPlanner.PlanRedirectedToFiles(Script(t, "dsh.exe"), ["web"], "/tmp/my logs/o.log", "/tmp/my logs/e.log");
        Assert.Equal(InvocationMode.CmdWrapper, plan.Mode);
        Assert.Contains("> \"/tmp/my logs/o.log\" 2> \"/tmp/my logs/e.log\"", plan.RawArguments);
        Assert.Throws<UnsafeCommandException>(() => ProcessPlanner.PlanRedirectedToFiles(Script(t, "dsh.exe"), ["web"], "/tmp/%TEMP%/o.log", "/tmp/e.log"));
    }
    [Test] public void RedirectedBatchFileRunsDirectlyUnderOneCmd()
    {
        using var t = new TempDir();
        var plan = ProcessPlanner.PlanRedirectedToFiles(Script(t, "dsh.cmd"), ["web"], "/tmp/o.log", "/tmp/e.log");
        Assert.Equal(1, plan.RawArguments!.Split("/c").Length - 1);
    }
    [Test] public void DisplayCommandLineRedactsApiKeys()
    {
        using var t = new TempDir();
        var plan = ProcessPlanner.Plan(Script(t, "llama-server.exe"), ["--api-key", "topsecret", "-c", "4096"]);
        Assert.DoesNotContain("topsecret", plan.DisplayCommandLine);
        Assert.Contains("--api-key ***", plan.DisplayCommandLine);
    }
    [Test] public void StartInfoUsesRawArgumentsOnlyForCmdWrapper()
    {
        using var t = new TempDir();
        var direct = ProcessTools.CreateStartInfo(ProcessPlanner.Plan(Script(t, "a.exe"), ["x y"]), t.Path, null, true);
        Assert.Equal("x y", direct.ArgumentList[0]); Assert.Equal("", direct.Arguments);
        var wrapped = ProcessTools.CreateStartInfo(ProcessPlanner.Plan(Script(t, "a.cmd"), ["x"]), t.Path, new Dictionary<string, string> { ["K"] = "V" }, false);
        Assert.True(wrapped.Arguments.StartsWith("/d")); Assert.Equal("V", wrapped.Environment["K"]);
    }
    // Real-process tests relax the extension whitelist (restored by the runner's reset below).
    [Test] public async Task CaptureRunsRealProcessAndReturnsOutput()
    {
        if (OperatingSystem.IsWindows()) return;
        ProcessPlanner.EnforceExtensionWhitelist = false;
        var r = await ProcessTools.RunCaptureAsync("/bin/echo", ["hello world"]);
        Assert.Equal(0, r.ExitCode); Assert.Equal("hello world", r.Stdout.Trim());
    }
    [Test] public async Task CaptureTimeoutKillsProcessAndThrowsTimeout()
    {
        if (OperatingSystem.IsWindows()) return;
        ProcessPlanner.EnforceExtensionWhitelist = false;
        await Assert.ThrowsAsync<TimeoutException>(() => ProcessTools.RunCaptureAsync("/bin/sleep", ["30"], timeout: TimeSpan.FromMilliseconds(300)));
    }
    [Test] public async Task CaptureCancellationPropagates()
    {
        if (OperatingSystem.IsWindows()) return;
        ProcessPlanner.EnforceExtensionWhitelist = false;
        using var cts = new CancellationTokenSource(200);
        await Assert.ThrowsAsync<OperationCanceledException>(() => ProcessTools.RunCaptureAsync("/bin/sleep", ["30"], ct: cts.Token));
    }
    [Test] public async Task LoggedProcessWritesRedactedOutputToFiles()
    {
        if (OperatingSystem.IsWindows()) return;
        ProcessPlanner.EnforceExtensionWhitelist = false;
        using var t = new TempDir();
        SecretRedactor.Register("zzsecretzz");
        using var lp = ProcessTools.StartLogged("/bin/sh", ["-c", "echo out zzsecretzz; echo err zzsecretzz 1>&2"], t.Path, null, Path.Combine(t.Path, "o.log"), Path.Combine(t.Path, "e.log"));
        await lp.Process.WaitForExitAsync(); await Task.Delay(200);
        Assert.Contains("out ***", File.ReadAllText(lp.StdoutPath)); Assert.Contains("err ***", File.ReadAllText(lp.StderrPath));
    }
    [Test] public void FindOnPathLocatesCommandsAndIgnoresBadEntries()
    {
        using var t = new TempDir();
        var exe = t.File("bin/mytool.exe");
        var path = string.Join(Path.PathSeparator, "bad\0dir", Path.Combine(t.Path, "bin"));
        Assert.Equal(exe, ProcessTools.FindOnPathInPath("mytool", path, ".exe"));
        Assert.Equal(null, ProcessTools.FindOnPathInPath("nothing", path, ".exe"));
    }
}

public class ProcessTreeTests
{
    [Test] public void DescendantsWalksTheWholeSubtree()
    {
        var parents = new Dictionary<int, int> { [10] = 1, [11] = 10, [12] = 10, [13] = 11, [14] = 99, [15] = 13 };
        var d = ProcessTree.Descendants(10, parents).OrderBy(x => x).ToList();
        Assert.Equal("11,12,13,15", string.Join(",", d));
    }
    [Test] public void DescendantsToleratesCyclesAndSelfParents()
    {
        var parents = new Dictionary<int, int> { [10] = 10, [11] = 12, [12] = 11, [13] = 10 };
        Assert.Equal("13", string.Join(",", ProcessTree.Descendants(10, parents)));
        Assert.Equal(0, ProcessTree.Descendants(11, new Dictionary<int, int> { [11] = 12, [12] = 11 }.Where(_ => false).ToDictionary(k => k.Key, k => k.Value)).Count);
    }
    [Test] public void IdentityDetectsLiveAndRecycledProcesses()
    {
        var me = ProcessIdentity.TryCapture(Environment.ProcessId)!.Value;
        Assert.True(me.IsAlive());
        Assert.False((me with { StartTimeUtc = me.StartTimeUtc.AddHours(-5) }).IsAlive(), "same PID, different start time = a different process");
        Assert.False(new ProcessIdentity(int.MaxValue - 7, DateTime.UtcNow, "none").IsAlive());
    }
}
