using System.Text;
using System.Text.RegularExpressions;

namespace DSHLauncher;

internal enum LlamaSetting { Context, GpuLayers, Device, TensorSplit, FlashAttention, CacheTypeK, CacheTypeV, Parallel }

/// <summary>
/// Reads and rewrites the common llama-server settings inside the free-form arguments text, so the graphical "Quick settings" tab and the
/// raw text editor stay in sync. Only the managed flags are touched: comments, unrelated flags and their order are preserved.
/// Accepts "--flag value" on one line or two, and "--flag=value".
/// </summary>
internal static class LlamaArgumentEditor
{
    private static readonly Dictionary<LlamaSetting, string[]> Aliases = new()
    {
        [LlamaSetting.Context] = ["-c", "--ctx-size"],
        [LlamaSetting.GpuLayers] = ["-ngl", "--n-gpu-layers", "--gpu-layers"],
        [LlamaSetting.Device] = ["--device", "-dev"],
        [LlamaSetting.TensorSplit] = ["-ts", "--tensor-split"],
        [LlamaSetting.FlashAttention] = ["--flash-attn", "-fa"],
        [LlamaSetting.CacheTypeK] = ["--cache-type-k", "-ctk"],
        [LlamaSetting.CacheTypeV] = ["--cache-type-v", "-ctv"],
        [LlamaSetting.Parallel] = ["--parallel", "-np"]
    };

    public static string CanonicalFlag(LlamaSetting setting) => setting switch
    {
        LlamaSetting.Context => "-c", LlamaSetting.GpuLayers => "-ngl", LlamaSetting.Device => "--device", LlamaSetting.TensorSplit => "--tensor-split",
        LlamaSetting.FlashAttention => "--flash-attn", LlamaSetting.CacheTypeK => "--cache-type-k", LlamaSetting.CacheTypeV => "--cache-type-v", _ => "--parallel"
    };

    private static readonly Regex TokenRegex = new("\"([^\"]*)\"|(\\S+)", RegexOptions.Compiled);
    private static readonly string[] KvTypes = ["f32", "f16", "bf16", "q8_0", "q4_0", "q4_1", "iq4_nl", "q5_0", "q5_1"];

    private sealed class Tok { public string Text = ""; public bool Quoted; public bool Removed; }
    private sealed class Line { public string? Raw; public List<Tok> Tokens = []; public bool Modified; public bool IsCode => Raw == null; }

