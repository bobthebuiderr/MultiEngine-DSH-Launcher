using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DSHLauncher;

internal sealed class ConPtyProcess : IDisposable
{
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const int PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;

    private IntPtr _hPC = IntPtr.Zero;
    private IntPtr _hProcess = IntPtr.Zero;
    private IntPtr _hThread = IntPtr.Zero;
    private SafeFileHandle? _inputWriteSide;
    private SafeFileHandle? _outputReadSide;
    private FileStream? _inputStream;
    private FileStream? _outputStream;
    private readonly object _writeGate = new();
    private bool _disposed;

    public int ProcessId { get; private set; }
    public Stream OutputStream => _outputStream ?? throw new ObjectDisposedException(nameof(ConPtyProcess));

    public static ConPtyProcess Start(string executable, IEnumerable<string> arguments, string workingDirectory, IDictionary<string, string>? environment, short cols, short rows)
    {
        var host = new ConPtyProcess();
        host.StartCore(executable, arguments, workingDirectory, environment, cols, rows);
        return host;
    }

    private void StartCore(string executable, IEnumerable<string> arguments, string workingDirectory, IDictionary<string, string>? environment, short cols, short rows)
    {
        var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = false };
        if (!CreatePipe(out var inputReadSide, out var inputWriteSide, ref sa, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (input) failed.");
        if (!CreatePipe(out var outputReadSide, out var outputWriteSide, ref sa, 0))
        {
            inputReadSide.Dispose(); inputWriteSide.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (output) failed.");
        }

        _inputWriteSide = inputWriteSide;
        _outputReadSide = outputReadSide;

        var size = new COORD { X = Math.Max((short)20, cols), Y = Math.Max((short)5, rows) };
        var hr = CreatePseudoConsole(size, inputReadSide, outputWriteSide, 0, out _hPC);
        inputReadSide.Dispose(); outputWriteSide.Dispose();
        if (hr != 0) { Dispose(); throw new Win32Exception(hr, $"CreatePseudoConsole failed (HRESULT 0x{hr:X8})."); }

        var commandLine = BuildCommandLine(executable, arguments);
        var attrSize = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
        var attrList = Marshal.AllocHGlobal(attrSize);
        var envBlock = BuildUnicodeEnvironmentBlock(environment);

        try
        {
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList failed.");
            try
            {
                if (!UpdateProcThreadAttribute(attrList, 0, (IntPtr)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, _hPC, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute failed.");
                var si = new STARTUPINFOEX { StartupInfo = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFOEX>() }, lpAttributeList = attrList };
                var cmdBuf = new StringBuilder(commandLine);
                var workDir = string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory;
                if (!CreateProcessW(null, cmdBuf, IntPtr.Zero, IntPtr.Zero, false, EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT, envBlock, workDir, ref si, out var pi))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateProcessW failed for '{executable}'.");
                _hProcess = pi.hProcess; _hThread = pi.hThread; ProcessId = pi.dwProcessId;
            }
            finally { DeleteProcThreadAttributeList(attrList); }
        }
        catch { Dispose(); throw; }
        finally { Marshal.FreeHGlobal(attrList); if (envBlock != IntPtr.Zero) Marshal.FreeHGlobal(envBlock); }

        _inputStream = new FileStream(_inputWriteSide, FileAccess.Write, 4096, false);
        _outputStream = new FileStream(_outputReadSide, FileAccess.Read, 4096, false);
    }

    public void Resize(short cols, short rows)
    {
        if (_disposed || _hPC == IntPtr.Zero) return;
        try { ResizePseudoConsole(_hPC, new COORD { X = Math.Max((short)20, cols), Y = Math.Max((short)5, rows) }); } catch { }
    }

    public void WriteInput(string text)
    {
        if (_disposed || string.IsNullOrEmpty(text)) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        lock (_writeGate)
        {
            if (_disposed || _inputStream == null) return;
            try { _inputStream.Write(bytes, 0, bytes.Length); _inputStream.Flush(); } catch { }
        }
    }

    public bool HasExited => _hProcess == IntPtr.Zero || WaitForSingleObject(_hProcess, 0) == 0;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { if (ProcessId > 0 && !HasExited) { using var proc = Process.GetProcessById(ProcessId); proc.Kill(entireProcessTree: true); } } catch { }
        if (_hPC != IntPtr.Zero) { try { ClosePseudoConsole(_hPC); } catch { } _hPC = IntPtr.Zero; }
        lock (_writeGate) { try { _inputStream?.Dispose(); } catch { } _inputStream = null; }
        try { _outputStream?.Dispose(); } catch { } _outputStream = null;
        try { _inputWriteSide?.Dispose(); } catch { }
        try { _outputReadSide?.Dispose(); } catch { }
        if (_hThread != IntPtr.Zero) { CloseHandle(_hThread); _hThread = IntPtr.Zero; }
        if (_hProcess != IntPtr.Zero) { CloseHandle(_hProcess); _hProcess = IntPtr.Zero; }
    }

    private static string BuildCommandLine(string executable, IEnumerable<string> arguments)
    {
        var ext = Path.GetExtension(executable);
        var argList = arguments.ToList();
        if (ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            var ps = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var fullArgs = new List<string> { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", executable };
            fullArgs.AddRange(argList);
            return QuoteArg(ps) + " " + string.Join(" ", fullArgs.Select(QuoteArg));
        }
        if (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var inner = QuoteArg(executable) + (argList.Count > 0 ? " " + string.Join(" ", argList.Select(QuoteArg)) : "");
            return QuoteArg(cmd) + " /d /s /c \"" + inner + "\"";
        }
        return QuoteArg(executable) + (argList.Count > 0 ? " " + string.Join(" ", argList.Select(QuoteArg)) : "");
    }

    private static string QuoteArg(string arg)
    {
        if (string.IsNullOrEmpty(arg)) return "\"\"";
        if (!arg.Any(c => char.IsWhiteSpace(c) || c == '"')) return arg;
        var sb = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var ch in arg)
        {
            if (ch == '\\') backslashes++;
            else if (ch == '"') { sb.Append('\\', backslashes * 2 + 1).Append('"'); backslashes = 0; }
            else { if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; } sb.Append(ch); }
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        return sb.Append('"').ToString();
    }

    private static IntPtr BuildUnicodeEnvironmentBlock(IDictionary<string, string>? overrides)
    {
        var merged = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            if (entry.Key is string k && entry.Value is string v) merged[k] = v;
        merged["TERM"] = "xterm-256color";
        merged["COLORTERM"] = "truecolor";
        merged["PYTHONUTF8"] = "1";
        merged["PYTHONIOENCODING"] = "utf-8";
        if (overrides != null) foreach (var kv in overrides) merged[kv.Key] = kv.Value;
        var sb = new StringBuilder();
        foreach (var kv in merged) sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        sb.Append('\0');
        return Marshal.StringToHGlobalUni(sb.ToString());
    }

    [StructLayout(LayoutKind.Sequential)] private struct COORD { public short X; public short Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct STARTUPINFO { public int cb; public string? lpReserved; public string? lpDesktop; public string? lpTitle; public int dwX; public int dwY; public int dwXSize; public int dwYSize; public int dwXCountChars; public int dwYCountChars; public int dwFillAttribute; public int dwFlags; public short wShowWindow; public short cbReserved2; public IntPtr lpReserved2; public IntPtr hStdInput; public IntPtr hStdOutput; public IntPtr hStdError; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr lpAttributeList; }
    [StructLayout(LayoutKind.Sequential)] private struct PROCESS_INFORMATION { public IntPtr hProcess; public IntPtr hThread; public int dwProcessId; public int dwThreadId; }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, int nSize);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int ResizePseudoConsole(IntPtr hPC, COORD size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern void ClosePseudoConsole(IntPtr hPC);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool CreateProcessW(string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFOEX lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr hObject);
}

internal sealed class TerminalControl : Control
{
    private struct Cell { public char Ch; public Color Fg; public Color Bg; public bool Bold; public bool Dim; public bool Underline; public bool Inverse; }
    private enum ParseState { Normal, Esc, Csi, Osc, OscEsc, Charset }

    private static readonly Color DefaultBg = Color.FromArgb(12, 14, 20);
    private static readonly Color DefaultFg = Color.FromArgb(232, 236, 244);
    private static readonly Color[] Ansi16 =
    [
        Color.FromArgb(24, 28, 36), Color.FromArgb(224, 108, 117), Color.FromArgb(152, 195, 121), Color.FromArgb(229, 192, 123),
        Color.FromArgb(97, 175, 239), Color.FromArgb(198, 120, 221), Color.FromArgb(86, 182, 194), Color.FromArgb(215, 218, 224),
        Color.FromArgb(100, 110, 130), Color.FromArgb(244, 135, 143), Color.FromArgb(175, 220, 145), Color.FromArgb(245, 213, 148),
        Color.FromArgb(130, 198, 255), Color.FromArgb(218, 152, 240), Color.FromArgb(118, 210, 222), Color.FromArgb(245, 247, 252)
    ];

    private readonly object _gridGate = new();
    private readonly System.Windows.Forms.Timer _renderTimer = new() { Interval = 33 };
    private readonly Decoder _utf8Decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _csiParams = new();
    private readonly StringBuilder _oscBuffer = new();

    private Font _normalFont;
    private Font _boldFont;
    private int _cellW = 8, _cellH = 16, _cols = 110, _rows = 32;
    private Cell[,] _mainGrid, _altGrid;
    private bool _usingAltScreen, _cursorVisible = true, _pendingWrap;
    private int _curX, _curY, _savedX, _savedY, _scrollTop, _scrollBottom;
    private Color _curFg = DefaultFg, _curBg = DefaultBg;
    private bool _curBold, _curDim, _curUnderline, _curInverse;
    private ParseState _state = ParseState.Normal;
    private ConPtyProcess? _pty;
    private CancellationTokenSource? _readCts;
    private volatile bool _dirty = true;

    public event Action<string>? StatusChanged;

    public TerminalControl()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Selectable, true);
        TabStop = true; BackColor = DefaultBg; ForeColor = DefaultFg;
        _normalFont = new Font("Consolas", 9.5F, FontStyle.Regular);
        _boldFont = new Font("Consolas", 9.5F, FontStyle.Bold);
        MeasureCell();
        _mainGrid = CreateGrid(_cols, _rows); _altGrid = CreateGrid(_cols, _rows);
        _scrollBottom = _rows - 1;
        _renderTimer.Tick += (_, _) => { if (!_dirty || IsDisposed) return; _dirty = false; Invalidate(); };
        _renderTimer.Start();
    }

