using System.Diagnostics;
namespace DSHLauncher.Tests;

public class StartupPipelineTests
{
    private static StageDefinition Stage(StartupStage s, Func<CancellationToken, Task>? run = null, Func<string?>? entry = null, Func<string?>? success = null, TimeSpan? timeout = null) =>
        new() { Stage = s, Run = run ?? (_ => Task.CompletedTask), EntryCondition = entry, SuccessCondition = success, Timeout = timeout };

    [Test] public async Task StagesRunInOrderAndRecordHistory()
    {
        var order = new List<StartupStage>();
        var p = new StartupPipeline();
        foreach (var s in new[] { StartupStage.Initialising, StartupStage.Validating, StartupStage.Ready })
        { var captured = s; p.Add(Stage(s, _ => { order.Add(captured); return Task.CompletedTask; })); }
        await p.RunAsync(CancellationToken.None);
        Assert.Equal("Initialising,Validating,Ready", string.Join(",", order));
        Assert.Equal(3, p.History.Count); Assert.True(p.History.All(h => h.Succeeded));
    }

    [Test] public async Task FailureRollsBackNewestFirstAndNamesTheStage()
    {
        var undo = new List<string>();
        var p = new StartupPipeline();
        p.RegisterRollback("first", () => { undo.Add("first"); return Task.CompletedTask; });
        p.Add(Stage(StartupStage.StartingDependencies, _ => { p.RegisterRollback("searxng", () => { undo.Add("searxng"); return Task.CompletedTask; }); return Task.CompletedTask; }));
        p.Add(Stage(StartupStage.StartingDsh, _ => throw new InvalidOperationException("dsh exploded")));
        var ex = await Assert.ThrowsAsync<StartupFailedException>(() => p.RunAsync(CancellationToken.None));
        Assert.Equal(StartupStage.StartingDsh, ex.Stage);
        Assert.Contains("STARTING_DSH", ex.Message); Assert.Contains("dsh exploded", ex.Message);
        Assert.Equal("searxng,first", string.Join(",", undo), "newest compensation must run first");
        Assert.Equal(2, ex.RollbackReport.Count);
    }

    [Test] public async Task SuccessDiscardsRollbackSteps()
    {
        var undone = false;
        var p = new StartupPipeline();
        p.RegisterRollback("x", () => { undone = true; return Task.CompletedTask; });
        p.Add(Stage(StartupStage.Ready));
        await p.RunAsync(CancellationToken.None);
        Assert.False(undone);
        Assert.Equal(0, (await p.RollbackAsync()).Count);
    }

    [Test] public async Task OneFailingRollbackStepDoesNotStopTheOthers()
    {
        var ran = new List<string>();
        var p = new StartupPipeline();
        p.RegisterRollback("a", () => { ran.Add("a"); return Task.CompletedTask; });
        p.RegisterRollback("bad", () => throw new IOException("cannot"));
        p.RegisterRollback("c", () => { ran.Add("c"); return Task.CompletedTask; });
        p.Add(Stage(StartupStage.Validating, _ => throw new Exception("boom")));
        var ex = await Assert.ThrowsAsync<StartupFailedException>(() => p.RunAsync(CancellationToken.None));
        Assert.Equal("c,a", string.Join(",", ran));
        Assert.True(ex.RollbackReport.Any(r => r.StartsWith("bad: failed")));
    }

    [Test] public async Task StageTimeoutIsReportedAsFailureNotCancellation()
    {
        var p = new StartupPipeline();
        p.Add(Stage(StartupStage.VerifyingInference, async ct => await Task.Delay(Timeout.Infinite, ct), timeout: TimeSpan.FromMilliseconds(150)));
        var ex = await Assert.ThrowsAsync<StartupFailedException>(() => p.RunAsync(CancellationToken.None));
        Assert.Contains("did not complete within", ex.Message);
        Assert.Equal(StartupStage.VerifyingInference, ex.Stage);
    }

