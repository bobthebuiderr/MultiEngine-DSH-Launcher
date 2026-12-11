using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DSHLauncher;

internal static class Palette
{
    public static readonly Color Background = Color.FromArgb(15, 17, 23);
    public static readonly Color Surface = Color.FromArgb(22, 25, 34);
    public static readonly Color SurfaceAlt = Color.FromArgb(30, 34, 46);
    public static readonly Color Border = Color.FromArgb(44, 50, 66);
    public static readonly Color Text = Color.FromArgb(237, 240, 247);
    public static readonly Color Muted = Color.FromArgb(142, 151, 171);
    public static readonly Color Accent = Color.FromArgb(79, 140, 255);
    public static readonly Color AccentSoft = Color.FromArgb(27, 45, 78);
    public static readonly Color Success = Color.FromArgb(52, 211, 153);
    public static readonly Color Warning = Color.FromArgb(251, 191, 36);
    public static readonly Color Danger = Color.FromArgb(248, 113, 113);
}

internal static class UiTheme
{
    public static bool KeepOnTop { get; set; }

    private static Icon? _applicationIcon;
    // Keep the manifest stream alive for the lifetime of the icon; this mirrors the
    // original launcher's resource lifetime and avoids GDI+ depending on a closed stream.
    private static Stream? _applicationIconStream;

    static UiTheme()
    {
        // Mirror the original launcher's dark native menu/scrollbar preference.
        // These Windows theme APIs are optional and must never prevent startup.
        try { _ = SetPreferredAppMode(2); FlushMenuThemes(); } catch { }
    }

    public static void Apply(Control root)
    {
        root.BackColor = Palette.Background;
        root.ForeColor = Palette.Text;
        foreach (Control c in root.Controls) ApplyControl(c);
    }

    private static void ApplyControl(Control c)
    {
        switch (c)
        {
            case ModernButton:
            case RoundedCard:
            case StatusPill:
            case ModernProgressBar:
            case EngineOptionCard:
            case ModernTabStrip:
            case ModernComboBox:
            case ModernCheckBox:
                break;
            case Button b:
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderColor = Palette.Border;
                b.FlatAppearance.MouseOverBackColor = Palette.SurfaceAlt;
                b.BackColor = Palette.Surface;
                b.ForeColor = Palette.Text;
                b.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
                b.Cursor = Cursors.Hand;
                break;
            case TextBox t:
                t.BackColor = Palette.SurfaceAlt;
                t.ForeColor = Palette.Text;
                t.BorderStyle = BorderStyle.FixedSingle;
                t.Font = new Font("Segoe UI", 9F);
                ApplyDarkControlTheme(t);
                t.HandleCreated += (_, _) => ApplyDarkControlTheme(t);
                break;
            case ComboBox cb:
                cb.Font = new Font("Segoe UI", 9.25F);
                DarkChrome.StyleDarkComboBox(cb);
                break;
            case CheckBox chk:
                chk.ForeColor = Palette.Text;
                chk.BackColor = Palette.Background;
                break;
            case RadioButton rb:
                rb.ForeColor = Palette.Text;
                rb.BackColor = Palette.Background;
                break;
            case Label l:
                if (l.Tag is Color labelColor) l.ForeColor = labelColor;
                l.BackColor = Palette.Background;
                break;
            case Panel p:
                if (p.Tag is Color color) p.BackColor = color;
                break;
            case TabControl tab:
                tab.BackColor = Palette.Background;
                tab.ForeColor = Palette.Text;
                break;
        }
        foreach (Control child in c.Controls) ApplyControl(child);
    }

    public static Label Label(string text, bool muted = false, bool title = false)
    {
        return new Label
        {
            Text = text,
            AutoSize = false,
            ForeColor = muted ? Palette.Muted : Palette.Text,
            BackColor = Palette.Background,
            Font = new Font("Segoe UI", title ? 17F : 9F, title ? FontStyle.Bold : FontStyle.Regular),
            TextAlign = ContentAlignment.MiddleLeft
        };
    }

    public static Button Button(string text, bool primary = false, bool danger = false)
    {
        return new ModernButton
        {
            Text = text,
            Height = 36,
            Width = 118,
            IsPrimary = primary,
            IsDanger = danger,
            Font = new Font("Segoe UI", 9.25F, primary ? FontStyle.Bold : FontStyle.Regular)
        };
    }