    public void StartProcess(string executable, IEnumerable<string> arguments, string workingDirectory, IDictionary<string, string>? environment = null)
    {
        StopProcess(); UpdateDimensionsFromSize(); ClearScreen();
        try
        {
            _pty = ConPtyProcess.Start(executable, arguments, workingDirectory, environment, (short)_cols, (short)_rows);
            _readCts = new CancellationTokenSource();
            var ct = _readCts.Token; var pty = _pty;
            StatusChanged?.Invoke($"Running (PID {pty.ProcessId})");
            _ = Task.Run(() => ReadLoop(pty, ct), ct);
        }
        catch (Exception ex) { WriteLocalMessage($"Could not start embedded terminal process:\r\n{ex.Message}\r\n"); StatusChanged?.Invoke("Failed to start"); }
    }

    public void StopProcess()
    {
        try { _readCts?.Cancel(); } catch { } try { _readCts?.Dispose(); } catch { } _readCts = null;
        try { _pty?.Dispose(); } catch { } _pty = null;
    }

    public void WriteLocalMessage(string text) { lock (_gridGate) { foreach (var ch in text) ProcessChar(ch); _dirty = true; } }

    private void ReadLoop(ConPtyProcess pty, CancellationToken ct)
    {
        var byteBuf = new byte[8192]; var charBuf = new char[8192];
        try
        {
            var stream = pty.OutputStream;
            while (!ct.IsCancellationRequested)
            {
                var read = stream.Read(byteBuf, 0, byteBuf.Length);
                if (read <= 0) break;
                var chars = _utf8Decoder.GetChars(byteBuf, 0, read, charBuf, 0, false);
                if (chars > 0) lock (_gridGate) { for (var i = 0; i < chars; i++) ProcessChar(charBuf[i]); _dirty = true; }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
        finally
        {
            if (!ct.IsCancellationRequested && !IsDisposed)
            {
                WriteLocalMessage("\r\n[Monitor process exited. Click 'Restart Monitor' to reconnect.]\r\n");
                try { BeginInvoke(() => StatusChanged?.Invoke("Exited")); } catch { }
            }
        }
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); UpdateDimensionsFromSize(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Focus(); }
    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.Tab or Keys.Home or Keys.End
            or Keys.PageUp or Keys.PageDown or Keys.Enter or Keys.Escape or Keys.Back or Keys.Delete || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_pty == null) return;
        if (e.Control && e.KeyCode == Keys.C) { _pty.WriteInput("\x03"); e.Handled = true; e.SuppressKeyPress = true; return; }
        string? seq = e.KeyCode switch
        {
            Keys.Up => "\x1b[A", Keys.Down => "\x1b[B", Keys.Right => "\x1b[C", Keys.Left => "\x1b[D",
            Keys.Home => "\x1b[H", Keys.End => "\x1b[F", Keys.PageUp => "\x1b[5~", Keys.PageDown => "\x1b[6~",
            Keys.Delete => "\x1b[3~", Keys.Insert => "\x1b[2~", Keys.Tab => e.Shift ? "\x1b[Z" : "\t",
            Keys.Enter => "\r", Keys.Back => "\x7f", Keys.Escape => "\x1b", _ => null
        };
        if (seq != null) { _pty.WriteInput(seq); e.Handled = true; e.SuppressKeyPress = true; }
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        if (_pty != null && e.KeyChar >= 0x20) { _pty.WriteInput(e.KeyChar.ToString()); e.Handled = true; }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(DefaultBg);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        lock (_gridGate)
        {
            var grid = ActiveGrid;
            const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            var run = new StringBuilder(_cols);
            for (var r = 0; r < _rows; r++)
            {
                var y = 4 + r * _cellH; var c = 0;
                while (c < _cols)
                {
                    var cell = grid[r, c];
                    var fg = cell.Inverse ? cell.Bg : cell.Fg; var bg = cell.Inverse ? cell.Fg : cell.Bg;
                    if (cell.Dim) fg = Color.FromArgb((fg.R + bg.R) / 2, (fg.G + bg.G) / 2, (fg.B + bg.B) / 2);
                    var bold = cell.Bold; var underline = cell.Underline;
                    var startC = c; run.Clear();
                    while (c < _cols)
                    {
                        var next = grid[r, c];
                        var nFg = next.Inverse ? next.Bg : next.Fg; var nBg = next.Inverse ? next.Fg : next.Bg;
                        if (next.Dim) nFg = Color.FromArgb((nFg.R + nBg.R) / 2, (nFg.G + nBg.G) / 2, (nFg.B + nBg.B) / 2);
                        if (nFg != fg || nBg != bg || next.Bold != bold || next.Underline != underline) break;
                        run.Append(next.Ch == '\0' ? ' ' : next.Ch); c++;
                    }
                    var x = 6 + startC * _cellW; var width = (c - startC) * _cellW;
                    if (bg != DefaultBg) { using var brush = new SolidBrush(bg); g.FillRectangle(brush, x, y, width, _cellH); }
                    var text = run.ToString();
                    if (!string.IsNullOrWhiteSpace(text)) TextRenderer.DrawText(g, text, bold ? _boldFont : _normalFont, new Point(x, y), fg, flags);
                    if (underline) { using var pen = new Pen(fg); g.DrawLine(pen, x, y + _cellH - 2, x + width, y + _cellH - 2); }
                }
            }
            if (_cursorVisible && Focused && _curY >= 0 && _curY < _rows && _curX >= 0 && _curX < _cols)
            {
                using var caretBrush = new SolidBrush(Color.FromArgb(140, 120, 175, 255));
                g.FillRectangle(caretBrush, 6 + _curX * _cellW, 4 + _curY * _cellH, _cellW, _cellH);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _renderTimer.Stop(); _renderTimer.Dispose(); StopProcess(); _normalFont.Dispose(); _boldFont.Dispose(); }
        base.Dispose(disposing);
    }

    private Cell[,] ActiveGrid => _usingAltScreen ? _altGrid : _mainGrid;
    private void MeasureCell() { const TextFormatFlags f = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine; var s10 = TextRenderer.MeasureText("MMMMMMMMMM", _normalFont, new Size(int.MaxValue, int.MaxValue), f); _cellW = Math.Max(6, (int)Math.Round(s10.Width / 10.0)); _cellH = Math.Max(12, s10.Height); }

    private void UpdateDimensionsFromSize()
    {
        if (Width <= 20 || Height <= 20) return;
        var newCols = Math.Max(40, (Width - 12) / _cellW); var newRows = Math.Max(10, (Height - 8) / _cellH);
        if (newCols == _cols && newRows == _rows) return;
        lock (_gridGate) { _mainGrid = ResizeGrid(_mainGrid, _cols, _rows, newCols, newRows); _altGrid = ResizeGrid(_altGrid, _cols, _rows, newCols, newRows); _cols = newCols; _rows = newRows; _scrollTop = 0; _scrollBottom = _rows - 1; _curX = Math.Clamp(_curX, 0, _cols - 1); _curY = Math.Clamp(_curY, 0, _rows - 1); _pendingWrap = false; _dirty = true; }
        _pty?.Resize((short)newCols, (short)newRows);
    }

    private static Cell BlankCell(Color fg, Color bg) => new() { Ch = ' ', Fg = fg, Bg = bg };
    private static Cell[,] CreateGrid(int cols, int rows) { var g = new Cell[rows, cols]; var b = BlankCell(DefaultFg, DefaultBg); for (var r = 0; r < rows; r++) for (var c = 0; c < cols; c++) g[r, c] = b; return g; }
    private static Cell[,] ResizeGrid(Cell[,] old, int oc, int orow, int nc, int nrow) { var n = CreateGrid(nc, nrow); for (var r = 0; r < Math.Min(orow, nrow); r++) for (var c = 0; c < Math.Min(oc, nc); c++) n[r, c] = old[r, c]; return n; }
    private void ClearScreen() { lock (_gridGate) { _mainGrid = CreateGrid(_cols, _rows); _altGrid = CreateGrid(_cols, _rows); _usingAltScreen = false; _curX = 0; _curY = 0; _scrollTop = 0; _scrollBottom = _rows - 1; _pendingWrap = false; ResetAttributes(); _dirty = true; } }
    private void ResetAttributes() { _curFg = DefaultFg; _curBg = DefaultBg; _curBold = false; _curDim = false; _curUnderline = false; _curInverse = false; }

    private void ProcessChar(char ch)
    {
        switch (_state)
        {
            case ParseState.Normal:
                if (ch == '\x1b') { _state = ParseState.Esc; return; }
                if (ch == '\r') { _curX = 0; _pendingWrap = false; return; }
                if (ch == '\n' || ch == '\v' || ch == '\f') { LineFeed(); return; }
                if (ch == '\b') { _curX = Math.Max(0, _curX - 1); _pendingWrap = false; return; }
                if (ch == '\t') { _curX = Math.Min(_cols - 1, ((_curX / 8) + 1) * 8); _pendingWrap = false; return; }
                if (ch < 0x20) return;
                PutChar(ch); break;
            case ParseState.Esc:
                if (ch == '[') { _csiParams.Clear(); _state = ParseState.Csi; }
                else if (ch == ']') { _oscBuffer.Clear(); _state = ParseState.Osc; }
                else if (ch is '(' or ')' or '*' or '+') _state = ParseState.Charset;
                else
                {
                    if (ch == '7') { _savedX = _curX; _savedY = _curY; }
                    else if (ch == '8') { _curX = Math.Clamp(_savedX, 0, _cols - 1); _curY = Math.Clamp(_savedY, 0, _rows - 1); _pendingWrap = false; }
                    else if (ch == 'D') LineFeed(); else if (ch == 'M') ReverseIndex(); else if (ch == 'E') { _curX = 0; LineFeed(); } else if (ch == 'c') ClearScreen();
                    _state = ParseState.Normal;
                }
                break;
            case ParseState.Charset: _state = ParseState.Normal; break;
            case ParseState.Osc: if (ch == '\x07') _state = ParseState.Normal; else if (ch == '\x1b') _state = ParseState.OscEsc; else if (_oscBuffer.Length < 1024) _oscBuffer.Append(ch); break;
            case ParseState.OscEsc: _state = ch == '\\' ? ParseState.Normal : ParseState.Osc; break;
            case ParseState.Csi: if (ch >= 0x40 && ch <= 0x7E) { ExecuteCsi(ch, _csiParams.ToString()); _state = ParseState.Normal; } else if (_csiParams.Length < 128) _csiParams.Append(ch); break;
        }
    }

    private void PutChar(char ch) { if (_pendingWrap) { _curX = 0; LineFeed(); _pendingWrap = false; } ActiveGrid[_curY, _curX] = new Cell { Ch = ch, Fg = _curFg, Bg = _curBg, Bold = _curBold, Dim = _curDim, Underline = _curUnderline, Inverse = _curInverse }; if (_curX >= _cols - 1) _pendingWrap = true; else _curX++; }
    private void LineFeed() { _pendingWrap = false; if (_curY == _scrollBottom) ScrollUp(1); else if (_curY < _rows - 1) _curY++; }
    private void ReverseIndex() { _pendingWrap = false; if (_curY == _scrollTop) ScrollDown(1); else if (_curY > 0) _curY--; }

    private void ScrollUp(int count) { var grid = ActiveGrid; var blank = BlankCell(DefaultFg, _curBg); count = Math.Clamp(count, 1, _scrollBottom - _scrollTop + 1); for (var r = _scrollTop; r <= _scrollBottom - count; r++) for (var c = 0; c < _cols; c++) grid[r, c] = grid[r + count, c]; for (var r = _scrollBottom - count + 1; r <= _scrollBottom; r++) for (var c = 0; c < _cols; c++) grid[r, c] = blank; }
    private void ScrollDown(int count) { var grid = ActiveGrid; var blank = BlankCell(DefaultFg, _curBg); count = Math.Clamp(count, 1, _scrollBottom - _scrollTop + 1); for (var r = _scrollBottom; r >= _scrollTop + count; r--) for (var c = 0; c < _cols; c++) grid[r, c] = grid[r - count, c]; for (var r = _scrollTop; r < _scrollTop + count; r++) for (var c = 0; c < _cols; c++) grid[r, c] = blank; }

    private void ExecuteCsi(char cmd, string raw)
    {
        var isPrivate = raw.StartsWith('?'); var clean = isPrivate ? raw[1..] : raw;
        var parts = clean.Length == 0 ? Array.Empty<string>() : clean.Split(';');
        int Param(int idx, int def) => idx < parts.Length && int.TryParse(parts[idx], out var v) ? (v == 0 ? def : v) : def;
        int RawParam(int idx, int def) => idx < parts.Length && int.TryParse(parts[idx], out var v) ? v : def;

        if (isPrivate)
        {
            var mode = RawParam(0, 0);
            if (cmd == 'h') { if (mode is 1049 or 47 or 1047) { if (mode == 1049) { _savedX = _curX; _savedY = _curY; } _usingAltScreen = true; _altGrid = CreateGrid(_cols, _rows); _curX = 0; _curY = 0; _pendingWrap = false; } else if (mode == 25) _cursorVisible = true; }
            else if (cmd == 'l') { if (mode is 1049 or 47 or 1047) { _usingAltScreen = false; if (mode == 1049) { _curX = Math.Clamp(_savedX, 0, _cols - 1); _curY = Math.Clamp(_savedY, 0, _rows - 1); } _pendingWrap = false; } else if (mode == 25) _cursorVisible = false; }
            return;
        }

        var grid = ActiveGrid; var blank = BlankCell(DefaultFg, _curBg);
        switch (cmd)
        {
            case 'A': _curY = Math.Max(_scrollTop, _curY - Param(0, 1)); _pendingWrap = false; break;
            case 'B': _curY = Math.Min(_scrollBottom, _curY + Param(0, 1)); _pendingWrap = false; break;
            case 'C': _curX = Math.Min(_cols - 1, _curX + Param(0, 1)); _pendingWrap = false; break;
            case 'D': _curX = Math.Max(0, _curX - Param(0, 1)); _pendingWrap = false; break;
            case 'E': _curX = 0; _curY = Math.Min(_scrollBottom, _curY + Param(0, 1)); _pendingWrap = false; break;
            case 'F': _curX = 0; _curY = Math.Max(_scrollTop, _curY - Param(0, 1)); _pendingWrap = false; break;
            case 'G': _curX = Math.Clamp(Param(0, 1) - 1, 0, _cols - 1); _pendingWrap = false; break;
            case 'd': _curY = Math.Clamp(Param(0, 1) - 1, 0, _rows - 1); _pendingWrap = false; break;
            case 'H': case 'f': _curY = Math.Clamp(Param(0, 1) - 1, 0, _rows - 1); _curX = Math.Clamp(Param(1, 1) - 1, 0, _cols - 1); _pendingWrap = false; break;
            case 'J':
                var ed = RawParam(0, 0);
                if (ed == 0) { for (var c = _curX; c < _cols; c++) grid[_curY, c] = blank; for (var r = _curY + 1; r < _rows; r++) for (var c = 0; c < _cols; c++) grid[r, c] = blank; }
                else if (ed == 1) { for (var r = 0; r < _curY; r++) for (var c = 0; c < _cols; c++) grid[r, c] = blank; for (var c = 0; c <= _curX; c++) grid[_curY, c] = blank; }
                else if (ed is 2 or 3) { for (var r = 0; r < _rows; r++) for (var c = 0; c < _cols; c++) grid[r, c] = blank; }
                break;
            case 'K':
                var el = RawParam(0, 0);
                if (el == 0) { for (var c = _curX; c < _cols; c++) grid[_curY, c] = blank; }
                else if (el == 1) { for (var c = 0; c <= _curX; c++) grid[_curY, c] = blank; }
                else if (el == 2) { for (var c = 0; c < _cols; c++) grid[_curY, c] = blank; }
                break;
            case 'X': var ech = Param(0, 1); for (var c = _curX; c < Math.Min(_cols, _curX + ech); c++) grid[_curY, c] = blank; break;
            case 'S': ScrollUp(Param(0, 1)); break;
            case 'T': ScrollDown(Param(0, 1)); break;
            case 'r': var top = Math.Clamp(Param(0, 1) - 1, 0, _rows - 1); var bot = Math.Clamp(Param(1, _rows) - 1, 0, _rows - 1); if (top < bot) { _scrollTop = top; _scrollBottom = bot; } _curX = 0; _curY = 0; _pendingWrap = false; break;
            case 's': _savedX = _curX; _savedY = _curY; break;
            case 'u': _curX = Math.Clamp(_savedX, 0, _cols - 1); _curY = Math.Clamp(_savedY, 0, _rows - 1); _pendingWrap = false; break;
            case 'n': if (RawParam(0, 0) == 6) _pty?.WriteInput($"\x1b[{_curY + 1};{_curX + 1}R"); break;
            case 'm': ApplySgr(parts); break;
        }
    }

    private void ApplySgr(string[] parts)
    {
        if (parts.Length == 0) { ResetAttributes(); return; }
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out var code)) code = 0;
            switch (code)
            {
                case 0: ResetAttributes(); break;
                case 1: _curBold = true; break;
                case 2: _curDim = true; break;
                case 4: _curUnderline = true; break;
                case 7: _curInverse = true; break;
                case 22: _curBold = false; _curDim = false; break;
                case 24: _curUnderline = false; break;
                case 27: _curInverse = false; break;
                case >= 30 and <= 37: _curFg = Ansi16[code - 30]; break;
                case 39: _curFg = DefaultFg; break;
                case >= 40 and <= 47: _curBg = Ansi16[code - 40]; break;
                case 49: _curBg = DefaultBg; break;
                case >= 90 and <= 97: _curFg = Ansi16[code - 90 + 8]; break;
                case >= 100 and <= 107: _curBg = Ansi16[code - 100 + 8]; break;
                case 38: case 48:
                    var isFg = code == 38;
                    if (i + 1 < parts.Length && int.TryParse(parts[i + 1], out var mode))
                    {
                        if (mode == 5 && i + 2 < parts.Length && int.TryParse(parts[i + 2], out var idx))
                        { var col = Ansi256Color(idx); if (isFg) _curFg = col; else _curBg = col; i += 2; }
                        else if (mode == 2 && i + 4 < parts.Length && int.TryParse(parts[i + 2], out var r) && int.TryParse(parts[i + 3], out var g) && int.TryParse(parts[i + 4], out var b))
                        { var col = Color.FromArgb(Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255)); if (isFg) _curFg = col; else _curBg = col; i += 4; }
                    }
                    break;
            }
        }
    }

    private static Color Ansi256Color(int index)
    {
        if (index < 0) return DefaultFg;
        if (index < 16) return Ansi16[index];
        if (index < 232) { var n = index - 16; var r = (n / 36) % 6; var g = (n / 6) % 6; var b = n % 6; return Color.FromArgb(r == 0 ? 0 : 55 + r * 40, g == 0 ? 0 : 55 + g * 40, b == 0 ? 0 : 55 + b * 40); }
        var gray = 8 + (Math.Min(index, 255) - 232) * 10;
        return Color.FromArgb(gray, gray, gray);
    }
}

