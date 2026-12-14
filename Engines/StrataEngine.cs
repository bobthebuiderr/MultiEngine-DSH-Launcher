using System.Text.RegularExpressions;

namespace DSHLauncher;

/// <summary>Strata Terminal, serving a saved profile. Strata owns the profile; the launcher never rewrites it.</summary>
internal sealed class StrataEngine : IInferenceEngine
{
    private static readonly Logger Log = LogService.For("strata");
    private string _exe = "", _dir = "", _profileDirectory = "", _helpText = "", _profileJson = "", _apiKey = "local";
    private List<string> _tokens = [];

    public InferenceEngine Id => InferenceEngine.Strata;
    public string Name => "Strata Terminal";
    public EngineCapabilities Capabilities { get; } = new("Saved Strata profile", true, false, true, false);

    public async Task ValidateAsync(EngineContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var o = ctx.Options; var request = ctx.Request;
        _exe = ProcessPlanner.ValidateExecutable(StrataProfileStore.ResolveCliExecutable(o));
        _dir = Path.GetDirectoryName(_exe)!;
        _profileDirectory = StrataProfileStore.ResolveDirectory(o);

        ctx.Status("Checking Strata profile CLI...");
        if (string.IsNullOrWhiteSpace(request.StrataProfileName))
            throw new InvalidOperationException("No saved Strata profile was selected. Reopen the launcher and choose a profile.");
        var profileEnvironment = ProfileEnvironment();
        var help = await ProcessTools.RunCaptureExternalAsync(_exe, ["serve", "--help"], _dir, TimeSpan.FromSeconds(20), ct, profileEnvironment).ConfigureAwait(false);
        _helpText = help.Stdout + Environment.NewLine + help.Stderr;
        if (help.ExitCode != 0 || !Regex.IsMatch(_helpText, "(?m)--profile"))
            throw new InvalidOperationException($"The configured Strata CLI does not support saved-profile serving ('strata serve --profile'). Configure the current Strata Terminal CLI wrapper (strata.cmd/strata.ps1), not the older Strata executable. Executable: {_exe}{Environment.NewLine}{_helpText}");
        var list = await ProcessTools.RunCaptureExternalAsync(_exe, ["profile", "list"], _dir, TimeSpan.FromSeconds(20), ct, profileEnvironment).ConfigureAwait(false);
        if (list.ExitCode != 0)
            throw new InvalidOperationException($"Strata could not enumerate saved profiles. Check the profile store and CLI installation.\r\n{list.Stdout}\r\n{list.Stderr}");
        var show = await ShowProfileAsync(request.StrataProfileName, ct).ConfigureAwait(false);
        if (show.ExitCode != 0)
            throw new InvalidOperationException($"Strata CLI could not load the selected profile '{request.StrataProfileName}'.\r\n{show.Stdout}\r\n{show.Stderr}");
        _profileJson = show.Stdout;

        var parsed = TextParsing.ParseArguments(request.ServerArgumentsText);
        TextParsing.PrepareStrataProfileArguments(parsed);
        _tokens = ctx.Secrets != null ? ctx.Secrets.ResolveArguments(parsed) : parsed;

        ctx.Environment.TryGetValue("LLAMA_CPP_API_KEY", out var llamaKey);
        ctx.Environment.TryGetValue("STRATA_API_KEY", out var strataKey);
        _apiKey = FirstNonEmpty(llamaKey, strataKey, Environment.GetEnvironmentVariable("LLAMA_CPP_API_KEY"), Environment.GetEnvironmentVariable("STRATA_API_KEY"), "local");
        SecretRedactor.Register(_apiKey);
    }

    public async Task<EngineStartResult> StartAsync(EngineContext ctx, CancellationToken ct)
    {
        var o = ctx.Options; var request = ctx.Request;
        // Re-read the profile right before launch: it may have been edited since validation.
        var current = await ShowProfileAsync(request.StrataProfileName, ct).ConfigureAwait(false);
        if (current.ExitCode != 0)
            throw new InvalidOperationException($"Strata could not refresh the selected profile immediately before launch.\r\n{current.Stdout}\r\n{current.Stderr}");
        _profileJson = current.Stdout;
        var endpoint = StrataProfileStore.ReadEndpoint(_profileJson, o.StrataHostAddress, o.StrataPort);
        var hostAndPort = $"{FormatHost(endpoint.Host)}:{endpoint.Port}";
        var baseUrl = $"http://{hostAndPort}";
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["STRATA_API_KEY"] = _apiKey,
            ["STRATA_PROFILE_DIR"] = _profileDirectory
        };
        var exposure = NetworkPolicy.Assess(endpoint.Host);

