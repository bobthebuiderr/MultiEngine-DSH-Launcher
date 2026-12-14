using System.Net;
using System.Net.Sockets;

namespace DSHLauncher;

internal enum ExposureKind
{
    /// <summary>Reachable only from this machine.</summary>
    Loopback,
    /// <summary>0.0.0.0 or :: — every network interface.</summary>
    Wildcard,
    /// <summary>A specific non-loopback address or a hostname that resolves to one.</summary>
    Network,
    /// <summary>A hostname that could not be resolved; treated as exposed because the real bind address is unknown.</summary>
    Unknown
}

internal sealed record ExposureAssessment(ExposureKind Kind, string Host, IReadOnlyList<string> Addresses)
{
    public bool IsLoopbackOnly => Kind == ExposureKind.Loopback;

    public string Summary => Kind switch
    {
        ExposureKind.Loopback => $"Loopback only ({Host}) — not reachable from other machines",
        ExposureKind.Wildcard => $"ALL NETWORK INTERFACES ({Host}) — reachable from the network",
        ExposureKind.Network => $"NETWORK-REACHABLE ({Host} → {string.Join(", ", Addresses)})",
        _ => $"UNKNOWN bind address ({Host} could not be resolved) — assumed network-reachable"
    };
}

/// <summary>
/// One network-security policy shared by every inference engine:
/// loopback by default, explicit opt-in for network exposure, authentication required when exposed.
/// </summary>
internal static class NetworkPolicy
{
    /// <summary>Classifies a bind address (IPv4, IPv6, wildcard or hostname). <paramref name="resolver"/> exists for tests.</summary>
    public static ExposureAssessment Assess(string? host, Func<string, IPAddress[]>? resolver = null)
    {
        var clean = (host ?? "").Trim().Trim('[', ']');
        if (clean.Length == 0) return new ExposureAssessment(ExposureKind.Unknown, host ?? "", []);

        if (clean.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return new ExposureAssessment(ExposureKind.Loopback, clean, ["127.0.0.1", "::1"]);

        if (IPAddress.TryParse(clean, out var literal)) return Classify(clean, [literal]);

        try
        {
            var resolved = (resolver ?? Dns.GetHostAddresses)(clean);
            return resolved.Length == 0 ? new ExposureAssessment(ExposureKind.Unknown, clean, []) : Classify(clean, resolved);
        }
        catch (Exception)
        {
            return new ExposureAssessment(ExposureKind.Unknown, clean, []);
        }
    }

    private static ExposureAssessment Classify(string host, IPAddress[] addresses)
    {
        var rendered = addresses.Select(a => a.ToString()).ToList();
        var normalized = addresses.Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToList();
        if (normalized.Any(a => a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any)))
            return new ExposureAssessment(ExposureKind.Wildcard, host, rendered);
        if (normalized.All(IPAddress.IsLoopback))
            return new ExposureAssessment(ExposureKind.Loopback, host, rendered);
        return new ExposureAssessment(ExposureKind.Network, host, rendered);
    }

    public static bool IsLoopbackHost(string? host) => Assess(host).IsLoopbackOnly;

    /// <summary>
    /// Wildcard addresses are valid to bind to but not to connect to (connecting to 0.0.0.0 fails on Windows),
    /// so health checks use the matching loopback address instead.
    /// </summary>
    public static string ClientHostFor(string? host)
    {
        var clean = (host ?? "").Trim().Trim('[', ']');
        if (IPAddress.TryParse(clean, out var address))
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (address.Equals(IPAddress.Any)) return "127.0.0.1";
            if (address.Equals(IPAddress.IPv6Any)) return "::1";
        }
        return clean.Length == 0 ? "127.0.0.1" : clean;
    }

    /// <summary>
    /// Decides whether a llama.cpp launch may proceed. Throws with an actionable message when the configuration
    /// would expose an unauthenticated API without an informed decision. Returns warnings for allowed-but-risky setups.
    /// </summary>
    public static IReadOnlyList<string> EvaluateLlamaLaunch(LauncherOptions options, IReadOnlyList<string> arguments, IDictionary<string, string>? environment)
    {
        var exposure = Assess(options.LlamaHostAddress);
        var warnings = new List<string>();
        if (exposure.IsLoopbackOnly) return warnings;

        if (!options.AllowNetworkExposure)
            throw new InvalidOperationException(
                $"llama-server is configured to listen on '{options.LlamaHostAddress}', which is {exposure.Summary}.\r\n\r\n" +
                "To keep your GPU and model private the launcher only binds to loopback by default. " +
                "Set LlamaHostAddress to 127.0.0.1, or set \"AllowNetworkExposure\": true in launcher-config.json if you really intend to serve other machines.");

        var authenticated = HasLlamaAuthentication(arguments, environment);
        if (!authenticated)
        {
            if (!options.AllowUnauthenticatedNetworkExposure)
                throw new InvalidOperationException(
                    $"llama-server would be reachable from the network ({exposure.Summary}) with NO authentication.\r\n\r\n" +
                    "Anyone who can reach this port could use your GPU and the loaded model. Add --api-key (or --api-key-file) to llama-server-args.txt, " +
                    "or set LLAMA_API_KEY in dsh-env.txt. To accept the risk anyway, set \"AllowUnauthenticatedNetworkExposure\": true in launcher-config.json.");
            warnings.Add($"SECURITY: llama-server is exposed to the network ({exposure.Summary}) without authentication; this was explicitly allowed in launcher-config.json.");
        }
        else warnings.Add($"llama-server is exposed to the network ({exposure.Summary}); authentication is configured.");
        return warnings;
    }

    /// <summary>llama-server authenticates when it is given --api-key, --api-key-file or LLAMA_API_KEY.</summary>
    public static bool HasLlamaAuthentication(IReadOnlyList<string> arguments, IDictionary<string, string>? environment)
    {
        foreach (var token in arguments)
        {
            var name = token.Split('=', 2)[0];
            if (name.Equals("--api-key", StringComparison.OrdinalIgnoreCase) || name.Equals("--api-key-file", StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (environment != null && environment.TryGetValue("LLAMA_API_KEY", out var fromRequest) && !string.IsNullOrWhiteSpace(fromRequest)) return true;
        return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LLAMA_API_KEY"));
    }

    /// <summary>The key the launcher itself should present to llama-server (first of a comma-separated list), if one is configured.</summary>
    public static string? ExtractLlamaApiKey(IReadOnlyList<string> arguments, IDictionary<string, string>? environment)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var token = arguments[i];
            var parts = token.Split('=', 2);
            string? value = null;
            if (parts[0].Equals("--api-key", StringComparison.OrdinalIgnoreCase))
                value = parts.Length == 2 ? parts[1] : i + 1 < arguments.Count ? arguments[i + 1] : null;
            else if (parts[0].Equals("--api-key-file", StringComparison.OrdinalIgnoreCase))
            {
                var path = parts.Length == 2 ? parts[1] : i + 1 < arguments.Count ? arguments[i + 1] : null;
                try { if (path != null && File.Exists(path)) value = File.ReadLines(path).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)); } catch { }
            }
            if (!string.IsNullOrWhiteSpace(value)) return value.Split(',')[0].Trim();
        }
        if (environment != null && environment.TryGetValue("LLAMA_API_KEY", out var fromRequest) && !string.IsNullOrWhiteSpace(fromRequest)) return fromRequest.Split(',')[0].Trim();
        var fromProcess = Environment.GetEnvironmentVariable("LLAMA_API_KEY");
        return string.IsNullOrWhiteSpace(fromProcess) ? null : fromProcess.Split(',')[0].Trim();
    }
}