    [Test] public async Task UserCancellationRollsBackAndRethrowsCancellation()
    {
        var undone = false;
        using var cts = new CancellationTokenSource();
        var p = new StartupPipeline();
        p.RegisterRollback("x", () => { undone = true; return Task.CompletedTask; });
        p.Add(Stage(StartupStage.StartingInference, async ct => { cts.Cancel(); await Task.Delay(Timeout.Infinite, ct); }));
        await Assert.ThrowsAsync<OperationCanceledException>(() => p.RunAsync(cts.Token));
        Assert.True(undone);
    }

    [Test] public async Task EntryConditionBlocksStageAndIsExplained()
    {
        var ran = false;
        var p = new StartupPipeline();
        p.Add(Stage(StartupStage.StartingDsh, _ => { ran = true; return Task.CompletedTask; }, entry: () => "inference is not verified"));
        var ex = await Assert.ThrowsAsync<StartupFailedException>(() => p.RunAsync(CancellationToken.None));
        Assert.False(ran); Assert.Contains("inference is not verified", ex.Message);
    }

    [Test] public async Task SuccessConditionFailureFailsTheStage()
    {
        var p = new StartupPipeline();
        p.Add(Stage(StartupStage.VerifyingDsh, success: () => "DSH is no longer running"));
        var ex = await Assert.ThrowsAsync<StartupFailedException>(() => p.RunAsync(CancellationToken.None));
        Assert.Contains("Success condition not met", ex.Message);
    }

    [Test] public async Task DiagnosticsAreCapturedBeforeRollbackAndFailuresInProviderAreContained()
    {
        var p = new StartupPipeline(_ => throw new InvalidOperationException("provider broke"));
        p.Add(Stage(StartupStage.Validating, _ => throw new Exception("x")));
        var ex = await Assert.ThrowsAsync<StartupFailedException>(() => p.RunAsync(CancellationToken.None));
        Assert.Contains("diagnostics unavailable", ex.Diagnostics);
    }

    [Test] public void StageNamesMatchTheDocumentedSequence()
    {
        var names = Enum.GetValues<StartupStage>().Select(StartupStageNames.Display);
        Assert.Equal("INITIALISING,VALIDATING,STARTING_DEPENDENCIES,STARTING_INFERENCE,VERIFYING_INFERENCE,STARTING_DSH,VERIFYING_DSH,READY", string.Join(",", names));
    }
}

public class ShutdownCoordinatorTests
{
    [Test] public async Task StepsRunByPhaseRegardlessOfRegistrationOrder()
    {
        var order = new List<string>();
        var s = new ShutdownCoordinator();
        s.AddStep(ShutdownPhase.ReleaseHandles, "release", () => order.Add("release"));
        s.AddStep(ShutdownPhase.StopMonitoring, "timers", () => order.Add("timers"));
        s.AddStep(ShutdownPhase.RequestGracefulTermination, "stop", () => order.Add("stop"));
        s.AddStep(ShutdownPhase.DetachUiHandlers, "detach", () => order.Add("detach"));
        s.AddStep(ShutdownPhase.FlushLogs, "flush", () => order.Add("flush"));
        await s.RunAsync("test");
        Assert.Equal("timers,detach,stop,flush,release", string.Join(",", order));
    }

    [Test] public async Task ShutdownIsIdempotentEvenWhenCalledConcurrently()
    {
        var count = 0;
        var s = new ShutdownCoordinator();
        s.AddStep(ShutdownPhase.RequestGracefulTermination, "stop", async _ => { Interlocked.Increment(ref count); await Task.Delay(100); });
        var tasks = Enumerable.Range(0, 20).Select(_ => Task.Run(() => s.RunAsync("x"))).ToArray();
        await Task.WhenAll(tasks);
        await s.RunAsync("again");
        Assert.Equal(1, count);
    }

