using System.Text;
using System.Text.Json;

namespace DSHLauncher;

/// <summary>
/// A saved launch configuration: engine, model, arguments and options. Strata profiles stay native to Strata: a launch profile only
/// stores the NAME of the Strata profile to use and never copies or edits Strata's own profile content.
/// </summary>
internal sealed class LaunchProfile
{
    public string Name { get; set; } = "";
    public string Engine { get; set; } = nameof(InferenceEngine.LlamaCpp);
    /// <summary>Path relative to the model directory (llama.cpp).</summary>
    public string ModelRelativePath { get; set; } = "";
    public string StrataProfileName { get; set; } = "";
    /// <summary>The engine's extra-arguments text exactly as edited (one argument per line).</summary>
    public string ServerArguments { get; set; } = "";
    public string Workspace { get; set; } = "";
    public bool SkipSearxng { get; set; }
    public bool UpdateDsh { get; set; }
    public DateTime Saved { get; set; } = DateTime.Now;
    public override string ToString() => Name;
}

internal sealed class LaunchProfileStore
{
    private readonly string _directory;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    public LaunchProfileStore(string directory) { _directory = directory; }

    public IReadOnlyList<LaunchProfile> List(InferenceEngine? engine = null)
    {
        if (!Directory.Exists(_directory)) return [];
        var result = new List<LaunchProfile>();
        foreach (var file in Directory.GetFiles(_directory, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var profile = JsonSerializer.Deserialize<LaunchProfile>(File.ReadAllText(file), Json);
                if (profile == null || string.IsNullOrWhiteSpace(profile.Name)) continue;
                if (engine.HasValue && !profile.Engine.Equals(engine.Value.ToString(), StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(profile);
            }
            catch (Exception ex) { LogService.For("profiles").Warn($"Ignoring unreadable launch profile '{Path.GetFileName(file)}': {ex.Message}"); }
        }
        return result;
    }

    public void Save(LaunchProfile profile)
    {
        profile.Name = profile.Name.Trim();
        if (profile.Name.Length is 0 or > 80) throw new ArgumentException("A profile name must be 1 to 80 characters.");
        profile.Saved = DateTime.Now;
        Directory.CreateDirectory(_directory);
        var path = PathFor(profile.Engine, profile.Name);
        File.WriteAllText(path, JsonSerializer.Serialize(profile, Json), new UTF8Encoding(false));
        LogService.For("profiles").Info($"Saved launch profile '{profile.Name}' ({profile.Engine}).");
    }

    public bool Delete(InferenceEngine engine, string name)
    {
        var path = PathFor(engine.ToString(), name);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    /// <summary>Profile names become file names; anything that is not safe in a file name is replaced, so names cannot escape the folder.</summary>
    internal string PathFor(string engine, string name)
    {
        var safe = new string(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or ' ' or '.' ? c : '_').ToArray()).Trim().Trim('.');
        if (safe.Length == 0) safe = "profile";
        return Path.Combine(_directory, $"{engine}-{safe}.json");
    }
}
