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
    public string LogDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar), "data", "logs");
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

    [JsonIgnore]
    public string LlamaBaseUrl => $"http://{FormatHost(LlamaHostAddress)}:{LlamaPort}";
    [JsonIgnore]
    public string StrataBaseUrl => $"http://{FormatHost(StrataHostAddress)}:{StrataPort}";
    [JsonIgnore]
    public string StrataHostAndPort => $"{FormatHost(StrataHostAddress)}:{StrataPort}";

    private static string FormatHost(string host) =>
        IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{host}]"
            : host;
    [JsonIgnore]
    public string DshEnvConfigPath => Path.Combine(AppContext.BaseDirectory, "data", "dsh-env.txt");
    [JsonIgnore]
    public string LlamaArgsConfigPath => Path.Combine(AppContext.BaseDirectory, "data", "llama-server-args.txt");
    [JsonIgnore]
    public string StrataArgsConfigPath => Path.Combine(AppContext.BaseDirectory, "data", "strata-serve-args.txt");
    [JsonIgnore]
    public string StatePath => Path.Combine(AppContext.BaseDirectory, "data", "launcher-state.json");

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
    public required string ModelId { get; init; }
    public required string BaseUrl { get; init; }
    public required string DshWebUrl { get; init; }
    public required string Workspace { get; init; }
    public required string Details { get; init; }
    public required string InferenceLog { get; init; }
    public string InferenceStdoutLog { get; init; } = "";
    public string InferenceStderrLog { get; init; } = "";
    public string ApiKey { get; init; } = "";
    public required string DshStdoutLog { get; init; }
    public required string DshStderrLog { get; init; }
    public Process? InferenceProcess { get; set; }
    public Process? DshProcess { get; set; }
    public bool InferenceStartedByLauncher { get; set; }
    public bool SkipSearxng { get; init; }
    public DateTime StartedAt { get; init; } = DateTime.Now;
}
