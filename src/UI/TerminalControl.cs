using System.Collections.Concurrent;
using System.Text;

namespace DSHLauncher;

/// <summary>
/// Draws a <see cref="VtScreen"/> and connects it to a <see cref="ConPtyProcess"/>. All terminal semantics live in VtScreen
/// (unit-tested); this control only paints dirty rows, translates keyboard/clipboard input, and manages the process lifetime.
/// </summary>
internal sealed class TerminalControl : Control
{
    private static readonly Logger Log = LogService.For("terminal");
    private const int PadX = 6, PadY = 4;

    private readonly VtScreen _screen = new(110, 32);
    private readonly System.Windows.Forms.Timer _renderTimer = new() { Interval = 33 };
    private readonly System.Windows.Forms.Timer _resizeTimer = new() { Interval = 120 };
    private readonly Dictionary<uint, SolidBrush> _brushes = new();
    private readonly ConcurrentQueue<string> _responses = new();
    private int _draining;
    private int _lastCursorRow;

    private readonly Font _normalFont, _boldFont, _italicFont, _boldItalicFont;
    private int _cellW = 8, _cellH = 16;

    private ConPtyProcess? _pty;
    private CancellationTokenSource? _lifetime;

    public event Action<string>? StatusChanged;
    /// <summary>Raised when the hosted process exits by itself (not when the user stops it). Argument: exit code.</summary>
    public event Action<int>? ProcessExited;