    [Test] public async Task IsShuttingDownBecomesTrueImmediately()
    {
        var gate = new TaskCompletionSource();
        var s = new ShutdownCoordinator();
        s.AddStep(ShutdownPhase.RequestGracefulTermination, "slow", _ => gate.Task);
        Assert.False(s.IsShuttingDown);
        var run = s.RunAsync("x");
        Assert.True(s.IsShuttingDown);
        gate.SetResult(); await run;
        Assert.Equal(ShutdownState.Completed, s.State);
        Assert.True(s.CurrentPhase is null);
    }

    [Test] public async Task FailingStepDoesNotPreventLaterStepsAndIsReported()
    {
        var released = false;
        var s = new ShutdownCoordinator();
        s.AddStep(ShutdownPhase.RequestGracefulTermination, "bad", () => throw new IOException("nope"));
        s.AddStep(ShutdownPhase.ReleaseHandles, "release", () => released = true);
        await s.RunAsync("x");
        Assert.True(released);
        Assert.True(s.Report.Any(r => r.Contains("FAILED")));
        Assert.Equal(ShutdownState.CompletedWithErrors, s.State);
        Assert.True(s.HasFailures);
    }

    [Test] public void BlockingRunCompletesBeforeReturning()
    {
        var done = false;
        var s = new ShutdownCoordinator();
        s.AddStep(ShutdownPhase.RequestGracefulTermination, "stop", async _ => { await Task.Delay(150); done = true; });
        s.RunBlocking("x");
        Assert.True(done);
    }

    [Test] public void BlockingRunDoesNotReturnAtDiagnosticTimeoutWhileCleanupIsActive()
    {
        var done = false;
        var s = new ShutdownCoordinator();
        s.AddStep(ShutdownPhase.RequestGracefulTermination, "slow", async _ => { await Task.Delay(120); done = true; });
        s.RunBlocking("timeout-test", TimeSpan.FromMilliseconds(10));
        Assert.True(done);
        Assert.Equal(ShutdownState.Completed, s.State);
    }
}

public class ProcessSupervisorTests
{
    private static Process Sleeper(int seconds = 60)
    {
        ProcessPlanner.EnforceExtensionWhitelist = false;
        var p = Process.Start(new ProcessStartInfo("/bin/sleep", seconds.ToString()) { UseShellExecute = false })!;
        return p;
    }

    [Test] public async Task OwnedProcessesAreStoppedAndExternalOnesAreNever()
    {
        if (OperatingSystem.IsWindows()) return;
        using var sup = new ProcessSupervisor(TimeSpan.FromSeconds(2));
        var owned = Sleeper(); var external = Sleeper();
        try
        {
            var mo = sup.RegisterOwned("inference", owned, "/bin/sleep", ProcessLifetime.StopOnLauncherExit, true);
            var me = sup.RegisterExternal("strata", external.Id, "/bin/sleep");
            Assert.False(await sup.StopAsync(me, "test"), "external processes must be refused");
            Assert.False(external.HasExited, "external process must survive");
            Assert.True(await sup.StopAsync(mo, "test"));
            owned.WaitForExit(3000);
            Assert.True(owned.HasExited);
            Assert.Equal(ManagedStatus.Exited, mo.Status);
        }
        finally { try { owned.Kill(); } catch { } try { external.Kill(); } catch { } }
    }