    private static void ApplyDarkTitleBar(Form f)
    {
        try
        {
            int useDark = 1;
            var result = DwmSetWindowAttribute(f.Handle, 20, ref useDark, sizeof(int));
            int captionColor = (Palette.Background.B << 16) | (Palette.Background.G << 8) | Palette.Background.R;
            _ = DwmSetWindowAttribute(f.Handle, 35, ref captionColor, sizeof(int));
            int roundPref = 2;
            _ = DwmSetWindowAttribute(f.Handle, 33, ref roundPref, sizeof(int));
            if (result != 0) _ = DwmSetWindowAttribute(f.Handle, 19, ref useDark, sizeof(int));
        }
        catch { }
    }

    private static void ApplyDarkControlTheme(Control control)
    {
        try { _ = SetWindowTheme(control.Handle, "DarkMode_Explorer", null); control.Invalidate(); } catch { }
    }

    private static Icon? GetApplicationIcon()
    {
        if (_applicationIcon != null) return _applicationIcon;
        try
        {
            _applicationIconStream = typeof(UiTheme).Assembly.GetManifestResourceStream("DSHLauncher.app.ico");
            if (_applicationIconStream != null) _applicationIcon = new Icon(_applicationIconStream);
        }
        catch { }
        return _applicationIcon;
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);

    [System.Runtime.InteropServices.DllImport("uxtheme.dll", EntryPoint = "SetWindowTheme", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? appName, string? idList);

    [System.Runtime.InteropServices.DllImport("uxtheme.dll", EntryPoint = "#135")]
    private static extern int SetPreferredAppMode(int mode);

    [System.Runtime.InteropServices.DllImport("uxtheme.dll", EntryPoint = "#136")]
    private static extern void FlushMenuThemes();

    public static void ConfigureForm(Form f, string title, Size size, Size? minimum = null)
    {
        f.Text = title;
        f.StartPosition = FormStartPosition.CenterScreen;
        f.ClientSize = size;
        f.MinimumSize = minimum ?? size;
        f.BackColor = Palette.Background;
        f.ForeColor = Palette.Text;
        f.Font = new Font("Segoe UI", 9F);
        f.ShowIcon = true;
        f.Icon = GetApplicationIcon();
        f.TopMost = KeepOnTop;
        f.HandleCreated += (_, _) => ApplyDarkTitleBar(f);
    }
}

internal static class LogService
{
    private static readonly object Gate = new();
    private static string _supervisorLog = "";
    public static string SupervisorLogPath => _supervisorLog;

    public static void Initialize(LauncherOptions options)
    {
        Directory.CreateDirectory(options.LogDirectory);
        _supervisorLog = Path.Combine(options.LogDirectory, "dsh-supervisor.log");
        try
        {
            if (File.Exists(_supervisorLog) && new FileInfo(_supervisorLog).Length > 1024 * 1024)
            {
                var old = _supervisorLog + ".old";
                if (File.Exists(old)) File.Delete(old);
                File.Move(_supervisorLog, old);
            }
        }
        catch (Exception ex) { Debug.WriteLine($"Supervisor log rotation failed: {ex.Message}"); }
        Write("INFO", "Launcher initialized.");
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}";
        lock (Gate)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(_supervisorLog)) File.AppendAllText(_supervisorLog, line + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }
        Debug.WriteLine(line);
    }

    public static void Rotate(LauncherOptions options, string pattern)
    {
        try
        {
            Directory.CreateDirectory(options.LogDirectory);
            var files = Directory.GetFiles(options.LogDirectory, pattern)
                .Select(p => new FileInfo(p)).ToList();
            // The configured retention is a count of service log pairs, not
            // individual stdout/stderr files.
            var groups = files
                .GroupBy(f => Regex.Replace(f.Name, @"\.(stdout|stderr)\.log$", "", RegexOptions.IgnoreCase))
                .OrderByDescending(g => g.Max(f => f.LastWriteTimeUtc))
                .ToList();
            foreach (var group in groups.Skip(Math.Max(1, options.LogRetentionCount)))
                foreach (var file in group)
                    try { file.Delete(); } catch { }
        }
        catch (Exception ex) { Error($"Log rotation failed: {ex.Message}"); }
    }

    public static string Tail(string path, int lines = 80)
    {
        try
        {
            if (!File.Exists(path)) return "(log file not available)";
            // Bound memory use when a service has produced a very large log.
            const int maxBytes = 512 * 1024;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var offset = Math.Max(0, stream.Length - maxBytes);
            stream.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var tail = reader.ReadToEnd();
            var result = tail.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
            if (offset > 0 && result.Length > 0) result = result.Skip(1).ToArray();
            return string.Join(Environment.NewLine, result.TakeLast(Math.Max(1, lines)));
        }
        catch (Exception ex) { return $"(could not read log: {ex.Message})"; }
    }
}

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
        process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (_gate) { if (!_disposed) _stdout.WriteLine(e.Data); } };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (_gate) { if (!_disposed) _stderr.WriteLine(e.Data); } };
        process.Exited += (_, _) => { try { lock (_gate) { if (!_disposed) { _stdout.Flush(); _stderr.Flush(); } } } catch { } };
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