    private static (List<Line> Lines, string Newline) Parse(string text)
    {
        var newline = (text ?? "").Contains("\r\n") ? "\r\n" : (text ?? "").Contains('\n') ? "\n" : Environment.NewLine;
        var lines = new List<Line>();
        foreach (var raw in (text ?? "").Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) { lines.Add(new Line { Raw = raw }); continue; }
            var line = new Line();
            foreach (Match m in TokenRegex.Matches(trimmed))
                line.Tokens.Add(new Tok { Text = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, Quoted = m.Groups[1].Success });
            lines.Add(line);
        }
        return (lines, newline);
    }

    private static bool IsFlag(string token) =>
        token.Length > 1 && token[0] == '-' && !(char.IsDigit(token[1]) || token[1] == '.');       // "-1" is a value, "-c" is a flag

    private sealed record Hit(LlamaSetting Setting, Line Line, int FlagIndex, Tok Flag, Tok? Value, Line? ValueLine, bool EqualsForm);

    private static List<Hit> FindHits(List<Line> lines)
    {
        var hits = new List<Hit>();
        // Flatten the code tokens with their lines so a value on the next line is found as easily as one on the same line.
        var flat = new List<(Line Line, int Index, Tok Tok)>();
        foreach (var line in lines.Where(l => l.IsCode))
            for (var i = 0; i < line.Tokens.Count; i++) flat.Add((line, i, line.Tokens[i]));

        for (var f = 0; f < flat.Count; f++)
        {
            var (line, index, tok) = flat[f];
            if (tok.Quoted) continue;
            var eq = tok.Text.IndexOf('=');
            var name = eq > 0 && tok.Text.StartsWith('-') ? tok.Text[..eq] : tok.Text;
            var setting = Aliases.FirstOrDefault(a => a.Value.Contains(name, StringComparer.Ordinal));
            if (setting.Value == null) continue;
            if (eq > 0 && tok.Text.StartsWith('-'))
            {
                hits.Add(new Hit(setting.Key, line, index, tok, null, null, EqualsForm: true));
                continue;
            }
            Tok? value = null; Line? valueLine = null;
            if (f + 1 < flat.Count && (flat[f + 1].Tok.Quoted || !IsFlag(flat[f + 1].Tok.Text))) { value = flat[f + 1].Tok; valueLine = flat[f + 1].Line; }
            hits.Add(new Hit(setting.Key, line, index, tok, value, valueLine, EqualsForm: false));
        }
        return hits;
    }

    /// <summary>The current value of each managed setting (first occurrence wins). A bare --flash-attn counts as "on".</summary>
    public static Dictionary<LlamaSetting, string> Read(string text)
    {
        var result = new Dictionary<LlamaSetting, string>();
        foreach (var hit in FindHits(Parse(text).Lines))
        {
            if (result.ContainsKey(hit.Setting)) continue;
            var value = hit.EqualsForm ? hit.Flag.Text[(hit.Flag.Text.IndexOf('=') + 1)..] : hit.Value?.Text ?? (hit.Setting == LlamaSetting.FlashAttention ? "on" : "");
            result[hit.Setting] = value;
        }
        return result;
    }

    /// <summary>Returns an error for an invalid value, or null. Empty means "not set" and is always valid.</summary>
    public static string? Validate(LlamaSetting setting, string? value)
    {
        value = value?.Trim() ?? "";
        if (value.Length == 0) return null;
        switch (setting)
        {
            case LlamaSetting.Context:
                return long.TryParse(value, out var ctx) && ctx is >= 128 and <= 10_000_000 ? null : "Context size must be a whole number between 128 and 10,000,000.";
            case LlamaSetting.GpuLayers:
                return value is "all" or "auto" || (int.TryParse(value, out var ngl) && ngl is >= -1 and <= 10_000) ? null : "GPU layers must be a whole number (use 99 or 'all' to offload everything).";
            case LlamaSetting.Parallel:
                return int.TryParse(value, out var np) && np is >= 1 and <= 256 ? null : "Parallel sequences must be a whole number between 1 and 256.";
            case LlamaSetting.FlashAttention:
                return value is "on" or "off" or "auto" ? null : "Flash attention must be on, off or auto.";
            case LlamaSetting.CacheTypeK:
            case LlamaSetting.CacheTypeV:
                return KvTypes.Contains(value, StringComparer.OrdinalIgnoreCase) ? null : $"KV cache type must be one of: {string.Join(", ", KvTypes)}.";
            case LlamaSetting.TensorSplit:
                return Regex.IsMatch(value, @"^\d+(\.\d+)?([,/]\d+(\.\d+)?)*$") ? null : "Tensor split must be proportions such as 1,1 or 3,1.";
            case LlamaSetting.Device:
                return Regex.IsMatch(value, @"^[A-Za-z0-9_.:\-]+(,[A-Za-z0-9_.:\-]+)*$") ? null : "Device must be a device name such as ROCm0, CUDA0 or ROCm0,ROCm1 (see 'llama-server --list-devices').";
        }
        return null;
    }

    /// <summary>
    /// Applies new values: a null or empty value removes the setting; an existing setting is edited in place; a missing one is appended.
    /// Duplicate occurrences of a managed flag are removed so the result is unambiguous.
    /// </summary>
    public static string Apply(string text, IReadOnlyDictionary<LlamaSetting, string?> values)
    {
        foreach (var (setting, value) in values)
            if (Validate(setting, value) is { } error) throw new FormatException(error);

        var (lines, newline) = Parse(text);
        var appended = new List<string>();
        foreach (var (setting, rawValue) in values)
        {
            var value = rawValue?.Trim() ?? "";
            var hits = FindHits(lines).Where(h => h.Setting == setting).ToList();
            if (hits.Count == 0)
            {
                if (value.Length > 0) { appended.Add(CanonicalFlag(setting)); appended.Add(Quote(value)); }
                continue;
            }
            for (var i = 0; i < hits.Count; i++)
            {
                var hit = hits[i];
                if (value.Length == 0 || i > 0) { Remove(hit); continue; }
                if (hit.EqualsForm) { hit.Flag.Text = hit.Flag.Text[..hit.Flag.Text.IndexOf('=')] + "=" + value; hit.Line.Modified = true; }
                else if (hit.Value != null) { hit.Value.Text = value; hit.Value.Quoted = value.Any(char.IsWhiteSpace); (hit.ValueLine ?? hit.Line).Modified = true; }
                else
                {
                    // Bare flag (for example "--flash-attn"): add the value token right after it.
                    hit.Line.Tokens.Insert(hit.FlagIndex + 1, new Tok { Text = value, Quoted = value.Any(char.IsWhiteSpace) });
                    hit.Line.Modified = true;
                }
            }
        }

        var output = new List<string>();
        foreach (var line in lines)
        {
            if (!line.IsCode) { output.Add(line.Raw!); continue; }
            var kept = line.Tokens.Where(t => !t.Removed).ToList();
            if (kept.Count == 0) continue;                                               // a line whose tokens were all removed disappears
            output.Add(line.Modified ? string.Join(" ", kept.Select(t => t.Quoted ? "\"" + t.Text + "\"" : t.Text)) : OriginalLine(line));
        }
        // Keep one trailing newline convention: drop trailing blank lines before appending, then end with a newline.
        while (output.Count > 0 && output[^1].Trim().Length == 0) output.RemoveAt(output.Count - 1);
        output.AddRange(appended);
        return output.Count == 0 ? "" : string.Join(newline, output) + newline;
    }

    private static string OriginalLine(Line line) => string.Join(" ", line.Tokens.Where(t => !t.Removed).Select(t => t.Quoted ? "\"" + t.Text + "\"" : t.Text));

    private static void Remove(Hit hit)
    {
        hit.Flag.Removed = true;
        hit.Line.Modified = true;
        if (hit.Value != null) { hit.Value.Removed = true; (hit.ValueLine ?? hit.Line).Modified = true; }
    }

    private static string Quote(string v) => v.Any(char.IsWhiteSpace) ? "\"" + v + "\"" : v;
}