    [Test] public async Task ConcurrentStopRequestsAreSerializedAndOnlyCompleteAfterExit()
    {
        if (OperatingSystem.IsWindows()) return;
        using var sup = new ProcessSupervisor(TimeSpan.FromSeconds(2));
        var child = Sleeper();
        try
        {
            var managed = sup.RegisterOwned("inference", child, "/bin/sleep", ProcessLifetime.StopOnLauncherExit, true);
            var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => sup.StopAsync(managed, "concurrency test")));
            Assert.True(results.All(x => x));
            Assert.True(child.HasExited);
            Assert.Equal(ManagedStatus.Exited, managed.Status);
        }
        finally { try { if (!child.HasExited) child.Kill(); } catch { } }
    }

    [Test] public async Task ShutdownStopsOwnedButLeavesSurvivorsAndExternals()
    {
        if (OperatingSystem.IsWindows()) return;
        using var sup = new ProcessSupervisor(TimeSpan.FromSeconds(2));
        Process a = Sleeper(), dsh = Sleeper(), ext = Sleeper();
        try
        {
            sup.RegisterOwned("inference", a, "sleep", ProcessLifetime.StopOnLauncherExit, true);
            sup.RegisterOwned("dsh", dsh, "sleep", ProcessLifetime.SurviveLauncherExit, true);
            sup.RegisterExternal("other", ext.Id, "sleep");
            await sup.StopOwnedForShutdownAsync();
            a.WaitForExit(3000);
            Assert.True(a.HasExited, "inference (StopOnLauncherExit) must be stopped");
            Assert.False(dsh.HasExited, "DSH must survive the launcher");
            Assert.False(ext.HasExited, "external process must survive");
        }
        finally { foreach (var p in new[] { a, dsh, ext }) try { p.Kill(); } catch { } }
    }

    [Test] public async Task FailedStartupStopsOnlyFlaggedProcesses()
    {
        if (OperatingSystem.IsWindows()) return;
        using var sup = new ProcessSupervisor(TimeSpan.FromSeconds(2));
        Process flagged = Sleeper(), unflagged = Sleeper();
        try
        {
            sup.RegisterOwned("inference", flagged, "sleep", ProcessLifetime.StopOnLauncherExit, stopOnStartupFailure: true);
            sup.RegisterOwned("helper", unflagged, "sleep", ProcessLifetime.SurviveLauncherExit, stopOnStartupFailure: false);
            await sup.StopForFailedStartupAsync();
            flagged.WaitForExit(3000);
            Assert.True(flagged.HasExited); Assert.False(unflagged.HasExited);
        }
        finally { foreach (var p in new[] { flagged, unflagged }) try { p.Kill(); } catch { } }
    }

    [Test] public async Task UnexpectedExitIsDetectedWithExitCodeAndEventRaised()
    {
        if (OperatingSystem.IsWindows()) return;
        ProcessPlanner.EnforceExtensionWhitelist = false;
        using var sup = new ProcessSupervisor(TimeSpan.FromSeconds(2));
        var p = Process.Start(new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", "exit 7" }, UseShellExecute = false })!;
        var m = sup.RegisterOwned("inference", p, "sh", ProcessLifetime.StopOnLauncherExit, true);
        ManagedProcess? seen = null; sup.ProcessExited += x => seen = x;
        p.WaitForExit();
        await Task.Delay(100);
        sup.Refresh();
        Assert.True(seen == m); Assert.Equal(7, m.ExitCode); Assert.Equal(ManagedStatus.Failed, m.Status);
        sup.Refresh();   // must not raise twice
    }

    [Test] public async Task StopIsIdempotent()
    {
        if (OperatingSystem.IsWindows()) return;
        using var sup = new ProcessSupervisor(TimeSpan.FromSeconds(2));
        var p = Sleeper();
        var m = sup.RegisterOwned("x", p, "sleep", ProcessLifetime.StopOnLauncherExit, true);
        Assert.True(await sup.StopAsync(m, "a")); Assert.True(await sup.StopAsync(m, "b"));
        sup.ReleaseHandles(); sup.ReleaseHandles();
    }

    [Test] public async Task StopCancelsTheProcessToken()
    {
        if (OperatingSystem.IsWindows()) return;
        using var sup = new ProcessSupervisor(TimeSpan.FromSeconds(2));
        var p = Sleeper();
        var m = sup.RegisterOwned("x", p, "sleep", ProcessLifetime.StopOnLauncherExit, true);
        await sup.StopAsync(m, "t");
        Assert.True(m.Cancellation.IsCancellationRequested);
    }

    [Test] public async Task ActiveSessionFileTracksOwnedProcessesAndIsRemovedOnRelease()
    {
        if (OperatingSystem.IsWindows()) return;
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "state", "active.json");
        using var sup = new ProcessSupervisor(TimeSpan.FromSeconds(2), file);
        var p = Sleeper();
        try
        {
            sup.RegisterOwned("inference", p, "sleep", ProcessLifetime.StopOnLauncherExit, true);
            Assert.True(File.Exists(file));
            await sup.StopOwnedForShutdownAsync(); sup.ReleaseHandles();
            Assert.False(File.Exists(file));
        }
        finally { try { p.Kill(); } catch { } }
    }

    [Test] public void StaleProcessesFromACrashedLauncherAreFoundAndTerminated()
    {
        if (OperatingSystem.IsWindows()) return;
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "active.json");
        var orphan = Sleeper();
        try
        {
            var id = ProcessIdentity.TryCapture(orphan.Id)!.Value;
            // A record written by a launcher whose own PID no longer exists.
            var record = new ProcessSupervisor.ActiveSessionRecord(int.MaxValue - 11, DateTime.UtcNow.AddHours(-1),
                [new ProcessSupervisor.ActiveProcessRecord("inference", id.Pid, id.StartTimeUtc, id.Name)]);
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(record));
            var stale = OrphanRecovery.FindStaleProcesses(file);
            Assert.Equal(1, stale.Count);
            Assert.Equal(1, OrphanRecovery.TerminateStale(stale, file));
            orphan.WaitForExit(3000);
            Assert.True(orphan.HasExited); Assert.False(File.Exists(file));
        }
        finally { try { orphan.Kill(); } catch { } }
    }

    [Test] public void LiveLauncherSessionIsNotTreatedAsStale()
    {
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "active.json");
        var me = ProcessIdentity.TryCapture(Environment.ProcessId)!.Value;
        var other = new ProcessSupervisor.ActiveSessionRecord(Environment.ProcessId, me.StartTimeUtc, [new("x", Environment.ProcessId, me.StartTimeUtc, "x")]);
        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(other));
        Assert.Equal(0, OrphanRecovery.FindStaleProcesses(file).Count);
    }

    [Test] public void RecycledPidIsNeverKilled()
    {
        var me = ProcessIdentity.TryCapture(Environment.ProcessId)!.Value;
        var wrongStart = me with { StartTimeUtc = me.StartTimeUtc.AddDays(-3) };
        Assert.False(wrongStart.TryKill());      // would otherwise kill the test runner
    }
}

