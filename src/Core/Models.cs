using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;

namespace DSHLauncher;

internal enum InferenceEngine { LlamaCpp, Strata }

internal sealed class LauncherOptions
{
    public string LlamaServer { get; set; } = @"C:\AI\llama-rocm\llama-server.exe";
    public string LlamaDirectory { get; set; } = @"C:\AI\llama-rocm";
    public string ModelDirectory { get; set; } = @"C:\AI\models";
    public string StrataExecutable { get; set; } = "";
    public string StrataDirectory { get; set; } = "";
    public string StrataProfileDirectory { get; set; } = "";
    /// <summary>Optional log folder. Empty (the default) means "&lt;data root&gt;\logs"; relative paths are relative to the data root.</summary>
    public string LogDirectory { get; set; } = "";
    /// <summary>Debug, Info, Warn or Error.</summary>
    public string LogLevel { get; set; } = "Info";
    public string LlamaHostAddress { get; set; } = "127.0.0.1";
    public int LlamaPort { get; set; } = 8080;
    public string StrataHostAddress { get; set; } = "127.0.0.1";
    public int StrataPort { get; set; } = 8080;
    public string SearxngBaseUrl { get; set; } = "http://127.0.0.1:8081";
    public string SearxngComposeDirectory { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "searxng");
    public string SearxngContainerName { get; set; } = "";
    public string DshCommandPath { get; set; } = "";
    public string DshWebUrl { get; set; } = "http://127.0.0.1:3080";
    public int LogRetentionCount { get; set; } = 20;
    public int StartupTimeoutSeconds { get; set; } = 300;
    public int HealthPollMilliseconds { get; set; } = 500;
    public int PortReleaseTimeoutSeconds { get; set; } = 30;
    public int SearxngStartupTimeoutSeconds { get; set; } = 90;
    public int SearxngComposeTimeoutSeconds { get; set; } = 120;
    public int DockerStartupTimeoutSeconds { get; set; } = 180;
    public int RecentFolderLimit { get; set; } = 10;
    public int MinRecommendedContext { get; set; } = 32768;
    public bool KeepWindowsOnTop { get; set; } = false;
    public string DefaultModelName { get; set; } = "";

    // ---- Network exposure policy (applies to llama.cpp; Strata is always loopback-only) ----
    /// <summary>Must be true before llama-server may bind to anything other than loopback (0.0.0.0, LAN addresses, hostnames).</summary>
    public bool AllowNetworkExposure { get; set; } = false;
    /// <summary>Must additionally be true to expose llama-server without --api-key / --api-key-file / LLAMA_API_KEY.</summary>
    public bool AllowUnauthenticatedNetworkExposure { get; set; } = false;

    // ---- Process execution ----
    /// <summary>Execution policy passed to powershell.exe when a .ps1 command must be run: Bypass, RemoteSigned, AllSigned, Unrestricted or Default (do not pass one).</summary>
    public string PowerShellExecutionPolicy { get; set; } = "Bypass";
    /// <summary>How long an owned process gets to exit after a graceful stop request before it is force-terminated.</summary>
    public int ProcessTerminationTimeoutSeconds { get; set; } = 10;

    // ---- Startup / recovery ----
    public int DshStartupTimeoutSeconds { get; set; } = 60;
    /// <summary>Wait for DshWebUrl to answer before reporting the launch as ready.</summary>
    public bool VerifyDshHttp { get; set; } = true;
    /// <summary>If startup fails after the launcher started SearXNG, stop it again so the machine returns to its previous state.</summary>
    public bool RollbackSearxngOnFailedStartup { get; set; } = true;
    /// <summary>Restart an inference server that the launcher owns if it exits unexpectedly.</summary>
    public bool AutoRestartInference { get; set; } = false;
    public int MaxAutoRestarts { get; set; } = 3;
    /// <summary>Run a real one-token generation as a readiness probe every N seconds. 0 disables the automatic probe (the Supervisor still offers a manual one).</summary>
    public int GenerationProbeIntervalSeconds { get; set; } = 0;
    /// <summary>Warn before launch when other inference servers are running or GPU memory is already heavily used.</summary>
    public bool CheckResourcesBeforeLaunch { get; set; } = true;
    public int GpuMemoryWarningPercent { get; set; } = 70;
    public int BackupRetentionCount { get; set; } = 10;

