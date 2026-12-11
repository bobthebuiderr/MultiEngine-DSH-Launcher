using System.Text.Json;

namespace DSHLauncher;

internal static class Program
{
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
            LogService.Error("Unhandled UI exception: " + e.Exception);
            MessageBox.Show(e.Exception.Message, "DSH Launcher error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) LogService.Error("Unhandled application exception: " + ex);
        };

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

            var paths = AppPaths.ResolveSettingsDirectory();
            Directory.CreateDirectory(paths);
            var options = AppPaths.LoadOptions(paths);
            UiTheme.KeepOnTop = options.KeepWindowsOnTop;
            LogService.Initialize(options);

            if (args.Any(a => a.Equals("--restore-settings-only", StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show("There are no launcher-managed DSH settings to restore.", "DSH Launcher", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            RunLauncher(options, paths);
        }
        catch (Exception ex)
        {
            LogService.Error(ex.ToString());
            MessageBox.Show(ex.Message, "DSH Launcher error", MessageBoxButtons.OK, MessageBoxIcon.Error);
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

    private static void RunLauncher(LauncherOptions options, string settingsDirectory)
    {
        var statePath = Path.Combine(settingsDirectory, "launcher-state.json");
        var llamaArgsPath = Path.Combine(settingsDirectory, "llama-server-args.txt");
        var strataArgsPath = Path.Combine(settingsDirectory, "strata-serve-args.txt");
        var dshEnvPath = Path.Combine(settingsDirectory, "dsh-env.txt");

        var state = ConfigStore.LoadState(statePath);
        state.RecentFolders ??= [];
        state.LastModel ??= "";
        state.LastStrataProfile ??= "";
        state.RecentFolders = state.RecentFolders.Where(x => !string.IsNullOrWhiteSpace(x) && Directory.Exists(x)).Distinct(StringComparer.OrdinalIgnoreCase).Take(options.RecentFolderLimit).ToList();
        InferenceEngine engine;
        selectEngine:
        using (var enginePicker = new EngineSelectionForm())
        {
            if (enginePicker.ShowDialog() != DialogResult.OK) { LogService.Info("Launch cancelled at engine selection."); return; }
            engine = enginePicker.SelectedEngine;
        }

        var llamaArgsText = "";
        var strataArgsText = "";
        var dshEnvText = ConfigStore.ReadOrCreate(dshEnvPath, LauncherOptions.DefaultDshEnvironment);
        if (engine == InferenceEngine.LlamaCpp)
            llamaArgsText = ConfigStore.UpgradeLegacyLlamaArguments(llamaArgsPath);
        else
            strataArgsText = ConfigStore.UpgradeLegacyStrataArguments(strataArgsPath);

        var strataProfiles = engine == InferenceEngine.Strata ? StrataProfileStore.Discover(options) : new List<StrataProfileChoice>();
        if (engine == InferenceEngine.Strata && strataProfiles.Count == 0)
        {
            var profileDirectory = StrataProfileStore.ResolveDirectory(options);
            throw new FileNotFoundException($"The Strata CLI did not report any valid saved profiles from:\r\n{profileDirectory}\r\n\r\nCreate or save a valid serving profile in Strata first. You can also use `strata profile create NAME --from-config CONFIG.json`. The default profile directory is %APPDATA%\\Strata\\profiles; STRATA_PROFILE_DIR can override it.");
        }
        var pickerLastModel = state.LastModel;

        LaunchRequest? selected = null;
        while (true)
        {
            var modelItems = new List<ModelChoice>();
            if (engine == InferenceEngine.LlamaCpp)
            {
                if (!Directory.Exists(options.ModelDirectory))
                {
                    var pick = MessageBox.Show($"Model directory was not found:\r\n{options.ModelDirectory}\r\n\r\nWould you like to select your GGUF models folder now?", "Select GGUF Models Folder", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (pick != DialogResult.Yes) goto selectEngine;
                    using var fbd = new FolderBrowserDialog { Description = "Select the folder containing your .gguf models", ShowNewFolderButton = true };
                    if (fbd.ShowDialog() != DialogResult.OK || !Directory.Exists(fbd.SelectedPath)) goto selectEngine;
                    options.ModelDirectory = fbd.SelectedPath;
                    try { File.WriteAllText(Path.Combine(settingsDirectory, "launcher-config.json"), System.Text.Json.JsonSerializer.Serialize(options, new System.Text.Json.JsonSerializerOptions { WriteIndented = true })); } catch { }
                }
                try
                {
                    modelItems = Directory.EnumerateFiles(options.ModelDirectory, "*.gguf", SearchOption.AllDirectories)
                        .Select(path => new FileInfo(path))
                        .OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase)
                        .Select(f => new ModelChoice { File = f, RelativePath = Path.GetRelativePath(options.ModelDirectory, f.FullName) })
                        .ToList();
                }
                catch (UnauthorizedAccessException ex) { throw new IOException($"Could not scan GGUF model directory '{options.ModelDirectory}'. {ex.Message}", ex); }
                if (modelItems.Count == 0) throw new FileNotFoundException($"No .gguf models were found in:\r\n{options.ModelDirectory}");
            }

            using var launcher = new LaunchConfigurationForm(options, engine, modelItems, pickerLastModel, strataProfiles, state.LastStrataProfile,
                state.RecentFolders, selected?.Workspace, selected?.ForceRestart ?? false, selected?.UpdateDsh ?? false, selected?.SkipSearxng ?? state.SkipSearxng);
            var launcherResult = launcher.ShowDialog();
            if (launcherResult == DialogResult.Retry) goto selectEngine;
            if (launcherResult != DialogResult.OK || launcher.Request == null)
            {
                LogService.Info("Launch cancelled at model/workspace selection."); return;
            }
            selected = launcher.Request;
            state.SkipSearxng = selected.SkipSearxng;
            if (engine == InferenceEngine.LlamaCpp)
                pickerLastModel = Path.GetRelativePath(options.ModelDirectory, selected.ModelPath);
            else
            {
                state.LastStrataProfile = selected.StrataProfileName;
            }

            // Persist the selection immediately, even if the user subsequently cancels settings.
            if (engine == InferenceEngine.LlamaCpp) state.LastModel = pickerLastModel;
            if (!string.IsNullOrWhiteSpace(selected.Workspace))
            {
                state.RecentFolders.RemoveAll(x => x.Equals(selected.Workspace, StringComparison.OrdinalIgnoreCase));
                state.RecentFolders.Insert(0, selected.Workspace);
                state.RecentFolders = state.RecentFolders.Take(options.RecentFolderLimit).ToList();
            }
            ConfigStore.SaveState(statePath, state);

            var argsText = engine == InferenceEngine.LlamaCpp ? llamaArgsText : strataArgsText;
            var argsPath = engine == InferenceEngine.LlamaCpp ? llamaArgsPath : strataArgsPath;
            using var settings = new LaunchSettingsForm(engine == InferenceEngine.LlamaCpp ? "llama-server" : "Strata serve", argsText, dshEnvText, argsPath, dshEnvPath);
            var settingsResult = settings.ShowDialog();
            if (settingsResult == DialogResult.Retry)
            {
                llamaArgsText = engine == InferenceEngine.LlamaCpp ? settings.ServerArgumentsText : llamaArgsText;
                strataArgsText = engine == InferenceEngine.Strata ? settings.ServerArgumentsText : strataArgsText;
                dshEnvText = settings.DshEnvironmentText;
                continue;
            }
            if (settingsResult != DialogResult.OK) { LogService.Info("Launch cancelled from settings."); return; }
            llamaArgsText = engine == InferenceEngine.LlamaCpp ? settings.ServerArgumentsText : llamaArgsText;
            strataArgsText = engine == InferenceEngine.Strata ? settings.ServerArgumentsText : strataArgsText;
            dshEnvText = settings.DshEnvironmentText;

            var extraEnv = TextParsing.ParseEnvironment(dshEnvText);
            var serverArgs = engine == InferenceEngine.LlamaCpp ? llamaArgsText : strataArgsText;
            var tokens = TextParsing.ParseArguments(serverArgs);
            if (engine == InferenceEngine.LlamaCpp)
            {
                foreach (var warning in TextParsing.ValidateLlamaArguments(tokens, options))
                    LogService.Info("WARNING: " + warning);
            }
            else _ = TextParsing.PrepareStrataProfileArguments(tokens);

            selected = new LaunchRequest
            {
                Engine = selected.Engine,
                ModelPath = selected.ModelPath,
                ModelId = selected.ModelId,
                ModelAlias = selected.ModelAlias,
                StrataProfileName = selected.StrataProfileName,
                Workspace = selected.Workspace,
                ForceRestart = selected.ForceRestart,
                UpdateDsh = selected.UpdateDsh,
                SkipSearxng = selected.SkipSearxng,
                ServerArgumentsText = serverArgs,
                DshEnvironmentText = dshEnvText,
                ExtraEnvironment = extraEnv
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
                orchestrator ??= new LauncherOrchestrator(options, status, startupCancellation.Token);
                return orchestrator.StartAsync(launchRequest);
            }, startupCancellation.Cancel);
            var result = progress.ShowDialog();
            if (result != DialogResult.OK || progress.Session == null)
            {
                orchestrator?.CleanupFailedStartup();
                if (progress.Failure is OperationCanceledException)
                {
                    LogService.Info("Startup cancelled by user.");
                    return;
                }
                var message = progress.Failure?.Message ?? "Startup did not complete.";
                LogService.Error(message);
                MessageBox.Show(message, "DSH startup failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            using var supervisor = new SupervisorForm(progress.Session, options);
            supervisor.ShowDialog();
            LogService.Info("Supervisor window closed.");
        }
        finally
        {
            orchestrator?.CleanupInference();
        }
    }
}

internal static class AppPaths
{
    public static string ResolveSettingsDirectory()
    {
        var overridePath = Environment.GetEnvironmentVariable("DSH_LAUNCHER_HOME");
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            var resolved = Path.GetFullPath(overridePath);
            Directory.CreateDirectory(resolved);
            return resolved;
        }
        var basePath = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var dataPath = Path.Combine(basePath, "data");
        Directory.CreateDirectory(dataPath);
        return dataPath;
    }

    private static bool HasLauncherFiles(string path) =>
        File.Exists(Path.Combine(path, "launcher-config.json")) ||
        File.Exists(Path.Combine(path, "launcher-state.json")) ||
        File.Exists(Path.Combine(path, "llama-server-args.txt")) ||
        File.Exists(Path.Combine(path, "strata-serve-args.txt")) ||
        File.Exists(Path.Combine(path, "strata-model-id.txt")) ||
        File.Exists(Path.Combine(path, "dsh-env.txt")) ||
        File.Exists(Path.Combine(path, "Start-DSH-MultiEngine.ps1")) ||
        File.Exists(Path.Combine(path, "Start-DSH(3).ps1"));

    private static bool IsUnderBuildOutput(string path)
    {
        var normalized = path.Replace('/', '\\');
        return normalized.Contains("\\bin\\Debug\\", StringComparison.OrdinalIgnoreCase) || normalized.Contains("\\bin\\Release\\", StringComparison.OrdinalIgnoreCase);
    }

    public static LauncherOptions LoadOptions(string directory)
    {
        var path = Path.Combine(directory, "launcher-config.json");
        if (!File.Exists(path))
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new LauncherOptions(), new JsonSerializerOptions { WriteIndented = true }));
            return new LauncherOptions();
        }
        try
        {
            var options = JsonSerializer.Deserialize<LauncherOptions>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new LauncherOptions();
            Validate(options);
            return options;
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"Could not read launcher-config.json. Correct the JSON or rename the file to regenerate defaults. {ex.Message}", ex);
        }
    }