public class EngineRegistryTests
{
    [Test] public void BothBuiltInEnginesAreRegisteredAndCreateWorkingInstances()
    {
        Assert.Equal(2, EngineRegistry.All.Count);
        Assert.Equal(InferenceEngine.LlamaCpp, EngineRegistry.Create(InferenceEngine.LlamaCpp).Id);
        Assert.Equal(InferenceEngine.Strata, EngineRegistry.Create(InferenceEngine.Strata).Id);
        Assert.True(EngineRegistry.Create(InferenceEngine.Strata).Capabilities.HasEmbeddedMonitor);
        Assert.False(EngineRegistry.Create(InferenceEngine.LlamaCpp).Capabilities.HasEmbeddedMonitor);
    }
    [Test] public void EachCreateReturnsAFreshInstance() =>
        Assert.False(ReferenceEquals(EngineRegistry.Create(InferenceEngine.LlamaCpp), EngineRegistry.Create(InferenceEngine.LlamaCpp)));
}

public class LlamaEngineValidationTests
{
    private static (EngineContext ctx, TempDir dir) Context(Action<LauncherOptions>? tweak = null, string args = "-c\n4096", Dictionary<string, string>? env = null)
    {
        var dir = new TempDir();
        var paths = AppPaths.Resolve(dir.Path, "/app"); paths.EnsureCreated();
        var exe = dir.File("llama/llama-server.exe", "x"); var model = dir.File("m/model.gguf", "GGUF");
        var options = new LauncherOptions { Paths = paths, LlamaServer = exe, LlamaDirectory = Path.GetDirectoryName(exe)!, ModelDirectory = Path.GetDirectoryName(model)! };
        tweak?.Invoke(options);
        var ctx = new EngineContext
        {
            Options = options, Supervisor = new ProcessSupervisor(TimeSpan.FromSeconds(1)), Status = _ => { },
            Environment = env ?? new Dictionary<string, string>(),
            Request = new LaunchRequest { Engine = InferenceEngine.LlamaCpp, ModelPath = model, ModelId = "model", ModelAlias = "model", ServerArgumentsText = args }
        };
        return (ctx, dir);
    }