        // A port owner may be a Desktop-managed runtime or another profile. Never terminate it by PID:
        // Strata owns its runtime lifecycle and process tree.
        ctx.Status("Checking whether the selected Strata profile is already serving...");
        var expectedModelId = StrataProfileStore.ReadModelId(_profileJson);
        var ownerPid = WindowsProcessLookup.GetPortOwner(endpoint.Host, endpoint.Port);
        if (ownerPid.HasValue)
        {
            var healthy = await NetworkChecks.IsInferenceHealthyAsync(baseUrl, _apiKey, ct: ct).ConfigureAwait(false);
            var ids = healthy ? await NetworkChecks.GetModelIdsAsync(baseUrl, _apiKey, ct).ConfigureAwait(false) : new List<string>();
            var managedVerified = false;
            if (!request.ForceRestart && !string.IsNullOrWhiteSpace(expectedModelId))
            {
                var verify = await ProcessTools.RunCaptureExternalAsync(_exe,
                    ["runtime", "verify", "--profile", request.StrataProfileName, "--wait", "15", "--output", "json"],
                    _dir, TimeSpan.FromSeconds(25), ct, env).ConfigureAwait(false);
                managedVerified = verify.ExitCode == 0;
                if (!managedVerified)
                    Log.Info($"Strata runtime verification did not confirm an owned instance for profile '{request.StrataProfileName}': {verify.Stdout} {verify.Stderr}");
            }
            var identityMatches = string.IsNullOrWhiteSpace(expectedModelId) || ids.Contains(expectedModelId, StringComparer.Ordinal);
            if (healthy && ids.Count > 0 && identityMatches && managedVerified)
            {
                var reusedId = expectedModelId ?? ids[0];
                Log.Info($"Reusing healthy Strata runtime verified for profile '{request.StrataProfileName}' and model '{reusedId}'. The existing runtime remains externally owned.");
                var external = ctx.Supervisor.RegisterExternal("inference", ownerPid.Value, ProcessInfo.TryGetExecutablePath(ownerPid.Value) ?? "strata runtime");
                return Build(baseUrl, hostAndPort, reusedId, expectedModelId, exposure, external, started: false, reused: true,
                    "(reused Strata-managed profile runtime; not owned by this launcher)", "", "", ["Reused a Strata-managed runtime; it is externally owned and will not be stopped by this launcher."]);
            }
            var reason = healthy
                ? $"The endpoint reports {(ids.Count == 0 ? "no model IDs" : string.Join(", ", ids))}; the selected profile resolves to '{expectedModelId ?? "an unknown model ID"}', and Strata runtime verification {(managedVerified ? "succeeded" : "did not confirm this profile's managed runtime")}."
                : "The process on the configured Strata port is not a healthy Strata API.";
            throw new InvalidOperationException($"Port {endpoint.Port} is already occupied (PID {ownerPid}). {reason} Stop the existing profile from Strata first, or change the selected profile's host/port. This launcher will not terminate a Desktop-managed or otherwise external Strata process.");
        }

