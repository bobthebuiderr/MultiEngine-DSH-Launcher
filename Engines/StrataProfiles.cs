using System.Net;
using System.Text.Json;

namespace DSHLauncher;

internal sealed class StrataProfileChoice
{
    public required string Name { get; init; }
    public override string ToString() => Name;
}

internal readonly record struct StrataProfileEndpoint(string Host, int Port);

internal static class StrataProfileStore
{
    public static string ResolveDirectory(LauncherOptions options)
    {
        var environmentOverride = Environment.GetEnvironmentVariable("STRATA_PROFILE_DIR");
        var configured = !string.IsNullOrWhiteSpace(environmentOverride)
            ? environmentOverride
            : options.StrataProfileDirectory ?? "";
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured));
        var appData = Environment.GetEnvironmentVariable("APPDATA");
        if (string.IsNullOrWhiteSpace(appData))
            appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Roaming");
        return Path.Combine(appData, "Strata", "profiles");
    }

    public static string ResolveCliExecutable(LauncherOptions options)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dataDirectory = Environment.GetEnvironmentVariable("STRATA_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataDirectory)) dataDirectory = Path.Combine(localAppData, "Strata");
        var terminalBin = Path.Combine(dataDirectory, "terminal", "current", "bin");
        var configuredExecutable = Environment.ExpandEnvironmentVariables(options.StrataExecutable ?? "");
        var configuredExtension = Path.GetExtension(configuredExecutable);
        if ((configuredExtension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || configuredExtension.Equals(".ps1", StringComparison.OrdinalIgnoreCase) || configuredExtension.Equals(".bat", StringComparison.OrdinalIgnoreCase)) && File.Exists(configuredExecutable))
            return Path.GetFullPath(configuredExecutable);

        var terminalCandidates = new[]
        {
            Path.Combine(terminalBin, "strata.cmd"),
            Path.Combine(terminalBin, "strata.ps1"),
            Path.Combine(terminalBin, "strata.exe")
        };
        foreach (var candidate in terminalCandidates)
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        if (configuredExtension.Equals(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(configuredExecutable))
            return Path.GetFullPath(configuredExecutable);

        var onPath = ProcessTools.FindOnPath("strata", ".cmd", ".ps1", ".exe", ".bat");
        if (onPath != null) return onPath;

        var strataDirectory = Environment.ExpandEnvironmentVariables(options.StrataDirectory ?? "");
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configuredExecutable)) candidates.Add(configuredExecutable);
        if (!string.IsNullOrWhiteSpace(strataDirectory))
        {
            candidates.Add(Path.Combine(strataDirectory, "strata.cmd"));
            candidates.Add(Path.Combine(strataDirectory, "strata.ps1"));
            candidates.Add(Path.Combine(strataDirectory, "strata.exe"));
            candidates.Add(Path.Combine(strataDirectory, "target", "release", "strata.exe"));
        }
        foreach (var candidate in candidates)
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);

        throw new FileNotFoundException("Strata Terminal CLI was not found. Configure StrataExecutable to the installed strata.cmd/strata.ps1 wrapper (or place the 'strata' command on PATH). strata-desktop.exe is not a CLI substitute.", options.StrataExecutable);
    }

    public static List<StrataProfileChoice> Discover(LauncherOptions options)
    {
        var executable = ResolveCliExecutable(options);
        var workingDirectory = Path.GetDirectoryName(executable)!;
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["STRATA_PROFILE_DIR"] = ResolveDirectory(options)
        };
        var result = ProcessTools.RunCaptureExternalAsync(executable, ["profile", "list", "--output", "json"],
            workingDirectory, timeout: TimeSpan.FromSeconds(20), environment: environment).GetAwaiter().GetResult();
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"Strata could not list saved profiles. Check the Terminal CLI and profile store.\r\n{result.Stdout}\r\n{result.Stderr}");

        try
        {
            using var document = JsonDocument.Parse(result.Stdout);
            var names = ExtractProfileNames(document.RootElement);
            return names.Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .Select(name => new StrataProfileChoice { Name = name })
                .ToList();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"'strata profile list --output json' did not return valid JSON.\r\n{ex.Message}\r\n{result.Stdout}", ex);
        }
    }

    public static StrataProfileEndpoint ReadEndpoint(string effectiveProfileJson, string fallbackHost, int fallbackPort)
    {
        var host = fallbackHost;
        var port = fallbackPort;
        var portSpecified = false;
        using var document = JsonDocument.Parse(effectiveProfileJson);
        var hostSpecified = false;
        var target = document.RootElement;
        foreach (var section in new[] { "effective", "config", "profile", "settings" })
        {
            if (TryGetPropertyIgnoreCase(document.RootElement, section, out var candidate) && candidate.ValueKind == JsonValueKind.Object)
            {
                target = candidate;
                break;
            }
        }
        ReadEndpointRecursive(target, ref host, ref hostSpecified, ref port, ref portSpecified);
        if (!hostSpecified || !portSpecified)
            ReadEndpointRecursive(document.RootElement, ref host, ref hostSpecified, ref port, ref portSpecified);
        if (string.IsNullOrWhiteSpace(host)) host = fallbackHost;
        if (!portSpecified) port = fallbackPort;
        if (port is < 1 or > 65535)
            throw new InvalidDataException($"The selected Strata profile resolves to port {port}. This launcher requires a fixed TCP port in 1..65535.");
        if (!IsLoopbackHost(host))
            throw new InvalidDataException($"The selected Strata profile specifies non-loopback host '{host}'. This launcher only connects to a local Strata API. Change the profile host to 127.0.0.1 or ::1.");
        return new StrataProfileEndpoint(host, port);
    }


    /// <summary>Finds the served model ID inside the JSON printed by "strata profile show --effective --output json".</summary>
    public static string? ReadModelId(string? effectiveProfileJson)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(effectiveProfileJson)) return null;
            using var document = JsonDocument.Parse(effectiveProfileJson);
            return FindModelId(document.RootElement);
        }
        catch (Exception ex)
        {
            LogService.For("strata").Info($"Could not resolve the model ID for the selected Strata profile before reuse: {ex.Message}");
            return null;
        }
    }

    private static string? FindModelId(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                var key = property.Name;
                if (IsProvenanceProperty(key)) continue;
                if ((key.Equals("model_id", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("model_name", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("model_ref", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("model", StringComparison.OrdinalIgnoreCase)) &&
                    property.Value.ValueKind == JsonValueKind.String)
                {
                    var value = property.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(value) && !value.Contains('\\') && !value.Contains('/')) return value;
                }
                if (key.Equals("model", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var modelKey in new[] { "id", "name", "model_id", "model_name" })
                        if (property.Value.TryGetProperty(modelKey, out var modelValue) && modelValue.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(modelValue.GetString()))
                            return modelValue.GetString();
                }
                if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    var nested = FindModelId(property.Value);
                    if (!string.IsNullOrWhiteSpace(nested)) return nested;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var nested = FindModelId(item);
                if (!string.IsNullOrWhiteSpace(nested)) return nested;
            }
        }
        return null;
    }

    private static List<string> ExtractProfileNames(JsonElement root)
    {
        var names = new List<string>();
        if (root.ValueKind == JsonValueKind.Array)
        {
            AddNamesFromArray(root, names);
            return names;
        }
        if (root.ValueKind != JsonValueKind.Object) return names;

        foreach (var key in new[] { "profiles", "items", "data", "entries" })
        {
            if (!TryGetPropertyIgnoreCase(root, key, out var collection)) continue;
            if (collection.ValueKind == JsonValueKind.Array)
            {
                AddNamesFromArray(collection, names);
                if (names.Count > 0) return names;
            }
            else if (collection.ValueKind == JsonValueKind.Object)
            {
                if (TryReadProfileName(collection, out var singleName)) names.Add(singleName);
                else
                    foreach (var entry in collection.EnumerateObject())
                        if (!string.IsNullOrWhiteSpace(entry.Name)) names.Add(entry.Name);
                if (names.Count > 0) return names;
            }
        }
        if (TryReadProfileName(root, out var rootName)) names.Add(rootName);
        return names;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool TryReadProfileName(JsonElement item, out string name)
    {
        foreach (var key in new[] { "name", "profile", "profile_name", "profile_id", "id" })
        {
            if (!TryGetPropertyIgnoreCase(item, key, out var value)) continue;
            if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
            {
                name = value.GetString()!;
                return true;
            }
            if (key.Equals("profile", StringComparison.OrdinalIgnoreCase) && value.ValueKind == JsonValueKind.Object &&
                TryGetPropertyIgnoreCase(value, "name", out var nestedName) && nestedName.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nestedName.GetString()))
            {
                name = nestedName.GetString()!;
                return true;
            }
        }
        name = "";
        return false;
    }

    private static void AddNamesFromArray(JsonElement array, List<string> names)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var name = item.GetString();
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
            }
            else if (item.ValueKind == JsonValueKind.Object &&
                     !(TryGetPropertyIgnoreCase(item, "error", out var error) && error.ValueKind == JsonValueKind.String) &&
                     TryReadProfileName(item, out var name))
            {
                names.Add(name);
            }
        }
    }

    private static bool IsProvenanceProperty(string name) =>
        name.Equals("sources", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("field_sources", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("provenance", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("origins", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("metadata", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("meta", StringComparison.OrdinalIgnoreCase);

    private static void ReadEndpointRecursive(JsonElement element, ref string host, ref bool hostSpecified, ref int port, ref bool portSpecified)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (IsProvenanceProperty(property.Name)) continue;
                if (!hostSpecified && property.Name.Equals("host", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                {
                    var value = property.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        host = value;
                        hostSpecified = true;
                    }
                }
                else if (!portSpecified && property.Name.Equals("port", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var parsed))
                {
                    port = parsed;
                    portSpecified = true;
                }
                else if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    ReadEndpointRecursive(property.Value, ref host, ref hostSpecified, ref port, ref portSpecified);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray()) ReadEndpointRecursive(child, ref host, ref hostSpecified, ref port, ref portSpecified);
        }
    }

    private static bool IsLoopbackHost(string host) => NetworkPolicy.IsLoopbackHost(host);
}