    [Test] public async Task ValidLoopbackConfigurationPasses()
    {
        var (ctx, dir) = Context(); using var _ = dir;
        await new LlamaEngine().ValidateAsync(ctx, CancellationToken.None);
    }
    [Test] public async Task WildcardBindWithoutOptInIsBlockedBeforeAnythingStarts()
    {
        var (ctx, dir) = Context(o => o.LlamaHostAddress = "0.0.0.0"); using var _ = dir;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new LlamaEngine().ValidateAsync(ctx, CancellationToken.None));
        Assert.Contains("AllowNetworkExposure", ex.Message);
        Assert.Equal(0, ctx.Supervisor.Snapshot().Count);
    }
    [Test] public async Task ExposedWithoutKeyIsBlockedAndWithKeyArgumentAllowed()
    {
        var (ctx, dir) = Context(o => { o.LlamaHostAddress = "0.0.0.0"; o.AllowNetworkExposure = true; }); using var _ = dir;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new LlamaEngine().ValidateAsync(ctx, CancellationToken.None));
        var (ctx2, dir2) = Context(o => { o.LlamaHostAddress = "0.0.0.0"; o.AllowNetworkExposure = true; }, "--api-key\nkeyvalue123"); using var _2 = dir2;
        await new LlamaEngine().ValidateAsync(ctx2, CancellationToken.None);
    }
    [Test] public async Task MissingModelAndMissingServerAreReported()
    {
        var (ctx, dir) = Context(); using var _ = dir;
        File.Delete(ctx.Request.ModelPath);
        await Assert.ThrowsAsync<FileNotFoundException>(() => new LlamaEngine().ValidateAsync(ctx, CancellationToken.None));
        var (ctx2, dir2) = Context(o => o.LlamaServer = Path.Combine(o.LlamaDirectory, "nope.exe")); using var _2 = dir2;
        await Assert.ThrowsAsync<FileNotFoundException>(() => new LlamaEngine().ValidateAsync(ctx2, CancellationToken.None));
    }
    [Test] public async Task SecretReferencesInArgumentsAreResolvedAndNeverLogged()
    {
        var (ctx, dir) = Context(o => { o.LlamaHostAddress = "0.0.0.0"; o.AllowNetworkExposure = true; }, "--api-key\nsecret:LLAMA"); using var _ = dir;
        var store = new SecretStore(Path.Combine(dir.Path, "s.dat"), new FakeProtector()); store.Set("LLAMA", "resolved-key-9999");
        var withSecrets = new EngineContext { Options = ctx.Options, Request = ctx.Request, Supervisor = ctx.Supervisor, Status = _ => { }, Environment = ctx.Environment, Secrets = store };
        LogService.Initialize(ctx.Options.Paths.LogsDirectory, LogLevel.Debug);
        await new LlamaEngine().ValidateAsync(withSecrets, CancellationToken.None);
        Assert.DoesNotContain("resolved-key-9999", File.ReadAllText(LogService.SupervisorLogPath));
    }
}
