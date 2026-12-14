namespace DSHLauncher;

internal static class Program
{
    private static readonly Logger Log = LogService.For("launcher");
    private const string MutexName = "Local\\DSHLlamaSearxngSupervisor";
    private static Mutex? _mutex;
    private static bool _mutexOwned;

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            Log.Error("Unhandled UI exception", e.Exception);
            MessageBox.Show(SecretRedactor.Redact(e.Exception.Message), "DSH Launcher error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) Log.Error("Unhandled application exception", ex);
        };

        LauncherPaths? paths = null;
        try
        {
            _mutex = new Mutex(false, MutexName);
            try { _mutexOwned = _mutex.WaitOne(0, false); }
            catch (AbandonedMutexException) { _mutexOwned = true; }
            if (!_mutexOwned)
            {
                MessageBox.Show("Another DSH multi-engine launcher/supervisor is already running.", "Already running", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // One resolution of every launcher path, done once and passed down. Nothing below rebuilds a path on its own.
            paths = AppPaths.Initialize();
            AppPaths.Migrate(paths, AppContext.BaseDirectory);
            var options = AppPaths.LoadOptions(paths);
            UiTheme.KeepOnTop = options.KeepWindowsOnTop;
            LogService.Initialize(options);
            ProcessTools.ConfigurePolicy(options);
            Log.Info("Launcher paths:" + Environment.NewLine + paths.Describe());
            if (paths.LogsAreOutsideRoot) Log.Info($"Logs are written outside the data folder (LogDirectory): {paths.LogsDirectory}");

            if (args.Any(a => a.Equals("--restore-settings-only", StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show("There are no launcher-managed DSH settings to restore.", "DSH Launcher", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            RecoverFromPreviousCrash(paths);
            RunLauncher(options);
        }
        catch (Exception ex)
        {
            // Make sure a startup failure is recorded even if it happened before logging was configured.
            if (string.IsNullOrEmpty(LogService.SupervisorLogPath) && paths != null)
                try { LogService.Initialize(paths.LogsDirectory, LogLevel.Info); } catch { }
            Log.Error("Fatal error", ex);
            MessageBox.Show(SecretRedactor.Redact(ex.Message), "DSH Launcher error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (_mutexOwned && _mutex != null)
            {
                try { _mutex.ReleaseMutex(); } catch { }
            }
            _mutex?.Dispose();
        }
    }

    /// <summary>If a previous launcher died without cleaning up, offer to terminate the processes it left behind.</summary>
    private static void RecoverFromPreviousCrash(LauncherPaths paths)
    {
        var stale = OrphanRecovery.FindStaleProcesses(paths.ActiveSessionFile);
        if (stale.Count == 0) { OrphanRecovery.Discard(paths.ActiveSessionFile); return; }
        var list = string.Join("\r\n", stale.Select(p => $"  {p.Name} (PID {p.Pid})"));
        var answer = MessageBox.Show(
            $"A previous launcher session ended unexpectedly and left these processes running:\r\n\r\n{list}\r\n\r\nStop them now? (They would otherwise keep using the GPU.)",
            "Leftover processes", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (answer == DialogResult.Yes) OrphanRecovery.TerminateStale(stale, paths.ActiveSessionFile);
        else OrphanRecovery.Discard(paths.ActiveSessionFile);
    }

    private static void RunLauncher(LauncherOptions options)
    {
        var paths = options.Paths;
        var state = ConfigStore.LoadState(paths.StateFile);
        state.RecentFolders ??= [];
        state.LastModel ??= "";
        state.LastStrataProfile ??= "";
        state.RecentFolders = state.RecentFolders.Where(x => !string.IsNullOrWhiteSpace(x) && Directory.Exists(x)).Distinct(StringComparer.OrdinalIgnoreCase).Take(options.RecentFolderLimit).ToList();

        var secrets = SecretStore.Open(paths);
        var library = new ModelLibrary(paths.ModelCacheFile);
        var profileStore = new LaunchProfileStore(paths.ProfilesDirectory);
        var preferred = Enum.TryParse<InferenceEngine>(state.LastEngine, out var lastEngine) ? lastEngine : InferenceEngine.LlamaCpp;

        InferenceEngine engine;
        selectEngine:
        using (var enginePicker = new EngineSelectionForm(options, preferred))
        {
            if (enginePicker.ShowDialog() != DialogResult.OK) { Log.Info("Launch cancelled at engine selection."); return; }
            engine = enginePicker.SelectedEngine;
            preferred = engine;
        }

        var llamaArgsText = "";
        var strataArgsText = "";
        var dshEnvText = ConfigStore.ReadOrCreate(paths.DshEnvFile, LauncherOptions.DefaultDshEnvironment);
        if (engine == InferenceEngine.LlamaCpp) llamaArgsText = ConfigStore.UpgradeLegacyLlamaArguments(paths.LlamaArgsFile);
        else strataArgsText = ConfigStore.UpgradeLegacyStrataArguments(paths.StrataArgsFile);

        var strataProfiles = engine == InferenceEngine.Strata ? StrataProfileStore.Discover(options) : new List<StrataProfileChoice>();
        if (engine == InferenceEngine.Strata && strataProfiles.Count == 0)
        {
            var profileDirectory = StrataProfileStore.ResolveDirectory(options);
            throw new FileNotFoundException($"The Strata CLI did not report any valid saved profiles from:\r\n{profileDirectory}\r\n\r\nCreate or save a valid serving profile in Strata first. You can also use `strata profile create` from a terminal.");
        }
        var pickerLastModel = state.LastModel;
        LaunchProfile? appliedProfile = null;

        LaunchRequest? selected = null;
        while (true)
        {
            if (engine == InferenceEngine.LlamaCpp && !Directory.Exists(options.ModelDirectory))
            {
                var pick = MessageBox.Show($"Model directory was not found:\r\n{options.ModelDirectory}\r\n\r\nWould you like to select your GGUF models folder now?", "Select GGUF Models Folder", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (pick != DialogResult.Yes) goto selectEngine;
                using var fbd = new FolderBrowserDialog { Description = "Select the folder containing your .gguf models", ShowNewFolderButton = true };
                if (fbd.ShowDialog() != DialogResult.OK || !Directory.Exists(fbd.SelectedPath)) goto selectEngine;
                options.ModelDirectory = fbd.SelectedPath;
                try { AppPaths.SaveOptions(options); }
                catch (Exception ex) { Log.Error("Could not save the model directory to launcher-config.json", ex); }
            }

            // Models are discovered inside the form (asynchronously, cancellable, with progress), not before it opens.
            using var launcher = new LaunchConfigurationForm(options, engine, library, profileStore, pickerLastModel, strataProfiles, state.LastStrataProfile,
                state.RecentFolders, selected?.Workspace, selected?.ForceRestart ?? false, selected?.UpdateDsh ?? false, selected?.SkipSearxng ?? state.SkipSearxng);
            var launcherResult = launcher.ShowDialog();
            if (launcherResult == DialogResult.Retry) goto selectEngine;
            if (launcherResult != DialogResult.OK || launcher.Request == null)
            {
                Log.Info("Launch cancelled at model/workspace selection."); return;
            }
            selected = launcher.Request;
            state.SkipSearxng = selected.SkipSearxng;
            state.LastEngine = engine.ToString();
            if (engine == InferenceEngine.LlamaCpp) pickerLastModel = Path.GetRelativePath(options.ModelDirectory, selected.ModelPath);
            else state.LastStrataProfile = selected.StrataProfileName;

            // A launch profile's arguments replace the saved ones for this launch, once, so later edits are not overwritten on "Back".
            if (launcher.LoadedProfile != null && !ReferenceEquals(launcher.LoadedProfile, appliedProfile) && launcher.LoadedProfile.ServerArguments.Length > 0)
            {
                if (engine == InferenceEngine.LlamaCpp) llamaArgsText = launcher.LoadedProfile.ServerArguments; else strataArgsText = launcher.LoadedProfile.ServerArguments;
                appliedProfile = launcher.LoadedProfile;
                Log.Info($"Applied launch profile '{appliedProfile.Name}'.");
            }

            // Persist the selection immediately, even if the user subsequently cancels settings.
            if (engine == InferenceEngine.LlamaCpp) state.LastModel = pickerLastModel;
            if (!string.IsNullOrWhiteSpace(selected.Workspace))
            {
                state.RecentFolders.RemoveAll(x => x.Equals(selected.Workspace, StringComparison.OrdinalIgnoreCase));
                state.RecentFolders.Insert(0, selected.Workspace);
                state.RecentFolders = state.RecentFolders.Take(options.RecentFolderLimit).ToList();
            }
            ConfigStore.SaveState(paths.StateFile, state);

            var argsText = engine == InferenceEngine.LlamaCpp ? llamaArgsText : strataArgsText;
            var argsPath = engine == InferenceEngine.LlamaCpp ? paths.LlamaArgsFile : paths.StrataArgsFile;
            var current = selected;
            using var settings = new LaunchSettingsForm(engine == InferenceEngine.LlamaCpp ? "llama-server" : "Strata serve", argsText, dshEnvText, argsPath, paths.DshEnvFile,
                secrets, saveProfile: (name, args) => profileStore.Save(new LaunchProfile
                {
                    Name = name, Engine = engine.ToString(),
                    ModelRelativePath = current.ModelPath.Length > 0 ? Path.GetRelativePath(options.ModelDirectory, current.ModelPath) : "",
                    StrataProfileName = current.StrataProfileName, ServerArguments = args, Workspace = current.Workspace,
                    SkipSearxng = current.SkipSearxng, UpdateDsh = current.UpdateDsh
                }), isLlama: engine == InferenceEngine.LlamaCpp, options: options);
            var settingsResult = settings.ShowDialog();
            llamaArgsText = engine == InferenceEngine.LlamaCpp ? settings.ServerArgumentsText : llamaArgsText;
            strataArgsText = engine == InferenceEngine.Strata ? settings.ServerArgumentsText : strataArgsText;
            dshEnvText = settings.DshEnvironmentText;
            if (settingsResult == DialogResult.Retry) continue;
            if (settingsResult != DialogResult.OK) { Log.Info("Launch cancelled from settings."); return; }

            var extraEnv = TextParsing.ParseEnvironment(dshEnvText);
            var serverArgs = engine == InferenceEngine.LlamaCpp ? llamaArgsText : strataArgsText;
            var tokens = TextParsing.ParseArguments(serverArgs);
            if (engine == InferenceEngine.LlamaCpp)
            {
                foreach (var warning in TextParsing.ValidateLlamaArguments(tokens, options)) Log.Warn(warning);
            }
            else _ = TextParsing.PrepareStrataProfileArguments(tokens);

            if (options.CheckResourcesBeforeLaunch && !ConfirmResources(options)) continue;

            selected = new LaunchRequest
            {
                Engine = selected.Engine, ModelPath = selected.ModelPath, ModelId = selected.ModelId, ModelAlias = selected.ModelAlias,
                StrataProfileName = selected.StrataProfileName, Workspace = selected.Workspace, ForceRestart = selected.ForceRestart,
                UpdateDsh = selected.UpdateDsh, SkipSearxng = selected.SkipSearxng,
                ServerArgumentsText = serverArgs, DshEnvironmentText = dshEnvText, ExtraEnvironment = extraEnv
            };
            break;
        }

        if (selected == null) return;
        LauncherOrchestrator? orchestrator = null;
        using var startupCancellation = new CancellationTokenSource();
        var launchRequest = selected;
        try
        {
            using var progress = new StartupProgressForm(status =>
            {
                orchestrator ??= new LauncherOrchestrator(options, status, startupCancellation.Token, secrets);
                return orchestrator.StartAsync(launchRequest);
            }, startupCancellation.Cancel);
            var result = progress.ShowDialog();
            if (result != DialogResult.OK || progress.Session == null)
            {
                orchestrator?.CleanupFailedStartup();
                if (progress.Failure is OperationCanceledException)
                {
                    Log.Info("Startup cancelled by user.");
                    return;
                }
                var message = SecretRedactor.Redact(progress.Failure?.Message ?? "Startup did not complete.");
                Log.Error(message);
                MessageBox.Show(message, "DSH startup failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            if (engine == InferenceEngine.LlamaCpp) ModelUsageStore.Record(paths.ModelUsageFile, launchRequest.ModelPath, EngineRegistry.Get(engine).DisplayName);
            // Keep the owning launcher process (and its Job Object handles) alive for the
            // entire inference session. If WinForms ever returns from the modal supervisor
            // without its coordinated shutdown completing, reopen it instead of unwinding
            // this scope and killing the inference process as a side effect.
            while (true)
            {
                using var supervisor = new SupervisorForm(progress.Session, options);
                supervisor.ShowDialog();
                if (supervisor.ShutdownCompleted)
                {
                    Log.Info("Supervisor closed after coordinated shutdown completed.");
                    break;
                }
                if (Environment.HasShutdownStarted)
                {
                    Log.Warn("Windows shutdown detected after supervisor closed; allowing process teardown.");
                    break;
                }
                Log.Error("Supervisor dialog returned without completing shutdown. Keeping the inference session alive and reopening the supervisor.");
                Thread.Sleep(750);
            }
        }
        finally
        {
            // Never tear down inference merely because a modal UI returned unexpectedly.
            // Normal user shutdown has already completed the coordinator; Windows shutdown
            // will terminate the owning process and its kill-on-close Job Objects.
            if (orchestrator?.Shutdown.IsShuttingDown == true)
                orchestrator.CleanupInference("launcher shutdown completed");
        }
    }

    /// <summary>Warns about competing GPU workloads. Advisory: any failure to check simply lets the launch proceed.</summary>
    private static bool ConfirmResources(LauncherOptions options)
    {
        try
        {
            Cursor.Current = Cursors.WaitCursor;
            var check = Task.Run(() => ResourcePreflight.CheckAsync(options, new HardwareMonitor(TimeSpan.Zero)));
            var report = check.Wait(TimeSpan.FromSeconds(20)) ? check.Result : new PreflightReport([]);
            if (!report.HasWarnings) return true;
            foreach (var w in report.Warnings) Log.Warn("Preflight: " + w);
            var text = "Other workloads may compete with the model for the GPU:\r\n\r\n  " + string.Join("\r\n  ", report.Warnings) + "\r\n\r\nContinue anyway?";
            return MessageBox.Show(text, "GPU resources", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
        }
        catch (Exception ex) { Log.Debug("Resource preflight skipped: " + ex.Message); return true; }
        finally { Cursor.Current = Cursors.Default; }
    }
}
