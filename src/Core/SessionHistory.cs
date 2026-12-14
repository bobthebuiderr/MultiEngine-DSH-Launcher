using System.Text.Json;

namespace DSHLauncher;

/// <summary>One line of session-history.jsonl: a launch attempt or the end of a session.</summary>
internal sealed class SessionRecord
{
    public string Kind { get; set; } = "launch";       // launch | ended
    public DateTime Time { get; set; } = DateTime.Now;
    public string Engine { get; set; } = "";
    public string Model { get; set; } = "";
    public bool Success { get; set; }
    public string FailedStage { get; set; } = "";
    public string Error { get; set; } = "";
    public double DurationSeconds { get; set; }
    public string Reason { get; set; } = "";
    public int Restarts { get; set; }
}

/// <summary>Append-only record of previous launches and failures, kept in the State directory.</summary>
internal static class SessionHistory
{
    private static readonly Logger Log = LogService.For("history");
    private const int MaxLines = 500;
    private static readonly object Gate = new();

    public static void Append(string path, SessionRecord record)
    {
        try
        {
            record.Error = SecretRedactor.Redact(record.Error.ReplaceLineEndings(" "));
            if (record.Error.Length > 400) record.Error = record.Error[..400] + "...";
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, JsonSerializer.Serialize(record) + Environment.NewLine);
                Trim(path);
            }
        }
        catch (Exception ex) { Log.Warn($"Could not write session history: {ex.Message}"); }
    }

    public static IReadOnlyList<SessionRecord> Read(string path, int count = 50)
    {
        try
        {
            if (!File.Exists(path)) return [];
            var records = new List<SessionRecord>();
            foreach (var line in File.ReadLines(path).Reverse().Take(count * 2))
            {
                try { var r = JsonSerializer.Deserialize<SessionRecord>(line); if (r != null) records.Add(r); } catch { }
                if (records.Count >= count) break;
            }
            return records;
        }
        catch { return []; }
    }

    private static void Trim(string path)
    {
        try
        {
            var lines = File.ReadAllLines(path);
            if (lines.Length > MaxLines) File.WriteAllLines(path, lines.Skip(lines.Length - MaxLines / 2));
        }
        catch { }
    }
}