internal sealed class LiveLogPanel : Panel
{
    private const int MaxChars = 120_000;
    private readonly List<(string Label, string Path, long Offset)> _sources = [];
    private readonly TextBox _box;
    private readonly ModernCheckBox _autoScroll;
    private readonly System.Windows.Forms.Timer _pollTimer = new() { Interval = 500 };

    public LiveLogPanel(IEnumerable<(string Label, string Path)> sources, string? emptyMessage = null)
    {
        Dock = DockStyle.Fill; BackColor = Color.FromArgb(12, 14, 20);
        var toolbar = new Panel { Dock = DockStyle.Top, Height = 38, BackColor = Palette.Surface };
        _autoScroll = new ModernCheckBox { Text = "Auto-scroll", Checked = true, Width = 104, Height = 26, Location = new Point(10, 6) };
        var clearBtn = UiTheme.Button("Clear"); clearBtn.Size = new Size(76, 26); clearBtn.Location = new Point(120, 6);
        var copyBtn = UiTheme.Button("Copy"); copyBtn.Size = new Size(76, 26); copyBtn.Location = new Point(204, 6);
        toolbar.Controls.AddRange([_autoScroll, clearBtn, copyBtn]);

        _box = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, BackColor = Color.FromArgb(12, 14, 20), ForeColor = Palette.Text, BorderStyle = BorderStyle.None, Font = new Font("Consolas", 9F) };
        DarkChrome.ApplyDarkScrollbars(_box);
        clearBtn.Click += (_, _) => _box.Clear();
        copyBtn.Click += (_, _) => { if (!string.IsNullOrEmpty(_box.Text)) Clipboard.SetText(_box.Text); };
        Controls.Add(_box); Controls.Add(toolbar);

