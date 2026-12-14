using System.Text.RegularExpressions;

namespace DSHLauncher;

internal static class TextParsing
{
    private static readonly Regex TokenRegex = new("\\\"([^\\\"]*)\\\"|(\\S+)", RegexOptions.Compiled);

    public static List<string> ParseArguments(string text)
    {
        var result = new List<string>();
        var lineNumber = 0;
        foreach (var raw in (text ?? "").Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            lineNumber++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.Count(c => c == '"') % 2 != 0)
                throw new FormatException($"Argument settings, line {lineNumber}: unmatched double quote.");
            foreach (Match match in TokenRegex.Matches(line))
                result.Add(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value);
        }
        return result;
    }

    public static Dictionary<string, string> ParseEnvironment(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = (text ?? "").Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var split = line.IndexOf('=');
            if (split < 1) throw new FormatException($"DSH environment, line {i + 1}: expected KEY=VALUE but found '{line}'.");
            var key = line[..split].Trim();
            var value = line[(split + 1)..].Trim();
            if (!Regex.IsMatch(key, "^[A-Za-z_][A-Za-z0-9_]*$")) throw new FormatException($"DSH environment, line {i + 1}: '{key}' is not a valid environment-variable name.");
            if (key.Equals("SEARXNG_BASE_URL", StringComparison.OrdinalIgnoreCase))
            {
                LogService.Info("SEARXNG_BASE_URL in dsh-env.txt is ignored; this launcher manages it.");
                continue;
            }
            if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\''))) value = value[1..^1];
            result[key] = value;
        }
        return result;
    }

    public static List<string> ValidateLlamaArguments(List<string> tokens, LauncherOptions options)
    {
        string[] reserved = ["-m", "--model", "--alias", "-a", "--host", "--port", "-hf", "-hfr", "--hf-repo", "--hf-file", "-mu", "--model-url"];
        int? context = null;
        var warnings = new List<string>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var name = token.Split('=', 2)[0];
            if (reserved.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new FormatException($"The argument '{name}' is managed by this launcher. Remove it from llama-server-args.txt.");
            if (name is "-c" or "--ctx-size")
            {
                string? value = null;
                if (token.Contains('=')) value = token.Split('=', 2)[1];
                else if (i + 1 < tokens.Count && !tokens[i + 1].StartsWith("-", StringComparison.Ordinal)) value = tokens[i + 1];
                if (value == null || !int.TryParse(value, out var parsed) || parsed < 1)
                    throw new FormatException($"The llama.cpp context argument '{token}' must be followed by a positive integer.");
                context = parsed;
            }
        }
        if (context.HasValue && context.Value < options.MinRecommendedContext) warnings.Add($"Context size is {context.Value} tokens. DSH plus tools can consume substantial context; {options.MinRecommendedContext} or more is recommended.");
        bool hasTemplate = tokens.Contains("--jinja") || tokens.Contains("--chat-template-file") || tokens.Contains("--chat-template");
        if (!hasTemplate) warnings.Add("Neither --jinja nor a chat template is set. Tool calling usually needs the model's chat template.");
        var templateIndex = tokens.IndexOf("--chat-template-file");
        if (templateIndex >= 0 && templateIndex + 1 < tokens.Count && !File.Exists(tokens[templateIndex + 1])) warnings.Add($"Chat template file not found: {tokens[templateIndex + 1]}");
        return warnings;
    }

    public static List<string> PrepareStrataProfileArguments(List<string> tokens)
    {
        // The saved profile owns all model, backend, context, host, port and serving-tuning values.
        // Only presentation/shutdown controls may be added by the optional argument file.
        string[] reserved = [
            "serve", "--profile", "--config", "--model", "-m", "--ctx", "-c", "--context",
            "--engine", "--host", "--port", "--api-key", "--parallel", "--batch-groups",
            "--max-queue", "--queue-timeout", "--batch-telemetry", "--no-batch-telemetry",
            "--offline", "--no-offline", "--ready-file", "--plan", "--json", "--help", "-h"
        ];
        foreach (var token in tokens)
        {
            var name = token.Split('=', 2)[0];
            if (reserved.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new FormatException($"The Strata argument '{name}' is controlled by the selected saved profile or by this launcher. Remove it from strata-serve-args.txt.");
        }
        return tokens;
    }

}
