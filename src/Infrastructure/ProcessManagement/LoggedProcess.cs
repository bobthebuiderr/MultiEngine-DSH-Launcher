using System.Diagnostics;

namespace DSHLauncher;

/// <summary>
/// A child process whose stdout/stderr are pumped into log files by the launcher.
/// Every line is passed through <see cref="SecretRedactor"/> on the way to disk.
/// </summary>
internal sealed class LoggedProcess : IDisposable
{
    private readonly StreamWriter _stdout;
    private readonly StreamWriter _stderr;
    private readonly object _gate = new();
    private bool _disposed;
    public Process Process { get; }
    public string StdoutPath { get; }
    public string StderrPath { get; }

    public LoggedProcess(Process process, string stdoutPath, string stderrPath)
    {
        Process = process;
        StdoutPath = stdoutPath;
        StderrPath = stderrPath;
        _stdout = new StreamWriter(new FileStream(stdoutPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        _stderr = new StreamWriter(new FileStream(stderrPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        process.OutputDataReceived += (_, e) => WriteLine(_stdout, e.Data);
        process.ErrorDataReceived += (_, e) => WriteLine(_stderr, e.Data);
        process.Exited += (_, _) => FlushQuietly();
    }

    private void WriteLine(StreamWriter writer, string? data)
    {
        if (data == null) return;
        var safe = SecretRedactor.Redact(data);
        lock (_gate)
        {
            if (_disposed) return;
            try { writer.WriteLine(safe); } catch (ObjectDisposedException) { }
        }
    }

    private void FlushQuietly()
    {
        try { lock (_gate) { if (!_disposed) { _stdout.Flush(); _stderr.Flush(); } } } catch { }
    }

    public void BeginReading()
    {
        Process.BeginOutputReadLine();
        Process.BeginErrorReadLine();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _stdout.Flush(); _stderr.Flush(); } catch { }
            _stdout.Dispose();
            _stderr.Dispose();
            Process.Dispose();
        }
    }
}