internal static class ProcessTools
{
    public static LoggedProcess StartLogged(string executable, IEnumerable<string> arguments, string workingDirectory,
        IDictionary<string, string>? environment, string stdoutPath, string stderrPath)
    {
        var psi = CreateStartInfo(executable, workingDirectory, environment, true);
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        return StartCaptured(psi, executable, stdoutPath, stderrPath);
    }

    public static LoggedProcess StartLoggedRaw(string executable, string rawArguments, string workingDirectory,
        IDictionary<string, string>? environment, string stdoutPath, string stderrPath)
    {
        var psi = CreateStartInfo(executable, workingDirectory, environment, true);
        psi.Arguments = rawArguments;
        return StartCaptured(psi, executable, stdoutPath, stderrPath);
    }

    private static ProcessStartInfo CreateStartInfo(string executable, string workingDirectory,
        IDictionary<string, string>? environment, bool redirect)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect
        };
        if (environment != null) foreach (var kv in environment) psi.Environment[kv.Key] = kv.Value;
        return psi;
    }

    private static LoggedProcess StartCaptured(ProcessStartInfo psi, string executable, string stdoutPath, string stderrPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(stdoutPath)!);
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        LoggedProcess? logged = null;
        try
        {
            logged = new LoggedProcess(process, stdoutPath, stderrPath);
            if (!process.Start()) throw new InvalidOperationException($"Could not start process: {executable}");
            logged.BeginReading();
            return logged;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(true); } catch { }
            logged?.Dispose();
            process.Dispose();
            throw;
        }
    }

    public static async Task<(int ExitCode, string Stdout, string Stderr)> RunCaptureRawAsync(
        string executable, string rawArguments, string? workingDirectory = null,
        TimeSpan? timeout = null, CancellationToken ct = default, IDictionary<string, string>? environment = null)
    {
        var psi = CreateStartInfo(executable, workingDirectory ?? Environment.CurrentDirectory, environment, true);
        psi.Arguments = rawArguments;
        using var p = new Process { StartInfo = psi };
        if (!p.Start()) throw new InvalidOperationException($"Could not start {executable}.");
        var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = p.StandardError.ReadToEndAsync(ct);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout.HasValue) timeoutCts.CancelAfter(timeout.Value);
        try { await p.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(true); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); } catch { }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"Process did not exit within {timeout}.");
        }
        return (p.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    public static async Task<(int ExitCode, string Stdout, string Stderr)> RunCaptureAsync(
        string executable, IEnumerable<string> arguments, string? workingDirectory = null,
        IDictionary<string, string>? environment = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
                ? workingDirectory : Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        if (environment != null) foreach (var kv in environment) psi.Environment[kv.Key] = kv.Value;
        using var p = new Process { StartInfo = psi };
        if (!p.Start()) throw new InvalidOperationException($"Could not start {executable}.");
        var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = p.StandardError.ReadToEndAsync(ct);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout.HasValue) timeoutCts.CancelAfter(timeout.Value);
        try { await p.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(true); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); } catch { }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"Process did not exit within {timeout}.");
        }
        return (p.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    public static Process StartRedirectedExternalToFiles(string executable, IEnumerable<string> arguments, string workingDirectory,
        IDictionary<string, string>? environment, string stdoutPath, string stderrPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(stdoutPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(stderrPath)!);

        var targetExecutable = executable;
        var targetArguments = arguments.ToList();
        if (Path.GetExtension(executable).Equals(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            targetExecutable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            targetArguments.InsertRange(0, ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", executable]);
        }

        // Let cmd.exe open the log files and pass those file handles to DSH.
        // This is deliberately not parent-pipe capture: DSH must keep writing logs
        // and remain usable after the launcher process exits.
        var command = QuoteWindowsArgument(targetExecutable) +
            (targetArguments.Count == 0 ? "" : " " + string.Join(" ", targetArguments.Select(QuoteWindowsArgument))) +
            " > " + QuoteWindowsArgument(stdoutPath) +
            " 2> " + QuoteWindowsArgument(stderrPath);
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = "/d /s /c \"" + command + "\"",
            WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (environment != null) foreach (var kv in environment) psi.Environment[kv.Key] = kv.Value;
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException($"Could not start DSH command: {executable}");
        }
        return process;
    }

    public static LoggedProcess StartLoggedExternal(string executable, IEnumerable<string> arguments, string workingDirectory,
        IDictionary<string, string>? environment, string stdoutPath, string stderrPath)
    {
        var ext = Path.GetExtension(executable);
        var targetExecutable = executable;
        var targetArguments = arguments.ToList();
        if (ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            targetExecutable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            targetArguments.InsertRange(0, ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", executable]);
        }
        else if (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            var command = "\"" + executable + "\" " + string.Join(" ", targetArguments.Select(QuoteWindowsArgument));
            var psi = CreateStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), workingDirectory, environment, true);
            psi.Arguments = "/d /s /c \"" + command + "\"";
            return StartCaptured(psi, executable, stdoutPath, stderrPath);
        }
        return StartLogged(targetExecutable, targetArguments, workingDirectory, environment, stdoutPath, stderrPath);
    }

    public static async Task<(int ExitCode, string Stdout, string Stderr)> RunCaptureExternalAsync(
        string executable, IEnumerable<string> arguments, string? workingDirectory = null,
        TimeSpan? timeout = null, CancellationToken ct = default, IDictionary<string, string>? environment = null)
    {
        var ext = Path.GetExtension(executable);
        var targetArguments = arguments.ToList();
        if (ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            targetArguments.InsertRange(0, ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", executable]);
            return await RunCaptureAsync(powershell, targetArguments, workingDirectory, environment, timeout, ct).ConfigureAwait(false);
        }
        if (!ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            return await RunCaptureAsync(executable, targetArguments, workingDirectory, environment, timeout, ct).ConfigureAwait(false);

        var command = "\"" + executable + "\" " + string.Join(" ", targetArguments.Select(QuoteWindowsArgument));
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        return await RunCaptureRawAsync(cmd, "/d /s /c \"" + command + "\"", workingDirectory, timeout, ct, environment).ConfigureAwait(false);
    }

    private static string QuoteWindowsArgument(string value)
    {
        // cmd.exe treats shell metacharacters specially even when no whitespace is
        // present. Quote those as well as whitespace/quotes so paths such as
        // `C:\Tools\Build&Run\dsh.cmd` remain one literal argument.
        if (value.Length > 0 && !value.Any(ch => char.IsWhiteSpace(ch) || "\"&|<>^()".Contains(ch))) return value;
        var result = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\') { backslashes++; continue; }
            if (ch == '"')
            {
                result.Append('\\', backslashes * 2 + 1).Append('"');
                backslashes = 0;
                continue;
            }
            result.Append('\\', backslashes).Append(ch);
            backslashes = 0;
        }
        result.Append('\\', backslashes * 2).Append('"');
        return result.ToString();
    }

    public static void StopTree(Process? process, string label)
    {
        if (process == null) return;
        try
        {
            if (process.HasExited) return;
            LogService.Info($"Stopping {label} process tree PID {process.Id}.");
            process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(10000)) LogService.Error($"Timed out waiting for {label} PID {process.Id} to exit.");
        }
        catch (Exception ex) { LogService.Error($"Could not stop {label}: {ex.Message}"); }
    }

    public static string? FindOnPath(string command, params string[] extensions) =>
        FindOnPathInPath(command, Environment.GetEnvironmentVariable("PATH"), extensions);

    public static string? FindOnPathInPath(string command, string? pathValue, params string[] extensions)
    {
        var path = pathValue ?? "";
        var pathExt = extensions.Length == 0
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';')
            : extensions;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in pathExt)
            {
                var name = Path.HasExtension(command) ? command : command + ext;
                var candidate = Path.Combine(dir.Trim('"'), name);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
        }
        return null;
    }
}