    [JsonIgnore]
    public string LlamaBaseUrl => $"http://{FormatHost(NetworkPolicy.ClientHostFor(LlamaHostAddress))}:{LlamaPort}";
    [JsonIgnore]
    public string LlamaClientHostAndPort => $"{FormatHost(NetworkPolicy.ClientHostFor(LlamaHostAddress))}:{LlamaPort}";
    [JsonIgnore]
    public string StrataBaseUrl => $"http://{FormatHost(StrataHostAddress)}:{StrataPort}";
    [JsonIgnore]
    public string StrataHostAndPort => $"{FormatHost(StrataHostAddress)}:{StrataPort}";

    private static string FormatHost(string host) =>
        IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{host}]"
            : host;
    /// <summary>The resolved data directories. Set by <see cref="AppPaths.LoadOptions(LauncherPaths)"/>; never serialised.</summary>
    [JsonIgnore]
    public LauncherPaths Paths { get; set; } = null!;

    public const string DefaultLlamaArguments =
        "# llama-server arguments, one argument per line.\r\n" +
        "# Model, alias, host and port are managed by this launcher.\r\n" +
        "--device\r\nROCm0\r\n-ngl\r\n99\r\n-c\r\n65536\r\n--parallel\r\n1\r\n" +
        "--flash-attn\r\non\r\n--cache-type-k\r\nq4_0\r\n--cache-type-v\r\nq4_0\r\n--jinja\r\n";

    public const string DefaultStrataArguments =
        "# Optional Strata serve overrides, one argument per line.\r\n" +
        "# The selected saved profile supplies the model, context, engine settings, host and port.\r\n" +
        "# Keep this file empty unless you intentionally want a command-line override.\r\n";

    public const string DefaultDshEnvironment =
        "# Extra environment variables passed to DSH (KEY=VALUE, one per line).\r\n" +
        "# Lines starting with # are ignored.\r\n" +
        "# SEARXNG_BASE_URL is managed automatically by this launcher.\r\n";
}

internal sealed class LauncherState
{
    public string LastModel { get; set; } = "";
    public string LastStrataProfile { get; set; } = "";
    public List<string> RecentFolders { get; set; } = [];
    public bool SkipSearxng { get; set; }
    public string LastEngine { get; set; } = "";
}

internal sealed class LaunchRequest
{
    public InferenceEngine Engine { get; init; }
    public string ModelPath { get; init; } = "";
    public string ModelId { get; init; } = "";
    public string ModelAlias { get; init; } = "";
    public string StrataProfileName { get; init; } = "";
    public string Workspace { get; init; } = "";
    public bool ForceRestart { get; init; }
    public bool UpdateDsh { get; init; }
    public bool SkipSearxng { get; init; }
    public string ServerArgumentsText { get; init; } = "";
    public string DshEnvironmentText { get; init; } = "";
    public Dictionary<string, string> ExtraEnvironment { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class RunningSession
{
    public required InferenceEngine Engine { get; init; }
    public required string ModelId { get; set; }
    public required string BaseUrl { get; init; }
    public required string DshWebUrl { get; init; }
    public required string Workspace { get; init; }
    public required string Details { get; set; }
    public required string InferenceLog { get; set; }
    public string InferenceStdoutLog { get; set; } = "";
    public string InferenceStderrLog { get; set; } = "";
    public string ApiKey { get; init; } = "";
    public required string DshStdoutLog { get; set; }
    public required string DshStderrLog { get; set; }
    public Process? InferenceProcess { get; set; }
    public Process? DshProcess { get; set; }
    public bool InferenceStartedByLauncher { get; set; }
    public bool SkipSearxng { get; init; }
    public DateTime StartedAt { get; init; } = DateTime.Now;

    /// <summary>Where the inference API listens, and whether that reaches beyond this machine.</summary>
    public ExposureAssessment Exposure { get; init; } = new(ExposureKind.Loopback, "127.0.0.1", ["127.0.0.1"]);
    public string StrataExecutable { get; init; } = "";
    public string StrataDirectory { get; init; } = "";
    public string StrataProfileDirectory { get; init; } = "";
    public string StrataProfileName { get; init; } = "";
    public string ModelPath { get; init; } = "";

    /// <summary>Operations that act on this session (restart, shutdown, process table, health). Set by the orchestrator.</summary>
    public required ISessionController Controller { get; init; }
}

/// <summary>What the Supervisor window may ask of a running session. Every operation respects process ownership.</summary>
internal interface ISessionController
{
    ProcessSupervisor Supervisor { get; }
    ShutdownCoordinator Shutdown { get; }
    HealthMonitor Health { get; }
    LauncherOptions Options { get; }
    /// <summary>Raised for events the user should see (automatic recovery, unexpected exits).</summary>
    event Action<string>? Notice;
    bool CanRestartInference(out string reason);
    Task RestartInferenceAsync(CancellationToken ct);
    Task RestartDshAsync(CancellationToken ct);
}
