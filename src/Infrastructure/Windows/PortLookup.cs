using System.Net;
using System.Text.RegularExpressions;

namespace DSHLauncher;

internal static class WindowsProcessLookup
{
    public static int? GetPortOwner(string address, int port)
    {
        try
        {
            var netstat = Path.Combine(Environment.SystemDirectory, "netstat.exe");
            var result = ProcessTools.RunCaptureAsync(netstat, ["-ano", "-p", "tcp"],
                timeout: TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"netstat.exe returned exit code {result.ExitCode}: {result.Stderr}");

            var expectedAddresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                address.Trim('[', ']')
            };
            if (IPAddress.TryParse(address.Trim('[', ']'), out var literal))
                expectedAddresses.Add(literal.ToString());
            else
            {
                foreach (var resolved in Dns.GetHostAddresses(address))
                    expectedAddresses.Add(resolved.ToString());
            }

            var requestedWildcard = address is "0.0.0.0" or "::";
            foreach (var raw in result.Stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = Regex.Split(raw.Trim(), @"\s+");
                if (parts.Length < 5 || !parts[0].Equals("TCP", StringComparison.OrdinalIgnoreCase)) continue;
                if (!parts[^2].Equals("LISTENING", StringComparison.OrdinalIgnoreCase)) continue;
                var local = parts[1];
                var colon = local.LastIndexOf(':');
                if (colon < 0 || !int.TryParse(local[(colon + 1)..], out var localPort) || localPort != port) continue;
                var localAddress = local[..colon].Trim('[', ']');
                var wildcard = localAddress is "0.0.0.0" or "::" or "*";
                if (!requestedWildcard && !wildcard && !expectedAddresses.Contains(localAddress)) continue;
                if (int.TryParse(parts[^1], out var pid)) return pid;
            }
            return null;
        }
        catch (Exception ex)
        {
            LogService.Error($"Could not reliably inspect TCP port {port}: {ex.Message}");
            throw new InvalidOperationException(
                $"Could not reliably determine which process owns TCP port {port}. The launcher will not assume the port is free. Details: {ex.Message}", ex);
        }
    }
}