    public TerminalControl()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Selectable, true);
        TabStop = true;
        BackColor = Color.FromArgb(unchecked((int)TermPalette.DefaultBg));
        ForeColor = Color.FromArgb(unchecked((int)TermPalette.DefaultFg));
        _normalFont = new Font("Consolas", 9.5F, FontStyle.Regular);
        _boldFont = new Font("Consolas", 9.5F, FontStyle.Bold);
        _italicFont = new Font("Consolas", 9.5F, FontStyle.Italic);
        _boldItalicFont = new Font("Consolas", 9.5F, FontStyle.Bold | FontStyle.Italic);
        MeasureCell();
        _screen.Respond = QueueResponse;
        _screen.TitleChanged += title => Log.Debug("Terminal title: " + title);
        _renderTimer.Tick += (_, _) => RenderTick();
        _renderTimer.Start();
        _resizeTimer.Tick += (_, _) => { _resizeTimer.Stop(); ApplySize(); };
    }

    // ================================================================== process lifetime

    public void StartProcess(string executable, IEnumerable<string> arguments, string workingDirectory, IDictionary<string, string>? environment = null)
    {
        StopProcess();
        ApplySize(force: true);
        lock (_screen.Lock) { _screen.Reset(); }
        try
        {
            var pty = ConPtyProcess.Start(executable, arguments, workingDirectory, environment, (short)_screen.Cols, (short)_screen.Rows);
            _pty = pty;
            _lifetime = new CancellationTokenSource();
            var ct = _lifetime.Token;
            StatusChanged?.Invoke($"Running (PID {pty.ProcessId})");
            _ = Task.Run(() => ReadLoop(pty, ct), ct);
            _ = Task.Run(() => WatchExitAsync(pty, ct), ct);
        }
        catch (Exception ex)
        {
            Log.Error("Could not start the embedded terminal process", ex);
            WriteLocalMessage($"Could not start embedded terminal process:\r\n{ExceptionFormatter.Format(ex)}\r\n");
            StatusChanged?.Invoke("Failed to start");
        }
    }

    public void StopProcess()
    {
        var cts = _lifetime; _lifetime = null;
        var pty = _pty; _pty = null;
        try { cts?.Cancel(); } catch { }
        if (pty != null)
            // Disposing waits for the pseudo-console to close; keep that off the UI thread.
            _ = Task.Run(() => { try { pty.Dispose(); } catch (Exception ex) { Log.Debug("PTY dispose failed: " + ex.Message); } cts?.Dispose(); });
        else cts?.Dispose();
    }

    public void WriteLocalMessage(string text)
    {
        lock (_screen.Lock) _screen.Feed(text);
    }

    private void ReadLoop(ConPtyProcess pty, CancellationToken ct)
    {
        var bytes = new byte[16 * 1024];
        var chars = new char[bytes.Length + 8];
        var decoder = new UTF8Encoding(false).GetDecoder();
        try
        {
            var stream = pty.OutputStream;
            while (!ct.IsCancellationRequested)
            {
                var read = stream.Read(bytes, 0, bytes.Length);
                if (read <= 0) break;
                var count = decoder.GetChars(bytes, 0, read, chars, 0, flush: false);
                if (count > 0) lock (_screen.Lock) _screen.Feed(chars.AsSpan(0, count));
            }
            // Flush a final incomplete multi-byte sequence as U+FFFD instead of silently losing it.
            var tail = decoder.GetChars([], 0, 0, chars, 0, flush: true);
            if (tail > 0) lock (_screen.Lock) _screen.Feed(chars.AsSpan(0, tail));
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or OperationCanceledException) { }
        catch (Exception ex) { Log.Error("Terminal read loop failed", ex); }
    }

    /// <summary>The output pipe does not reliably close when the child exits, so exit is detected from the process handle.</summary>
    private async Task WatchExitAsync(ConPtyProcess pty, CancellationToken ct)
    {
        var code = await pty.WaitForExitAsync(ct).ConfigureAwait(false);
        if (code is null || ct.IsCancellationRequested || IsDisposed) return;
        await Task.Delay(250, CancellationToken.None).ConfigureAwait(false);     // let the final output drain into the screen
        var description = ExitCodes.Describe(code.Value);
        Log.Info($"Embedded terminal process exited: {description}.");
        WriteLocalMessage($"\r\n[Monitor process exited - {description}. Click 'Restart Monitor' to reconnect.]\r\n");
        try
        {
            BeginInvoke(() =>
            {
                StatusChanged?.Invoke($"Exited ({description})");
                ProcessExited?.Invoke(code.Value);
                StopProcess();
            });
        }
        catch (InvalidOperationException) { }       // handle gone: the window is closing
    }

    // ================================================================== sizing

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        _resizeTimer.Stop(); _resizeTimer.Start();     // debounce: resizing a window raises dozens of events per second
    }

    private void ApplySize(bool force = false)
    {
        if (Width <= 20 || Height <= 20) return;
        var cols = Math.Max(40, (Width - 2 * PadX) / _cellW);
        var rows = Math.Max(10, (Height - 2 * PadY) / _cellH);
        if (!force && cols == _screen.Cols && rows == _screen.Rows) return;
        lock (_screen.Lock) _screen.Resize(cols, rows);
        _pty?.Resize((short)cols, (short)rows);
        Invalidate();
    }

    private void MeasureCell()
    {
        const TextFormatFlags f = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        var size = TextRenderer.MeasureText("MMMMMMMMMM", _normalFont, new Size(int.MaxValue, int.MaxValue), f);
        _cellW = Math.Max(6, (int)Math.Round(size.Width / 10.0));
        _cellH = Math.Max(12, size.Height);
    }

    // ================================================================== responses (kept off the screen lock)

    private void QueueResponse(string text)
    {
        _responses.Enqueue(text);
        if (Interlocked.CompareExchange(ref _draining, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try { while (_responses.TryDequeue(out var reply)) _pty?.WriteInput(reply); }
            finally { Interlocked.Exchange(ref _draining, 0); }
        });
    }

    // ================================================================== input

    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Focus(); }

    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.Tab or Keys.Home or Keys.End
            or Keys.PageUp or Keys.PageDown or Keys.Enter or Keys.Escape or Keys.Back or Keys.Delete or Keys.Insert
            || ((keyData & Keys.KeyCode) >= Keys.F1 && (keyData & Keys.KeyCode) <= Keys.F12)
            || base.IsInputKey(keyData);

    private static TermKey MapKey(Keys key) => key switch
    {
        Keys.Up => TermKey.Up, Keys.Down => TermKey.Down, Keys.Left => TermKey.Left, Keys.Right => TermKey.Right,
        Keys.Home => TermKey.Home, Keys.End => TermKey.End, Keys.PageUp => TermKey.PageUp, Keys.PageDown => TermKey.PageDown,
        Keys.Insert => TermKey.Insert, Keys.Delete => TermKey.Delete, Keys.Tab => TermKey.Tab, Keys.Enter => TermKey.Enter,
        Keys.Escape => TermKey.Escape, Keys.Back => TermKey.Backspace, Keys.Space => TermKey.Space,
        >= Keys.F1 and <= Keys.F12 => TermKey.F1 + (key - Keys.F1),
        _ => TermKey.None
    };

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var pty = _pty;
        if (pty == null) return;

        // Paste: Ctrl+Shift+V or Shift+Insert (plain Ctrl+V must reach the program).
        if ((e.Control && e.Shift && e.KeyCode == Keys.V) || (e.Shift && !e.Control && e.KeyCode == Keys.Insert)) { Paste(pty); Handled(e); return; }

        // AltGr is reported as Ctrl+Alt on many layouts: it produces ordinary characters, not control codes.
        var isAltGr = e.Control && e.Alt;
        var mods = (e.Shift ? KeyMods.Shift : 0) | (e.Alt && !isAltGr ? KeyMods.Alt : 0) | (e.Control && !isAltGr ? KeyMods.Ctrl : 0);

        var key = MapKey(e.KeyCode);
        if (key != TermKey.None)
        {
            bool appKeys; lock (_screen.Lock) appKeys = _screen.ApplicationCursorKeys;
            var sequence = KeyEncoder.Encode(key, mods, appKeys);
            if (sequence != null) { pty.WriteInput(sequence); Handled(e); }
            return;
        }

        if (mods.HasFlag(KeyMods.Ctrl) && !mods.HasFlag(KeyMods.Alt))
        {
            var ch = ControlCharFor(e.KeyCode);
            var control = ch.HasValue ? KeyEncoder.EncodeControlChar(ch.Value) : null;
            if (control != null) { pty.WriteInput(control); Handled(e); }
        }
    }

    private static char? ControlCharFor(Keys key) => key switch
    {
        >= Keys.A and <= Keys.Z => (char)('a' + (key - Keys.A)),
        Keys.OemOpenBrackets => '[', Keys.OemCloseBrackets => ']', Keys.OemPipe or Keys.OemBackslash => '\\',
        Keys.D2 => '@', Keys.D6 => '^', Keys.OemMinus => '_', Keys.OemQuestion => '/',
        _ => null
    };

    private static void Handled(KeyEventArgs e) { e.Handled = true; e.SuppressKeyPress = true; }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        var pty = _pty;
        if (pty == null || e.KeyChar < 0x20) return;
        var text = e.KeyChar.ToString();
        var altOnly = (ModifierKeys & Keys.Alt) != 0 && (ModifierKeys & Keys.Control) == 0;
        pty.WriteInput(altOnly ? KeyEncoder.EncodeAlt(text) : text);
        e.Handled = true;
    }

    private void Paste(ConPtyProcess pty)
    {
        string text;
        try { text = Clipboard.ContainsText() ? Clipboard.GetText() : ""; }
        catch (Exception ex) { Log.Debug("Clipboard unavailable: " + ex.Message); return; }
        if (text.Length == 0) return;
        bool bracketed; lock (_screen.Lock) bracketed = _screen.BracketedPaste;
        pty.WriteInput(KeyEncoder.PrepareForPaste(text, bracketed));
    }

    // ================================================================== painting

    private void RenderTick()
    {
        if (IsDisposed || !Visible) return;
        int first, last; bool any; int cursorRow;
        lock (_screen.Lock)
        {
            any = _screen.TakeDirtyRows(out first, out last);
            cursorRow = _screen.CursorY;
        }
        // The cursor is drawn over its row, so both the old and the new row must be repainted when it moves.
        var rows = new List<int>(2) { cursorRow };
        if (_lastCursorRow != cursorRow) rows.Add(_lastCursorRow);
        _lastCursorRow = cursorRow;
        if (!any) { first = rows.Min(); last = rows.Max(); }
        else { first = Math.Min(first, rows.Min()); last = Math.Max(last, rows.Max()); }
        if (!any && rows.Count == 1 && !Focused) return;
        Invalidate(new Rectangle(0, PadY + first * _cellH, Width, (last - first + 1) * _cellH));
    }

    private SolidBrush Brush(uint argb)
    {
        if (!_brushes.TryGetValue(argb, out var brush))
        {
            if (_brushes.Count > 512) { foreach (var b in _brushes.Values) b.Dispose(); _brushes.Clear(); }   // bounded: TrueColor output can use millions of colours
            _brushes[argb] = brush = new SolidBrush(Color.FromArgb((int)argb));
        }
        return brush;
    }

    private static uint Effective(uint fg, uint bg, CellFlags flags, bool background)
    {
        var f = flags.HasFlag(CellFlags.Inverse) ? bg : fg;
        var b = flags.HasFlag(CellFlags.Inverse) ? fg : bg;
        if (!background && flags.HasFlag(CellFlags.Dim))
        {
            uint Mix(int shift) => (uint)((((f >> shift) & 0xFF) + ((b >> shift) & 0xFF)) / 2) << shift;
            f = 0xFF000000u | Mix(16) | Mix(8) | Mix(0);
        }
        return background ? b : f;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        var clip = e.ClipRectangle;
        lock (_screen.Lock)
        {
            var firstRow = Math.Clamp((clip.Top - PadY) / _cellH, 0, _screen.Rows - 1);
            var lastRow = Math.Clamp((clip.Bottom - PadY) / _cellH, 0, _screen.Rows - 1);
            for (var r = firstRow; r <= lastRow; r++) DrawRow(g, r);
            if (_screen.CursorVisible && Focused && _screen.CursorY >= firstRow && _screen.CursorY <= lastRow && _screen.CursorX < _screen.Cols)
                g.FillRectangle(Brush(0x8C78AFFFu), PadX + _screen.CursorX * _cellW, PadY + _screen.CursorY * _cellH, _cellW, _cellH);
        }
    }

    private void DrawRow(Graphics g, int r)
    {
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        var y = PadY + r * _cellH;
        var run = new StringBuilder(_screen.Cols);
        var cols = _screen.Cols;
        var c = 0;
        while (c < cols)
        {
            var cell = _screen.GetCell(r, c);
            if (cell.Flags.HasFlag(CellFlags.WideTail)) { c++; continue; }
            var bg = Effective(cell.Fg, cell.Bg, cell.Flags, true);
            var fg = Effective(cell.Fg, cell.Bg, cell.Flags, false);
            var style = cell.Flags & (CellFlags.Bold | CellFlags.Italic | CellFlags.Underline | CellFlags.Strike | CellFlags.Hidden);
            var x = PadX + c * _cellW;
            var wide = TerminalWidth.Of(cell.Cp) == 2;

            if (wide || cell.Combining != null || cell.Cp > 0xFFFF)
            {
                // Glyphs whose advance may not match the grid are drawn one cell at a time at their exact position.
                var width = (wide ? 2 : 1) * _cellW;
                if (bg != TermPalette.DefaultBg) g.FillRectangle(Brush(bg), x, y, width, _cellH);
                DrawGlyphs(g, cell.Text, style, fg, x, y, width, flags);
                c += wide ? 2 : 1;
                continue;
            }

            // Otherwise merge following narrow cells with identical appearance into one run (fast path for ordinary text).
            var start = c; run.Clear();
            while (c < cols)
            {
                var next = _screen.GetCell(r, c);
                if (next.Flags.HasFlag(CellFlags.WideTail) || next.Combining != null || next.Cp > 0xFFFF || TerminalWidth.Of(next.Cp) == 2) break;
                if (Effective(next.Fg, next.Bg, next.Flags, true) != bg || Effective(next.Fg, next.Bg, next.Flags, false) != fg ||
                    (next.Flags & (CellFlags.Bold | CellFlags.Italic | CellFlags.Underline | CellFlags.Strike | CellFlags.Hidden)) != style) break;
                run.Append(next.Cp == 0 ? ' ' : (char)next.Cp); c++;
            }
            var runWidth = (c - start) * _cellW;
            var runX = PadX + start * _cellW;
            if (bg != TermPalette.DefaultBg) g.FillRectangle(Brush(bg), runX, y, runWidth, _cellH);
            DrawGlyphs(g, run.ToString(), style, fg, runX, y, runWidth, flags);
        }
    }

    private void DrawGlyphs(Graphics g, string text, CellFlags style, uint fg, int x, int y, int width, TextFormatFlags flags)
    {
        if (style.HasFlag(CellFlags.Hidden)) return;
        var color = Color.FromArgb((int)fg);
        if (!string.IsNullOrWhiteSpace(text))
        {
            var bold = style.HasFlag(CellFlags.Bold); var italic = style.HasFlag(CellFlags.Italic);
            var font = bold && italic ? _boldItalicFont : bold ? _boldFont : italic ? _italicFont : _normalFont;
            TextRenderer.DrawText(g, text, font, new Point(x, y), color, flags);
        }
        if (style.HasFlag(CellFlags.Underline)) g.FillRectangle(Brush(fg), x, y + _cellH - 2, width, 1);
        if (style.HasFlag(CellFlags.Strike)) g.FillRectangle(Brush(fg), x, y + _cellH / 2, width, 1);
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _renderTimer.Stop(); _renderTimer.Dispose(); _resizeTimer.Stop(); _resizeTimer.Dispose();
            StopProcess();
            foreach (var b in _brushes.Values) b.Dispose();
            _brushes.Clear();
            _normalFont.Dispose(); _boldFont.Dispose(); _italicFont.Dispose(); _boldItalicFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