        foreach (var (label, path) in sources)
            if (!string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Path.IsPathRooted(path))) _sources.Add((label, path, 0));

        if (_sources.Count == 0 && !string.IsNullOrWhiteSpace(emptyMessage)) _box.Text = emptyMessage;
        else { Poll(); _pollTimer.Tick += (_, _) => Poll(); _pollTimer.Start(); }
    }

    private void Poll()
    {
        if (IsDisposed || _sources.Count == 0) return;
        var appended = new StringBuilder();
        for (var i = 0; i < _sources.Count; i++)
        {
            var (label, path, offset) = _sources[i];
            try
            {
                if (!File.Exists(path)) continue;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length < offset) offset = 0;
                if (offset == 0 && stream.Length > 65536) offset = stream.Length - 65536;
                if (stream.Length == offset) continue;
                stream.Seek(offset, SeekOrigin.Begin);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var chunk = reader.ReadToEnd();
                _sources[i] = (label, path, stream.Position);
                if (string.IsNullOrEmpty(chunk)) continue;
                if (_sources.Count > 1)
                    foreach (var line in chunk.Split(["\r\n", "\n"], StringSplitOptions.None)) { if (line.Length == 0) continue; appended.Append('[').Append(label).Append("] ").AppendLine(line); }
                else appended.Append(chunk.Replace("\r\n", "\n").Replace("\n", Environment.NewLine));
            }
            catch { }
        }
        if (appended.Length == 0) return;
        if (_box.TextLength + appended.Length > MaxChars)
        {
            var combined = _box.Text + appended;
            var keep = combined.Substring(Math.Max(0, combined.Length - MaxChars));
            var cut = keep.IndexOf('\n');
            _box.Text = cut > 0 ? keep[(cut + 1)..] : keep;
        }
        else _box.AppendText(appended.ToString());
        if (_autoScroll.Checked) { _box.SelectionStart = _box.TextLength; _box.ScrollToCaret(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _pollTimer.Stop(); _pollTimer.Dispose(); }
        base.Dispose(disposing);
    }
}