internal static class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public static string ReadOrCreate(string path, string defaultText)
    {
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, defaultText, new UTF8Encoding(false));
            LogService.Info($"Created settings file with defaults: {path}");
        }
        return File.ReadAllText(path, Encoding.UTF8);
    }

    public static void Save(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        if (File.Exists(path))
        {
            try { File.Replace(temp, path, null, true); }
            catch { File.Copy(temp, path, true); File.Delete(temp); }
        }
        else File.Move(temp, path);
        LogService.Info($"Settings saved: {path}");
    }

    public static LauncherState LoadState(string path)
    {
        try
        {
            if (!File.Exists(path)) return new LauncherState();
            return JsonSerializer.Deserialize<LauncherState>(File.ReadAllText(path), JsonOptions) ?? new LauncherState();
        }
        catch (Exception ex) { LogService.Error($"Could not load launcher-state.json; defaults will be used. {ex.Message}"); return new LauncherState(); }
    }

    public static void SaveState(string path, LauncherState state)
    {
        Save(path, JsonSerializer.Serialize(state, JsonOptions));
    }

    public static string UpgradeLegacyStrataArguments(string path)
    {
        var current = ReadOrCreate(path, LauncherOptions.DefaultStrataArguments);
        var legacy = current.Replace("\r\n", "\n").Trim();
        const string old = "# Strata `serve` arguments, one argument per line.\n# Model, host and API key are managed by this launcher.\n# Context is controlled by the context field in the launcher.\n--ctx\n262144";
        if (legacy == old)
        {
            Save(path, LauncherOptions.DefaultStrataArguments);
            return LauncherOptions.DefaultStrataArguments;
        }
        return current;
    }

    public static string UpgradeLegacyLlamaArguments(string path)
    {
        var current = ReadOrCreate(path, LauncherOptions.DefaultLlamaArguments);
        var legacy = current.Replace("\r\n", "\n").Trim();
        const string old = "--device\nROCm0\n-ngl\n99\n-c\n65536\n--parallel\n1\n--flash-attn\non\n--cache-type-k\nq4_0\n--cache-type-v\nq4_0\n--jinja";
        if (legacy == old)
        {
            Save(path, LauncherOptions.DefaultLlamaArguments);
            return LauncherOptions.DefaultLlamaArguments;
        }
        return current;
    }
}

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