    private static void Validate(LauncherOptions o)
    {
        static void Required(string? value, string name)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException($"{name} cannot be empty in launcher-config.json.");
        }
        static void HttpUrl(string? value, string name)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidDataException($"{name} must be an absolute HTTP or HTTPS URL in launcher-config.json.");
        }
        static void HostAddress(string? value, string name)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidDataException($"{name} cannot be empty in launcher-config.json.");
            var host = value.Trim();
            if (!string.Equals(value, host, StringComparison.Ordinal) ||
                (!System.Net.IPAddress.TryParse(host, out _) && Uri.CheckHostName(host) == UriHostNameType.Unknown))
                throw new InvalidDataException($"{name} must be a hostname or IP address without a scheme or port in launcher-config.json.");
        }
        Required(o.LlamaServer, nameof(o.LlamaServer));
        Required(o.LlamaDirectory, nameof(o.LlamaDirectory));
        Required(o.ModelDirectory, nameof(o.ModelDirectory));
        Required(o.LogDirectory, nameof(o.LogDirectory));
        HostAddress(o.LlamaHostAddress, nameof(o.LlamaHostAddress));
        HostAddress(o.StrataHostAddress, nameof(o.StrataHostAddress));
        if (o.LlamaPort is < 1 or > 65535 || o.StrataPort is < 1 or > 65535) throw new InvalidDataException("Inference port must be between 1 and 65535.");
        if (o.StartupTimeoutSeconds < 10 || o.StartupTimeoutSeconds > 3600) throw new InvalidDataException("StartupTimeoutSeconds must be between 10 and 3600.");
        if (o.HealthPollMilliseconds < 100 || o.HealthPollMilliseconds > 10000) throw new InvalidDataException("HealthPollMilliseconds must be between 100 and 10000.");
        if (o.PortReleaseTimeoutSeconds < 1 || o.PortReleaseTimeoutSeconds > 600) throw new InvalidDataException("PortReleaseTimeoutSeconds must be between 1 and 600.");
        if (o.SearxngStartupTimeoutSeconds < 10 || o.SearxngStartupTimeoutSeconds > 3600) throw new InvalidDataException("SearxngStartupTimeoutSeconds must be between 10 and 3600.");
        if (o.SearxngComposeTimeoutSeconds < 1 || o.SearxngComposeTimeoutSeconds > 3600) throw new InvalidDataException("SearxngComposeTimeoutSeconds must be between 1 and 3600.");
        if (o.DockerStartupTimeoutSeconds < 1 || o.DockerStartupTimeoutSeconds > 3600) throw new InvalidDataException("DockerStartupTimeoutSeconds must be between 1 and 3600.");
        if (o.MinRecommendedContext < 1024 || o.MinRecommendedContext > 1048576) throw new InvalidDataException("MinRecommendedContext must be between 1024 and 1048576.");
        if (o.RecentFolderLimit < 1 || o.RecentFolderLimit > 100) throw new InvalidDataException("RecentFolderLimit must be between 1 and 100.");
        if (o.LogRetentionCount < 1 || o.LogRetentionCount > 200) throw new InvalidDataException("LogRetentionCount must be between 1 and 200.");
        HttpUrl(o.SearxngBaseUrl, nameof(o.SearxngBaseUrl));
        HttpUrl(o.DshWebUrl, nameof(o.DshWebUrl));
    }
}
