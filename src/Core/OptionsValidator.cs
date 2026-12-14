namespace DSHLauncher;

/// <summary>Validates launcher-config.json. Extracted from Program so that it can be tested and reused.</summary>
internal static class OptionsValidator
{
    private static readonly string[] ExecutionPolicies = ["Bypass", "RemoteSigned", "AllSigned", "Unrestricted", "Default"];

    public static void Validate(LauncherOptions o)
    {
        Required(o.LlamaServer, nameof(o.LlamaServer));
        Required(o.LlamaDirectory, nameof(o.LlamaDirectory));
        Required(o.ModelDirectory, nameof(o.ModelDirectory));
        HostAddress(o.LlamaHostAddress, nameof(o.LlamaHostAddress));
        HostAddress(o.StrataHostAddress, nameof(o.StrataHostAddress));
        Range(o.LlamaPort, 1, 65535, "LlamaPort");
        Range(o.StrataPort, 1, 65535, "StrataPort");
        Range(o.StartupTimeoutSeconds, 10, 3600, nameof(o.StartupTimeoutSeconds));
        Range(o.HealthPollMilliseconds, 100, 10000, nameof(o.HealthPollMilliseconds));
        Range(o.PortReleaseTimeoutSeconds, 1, 600, nameof(o.PortReleaseTimeoutSeconds));
        Range(o.SearxngStartupTimeoutSeconds, 10, 3600, nameof(o.SearxngStartupTimeoutSeconds));
        Range(o.SearxngComposeTimeoutSeconds, 1, 3600, nameof(o.SearxngComposeTimeoutSeconds));
        Range(o.DockerStartupTimeoutSeconds, 1, 3600, nameof(o.DockerStartupTimeoutSeconds));
        Range(o.MinRecommendedContext, 1024, 1048576, nameof(o.MinRecommendedContext));
        Range(o.RecentFolderLimit, 1, 100, nameof(o.RecentFolderLimit));
        Range(o.LogRetentionCount, 1, 200, nameof(o.LogRetentionCount));
        Range(o.ProcessTerminationTimeoutSeconds, 1, 300, nameof(o.ProcessTerminationTimeoutSeconds));
        Range(o.DshStartupTimeoutSeconds, 5, 3600, nameof(o.DshStartupTimeoutSeconds));
        Range(o.MaxAutoRestarts, 0, 20, nameof(o.MaxAutoRestarts));
        Range(o.GenerationProbeIntervalSeconds, 0, 86400, nameof(o.GenerationProbeIntervalSeconds));
        Range(o.GpuMemoryWarningPercent, 1, 100, nameof(o.GpuMemoryWarningPercent));
        Range(o.BackupRetentionCount, 1, 200, nameof(o.BackupRetentionCount));
        HttpUrl(o.SearxngBaseUrl, nameof(o.SearxngBaseUrl));
        HttpUrl(o.DshWebUrl, nameof(o.DshWebUrl));

        if (!ExecutionPolicies.Contains(o.PowerShellExecutionPolicy ?? "", StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException($"PowerShellExecutionPolicy must be one of: {string.Join(", ", ExecutionPolicies)}.");
        if (!Enum.TryParse<LogLevel>(o.LogLevel, ignoreCase: true, out _))
            throw new InvalidDataException("LogLevel must be one of: Debug, Info, Warn, Error.");

        // Network exposure is a deliberate decision: binding beyond loopback needs an explicit opt-in.
        var exposure = NetworkPolicy.Assess(o.LlamaHostAddress);
        if (!exposure.IsLoopbackOnly && !o.AllowNetworkExposure)
            throw new InvalidDataException(
                $"LlamaHostAddress '{o.LlamaHostAddress}' is {exposure.Summary}. Use 127.0.0.1, or set \"AllowNetworkExposure\": true in launcher-config.json to confirm that you want to serve other machines.");
        if (!NetworkPolicy.IsLoopbackHost(o.StrataHostAddress))
            throw new InvalidDataException($"StrataHostAddress '{o.StrataHostAddress}' is not a loopback address. This launcher only connects to a local Strata API (127.0.0.1, ::1 or localhost).");
    }

    private static void Required(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException($"{name} cannot be empty in launcher-config.json.");
    }

    private static void Range(int value, int min, int max, string name)
    {
        if (value < min || value > max) throw new InvalidDataException($"{name} must be between {min} and {max}.");
    }

    private static void HttpUrl(string? value, string name)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidDataException($"{name} must be an absolute HTTP or HTTPS URL in launcher-config.json.");
    }

    private static void HostAddress(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException($"{name} cannot be empty in launcher-config.json.");
        var host = value.Trim();
        if (!string.Equals(value, host, StringComparison.Ordinal) ||
            (!System.Net.IPAddress.TryParse(host, out _) && Uri.CheckHostName(host) == UriHostNameType.Unknown))
            throw new InvalidDataException($"{name} must be a hostname or IP address without a scheme or port in launcher-config.json.");
    }
}
