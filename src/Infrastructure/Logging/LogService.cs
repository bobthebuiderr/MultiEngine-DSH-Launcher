using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace DSHLauncher;

internal enum LogLevel { Debug = 0, Info = 1, Warn = 2, Error = 3 }

/// <summary>A component-tagged logger. Obtain one with <see cref="LogService.For"/>.</summary>
internal readonly struct Logger
{
    private readonly string _component;
    public Logger(string component) { _component = component; }
    public void Debug(string message) => LogService.Write(LogLevel.Debug, _component, message);
    public void Info(string message) => LogService.Write(LogLevel.Info, _component, message);
    public void Warn(string message) => LogService.Write(LogLevel.Warn, _component, message);
    public void Error(string message) => LogService.Write(LogLevel.Error, _component, message);
    public void Error(string message, Exception exception) => LogService.Write(LogLevel.Error, _component, message + " " + ExceptionFormatter.Format(exception));
}

/// <summary>
/// Structured, redacting launcher log. Every line carries a timestamp, a severity and a component identifier
/// and is passed through <see cref="SecretRedactor"/> before being written.
/// </summary>
internal static class LogService
{
    private static readonly object Gate = new();
    private static readonly Queue<string> PreInitialisationBuffer = new();
    private const int MaxBufferedLines = 2000;
    private const long RotateAtBytes = 2L * 1024 * 1024;

    private static string _supervisorLog = "";
    private static bool _initialized;
    public static LogLevel MinimumLevel { get; set; } = LogLevel.Info;
    public static string SupervisorLogPath => _supervisorLog;

    public static Logger For(string component) => new(component);

    public static void Initialize(LauncherOptions options) => Initialize(options.Paths.LogsDirectory, ParseLevel(options.LogLevel));

    public static void Initialize(string logDirectory, LogLevel level)
    {
        lock (Gate)
        {
            MinimumLevel = level;
            Directory.CreateDirectory(logDirectory);
            _supervisorLog = Path.Combine(logDirectory, "dsh-supervisor.log");
            try
            {
                if (File.Exists(_supervisorLog) && new FileInfo(_supervisorLog).Length > RotateAtBytes)
                {
                    var old = _supervisorLog + ".old";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(_supervisorLog, old);
                }
            }
            catch (Exception ex) { Debug.WriteLine($"Supervisor log rotation failed: {ex.Message}"); }
            _initialized = true;
            while (PreInitialisationBuffer.Count > 0) AppendLine(PreInitialisationBuffer.Dequeue());
        }
        Write(LogLevel.Info, "launcher", $"Launcher initialized (log level {level}).");
    }

    /// <summary>Test hook: return the logger to its uninitialised state.</summary>
    internal static void ResetForTests()
    {
        lock (Gate) { _initialized = false; _supervisorLog = ""; PreInitialisationBuffer.Clear(); MinimumLevel = LogLevel.Info; }
    }

    public static LogLevel ParseLevel(string? text) =>
        Enum.TryParse<LogLevel>(text, ignoreCase: true, out var level) ? level : LogLevel.Info;

    public static void Info(string message) => Write(LogLevel.Info, "app", message);
    public static void Warn(string message) => Write(LogLevel.Warn, "app", message);
    public static void Error(string message) => Write(LogLevel.Error, "app", message);

    internal static void Write(LogLevel level, string component, string message)
    {
        if (level < MinimumLevel) return;
        var line = FormatLine(DateTime.Now, level, component, SecretRedactor.Redact(message));
        lock (Gate)
        {
            if (!_initialized)
            {
                if (PreInitialisationBuffer.Count >= MaxBufferedLines) PreInitialisationBuffer.Dequeue();
                PreInitialisationBuffer.Enqueue(line);
            }
            else AppendLine(line);
        }
        Debug.WriteLine(line);
    }

    internal static string FormatLine(DateTime time, LogLevel level, string component, string message)
    {
        var tag = level switch { LogLevel.Debug => "DEBUG", LogLevel.Info => "INFO ", LogLevel.Warn => "WARN ", _ => "ERROR" };
        return $"[{time:yyyy-MM-dd HH:mm:ss.fff}] [{tag}] [{component}] {message}";
    }

    private static void AppendLine(string line)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_supervisorLog)) File.AppendAllText(_supervisorLog, line + Environment.NewLine, Encoding.UTF8);
        }
        catch { /* logging must never take the launcher down */ }
    }

    /// <summary>Keeps the newest <see cref="LauncherOptions.LogRetentionCount"/> log groups (stdout+stderr pairs count as one).</summary>
    public static void Rotate(LauncherOptions options, string pattern)
    {
        try
        {
            var directory = options.Paths.LogsDirectory;
            Directory.CreateDirectory(directory);
            var files = Directory.GetFiles(directory, pattern).Select(p => new FileInfo(p)).ToList();
            var groups = files
                .GroupBy(f => Regex.Replace(f.Name, @"\.(stdout|stderr)\.log$", "", RegexOptions.IgnoreCase))
                .OrderByDescending(g => g.Max(f => f.LastWriteTimeUtc))
                .ToList();
            foreach (var group in groups.Skip(Math.Max(1, options.LogRetentionCount)))
                foreach (var file in group)
                    try { file.Delete(); } catch { }
        }
        catch (Exception ex) { Write(LogLevel.Error, "launcher", $"Log rotation failed: {ex.Message}"); }
    }

    /// <summary>Returns the last <paramref name="lines"/> lines of a log, redacted. Reads at most the final 512 KB.</summary>
    public static string Tail(string path, int lines = 80)
    {
        try
        {
            if (!File.Exists(path)) return "(log file not available)";
            const int maxBytes = 512 * 1024;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var offset = Math.Max(0, stream.Length - maxBytes);
            stream.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var tail = reader.ReadToEnd();
            var result = tail.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
            if (offset > 0 && result.Length > 0) result = result.Skip(1).ToArray();
            return SecretRedactor.Redact(string.Join(Environment.NewLine, result.TakeLast(Math.Max(1, lines))));
        }
        catch (Exception ex) { return $"(could not read log: {ex.Message})"; }
    }
}

/// <summary>Formats exceptions without leaking secrets and without flooding logs with stack traces at normal verbosity.</summary>
internal static class ExceptionFormatter
{
    public static string Format(Exception exception, bool includeStack = false)
    {
        var builder = new StringBuilder();
        var depth = 0;
        for (Exception? current = exception; current != null && depth < 5; current = current.InnerException, depth++)
        {
            if (depth > 0) builder.Append(" <- ");
            builder.Append(current.GetType().Name).Append(": ").Append(current.Message.ReplaceLineEndings(" "));
            if (current is System.ComponentModel.Win32Exception win && win.NativeErrorCode != 0)
                builder.Append(" (Win32 error ").Append(win.NativeErrorCode).Append(')');
        }
        if (includeStack || LogService.MinimumLevel == LogLevel.Debug)
            builder.Append(Environment.NewLine).Append(exception.StackTrace);
        return SecretRedactor.Redact(builder.ToString());
    }
}
