using System.Text.Json;

namespace DSHLauncher;

internal sealed class BenchmarkRecord
{
    public DateTime Time { get; set; } = DateTime.Now;
    public string Engine { get; set; } = "";
    public string Model { get; set; } = "";
    public bool Success { get; set; }
    public long LatencyMs { get; set; }
    public int CompletionTokens { get; set; }
    public double? TokensPerSecond { get; set; }
    public string Error { get; set; } = "";

    public string Summary => Success
        ? $"{Time:HH:mm:ss}  {Model}: {(TokensPerSecond.HasValue ? $"{TokensPerSecond:0.0} tok/s" : "n/a")}, {CompletionTokens} tokens in {LatencyMs} ms"
        : $"{Time:HH:mm:ss}  {Model}: FAILED - {Error}";
}

/// <summary>Records generation speed measured against the running engine, so changes in settings can be compared over time.</summary>
internal static class BenchmarkService
{
    public const string Prompt = "Write a short paragraph explaining why the sky is blue.";
    private const int Tokens = 128;

    public static async Task<BenchmarkRecord> RunAsync(HealthMonitor health, string engine, string model, string recordFile, CancellationToken ct)
    {
        var probe = await health.RunGenerationProbeAsync(Tokens, Prompt, ct).ConfigureAwait(false);
        var record = new BenchmarkRecord
        {
            Engine = engine, Model = model, Success = probe.Ok, LatencyMs = probe.LatencyMs,
            CompletionTokens = probe.CompletionTokens, TokensPerSecond = probe.TokensPerSecond.HasValue ? Math.Round(probe.TokensPerSecond.Value, 1) : null,
            Error = probe.Error
        };
        Append(recordFile, record);
        return record;
    }

    public static void Append(string file, BenchmarkRecord record)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            record.Error = SecretRedactor.Redact(record.Error.ReplaceLineEndings(" "));
            File.AppendAllText(file, JsonSerializer.Serialize(record) + Environment.NewLine);
        }
        catch (Exception ex) { LogService.For("benchmark").Warn("Could not save benchmark result: " + ex.Message); }
    }

    public static IReadOnlyList<BenchmarkRecord> ReadRecent(string file, int count = 10)
    {
        try
        {
            if (!File.Exists(file)) return [];
            var result = new List<BenchmarkRecord>();
            foreach (var line in File.ReadLines(file).Reverse().Take(count * 2))
            {
                try { var r = JsonSerializer.Deserialize<BenchmarkRecord>(line); if (r != null) result.Add(r); } catch { }
                if (result.Count >= count) break;
            }
            return result;
        }
        catch { return []; }
    }
}
