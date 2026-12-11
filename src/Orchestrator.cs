using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace DSHLauncher;

internal sealed class LauncherOrchestrator
{
    private readonly LauncherOptions _options;
    private readonly Action<string> _status;
    private readonly CancellationToken _cancellationToken;
    private LoggedProcess? _inference;
    private Process? _dsh;
    private bool _inferenceStarted;
    private bool _startupSucceeded;
    private bool _cleanupCompleted;
    private string _inferenceLog = "";
    private string? _resolvedStrataExecutable;
    private string? _resolvedStrataDirectory;
    private string? _strataHelpText;
    private string? _strataProfileJson;

    public LauncherOrchestrator(LauncherOptions options, Action<string> status, CancellationToken cancellationToken)
    {
        _options = options;
        _status = status;
        _cancellationToken = cancellationToken;
    }

    public async Task<RunningSession> StartAsync(LaunchRequest request)
    {
        Directory.CreateDirectory(_options.LogDirectory);
        LogService.Info(request.Engine == InferenceEngine.Strata
            ? $"Launch requested: Strata profile={request.StrataProfileName}."
            : $"Launch requested: {request.Engine}, model={request.ModelId}.");
        if (!string.IsNullOrWhiteSpace(request.Workspace) && !Directory.Exists(request.Workspace))
            throw new DirectoryNotFoundException($"The selected DSH workspace no longer exists: {request.Workspace}");

        // Resolve executable paths and validate the selected engine before starting
        // Docker/SearXNG. A bad path must not trigger unrelated service startup.
        var dshExecutable = ResolveDshCommand();
        await ValidateEnginePrerequisitesAsync(request).ConfigureAwait(false);

        if (!request.SkipSearxng)
        {
            _status("Checking SearXNG...");
            await StartSearxngIfNeededAsync().ConfigureAwait(false);
        }
        else LogService.Info("Skipping SearXNG startup (disabled by user).");
        _cancellationToken.ThrowIfCancellationRequested();

        string baseUrl;
        string apiKey = "";
        var servedModelId = request.ModelId;
        if (request.Engine == InferenceEngine.LlamaCpp)
        {
            baseUrl = _options.LlamaBaseUrl;
            await StartLlamaAsync(request).ConfigureAwait(false);
        }
        else
        {
            request.ExtraEnvironment.TryGetValue("LLAMA_CPP_API_KEY", out var configuredLlamaKey);
            request.ExtraEnvironment.TryGetValue("STRATA_API_KEY", out var configuredStrataKey);
            apiKey = FirstNonEmpty(
                configuredLlamaKey,
                configuredStrataKey,
                Environment.GetEnvironmentVariable("LLAMA_CPP_API_KEY"),
                Environment.GetEnvironmentVariable("STRATA_API_KEY"),
                "local");
            servedModelId = await StartStrataAsync(request, apiKey).ConfigureAwait(false);
            baseUrl = _options.StrataBaseUrl;
        }

        _cancellationToken.ThrowIfCancellationRequested();
        _status("Configuring DSH environment...");
        var childEnvironment = new Dictionary<string, string>(request.ExtraEnvironment, StringComparer.OrdinalIgnoreCase);
        if (!request.SkipSearxng) childEnvironment["SEARXNG_BASE_URL"] = _options.SearxngBaseUrl;
        if (request.Engine == InferenceEngine.Strata)
        {
            // DSH's existing OpenAI-compatible provider may retain apiKeyEnv=LLAMA_CPP_API_KEY.
            childEnvironment["LLAMA_CPP_API_KEY"] = apiKey;
            childEnvironment["STRATA_API_KEY"] = apiKey;
            childEnvironment["STRATA_HOST"] = _options.StrataHostAndPort;
        }
        else
        {
            // The PowerShell launcher prepended the llama.cpp directory to PATH.
            // Preserve this for ROCm DLL resolution by llama-server and its child processes.
            // In the PowerShell version, dsh-env.txt was applied after the launcher
            // prepended the llama.cpp directory. An explicit PATH in that file wins.
            if (!request.ExtraEnvironment.ContainsKey("PATH"))
            {
                var currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
                childEnvironment["PATH"] = _options.LlamaDirectory + Path.PathSeparator + currentPath;
            }
        }

        if (request.Engine == InferenceEngine.Strata)
            ValidateDshStrataProvider(servedModelId, baseUrl, apiKey);

        if (request.UpdateDsh) await UpdateDshAsync(dshExecutable, childEnvironment).ConfigureAwait(false);
        _cancellationToken.ThrowIfCancellationRequested();

        _status("Launching DSH Web...");
        var dshExe = dshExecutable;
        var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var dshStdout = Path.Combine(_options.LogDirectory, $"dsh-server-{timestamp}.stdout.log");
        var dshStderr = Path.Combine(_options.LogDirectory, $"dsh-server-{timestamp}.stderr.log");
        LogService.Rotate(_options, "dsh-server-*.log");
        var workingDirectory = string.IsNullOrWhiteSpace(request.Workspace)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : request.Workspace;
        LogService.Info($"Starting DSH Web from '{workingDirectory}' via '{dshExe}'.");
        _dsh = ProcessTools.StartRedirectedExternalToFiles(dshExe, ["web"], workingDirectory, childEnvironment, dshStdout, dshStderr);
        await Task.Delay(TimeSpan.FromSeconds(3), _cancellationToken).ConfigureAwait(false);
        _dsh.Refresh();
        if (_dsh.HasExited)
            throw new InvalidOperationException($"DSH exited immediately after launch (exit code {_dsh.ExitCode}).\r\n\r\n{LogService.Tail(dshStderr)}");

        string displayEngine = request.Engine == InferenceEngine.LlamaCpp ? "llama.cpp" : "Strata";
        var details = new List<string>
        {
            $"Inference engine : {displayEngine}",
            $"Model ID         : {servedModelId}"
        };
        if (request.Engine == InferenceEngine.LlamaCpp) details.Add($"Model file       : {request.ModelPath}");
        else
        {
            details.Add($"Strata profile   : {request.StrataProfileName}");
            details.Add($"Strata CLI       : {_options.StrataExecutable}");
        }
        details.Add($"API endpoint     : {baseUrl}/v1");
        details.Add($"SearXNG          : {(request.SkipSearxng ? "(skipped)" : _options.SearxngBaseUrl)}");
        details.Add($"DSH Web          : {_options.DshWebUrl}");
        details.Add($"Workspace        : {(string.IsNullOrWhiteSpace(request.Workspace) ? "(none)" : request.Workspace)}");
        details.Add($"Inference log    : {_inferenceLog}");
        details.Add($"DSH stdout log   : {dshStdout}");
        details.Add($"DSH stderr log   : {dshStderr}");
        details.Add("");
        details.Add("The DSH custom OpenAI-compatible provider must point to the API endpoint above.");
        if (request.Engine == InferenceEngine.Strata) details.Add("For Strata, the DSH model ID must exactly match the ID returned by /v1/models.");
        details.Add("Closing the supervisor stops only an inference server started by this launcher.");
        details.Add(request.SkipSearxng ? "DSH is intentionally left running." : "SearXNG and DSH are intentionally left running.");

        LogService.Info($"DSH started with PID {_dsh.Id}; stdout={dshStdout}; stderr={dshStderr}.");
        _status("Ready.");
        var session = new RunningSession
        {
            Engine = request.Engine,
            ModelId = servedModelId,
            BaseUrl = baseUrl,
            DshWebUrl = _options.DshWebUrl,
            Workspace = workingDirectory,
            Details = string.Join(Environment.NewLine, details),
            InferenceLog = _inferenceLog,
            InferenceStdoutLog = _inference?.StdoutPath ?? "",
            InferenceStderrLog = _inference?.StderrPath ?? "",
            ApiKey = apiKey,
            DshStdoutLog = dshStdout,
            DshStderrLog = dshStderr,
            InferenceProcess = _inference?.Process,
            DshProcess = _dsh,
            InferenceStartedByLauncher = _inferenceStarted,
            SkipSearxng = request.SkipSearxng
        };
        _startupSucceeded = true;
        return session;
    }