        LogService.Rotate(o, "strata-server-*.log");
        var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var stdout = Path.Combine(o.Paths.LogsDirectory, $"strata-server-{timestamp}.stdout.log");
        var stderr = Path.Combine(o.Paths.LogsDirectory, $"strata-server-{timestamp}.stderr.log");
        var allArgs = new List<string> { "serve", "--profile", request.StrataProfileName };
        allArgs.AddRange(_tokens);
        ctx.Status($"Starting Strata profile '{request.StrataProfileName}'...");
        var logged = ProcessTools.StartLoggedExternal(_exe, allArgs, _dir, env, stdout, stderr);
        var managed = ctx.Supervisor.RegisterOwned("inference", logged.Process, _exe, ProcessLifetime.StopOnLauncherExit,
            stopOnStartupFailure: true, logged, [stdout, stderr], supportsCtrlC: false);
        Log.Info($"Strata profile '{request.StrataProfileName}' started through '{_exe}' (launcher process PID {logged.Process.Id}).");
        return Build(baseUrl, hostAndPort, expectedModelId ?? "", expectedModelId, exposure, managed, started: true, reused: false, stderr, stdout, stderr, []);
    }

    private EngineStartResult Build(string baseUrl, string hostAndPort, string servedId, string? expectedId, ExposureAssessment exposure,
        ManagedProcess process, bool started, bool reused, string log, string stdout, string stderr, IReadOnlyList<string> notes) => new()
    {
        ServedModelId = servedId,
        BaseUrl = baseUrl,
        HostAndPort = hostAndPort,
        ApiKey = _apiKey,
        StartedByLauncher = started,
        Reused = reused,
        InferenceLog = log, StdoutLog = stdout, StderrLog = stderr,
        Process = process,
        Exposure = exposure,
        Notes = notes,
        ExpectedModelId = expectedId,
        StrataExecutable = _exe,
        StrataDirectory = _dir,
        StrataProfileDirectory = _profileDirectory
    };

    public async Task<EngineStartResult> VerifyAsync(EngineContext ctx, EngineStartResult started, CancellationToken ct)
    {
        if (started.Reused) return started;
        var o = ctx.Options;
        var process = started.Process?.Process ?? throw new InvalidOperationException("The Strata process handle is not available.");
        var profile = ctx.Request.StrataProfileName;
        var startedAt = DateTime.UtcNow;
        var deadline = startedAt.AddSeconds(o.StartupTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            process.Refresh();
            if (process.HasExited)
                throw new InvalidOperationException($"Strata exited during profile startup (exit code {process.ExitCode}).\r\n\r\n{LogService.Tail(started.StderrLog)}");
            ctx.Status($"Loading Strata profile '{profile}'... {(int)(DateTime.UtcNow - startedAt).TotalSeconds}s elapsed");
            if (await NetworkChecks.IsInferenceHealthyAsync(started.BaseUrl, started.ApiKey, ct: ct).ConfigureAwait(false))
            {
                var ids = await NetworkChecks.GetModelIdsAsync(started.BaseUrl, started.ApiKey, ct).ConfigureAwait(false);
                if (ids.Count > 0)
                {
                    if (!string.IsNullOrWhiteSpace(started.ExpectedModelId) && !ids.Contains(started.ExpectedModelId, StringComparer.Ordinal))
                        throw new InvalidOperationException($"Strata started profile '{profile}' but /v1/models reports [{string.Join(", ", ids)}], which does not include the profile's effective model ID '{started.ExpectedModelId}'. The launcher will stop this mismatched process.");
                    var actual = started.ExpectedModelId ?? ids[0];
                    Log.Info($"Verified Strata profile '{profile}' API identity: {actual} (advertised IDs: {string.Join(", ", ids)}).");
                    return started with { ServedModelId = actual };
                }
            }
            await Task.Delay(o.HealthPollMilliseconds, ct).ConfigureAwait(false);
        }
        throw new TimeoutException($"Strata profile '{profile}' did not become healthy within {o.StartupTimeoutSeconds} seconds.\r\n\r\n{LogService.Tail(started.StderrLog)}");
    }

    public async Task<EngineHealth> GetHealthAsync(EngineStartResult started, CancellationToken ct)
    {
        var alive = started.Process == null || !started.Process.HasExited;
        if (!alive) return new EngineHealth(false, false, "process exited");
        var ready = await NetworkChecks.IsInferenceHealthyAsync(started.BaseUrl, started.ApiKey, ct: ct).ConfigureAwait(false);
        return new EngineHealth(true, ready, ready ? "ready" : "not ready");
    }

    public async Task StopAsync(EngineContext ctx, EngineStartResult started, CancellationToken ct)
    {
        if (started.Process != null) await ctx.Supervisor.StopAsync(started.Process, "stop requested", ct).ConfigureAwait(false);
    }

    private Dictionary<string, string> ProfileEnvironment() => new(StringComparer.OrdinalIgnoreCase) { ["STRATA_PROFILE_DIR"] = _profileDirectory };

    private Task<(int ExitCode, string Stdout, string Stderr)> ShowProfileAsync(string name, CancellationToken ct) =>
        ProcessTools.RunCaptureExternalAsync(_exe, ["profile", "show", name, "--effective", "--output", "json"], _dir, TimeSpan.FromSeconds(20), ct, ProfileEnvironment());

    private static string FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "local";

    private static string FormatHost(string host) =>
        System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{host.Trim('[', ']')}]" : host;
}
