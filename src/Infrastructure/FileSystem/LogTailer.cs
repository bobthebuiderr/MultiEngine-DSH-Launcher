using System.Text;

namespace DSHLauncher;

/// <summary>
/// Reads new data appended to one log file without re-reading the whole file. Handles appends, truncation, rotation/replacement,
/// partial last lines, very large files (starts near the end), and files that do not exist yet. Output is redacted.
/// </summary>
internal sealed class LogTailer
{
    private readonly string _path;
    private readonly int _initialBytes;
    private long _offset = -1;                  // -1 = never read
    // Replacement is detected by content, not by timestamps: creation time is not reliable across filesystems.
    private const int HeadBytes = 256;
    private byte[] _head = [];
    private readonly StringBuilder _partialLine = new();
    private readonly Decoder _decoder = new UTF8Encoding(false).GetDecoder();

    public string Path => _path;

    public LogTailer(string path, int initialBytes = 64 * 1024) { _path = path; _initialBytes = initialBytes; }

    /// <summary>Returns complete new lines since the last call (possibly none). Never throws for I/O problems.</summary>
    public IReadOnlyList<string> ReadNewLines()
    {
        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists) { return []; }

            var notice = new List<string>();
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (_offset >= 0)
            {
                var truncated = stream.Length < _offset;
                var replaced = !truncated && !HeadMatches(stream);
                if (truncated || replaced)
                {
                    notice.Add(truncated ? "--- log file was truncated; reading from the start ---" : "--- log file was replaced; reading from the start ---");
                    _offset = 0; _partialLine.Clear(); _decoder.Reset(); _head = [];
                }
            }
            RememberHead(stream);
            if (_offset < 0)
            {
                // First read of a big file: show only the tail rather than loading gigabytes.
                _offset = Math.Max(0, stream.Length - _initialBytes);
                if (_offset > 0) { stream.Seek(_offset, SeekOrigin.Begin); SkipToLineStart(stream); _offset = stream.Position; }
            }
            if (stream.Length == _offset) return notice;

            stream.Seek(_offset, SeekOrigin.Begin);
            var buffer = new byte[64 * 1024];
            var chars = new char[buffer.Length + 4];
            var lines = new List<string>(notice);
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                var count = _decoder.GetChars(buffer, 0, read, chars, 0, flush: false);
                for (var i = 0; i < count; i++)
                {
                    var ch = chars[i];
                    if (ch == '\n') { lines.Add(Finish()); }
                    else if (ch != '\r') _partialLine.Append(ch);
                    if (_partialLine.Length > 16_384) lines.Add(Finish());       // runaway line without newline
                }
                _offset += read;
            }
            return lines;
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    /// <summary>True when the start of the file still equals what was seen before (the file has only grown).</summary>
    private bool HeadMatches(FileStream stream)
    {
        if (_head.Length == 0) return true;
        var current = new byte[_head.Length];
        var saved = stream.Position;
        try
        {
            stream.Seek(0, SeekOrigin.Begin);
            var read = stream.Read(current, 0, current.Length);
            return read == current.Length && current.AsSpan().SequenceEqual(_head);
        }
        finally { stream.Seek(saved, SeekOrigin.Begin); }
    }

    private void RememberHead(FileStream stream)
    {
        var want = (int)Math.Min(HeadBytes, stream.Length);
        if (want <= _head.Length) return;          // already have at least this much
        var buffer = new byte[want];
        var saved = stream.Position;
        stream.Seek(0, SeekOrigin.Begin);
        var read = stream.Read(buffer, 0, want);
        stream.Seek(saved, SeekOrigin.Begin);
        _head = read == want ? buffer : buffer[..read];
    }

    private string Finish()
    {
        var line = SecretRedactor.Redact(_partialLine.ToString());
        _partialLine.Clear();
        return line;
    }

    private static void SkipToLineStart(FileStream stream)
    {
        int b;
        while ((b = stream.ReadByte()) >= 0 && b != '\n') { }
    }
}

/// <summary>Merges several tailers into one chronological-per-poll stream, labelling lines when there is more than one source.</summary>
internal sealed class MultiLogTailer
{
    private readonly List<(string Label, LogTailer Tailer)> _sources = [];

    public MultiLogTailer(IEnumerable<(string Label, string Path)> sources)
    {
        foreach (var (label, path) in sources)
            if (!string.IsNullOrWhiteSpace(path)) _sources.Add((label, new LogTailer(path)));
    }

    public int SourceCount => _sources.Count;

    public IReadOnlyList<string> Poll()
    {
        var result = new List<string>();
        foreach (var (label, tailer) in _sources)
            foreach (var line in tailer.ReadNewLines())
                if (line.Length > 0) result.Add(_sources.Count > 1 ? $"[{label}] {line}" : line);
        return result;
    }
}