internal static class NetworkChecks
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(4) };

    public static async Task<bool> IsInferenceHealthyAsync(string baseUrl, string? apiKey = null, bool requireStatusOk = false, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/health");
            AddAuth(req, apiKey);
            using var response = await Client.SendAsync(req, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return true;
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (requireStatusOk)
                    return doc.RootElement.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString()!.Equals("ok", StringComparison.OrdinalIgnoreCase);
                return true;
            }
            catch { return true; }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    public static async Task<List<string>> GetModelIdsAsync(string baseUrl, string? apiKey = null, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/v1/models");
            AddAuth(req, apiKey);
            using var response = await Client.SendAsync(req, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var ids = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                foreach (var item in data.EnumerateArray())
                    if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString()))
                        ids.Add(id.GetString()!);
            return ids;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return []; }
    }

    public static async Task<(bool Match, List<string> Ids)> CheckModelIdentityAsync(string baseUrl, string expectedId, string? apiKey = null, bool requireSingleModel = false, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/v1/models");
            AddAuth(req, apiKey);
            using var response = await Client.SendAsync(req, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var ids = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                    if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String) ids.Add(id.GetString()!);
            }
            return (ids.Contains(expectedId, StringComparer.Ordinal) && (!requireSingleModel || (ids.Count == 1 && ids[0] == expectedId)), ids);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return (false, []); }
    }

    public static async Task<(bool Healthy, string Error)> IsSearxngHealthyAsync(string baseUrl, CancellationToken ct = default)
    {
        try
        {
            var url = baseUrl.TrimEnd('/') + "/search?q=test&format=json";
            using var response = await Client.GetAsync(url, ct).ConfigureAwait(false);
            if ((int)response.StatusCode != 200) return (false, $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!body.Contains("\"results\"", StringComparison.OrdinalIgnoreCase)) return (false, "HTTP 200 but response did not contain SearXNG JSON 'results'. Check search.formats includes json.");
            return (true, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static void AddAuth(HttpRequestMessage req, string? key)
    {
        if (!string.IsNullOrWhiteSpace(key)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }
}

internal static class WindowsProcessLookup
{
    public static int? GetPortOwner(string address, int port)
    {
        try
        {
            var netstat = Path.Combine(Environment.SystemDirectory, "netstat.exe");
            var result = ProcessTools.RunCaptureAsync(netstat, ["-ano", "-p", "tcp"],
                timeout: TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"netstat.exe returned exit code {result.ExitCode}: {result.Stderr}");

            var expectedAddresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                address.Trim('[', ']')
            };
            if (IPAddress.TryParse(address.Trim('[', ']'), out var literal))
                expectedAddresses.Add(literal.ToString());
            else
            {
                foreach (var resolved in Dns.GetHostAddresses(address))
                    expectedAddresses.Add(resolved.ToString());
            }

            var requestedWildcard = address is "0.0.0.0" or "::";
            foreach (var raw in result.Stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = Regex.Split(raw.Trim(), @"\s+");
                if (parts.Length < 5 || !parts[0].Equals("TCP", StringComparison.OrdinalIgnoreCase)) continue;
                if (!parts[^2].Equals("LISTENING", StringComparison.OrdinalIgnoreCase)) continue;
                var local = parts[1];
                var colon = local.LastIndexOf(':');
                if (colon < 0 || !int.TryParse(local[(colon + 1)..], out var localPort) || localPort != port) continue;
                var localAddress = local[..colon].Trim('[', ']');
                var wildcard = localAddress is "0.0.0.0" or "::" or "*";
                if (!requestedWildcard && !wildcard && !expectedAddresses.Contains(localAddress)) continue;
                if (int.TryParse(parts[^1], out var pid)) return pid;
            }
            return null;
        }
        catch (Exception ex)
        {
            LogService.Error($"Could not reliably inspect TCP port {port}: {ex.Message}");
            throw new InvalidOperationException(
                $"Could not reliably determine which process owns TCP port {port}. The launcher will not assume the port is free. Details: {ex.Message}", ex);
        }
    }
}

internal static class ExternalEditor
{
    public static string? EditInNotepad(string initialText, string title)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dsh-launcher-edit-{Guid.NewGuid():N}.txt");
        Process? notepad = null;
        try
        {
            File.WriteAllText(path, initialText, new UTF8Encoding(false));
            var notepadPath = Path.Combine(Environment.SystemDirectory, "notepad.exe");
            var psi = new ProcessStartInfo(notepadPath) { UseShellExecute = false, CreateNoWindow = false };
            psi.ArgumentList.Add(path);
            notepad = Process.Start(psi);
            if (notepad == null) return null;

            using var prompt = new Form();
            UiTheme.ConfigureForm(prompt, "DSH Multi-Engine — " + title, new Size(560, 220));
            prompt.FormBorderStyle = FormBorderStyle.FixedDialog;
            prompt.MaximizeBox = false;
            prompt.MinimizeBox = false;
            var heading = UiTheme.Label(title, title: true);
            heading.Location = new Point(24, 20); heading.Size = new Size(500, 32);
            var body = UiTheme.Label("Edit the settings in Notepad and save the file (Ctrl+S). Then click Done to return to the launcher.", muted: true);
            body.Location = new Point(24, 62); body.Size = new Size(500, 54);
            var hint = UiTheme.Label("Changes are read from the temporary file after you click Done.", muted: true);
            hint.Location = new Point(24, 118); hint.Size = new Size(500, 24);
            var cancel = UiTheme.Button("Cancel launch"); cancel.Location = new Point(322, 164); cancel.DialogResult = DialogResult.Cancel;
            var done = UiTheme.Button("Done", primary: true); done.Location = new Point(434, 164); done.DialogResult = DialogResult.OK;
            prompt.Controls.AddRange([heading, body, hint, cancel, done]);
            prompt.AcceptButton = done; prompt.CancelButton = cancel;
            UiTheme.Apply(prompt);
            if (prompt.ShowDialog() != DialogResult.OK) return null;

            // Notepad can remain open after the user presses Done. Ask it to close,
            // but do not force-kill an unrelated Notepad instance if Windows delegated the file.
            try
            {
                notepad.Refresh();
                if (!notepad.HasExited) notepad.CloseMainWindow();
            }
            catch { }
            return File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not open or read Notepad settings: {ex.Message}", title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return null;
        }
        finally
        {
            try
            {
                if (notepad != null)
                {
                    notepad.Refresh();
                    if (!notepad.HasExited) notepad.CloseMainWindow();
                }
            }
            catch { }
            notepad?.Dispose();
            try { File.Delete(path); } catch { }
        }
    }
}
