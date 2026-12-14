using System.Text.RegularExpressions;

namespace DSHLauncher;

/// <summary>
/// Removes credentials from text before it reaches a log file, a log viewer, a diagnostics bundle or an
/// error dialog. Two mechanisms are combined:
///  1. Exact values that the launcher knows are secret (registered at launch time) are replaced wherever they appear.
///  2. Pattern rules catch common credential shapes (API-key arguments, bearer tokens, KEY=value pairs, JSON fields).
/// </summary>
internal static class SecretRedactor
{
    public const string Mask = "***";
    private const int MinimumSecretLength = 4;

    private static readonly object Gate = new();
    private static string[] _knownSecrets = [];

    // Sensitive name fragments used both for pattern redaction and for "is this variable a secret?" decisions.
    private static readonly string[] SensitiveNameFragments = ["API_KEY", "APIKEY", "API-KEY", "TOKEN", "SECRET", "PASSWORD", "PASSWD", "PWD", "PRIVATE_KEY", "CREDENTIAL"];

    private static readonly Regex[] PatternRules =
    [
        // llama-server / generic: --api-key VALUE, --api-key=VALUE, --api-key-file PATH is a path, still masked to be safe
        new(@"(?i)(--api-key(?:-file)?)(\s+|=)(""[^""]*""|'[^']*'|\S+)", RegexOptions.Compiled),
        // HTTP headers: Authorization: Bearer xxx / Basic xxx
        new(@"(?i)\b(authorization\s*[:=]\s*(?:bearer|basic)\s+)([^\s""']+)", RegexOptions.Compiled),
        // Bare bearer tokens
        new(@"(?i)\b(bearer\s+)([A-Za-z0-9._~+/=\-]{8,})", RegexOptions.Compiled),
        // JSON style: "api_key": "value"
        new(@"(?i)(""[A-Za-z0-9_\-]*(?:api[_\-]?key|token|secret|password|passwd|credential)[A-Za-z0-9_\-]*""\s*:\s*)(""[^""]*"")", RegexOptions.Compiled),
        // KEY=value / KEY: value where the name looks sensitive
        new(@"(?i)\b([A-Za-z0-9_]*(?:api[_\-]?key|token|secret|password|passwd|pwd|private[_\-]?key|credential)[A-Za-z0-9_]*)(\s*[=:]\s*)(""[^""]*""|'[^']*'|[^\s,;&]+)", RegexOptions.Compiled),
        // Well-known key shapes
        new(@"\bsk-[A-Za-z0-9_\-]{16,}", RegexOptions.Compiled),
    ];

    // "secret:NAME" is a reference to an encrypted secret, not a secret: it must stay readable in logs and diagnostics.
    private static string KeyValueEvaluator(Match m)
    {
        var name = m.Groups[1].Value;
        var separator = m.Groups[2].Value;
        var value = m.Groups[3].Value.Trim('"', '\'');
        if (SecretStore.IsReference(value)) return m.Value;
        if (name.Equals("secret", StringComparison.OrdinalIgnoreCase) && separator.Trim() == ":") return m.Value;
        return name + separator + Mask;
    }

    /// <summary>True when an environment-variable / setting name indicates a secret value.</summary>
    public static bool IsSensitiveName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var upper = name.ToUpperInvariant().Replace('-', '_');
        foreach (var fragment in SensitiveNameFragments)
            if (upper.Contains(fragment.Replace('-', '_'), StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>Registers an exact secret value so it is masked wherever it appears.</summary>
    public static void Register(string? secret)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length < MinimumSecretLength) return;
        lock (Gate)
        {
            if (_knownSecrets.Contains(secret, StringComparer.Ordinal)) return;
            _knownSecrets = _knownSecrets.Append(secret).OrderByDescending(s => s.Length).ToArray();
        }
    }

    public static void RegisterMany(IEnumerable<string?> secrets)
    {
        foreach (var secret in secrets) Register(secret);
    }

    /// <summary>Test hook and "log out" support: forget every registered secret.</summary>
    public static void Clear()
    {
        lock (Gate) _knownSecrets = [];
    }

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var result = text;
        string[] secrets;
        lock (Gate) secrets = _knownSecrets;
        foreach (var secret in secrets)
            if (result.Contains(secret, StringComparison.Ordinal)) result = result.Replace(secret, Mask, StringComparison.Ordinal);

        result = PatternRules[0].Replace(result, "$1$2" + Mask);
        result = PatternRules[1].Replace(result, "$1" + Mask);
        result = PatternRules[2].Replace(result, "$1" + Mask);
        result = PatternRules[3].Replace(result, "$1\"" + Mask + "\"");
        result = PatternRules[4].Replace(result, KeyValueEvaluator);
        result = PatternRules[5].Replace(result, Mask);
        return result;
    }

    /// <summary>Redacts a command line given as separate arguments, masking the value that follows a secret-bearing flag.</summary>
    public static string RedactArguments(IEnumerable<string> arguments)
    {
        var rendered = new List<string>();
        var maskNext = false;
        foreach (var argument in arguments)
        {
            if (maskNext) { rendered.Add(Mask); maskNext = false; continue; }
            var name = argument.Split('=', 2)[0];
            if (name.StartsWith('-') && IsSensitiveName(name.TrimStart('-')))
            {
                if (argument.Contains('=')) { rendered.Add(name + "=" + Mask); continue; }
                rendered.Add(argument);
                maskNext = true;
                continue;
            }
            rendered.Add(Redact(argument));
        }
        return string.Join(" ", rendered.Select(QuoteForDisplay));
    }

    private static string QuoteForDisplay(string value) =>
        value.Length == 0 || value.Any(char.IsWhiteSpace) ? "\"" + value.Replace("\"", "\\\"") + "\"" : value;
}