    public void CleanupFailedStartup()
    {
        if (!_startupSucceeded && _dsh != null)
        {
            ProcessTools.StopTree(_dsh, "DSH from failed startup");
            _dsh.Dispose();
            _dsh = null;
        }
        CleanupInference();
    }

    public void CleanupInference()
    {
        if (_cleanupCompleted) return;
        _cleanupCompleted = true;
        if (_inferenceStarted && _inference != null)
        {
            ProcessTools.StopTree(_inference.Process, "owned inference server");
            _inference.Dispose();
            _inference = null;
            _inferenceStarted = false;
        }
        else LogService.Info("Inference server was reused or not started by this launcher; leaving it running.");

        // DSH intentionally remains alive, but the launcher must release its log file handles.
        _dsh?.Dispose();
        _dsh = null;
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "local";

    private async Task ValidateEnginePrerequisitesAsync(LaunchRequest request)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (request.Engine == InferenceEngine.LlamaCpp)
        {
            if (!File.Exists(_options.LlamaServer)) throw new FileNotFoundException("llama-server.exe was not found.", _options.LlamaServer);
            if (!Directory.Exists(_options.LlamaDirectory)) throw new DirectoryNotFoundException($"llama.cpp directory not found: {_options.LlamaDirectory}");
            if (!File.Exists(request.ModelPath)) throw new FileNotFoundException("Selected GGUF model was not found.", request.ModelPath);
            return;
        }

        _resolvedStrataExecutable = ResolveStrataExecutable();
        _resolvedStrataDirectory = Path.GetDirectoryName(_resolvedStrataExecutable)!;
        _options.StrataExecutable = _resolvedStrataExecutable;
        _options.StrataDirectory = _resolvedStrataDirectory;

        _status("Checking Strata profile CLI...");
        var profileEnvironment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["STRATA_PROFILE_DIR"] = StrataProfileStore.ResolveDirectory(_options)
        };
        if (string.IsNullOrWhiteSpace(request.StrataProfileName))
            throw new InvalidOperationException("No saved Strata profile was selected. Reopen the launcher and choose a profile.");
        var help = await ProcessTools.RunCaptureExternalAsync(_resolvedStrataExecutable, ["serve", "--help"],
            _resolvedStrataDirectory, timeout: TimeSpan.FromSeconds(20), ct: _cancellationToken, environment: profileEnvironment).ConfigureAwait(false);
        _strataHelpText = help.Stdout + Environment.NewLine + help.Stderr;
        if (help.ExitCode != 0 || !Regex.IsMatch(_strataHelpText, "(?m)--profile"))
            throw new InvalidOperationException($"The configured Strata CLI does not support saved-profile serving ('strata serve --profile'). Configure the current Strata Terminal CLI wrapper (strata.cmd/strata.ps1), not the older Strata executable. Executable: {_resolvedStrataExecutable}{Environment.NewLine}{_strataHelpText}");
        var profileList = await ProcessTools.RunCaptureExternalAsync(_resolvedStrataExecutable, ["profile", "list"],
            _resolvedStrataDirectory, timeout: TimeSpan.FromSeconds(20), ct: _cancellationToken, environment: profileEnvironment).ConfigureAwait(false);
        if (profileList.ExitCode != 0)
            throw new InvalidOperationException($"Strata could not enumerate saved profiles. Check the profile store and CLI installation.\r\n{profileList.Stdout}\r\n{profileList.Stderr}");
        var profileCheck = await ProcessTools.RunCaptureExternalAsync(_resolvedStrataExecutable,
            ["profile", "show", request.StrataProfileName, "--effective", "--output", "json"],
            _resolvedStrataDirectory, timeout: TimeSpan.FromSeconds(20), ct: _cancellationToken, environment: profileEnvironment).ConfigureAwait(false);
        if (profileCheck.ExitCode != 0)
            throw new InvalidOperationException($"Strata CLI could not load the selected profile '{request.StrataProfileName}'.\r\n{profileCheck.Stdout}\r\n{profileCheck.Stderr}");
        _strataProfileJson = profileCheck.Stdout;
    }

    private async Task StartLlamaAsync(LaunchRequest request)
    {
        if (!File.Exists(_options.LlamaServer)) throw new FileNotFoundException("llama-server.exe was not found.", _options.LlamaServer);
        if (!Directory.Exists(_options.LlamaDirectory)) throw new DirectoryNotFoundException($"llama.cpp directory not found: {_options.LlamaDirectory}");
        if (!File.Exists(request.ModelPath)) throw new FileNotFoundException("Selected GGUF model was not found.", request.ModelPath);

        _status("Checking for an existing llama-server...");
        var ownerPid = WindowsProcessLookup.GetPortOwner(_options.LlamaHostAddress, _options.LlamaPort);
        if (ownerPid.HasValue)
        {
            using var owner = TryGetProcess(ownerPid.Value);
            if (owner == null) throw new InvalidOperationException($"Port {_options.LlamaPort} is occupied by PID {ownerPid}, but its process could not be identified.");
            if (!owner.ProcessName.Equals("llama-server", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Port {_options.LlamaPort} is occupied by {owner.ProcessName} (PID {ownerPid}), not llama-server.");
            var healthy = await NetworkChecks.IsInferenceHealthyAsync(_options.LlamaBaseUrl, requireStatusOk: true, ct: _cancellationToken).ConfigureAwait(false);
            var identity = await NetworkChecks.CheckModelIdentityAsync(_options.LlamaBaseUrl, request.ModelAlias, requireSingleModel: true, ct: _cancellationToken).ConfigureAwait(false);
            if (!request.ForceRestart && healthy && identity.Match)
            {
                LogService.Info($"Reusing existing healthy llama-server PID {ownerPid}.");
                _inferenceLog = "(reused existing server; no launcher log file)";
                return;
            }
            var ownerPath = TryGetExecutablePath(ownerPid.Value);
            if (ownerPath == null || !SamePath(ownerPath, _options.LlamaServer))
                throw new InvalidOperationException(
                    $"Port {_options.LlamaPort} belongs to a llama-server process from a different or unverifiable installation ('{ownerPath ?? "path unavailable"}'). The launcher will not terminate it. Stop it manually or configure the matching llama-server.exe path.");
            _status($"Stopping existing llama-server PID {ownerPid}...");
            ProcessTools.StopTree(owner, "existing llama-server");
            await WaitForPortReleaseAsync(_options.LlamaHostAddress, _options.LlamaPort, "llama-server").ConfigureAwait(false);
        }

        var userTokens = TextParsing.ParseArguments(request.ServerArgumentsText);
        var warnings = TextParsing.ValidateLlamaArguments(userTokens, _options);
        var args = new List<string> { "-m", request.ModelPath, "--alias", request.ModelAlias };
        args.AddRange(userTokens);
        args.AddRange(["--host", _options.LlamaHostAddress, "--port", _options.LlamaPort.ToString()]);
        foreach (var warning in warnings) LogService.Info("WARNING: " + warning);

        LogService.Rotate(_options, "llama-server-*.log");
        var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var stdout = Path.Combine(_options.LogDirectory, $"llama-server-{timestamp}.stdout.log");
        var stderr = Path.Combine(_options.LogDirectory, $"llama-server-{timestamp}.stderr.log");
        _inferenceLog = stderr;
        _status("Starting llama-server...");
        var llamaEnvironment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = _options.LlamaDirectory + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? "")
        };
        _inference = ProcessTools.StartLogged(_options.LlamaServer, args, _options.LlamaDirectory, llamaEnvironment, stdout, stderr);
        _inferenceStarted = true;
        LogService.Info($"llama-server started with PID {_inference.Process.Id}.");
        await WaitForInferenceAsync(_options.LlamaBaseUrl, request.ModelAlias, null, "llama-server", _inference, stderr).ConfigureAwait(false);
    }

    private async Task<string> StartStrataAsync(LaunchRequest request, string apiKey)
    {
        var strataExe = _resolvedStrataExecutable ?? ResolveStrataExecutable();
        var strataDir = _resolvedStrataDirectory ?? Path.GetDirectoryName(strataExe)!;
        _options.StrataExecutable = strataExe;
        _options.StrataDirectory = strataDir;
        if (string.IsNullOrWhiteSpace(_strataHelpText)) throw new InvalidOperationException("Strata profile CLI preflight did not complete.");

        var profileEnvironment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["STRATA_PROFILE_DIR"] = StrataProfileStore.ResolveDirectory(_options)
        };
        var currentProfile = await ProcessTools.RunCaptureExternalAsync(strataExe,
            ["profile", "show", request.StrataProfileName, "--effective", "--output", "json"],
            strataDir, timeout: TimeSpan.FromSeconds(20), ct: _cancellationToken, environment: profileEnvironment).ConfigureAwait(false);
        if (currentProfile.ExitCode != 0)
            throw new InvalidOperationException($"Strata could not refresh the selected profile immediately before launch.\r\n{currentProfile.Stdout}\r\n{currentProfile.Stderr}");
        _strataProfileJson = currentProfile.Stdout;
        var endpoint = StrataProfileStore.ReadEndpoint(_strataProfileJson, _options.StrataHostAddress, _options.StrataPort);
        _options.StrataHostAddress = endpoint.Host;
        _options.StrataPort = endpoint.Port;
        var baseUrl = _options.StrataBaseUrl;
        var argsFromFile = TextParsing.ParseArguments(request.ServerArgumentsText);
        var strataArgs = TextParsing.PrepareStrataProfileArguments(argsFromFile);
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["STRATA_API_KEY"] = apiKey,
            ["STRATA_PROFILE_DIR"] = StrataProfileStore.ResolveDirectory(_options)
        };

        // A port owner may be a Desktop-managed runtime or another profile. Never
        // terminate it by PID: Strata owns its runtime lifecycle and process tree.
        _status("Checking whether the selected Strata profile is already serving...");
        var expectedModelId = ReadProfileModelId();
        var ownerPid = WindowsProcessLookup.GetPortOwner(_options.StrataHostAddress, _options.StrataPort);
        if (ownerPid.HasValue)
        {
            var healthy = await NetworkChecks.IsInferenceHealthyAsync(baseUrl, apiKey, ct: _cancellationToken).ConfigureAwait(false);
            var ids = healthy ? await NetworkChecks.GetModelIdsAsync(baseUrl, apiKey, _cancellationToken).ConfigureAwait(false) : new List<string>();
            var managedVerified = false;
            if (!request.ForceRestart && !string.IsNullOrWhiteSpace(expectedModelId))
            {
                var verify = await ProcessTools.RunCaptureExternalAsync(strataExe,
                    ["runtime", "verify", "--profile", request.StrataProfileName, "--wait", "15", "--output", "json"],
                    strataDir, timeout: TimeSpan.FromSeconds(25), ct: _cancellationToken, environment: env).ConfigureAwait(false);
                managedVerified = verify.ExitCode == 0;
                if (!managedVerified)
                    LogService.Info($"Strata runtime verification did not confirm an owned instance for profile '{request.StrataProfileName}': {verify.Stdout} {verify.Stderr}");
            }
            var profileIdentityMatches = string.IsNullOrWhiteSpace(expectedModelId) || ids.Contains(expectedModelId, StringComparer.Ordinal);
            if (healthy && ids.Count > 0 && profileIdentityMatches && managedVerified)
            {
                var reusedModelId = expectedModelId ?? ids[0];
                LogService.Info($"Reusing healthy Strata runtime verified for profile '{request.StrataProfileName}' and model '{reusedModelId}'. The existing runtime remains externally owned.");
                _inferenceLog = "(reused Strata-managed profile runtime; not owned by this launcher)";
                return reusedModelId;
            }
            var reason = healthy
                ? $"The endpoint reports {(ids.Count == 0 ? "no model IDs" : string.Join(", ", ids))}; the selected profile resolves to '{expectedModelId ?? "an unknown model ID"}', and Strata runtime verification {(managedVerified ? "succeeded" : "did not confirm this profile's managed runtime")}."
                : "The process on the configured Strata port is not a healthy Strata API.";
            throw new InvalidOperationException($"Port {_options.StrataPort} is already occupied (PID {ownerPid}). {reason} Stop the existing profile from Strata first, or change the selected profile's host/port. This launcher will not terminate a Desktop-managed or otherwise external Strata process.");
        }

        LogService.Rotate(_options, "strata-server-*.log");
        var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var stdout = Path.Combine(_options.LogDirectory, $"strata-server-{timestamp}.stdout.log");
        var stderr = Path.Combine(_options.LogDirectory, $"strata-server-{timestamp}.stderr.log");
        _inferenceLog = stderr;
        var allArgs = new List<string> { "serve", "--profile", request.StrataProfileName };
        allArgs.AddRange(strataArgs);
        _status($"Starting Strata profile '{request.StrataProfileName}'...");
        _inference = ProcessTools.StartLoggedExternal(strataExe, allArgs, strataDir, env, stdout, stderr);
        _inferenceStarted = true;
        LogService.Info($"Strata profile '{request.StrataProfileName}' started through '{strataExe}' (launcher process PID {_inference.Process.Id}).");
        return await WaitForStrataProfileAsync(baseUrl, apiKey, request.StrataProfileName, expectedModelId, _inference, stderr).ConfigureAwait(false);
    }

    private string? ReadProfileModelId()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_strataProfileJson)) return null;
            using var document = System.Text.Json.JsonDocument.Parse(_strataProfileJson);
            return FindModelId(document.RootElement);
        }
        catch (Exception ex)
        {
            LogService.Info($"Could not resolve the model ID for the selected Strata profile before reuse: {ex.Message}");
            return null;
        }
    }

    private static string? FindModelId(System.Text.Json.JsonElement element)
    {
        if (element.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                var key = property.Name;
                if (key.Equals("sources", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("field_sources", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("provenance", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("origins", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("metadata", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("meta", StringComparison.OrdinalIgnoreCase)) continue;
                if ((key.Equals("model_id", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("model_name", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("model_ref", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("model", StringComparison.OrdinalIgnoreCase)) &&
                    property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    var value = property.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(value) && !value.Contains('\\') && !value.Contains('/')) return value;
                }
                if (key.Equals("model", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    foreach (var modelKey in new[] { "id", "name", "model_id", "model_name" })
                        if (property.Value.TryGetProperty(modelKey, out var modelValue) && modelValue.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(modelValue.GetString()))
                            return modelValue.GetString();
                }
                if (property.Value.ValueKind is System.Text.Json.JsonValueKind.Object or System.Text.Json.JsonValueKind.Array)
                {
                    var nested = FindModelId(property.Value);
                    if (!string.IsNullOrWhiteSpace(nested)) return nested;
                }
            }
        }
        else if (element.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var nested = FindModelId(item);
                if (!string.IsNullOrWhiteSpace(nested)) return nested;
            }
        }
        return null;
    }

    private async Task<string> WaitForStrataProfileAsync(string baseUrl, string apiKey, string profileName, string? expectedModelId, LoggedProcess process, string stderr)
    {
        var startedAt = DateTime.UtcNow;
        var deadline = startedAt.AddSeconds(_options.StartupTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            process.Process.Refresh();
            if (process.Process.HasExited)
                throw new InvalidOperationException($"Strata exited during profile startup (exit code {process.Process.ExitCode}).\r\n\r\n{LogService.Tail(stderr)}");
            _status($"Loading Strata profile '{profileName}'... {(int)(DateTime.UtcNow - startedAt).TotalSeconds}s elapsed");
            if (await NetworkChecks.IsInferenceHealthyAsync(baseUrl, apiKey, ct: _cancellationToken).ConfigureAwait(false))
            {
                var ids = await NetworkChecks.GetModelIdsAsync(baseUrl, apiKey, _cancellationToken).ConfigureAwait(false);
                if (ids.Count > 0)
                {
                    if (!string.IsNullOrWhiteSpace(expectedModelId) && !ids.Contains(expectedModelId, StringComparer.Ordinal))
                        throw new InvalidOperationException($"Strata started profile '{profileName}' but /v1/models reports [{string.Join(", ", ids)}], which does not include the profile's effective model ID '{expectedModelId}'. The launcher will stop this mismatched process.");
                    var actualModelId = expectedModelId ?? ids[0];
                    LogService.Info($"Verified Strata profile '{profileName}' API identity: {actualModelId} (advertised IDs: {string.Join(", ", ids)}).");
                    return actualModelId;
                }
            }
            await Task.Delay(_options.HealthPollMilliseconds, _cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException($"Strata profile '{profileName}' did not become healthy within {_options.StartupTimeoutSeconds} seconds.\r\n\r\n{LogService.Tail(stderr)}");
    }

    private async Task WaitForInferenceAsync(string baseUrl, string expectedModel, string? apiKey, string serviceName, LoggedProcess process, string stderr)
    {
        var startedAt = DateTime.UtcNow;
        var deadline = startedAt.AddSeconds(_options.StartupTimeoutSeconds);
        var healthy = false;
        while (DateTime.UtcNow < deadline)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            process.Process.Refresh();
            if (process.Process.HasExited)
                throw new InvalidOperationException($"{serviceName} exited during startup (exit code {process.Process.ExitCode}).\r\n\r\n{LogService.Tail(stderr)}");
            _status($"Loading model '{expectedModel}'... {(int)(DateTime.UtcNow - startedAt).TotalSeconds}s elapsed");
            if (await NetworkChecks.IsInferenceHealthyAsync(baseUrl, apiKey, requireStatusOk: serviceName == "llama-server", ct: _cancellationToken).ConfigureAwait(false)) { healthy = true; break; }
            await Task.Delay(_options.HealthPollMilliseconds, _cancellationToken).ConfigureAwait(false);
        }
        if (!healthy) throw new TimeoutException($"{serviceName} did not become healthy within {_options.StartupTimeoutSeconds} seconds.\r\n\r\n{LogService.Tail(stderr)}");
        var identityDeadline = DateTime.UtcNow.AddSeconds(15);
        (bool Match, List<string> Ids) identity = (false, []);
        do
        {
            _cancellationToken.ThrowIfCancellationRequested();
            identity = await NetworkChecks.CheckModelIdentityAsync(baseUrl, expectedModel, apiKey,
                requireSingleModel: serviceName == "llama-server", ct: _cancellationToken).ConfigureAwait(false);
            if (identity.Match) break;
            process.Process.Refresh();
            if (process.Process.HasExited)
                throw new InvalidOperationException($"{serviceName} exited while verifying its model identity (exit code {process.Process.ExitCode}).\r\n\r\n{LogService.Tail(stderr)}");
            if (DateTime.UtcNow >= identityDeadline) break;
            await Task.Delay(500, _cancellationToken).ConfigureAwait(false);
        } while (true);

        if (!identity.Match)
            throw new InvalidOperationException($"{serviceName} is healthy but /v1/models does not expose the expected model ID '{expectedModel}'. Reported IDs: {(identity.Ids.Count == 0 ? "(unavailable)" : string.Join(", ", identity.Ids))}.\r\n\r\n{LogService.Tail(stderr)}");
        LogService.Info($"Verified {serviceName} model identity: {expectedModel}.");
    }

    private async Task WaitForPortReleaseAsync(string address, int port, string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(_options.PortReleaseTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (WindowsProcessLookup.GetPortOwner(address, port) == null) return;
            await Task.Delay(250, _cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException($"{description} did not release port {port} within {_options.PortReleaseTimeoutSeconds} seconds.");
    }

    private async Task StartSearxngIfNeededAsync()
    {
        var check = await NetworkChecks.IsSearxngHealthyAsync(_options.SearxngBaseUrl, _cancellationToken).ConfigureAwait(false);
        if (check.Healthy) { LogService.Info($"SearXNG is already healthy at {_options.SearxngBaseUrl}."); return; }
        _status("SearXNG is unavailable; checking Docker...");
        var docker = ResolveDockerExecutable();
        if (!await TestDockerEngineAsync(docker).ConfigureAwait(false)) await StartDockerDesktopAsync(docker).ConfigureAwait(false);

        var composeFile = Directory.Exists(_options.SearxngComposeDirectory)
            ? new[] { "compose.yaml", "compose.yml", "docker-compose.yaml", "docker-compose.yml" }
                .Select(n => Path.Combine(_options.SearxngComposeDirectory, n)).FirstOrDefault(File.Exists)
            : null;
        string[] command;
        string working;
        string label;
        if (composeFile != null)
        {
            command = ["compose", "up", "-d"];
            working = _options.SearxngComposeDirectory;
            label = "Docker Compose";
        }
        else if (!string.IsNullOrWhiteSpace(_options.SearxngContainerName))
        {
            command = ["start", _options.SearxngContainerName];
            working = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            label = "docker start";
        }
        else
        {
            throw new InvalidOperationException($"Could not find a way to start SearXNG. No compose.yaml/compose.yml/docker-compose.yaml/docker-compose.yml was found in '{_options.SearxngComposeDirectory}', and no container name is configured.");
        }

        var stdout = Path.Combine(_options.LogDirectory, "searxng-compose.log");
        var stderr = Path.Combine(_options.LogDirectory, "searxng-compose.err.log");
        // These filenames are stable (unlike timestamped inference logs), so
        // truncate them before each Compose/container invocation.
        try { if (File.Exists(stdout)) File.Delete(stdout); } catch (Exception ex) { LogService.Info($"Could not clear prior SearXNG stdout log: {ex.Message}"); }
        try { if (File.Exists(stderr)) File.Delete(stderr); } catch (Exception ex) { LogService.Info($"Could not clear prior SearXNG stderr log: {ex.Message}"); }
        _status($"Starting SearXNG using {label}...");
        var start = ProcessTools.StartLoggedExternal(docker, command, working, null, stdout, stderr);
        using (start)
        {
            if (!await WaitForProcessAsync(start.Process, TimeSpan.FromSeconds(_options.SearxngComposeTimeoutSeconds), _cancellationToken).ConfigureAwait(false))
            {
                ProcessTools.StopTree(start.Process, label);
                throw new TimeoutException($"{label} did not finish within {_options.SearxngComposeTimeoutSeconds} seconds.");
            }
            if (start.Process.ExitCode != 0)
                throw new InvalidOperationException($"{label} failed with exit code {start.Process.ExitCode}.\r\nstdout:\r\n{LogService.Tail(stdout)}\r\nstderr:\r\n{LogService.Tail(stderr)}");
        }

        _status("Waiting for SearXNG to become healthy...");
        var deadline = DateTime.UtcNow.AddSeconds(_options.SearxngStartupTimeoutSeconds);
        string lastError = check.Error;
        while (DateTime.UtcNow < deadline)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            check = await NetworkChecks.IsSearxngHealthyAsync(_options.SearxngBaseUrl, _cancellationToken).ConfigureAwait(false);
            if (check.Healthy) { LogService.Info($"SearXNG became healthy at {_options.SearxngBaseUrl}."); return; }
            lastError = check.Error;
            await Task.Delay(500, _cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException($"SearXNG did not become healthy within {_options.SearxngStartupTimeoutSeconds} seconds.\r\nLast health check: {lastError}\r\nDocker stdout:\r\n{LogService.Tail(stdout)}\r\nDocker stderr:\r\n{LogService.Tail(stderr)}");
    }

    private async Task<bool> TestDockerEngineAsync(string docker)
    {
        try
        {
            var r = await ProcessTools.RunCaptureExternalAsync(docker, ["info", "--format", "{{.ServerVersion}}"], timeout: TimeSpan.FromSeconds(20), ct: _cancellationToken).ConfigureAwait(false);
            return r.ExitCode == 0;
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    private async Task StartDockerDesktopAsync(string docker)
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Docker", "Docker", "Docker Desktop.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Docker", "Docker", "Docker Desktop.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Docker", "Docker", "Docker Desktop.exe")
        };
        var desktop = candidates.FirstOrDefault(File.Exists);
        if (desktop == null) throw new InvalidOperationException("Docker engine is not running and Docker Desktop could not be found. Start Docker Desktop manually, wait until it reports 'Engine running', then retry.");

        if (!Process.GetProcessesByName("Docker Desktop").Any())
        {
            _status("Starting Docker Desktop...");
            Process.Start(new ProcessStartInfo(desktop) { UseShellExecute = true });
        }
        else _status("Waiting for Docker engine...");

        var deadline = DateTime.UtcNow.AddSeconds(_options.DockerStartupTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(3000, _cancellationToken).ConfigureAwait(false);
            if (await TestDockerEngineAsync(docker).ConfigureAwait(false)) { LogService.Info("Docker engine became ready."); return; }
        }
        throw new TimeoutException($"Docker Desktop was started, but the Docker engine did not become ready within {_options.DockerStartupTimeoutSeconds} seconds. Check Docker Desktop for WSL or startup errors.");
    }

    private string ResolveDockerExecutable()
    {
        var found = ProcessTools.FindOnPath("docker", ".exe", ".cmd", ".bat");
        if (found != null) return found;
        throw new FileNotFoundException("Docker was not found on PATH. Start Docker Desktop and verify 'docker --version' works in a terminal.");
    }

    private string ResolveStrataExecutable() => StrataProfileStore.ResolveCliExecutable(_options);

    private string ResolveDshCommand()
    {
        if (!string.IsNullOrWhiteSpace(_options.DshCommandPath))
        {
            if (!File.Exists(_options.DshCommandPath)) throw new FileNotFoundException("Configured DSH command was not found.", _options.DshCommandPath);
            return Path.GetFullPath(_options.DshCommandPath);
        }
        foreach (var name in new[] { "dsh.cmd", "dsh.ps1", "dsh.exe" })
        {
            var found = ProcessTools.FindOnPath(Path.GetFileNameWithoutExtension(name), Path.GetExtension(name));
            if (found != null) return found;
        }
        throw new FileNotFoundException("Could not find dsh.cmd, dsh.ps1 or dsh.exe on PATH. Install DSH globally or configure its command path.");
    }

    private async Task UpdateDshAsync(string dshExecutable, IDictionary<string, string> environment)
    {
        var npmPrefix = await TryCommandLineAsync("npm", ["prefix", "-g"], environment).ConfigureAwait(false);
        var npmRoot = await TryCommandLineAsync("npm", ["root", "-g"], environment).ConfigureAwait(false);
        var pnpmBin = await TryCommandLineAsync("pnpm", ["bin", "-g"], environment).ConfigureAwait(false);
        var pnpmRoot = await TryCommandLineAsync("pnpm", ["root", "-g"], environment).ConfigureAwait(false);
        var exeFull = Path.GetFullPath(dshExecutable);
        var matches = new List<string>();
        if (npmPrefix != null && npmRoot != null && File.Exists(Path.Combine(npmRoot, "@deepseek-ai", "dsh", "package.json")) && SamePath(exeFull, Path.Combine(npmPrefix, "dsh.cmd"))) matches.Add("npm");
        if (pnpmBin != null && pnpmRoot != null && File.Exists(Path.Combine(pnpmRoot, "@deepseek-ai", "dsh", "package.json")) && SamePath(exeFull, Path.Combine(pnpmBin, "dsh.cmd"))) matches.Add("pnpm");
        if (matches.Count == 0 && pnpmBin != null && SamePath(exeFull, Path.Combine(pnpmBin, "dsh.cmd")))
            throw new InvalidOperationException("DSH appears to be in pnpm's global bin, but its package root could not be verified. Refusing to guess the update target.");
        if (matches.Count == 0)
            throw new InvalidOperationException($"DSH installation method could not be identified safely. Update supports verified global npm or pnpm installs only. Detected executable: {dshExecutable}");

        string method;
        if (matches.Count == 1) method = matches[0];
        else
        {
            // If both package managers resolve to the same shim, inspect the shim
            // target just as the PowerShell launcher did instead of assuming npm.
            var shimText = File.ReadAllText(exeFull);
            method = Regex.IsMatch(shimText, @"(?i)\\pnpm\\global\\|\.pnpm\\") ? "pnpm" : "npm";
        }
        _status($"Updating DSH using {method}...");
        var updater = method == "npm" ? "npm" : "pnpm";
        var searchPath = environment.TryGetValue("PATH", out var configuredPath)
            ? configuredPath : Environment.GetEnvironmentVariable("PATH");
        var updaterExecutable = ProcessTools.FindOnPathInPath(updater, searchPath, ".exe", ".cmd", ".bat");
        if (updaterExecutable == null) throw new FileNotFoundException($"The verified {method} package manager executable was not found on PATH.");
        var updateArgs = method == "npm" ? new[] { "install", "--global", "@deepseek-ai/dsh@latest" } : new[] { "update", "--global", "--latest", "@deepseek-ai/dsh" };
        var update = await ProcessTools.RunCaptureExternalAsync(updaterExecutable, updateArgs, timeout: TimeSpan.FromMinutes(10), ct: _cancellationToken, environment: environment).ConfigureAwait(false);
        if (update.ExitCode != 0) throw new InvalidOperationException($"DSH update failed using {method} (exit code {update.ExitCode}).\r\n{update.Stdout}\r\n{update.Stderr}");
        LogService.Info($"DSH update completed successfully using {method}.");
    }

    private async Task<string?> TryCommandLineAsync(string command, string[] args, IDictionary<string, string> environment)
    {
        try
        {
            var searchPath = environment.TryGetValue("PATH", out var configuredPath)
                ? configuredPath : Environment.GetEnvironmentVariable("PATH");
            var executable = ProcessTools.FindOnPathInPath(command, searchPath, ".exe", ".cmd", ".bat");
            if (executable == null) return null;
            var actual = executable;
            (int ExitCode, string Stdout, string Stderr) r;
            if (Path.GetExtension(executable).Equals(".cmd", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(executable).Equals(".bat", StringComparison.OrdinalIgnoreCase))
            {
                actual = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                var raw = $"/d /s /c \"\"{executable}\" {string.Join(" ", args)}\"";
                r = await ProcessTools.RunCaptureRawAsync(actual, raw, timeout: TimeSpan.FromSeconds(15), ct: _cancellationToken, environment: environment).ConfigureAwait(false);
            }
            else r = await ProcessTools.RunCaptureAsync(actual, args, environment: environment, timeout: TimeSpan.FromSeconds(15), ct: _cancellationToken).ConfigureAwait(false);
            return r.ExitCode == 0 ? r.Stdout.Trim().Split('\n').LastOrDefault()?.Trim() : null;
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    private void ValidateDshStrataProvider(string modelId, string baseUrl, string apiKey)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dshHome = Environment.GetEnvironmentVariable("DSH_HOME");
        if (string.IsNullOrWhiteSpace(dshHome)) dshHome = Path.Combine(userProfile, ".dsh");
        var patch = Path.Combine(dshHome, "profiles", "web", "cordis.patch.yml");
        if (!File.Exists(patch))
        {
            LogService.Info($"WARNING: DSH patch file not found at usual path '{patch}'. Verify its custom provider points to {baseUrl}/v1 and its model ID is '{modelId}'.");
            return;
        }
        var text = File.ReadAllText(patch);
        if (!text.Contains(modelId, StringComparison.Ordinal))
            throw new InvalidOperationException($"Selected Strata model ID '{modelId}' is not present in DSH's cordis.patch.yml. Update the DSH model entry to this exact ID. File: {patch}");
        var expectedUrl = baseUrl.TrimEnd('/') + "/v1";
        if (!text.Contains(expectedUrl, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"DSH's cordis.patch.yml does not point to {expectedUrl}. Update the provider baseURL before launching Strata. File: {patch}");
        LogService.Info($"Validated DSH provider model ID and endpoint in {patch}.");
    }

    private static Process? TryGetProcess(int pid)
    {
        try { return Process.GetProcessById(pid); }
        catch { return null; }
    }

    private static string? TryGetExecutablePath(int pid)
    {
        try
        {
            using var target = Process.GetProcessById(pid);
            var mainPath = target.MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(mainPath)) return mainPath;
        }
        catch { }
        const uint ProcessQueryLimitedInformation = 0x1000;
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new StringBuilder(32768);
            uint length = (uint)buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref length) ? buffer.ToString() : null;
        }
        catch { return null; }
        finally { _ = CloseHandle(handle); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder executablePath, ref uint size);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    private static bool SamePath(string left, string right)
    {
        try { return Path.GetFullPath(left).Equals(Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private static async Task<bool> WaitForProcessAsync(Process process, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try { await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ProcessTools.StopTree(process, "cancelled external command");
            throw;
        }
        catch (OperationCanceledException) { return false; }
    }
}
