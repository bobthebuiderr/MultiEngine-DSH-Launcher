using System.Text;

namespace DSHLauncher;

[Flags]
internal enum CellFlags : byte
{
    None = 0, Bold = 1, Dim = 2, Underline = 4, Inverse = 8, Italic = 16, Strike = 32, Hidden = 64,
    /// <summary>The right-hand half of a double-width character; the glyph lives in the cell to its left.</summary>
    WideTail = 128
}

internal struct TermCell
{
    /// <summary>Unicode code point; 0 for the tail half of a wide character.</summary>
    public int Cp;
    /// <summary>Combining marks / joiners attached to this cell's base character.</summary>
    public string? Combining;
    public uint Fg, Bg;
    public CellFlags Flags;

    public readonly bool IsWideHead => Flags.HasFlag(CellFlags.WideTail) == false && Cp != 0 && TerminalWidth.Of(Cp) == 2;
    public readonly string Text => Cp == 0 ? "" : char.ConvertFromUtf32(Cp) + Combining;
}

internal static class TermPalette
{
    public const uint DefaultFg = 0xFFE8ECF4, DefaultBg = 0xFF0C0E14;
    public static readonly uint[] Ansi16 =
    [
        0xFF181C24, 0xFFE06C75, 0xFF98C379, 0xFFE5C07B, 0xFF61AFEF, 0xFFC678DD, 0xFF56B6C2, 0xFFD7DAE0,
        0xFF646E82, 0xFFF4878F, 0xFFAFDC91, 0xFFF5D594, 0xFF82C6FF, 0xFFDA98F0, 0xFF76D2DE, 0xFFF5F7FC
    ];

    public static uint Rgb(int r, int g, int b) => 0xFF000000u | (uint)(Math.Clamp(r, 0, 255) << 16) | (uint)(Math.Clamp(g, 0, 255) << 8) | (uint)Math.Clamp(b, 0, 255);

    public static uint Ansi256(int index)
    {
        if (index < 0) return DefaultFg;
        if (index < 16) return Ansi16[index];
        if (index < 232)
        {
            var n = index - 16; var r = (n / 36) % 6; var g = (n / 6) % 6; var b = n % 6;
            return Rgb(r == 0 ? 0 : 55 + r * 40, g == 0 ? 0 : 55 + g * 40, b == 0 ? 0 : 55 + b * 40);
        }
        var gray = 8 + (Math.Min(index, 255) - 232) * 10;
        return Rgb(gray, gray, gray);
    }
}

/// <summary>
/// A VT100/xterm-compatible screen model with no UI dependency: feed it the characters a program writes, read back a grid of cells.
/// The WinForms control only draws what this class holds, which makes the parser testable (see the VT compatibility tests).
/// Not thread-safe by itself; hold <see cref="Lock"/> around feeds and reads.
/// </summary>
internal sealed class VtScreen
{
    private enum State { Ground, Escape, EscapeIntermediate, Csi, Osc, OscEscape, String, StringEscape }
    private enum Charset { Ascii, DecGraphics }

    public readonly object Lock = new();

    private TermCell[] _main, _alt;
    private TermCell[] _grid;
    private int _cols, _rows;
    private bool[] _dirtyRows;
    private bool[] _tabStops;

    // cursor / modes
    private int _x, _y;
    private bool _pendingWrap;
    private bool _autowrap = true, _insertMode, _newlineMode, _originMode;
    private int _top, _bottom;
    private uint _fg = TermPalette.DefaultFg, _bg = TermPalette.DefaultBg;
    private CellFlags _flags;
    private Charset _g0 = Charset.Ascii, _g1 = Charset.Ascii;
    private bool _shifted;

    private record struct Saved(int X, int Y, uint Fg, uint Bg, CellFlags Flags, Charset G0, Charset G1, bool Shifted, bool Autowrap, bool Pending);
    private Saved _savedMain, _savedAlt, _savedForAltSwitch;
    private bool _hasSavedForAlt;

    // parser
    private State _state = State.Ground;
    private readonly StringBuilder _params = new();
    private readonly StringBuilder _intermediates = new();
    private char _csiPrefix;
    private readonly StringBuilder _osc = new();
    private int _highSurrogate;
    private int _lastPrinted;

    public int Cols => _cols;
    public int Rows => _rows;
    public int CursorX => _x;
    public int CursorY => _y;
    public bool CursorVisible { get; private set; } = true;
    public bool UsingAlternateScreen { get; private set; }
    public bool ApplicationCursorKeys { get; private set; }
    public bool BracketedPaste { get; private set; }
    public bool MouseReporting { get; private set; }
    public string Title { get; private set; } = "";

    public event Action<string>? TitleChanged;
    /// <summary>Raised for replies the terminal must send back to the program (cursor position, device attributes).</summary>
    public Action<string>? Respond { get; set; }

    public VtScreen(int cols = 110, int rows = 32)
    {
        _cols = Math.Max(1, cols); _rows = Math.Max(1, rows);
        _main = NewGrid(_cols, _rows); _alt = NewGrid(_cols, _rows); _grid = _main;
        _dirtyRows = new bool[_rows]; _tabStops = DefaultTabs(_cols);
        _top = 0; _bottom = _rows - 1;
        MarkAllDirty();
    }

    // ================================================================== public read API

    public TermCell GetCell(int row, int col) => _grid[row * _cols + col];

    /// <summary>The visible text of one row (wide characters appear once; trailing spaces trimmed).</summary>
    public string GetLine(int row)
    {
        var sb = new StringBuilder();
        for (var c = 0; c < _cols; c++)
        {
            var cell = _grid[row * _cols + c];
            if (cell.Flags.HasFlag(CellFlags.WideTail)) continue;
            sb.Append(cell.Cp == 0 ? " " : cell.Text);
        }
        return sb.ToString().TrimEnd();
    }

    public string GetText() => string.Join("\n", Enumerable.Range(0, _rows).Select(GetLine)).TrimEnd('\n');

    /// <summary>Returns and clears the set of rows changed since the last call (inclusive range), or false if nothing changed.</summary>
    public bool TakeDirtyRows(out int first, out int last)
    {
        first = -1; last = -1;
        for (var r = 0; r < _rows; r++)
        {
            if (!_dirtyRows[r]) continue;
            if (first < 0) first = r;
            last = r; _dirtyRows[r] = false;
        }
        return first >= 0;
    }

    public void MarkAllDirty() { for (var r = 0; r < _rows; r++) _dirtyRows[r] = true; }

    // ================================================================== input

    public void Feed(string text) { foreach (var ch in text) FeedChar(ch); }
    public void Feed(ReadOnlySpan<char> text) { foreach (var ch in text) FeedChar(ch); }

    public void Reset()
    {
        _main = NewGrid(_cols, _rows); _alt = NewGrid(_cols, _rows); _grid = _main; UsingAlternateScreen = false;
        _x = _y = 0; _pendingWrap = false; _top = 0; _bottom = _rows - 1; _tabStops = DefaultTabs(_cols);
        ResetAttributes(); _autowrap = true; _insertMode = false; _newlineMode = false; _originMode = false;
        _g0 = _g1 = Charset.Ascii; _shifted = false; CursorVisible = true; ApplicationCursorKeys = false; BracketedPaste = false;
        MouseReporting = false; _state = State.Ground; _highSurrogate = 0; MarkAllDirty();
    }

    /// <summary>Resizes the screen keeping content. When shrinking vertically the lines above the cursor scroll off the top.</summary>
    public void Resize(int cols, int rows)
    {
        cols = Math.Max(1, cols); rows = Math.Max(1, rows);
        if (cols == _cols && rows == _rows) return;
        var shift = 0;
        if (!UsingAlternateScreen && rows < _rows && _y >= rows) shift = _y - rows + 1;
        var oldMain = _main; var oldAlt = _alt;
        var newMain = Reflow(oldMain, _cols, _rows, cols, rows, UsingAlternateScreen ? 0 : shift);
        var newAlt = Reflow(oldAlt, _cols, _rows, cols, rows, UsingAlternateScreen ? Math.Max(0, _y - rows + 1) : 0);
        _main = newMain; _alt = newAlt; _grid = UsingAlternateScreen ? _alt : _main;
        _cols = cols; _rows = rows;
        _y = Math.Clamp(_y - (shift > 0 && !UsingAlternateScreen ? shift : 0), 0, rows - 1);
        _x = Math.Clamp(_x, 0, cols - 1); _pendingWrap = false;
        _top = 0; _bottom = rows - 1;
        _tabStops = DefaultTabs(cols); _dirtyRows = new bool[rows]; MarkAllDirty();
    }

    // ================================================================== parser

    private void FeedChar(char ch)
    {
        // Strings (OSC/DCS/APC...) swallow everything until their terminator.
        switch (_state)
        {
            case State.Osc:
                if (ch == '\a') { EndOsc(); return; }
                if (ch == '\x1b') { _state = State.OscEscape; return; }
                if (ch == '\x18' || ch == '\x1a') { _state = State.Ground; return; }
                if (_osc.Length < 2048) _osc.Append(ch);
                return;
            case State.OscEscape:
                if (ch == '\\') { EndOsc(); return; }
                _state = State.Osc; _osc.Append('\x1b'); if (ch != '\x1b') FeedChar(ch); return;
            case State.String:
                if (ch == '\x1b') { _state = State.StringEscape; return; }
                if (ch == '\x18' || ch == '\x1a') _state = State.Ground;
                return;
            case State.StringEscape:
                _state = ch == '\\' ? State.Ground : State.String; return;
        }

        // C0 controls act immediately in every other state (they do not become part of sequences).
        if (ch < 0x20 && ch != '\x1b')
        {
            if (ch == '\x18' || ch == '\x1a') { _state = State.Ground; return; }   // CAN / SUB abort a sequence
            Control(ch); return;
        }
        if (ch == '\x7f') return;

        switch (_state)
        {
            case State.Ground:
                if (ch == '\x1b') { _state = State.Escape; return; }
                PrintChar(ch); return;

            case State.Escape:
                if (ch == '\x1b') return;
                if (ch == '[') { _params.Clear(); _intermediates.Clear(); _csiPrefix = '\0'; _state = State.Csi; return; }
                if (ch == ']') { _osc.Clear(); _state = State.Osc; return; }
                if (ch is 'P' or 'X' or '^' or '_') { _state = State.String; return; }       // DCS, SOS, PM, APC
                if (ch is '(' or ')' or '*' or '+' or '#' or ' ' or '%') { _intermediates.Clear(); _intermediates.Append(ch); _state = State.EscapeIntermediate; return; }
                _state = State.Ground; ExecuteEscape(ch); return;

            case State.EscapeIntermediate:
                _state = State.Ground; ExecuteEscapeWithIntermediate(_intermediates[0], ch); return;

            case State.Csi:
                if (ch == '\x1b') { _state = State.Escape; return; }
                if (ch >= '0' && ch <= '9' || ch == ';' || ch == ':') { if (_params.Length < 256) _params.Append(ch); return; }
                if (ch is '<' or '=' or '>' or '?' && _params.Length == 0 && _intermediates.Length == 0) { _csiPrefix = ch; return; }
                if (ch >= 0x20 && ch <= 0x2F) { if (_intermediates.Length < 4) _intermediates.Append(ch); return; }
                if (ch >= 0x40 && ch <= 0x7E) { _state = State.Ground; ExecuteCsi(ch); return; }
                _state = State.Ground; return;   // malformed: drop the sequence
        }
    }

    private void EndOsc()
    {
        _state = State.Ground;
        var text = _osc.ToString();
        var sep = text.IndexOf(';');
        if (sep <= 0) return;
        if (int.TryParse(text[..sep], out var code) && code is 0 or 2)
        {
            Title = text[(sep + 1)..];
            TitleChanged?.Invoke(Title);
        }
    }

    private void Control(char ch)
    {
        switch (ch)
        {
            case '\r': _x = 0; _pendingWrap = false; break;
            case '\n': case '\v': case '\f': LineFeed(); if (_newlineMode) _x = 0; break;
            case '\b': if (_x > 0) _x--; _pendingWrap = false; break;
            case '\t': _x = NextTabStop(_x); _pendingWrap = false; break;
            case '\x0e': _shifted = true; break;      // SO: use G1
            case '\x0f': _shifted = false; break;     // SI: use G0
            case '\a': break;
        }
    }

    // ------------------------------------------------------------------ printing

    private void PrintChar(char ch)
    {
        if (char.IsHighSurrogate(ch)) { _highSurrogate = ch; return; }
        int cp;
        if (char.IsLowSurrogate(ch))
        {
            if (_highSurrogate == 0) return;                     // stray low surrogate
            cp = char.ConvertToUtf32((char)_highSurrogate, ch); _highSurrogate = 0;
        }
        else { _highSurrogate = 0; cp = ch; }
        Print(MapCharset(cp));
    }

    private int MapCharset(int cp)
    {
        var set = _shifted ? _g1 : _g0;
        if (set != Charset.DecGraphics || cp < 0x60 || cp > 0x7E) return cp;
        return DecGraphics[cp - 0x60];
    }

    private static readonly int[] DecGraphics =
        "◆▒␉␌␍␊°±␤␋┘┐┌└┼⎺⎻─⎼⎽├┤┴┬│≤≥π≠£·".Select(c => (int)c).ToArray();

    private void Print(int cp)
    {
        var width = TerminalWidth.Of(cp);
        if (width == 0) { AttachCombining(cp); return; }

        if (_pendingWrap)
        {
            if (_autowrap) { _x = 0; LineFeed(); }
            _pendingWrap = false;
        }
        if (width == 2 && _x == _cols - 1)
        {
            // A wide character cannot straddle the right margin.
            if (!_autowrap) return;
            SetCell(_y, _x, BlankCell());
            _x = 0; LineFeed();
        }
        if (_insertMode) InsertChars(width);

        PutCell(_y, _x, new TermCell { Cp = cp, Fg = _fg, Bg = _bg, Flags = _flags });
        if (width == 2) PutCell(_y, _x + 1, new TermCell { Cp = 0, Fg = _fg, Bg = _bg, Flags = _flags | CellFlags.WideTail });
        _lastPrinted = cp;
        var next = _x + width;
        if (next >= _cols) { _x = _cols - 1; _pendingWrap = _autowrap; }
        else _x = next;
    }

    private void AttachCombining(int cp)
    {
        // The mark belongs to the character just printed: at the cursor if a wrap is pending, otherwise one cell left.
        var col = _pendingWrap ? _x : _x - 1;
        if (col < 0) return;
        if (_grid[_y * _cols + col].Flags.HasFlag(CellFlags.WideTail)) col--;
        if (col < 0) return;
        ref var cell = ref _grid[_y * _cols + col];
        if (cell.Cp == 0) return;
        cell.Combining = (cell.Combining ?? "") + char.ConvertFromUtf32(cp);
        _dirtyRows[_y] = true;
    }

    /// <summary>Writes a cell, first repairing any wide character whose other half is being overwritten.</summary>
    private void PutCell(int row, int col, TermCell cell)
    {
        if (col < 0 || col >= _cols) return;
        ref var target = ref _grid[row * _cols + col];
        if (target.Flags.HasFlag(CellFlags.WideTail) && col > 0) { _grid[row * _cols + col - 1] = BlankCell(); }
        else if (target.IsWideHead && col + 1 < _cols) { _grid[row * _cols + col + 1] = BlankCell(); }
        target = cell;
        _dirtyRows[row] = true;
    }

    private void SetCell(int row, int col, TermCell cell) => PutCell(row, col, cell);

    // ------------------------------------------------------------------ cursor & scrolling

    private void LineFeed()
    {
        _pendingWrap = false;
        if (_y == _bottom) ScrollUp(1);
        else if (_y < _rows - 1) _y++;
    }

    private void ReverseIndex()
    {
        _pendingWrap = false;
        if (_y == _top) ScrollDown(1);
        else if (_y > 0) _y--;
    }

    private void ScrollUp(int count)
    {
        count = Math.Clamp(count, 1, _bottom - _top + 1);
        if (_bottom - _top + 1 > count)
            Array.Copy(_grid, (_top + count) * _cols, _grid, _top * _cols, (_bottom - _top + 1 - count) * _cols);
        var blank = BlankCell();
        for (var r = _bottom - count + 1; r <= _bottom; r++) FillRow(r, blank);
        for (var r = _top; r <= _bottom; r++) _dirtyRows[r] = true;
    }

    private void ScrollDown(int count)
    {
        count = Math.Clamp(count, 1, _bottom - _top + 1);
        if (_bottom - _top + 1 > count)
            Array.Copy(_grid, _top * _cols, _grid, (_top + count) * _cols, (_bottom - _top + 1 - count) * _cols);
        var blank = BlankCell();
        for (var r = _top; r < _top + count; r++) FillRow(r, blank);
        for (var r = _top; r <= _bottom; r++) _dirtyRows[r] = true;
    }

    private void FillRow(int row, TermCell cell) => Array.Fill(_grid, cell, row * _cols, _cols);

    private int NextTabStop(int from)
    {
        for (var c = from + 1; c < _cols; c++) if (_tabStops[c]) return c;
        return _cols - 1;
    }

    private int PreviousTabStop(int from)
    {
        for (var c = from - 1; c > 0; c--) if (_tabStops[c]) return c;
        return 0;
    }

    private TermCell BlankCell() => new() { Cp = ' ', Fg = TermPalette.DefaultFg, Bg = _bg };

    private void ClearRange(int row, int fromCol, int toColExclusive)
    {
        fromCol = Math.Max(0, fromCol); toColExclusive = Math.Min(_cols, toColExclusive);
        if (fromCol >= toColExclusive) return;
        // Erasing half of a wide character must erase the other half too.
        if (fromCol > 0 && _grid[row * _cols + fromCol].Flags.HasFlag(CellFlags.WideTail)) fromCol--;
        if (toColExclusive < _cols && _grid[row * _cols + toColExclusive].Flags.HasFlag(CellFlags.WideTail)) toColExclusive++;
        Array.Fill(_grid, BlankCell(), row * _cols + fromCol, toColExclusive - fromCol);
        _dirtyRows[row] = true;
    }

    private void InsertChars(int count)
    {
        count = Math.Clamp(count, 1, _cols - _x);
        var row = _y * _cols;
        Array.Copy(_grid, row + _x, _grid, row + _x + count, _cols - _x - count);
        Array.Fill(_grid, BlankCell(), row + _x, count);
        _dirtyRows[_y] = true;
    }

    private void DeleteChars(int count)
    {
        count = Math.Clamp(count, 1, _cols - _x);
        var row = _y * _cols;
        Array.Copy(_grid, row + _x + count, _grid, row + _x, _cols - _x - count);
        Array.Fill(_grid, BlankCell(), row + _cols - count, count);
        _dirtyRows[_y] = true;
    }

    private void InsertLines(int count)
    {
        if (_y < _top || _y > _bottom) return;
        var savedTop = _top; _top = _y; ScrollDown(count); _top = savedTop; _x = 0; _pendingWrap = false;
    }

    private void DeleteLines(int count)
    {
        if (_y < _top || _y > _bottom) return;
        var savedTop = _top; _top = _y; ScrollUp(count); _top = savedTop; _x = 0; _pendingWrap = false;
    }

    private void ResetAttributes() { _fg = TermPalette.DefaultFg; _bg = TermPalette.DefaultBg; _flags = CellFlags.None; }

    // ------------------------------------------------------------------ ESC sequences

    private void ExecuteEscape(char ch)
    {
        switch (ch)
        {
            case '7': SaveCursor(); break;
            case '8': RestoreCursor(); break;
            case 'D': LineFeed(); break;
            case 'E': _x = 0; LineFeed(); break;
            case 'M': ReverseIndex(); break;
            case 'H': _tabStops[Math.Clamp(_x, 0, _cols - 1)] = true; break;
            case 'c': Reset(); break;
            case '=': case '>': break;          // keypad modes
            case 'N': case 'O': break;          // single shifts
        }
    }

    private void ExecuteEscapeWithIntermediate(char intermediate, char final)
    {
        switch (intermediate)
        {
            case '(': _g0 = final == '0' ? Charset.DecGraphics : Charset.Ascii; break;
            case ')': _g1 = final == '0' ? Charset.DecGraphics : Charset.Ascii; break;
            case '#' when final == '8':          // DECALN screen alignment test
                Array.Fill(_grid, new TermCell { Cp = 'E', Fg = TermPalette.DefaultFg, Bg = TermPalette.DefaultBg }); MarkAllDirty(); break;
        }
    }

    private Saved Capture() => new(_x, _y, _fg, _bg, _flags, _g0, _g1, _shifted, _autowrap, _pendingWrap);

    private void Apply(Saved s)
    {
        _x = Math.Clamp(s.X, 0, _cols - 1); _y = Math.Clamp(s.Y, 0, _rows - 1);
        _fg = s.Fg; _bg = s.Bg; _flags = s.Flags; _g0 = s.G0; _g1 = s.G1; _shifted = s.Shifted; _autowrap = s.Autowrap; _pendingWrap = false;
    }

    private void SaveCursor() { if (UsingAlternateScreen) _savedAlt = Capture(); else _savedMain = Capture(); }
    private void RestoreCursor()
    {
        var s = UsingAlternateScreen ? _savedAlt : _savedMain;
        if (s == default) { _x = _y = 0; _pendingWrap = false; return; }
        Apply(s);
    }

    // ------------------------------------------------------------------ CSI

    private List<int[]> ParseParams()
    {
        // Each ';'-separated parameter may carry ':'-separated sub-parameters (38:2::255:0:0).
        var result = new List<int[]>();
        if (_params.Length == 0) return result;
        foreach (var part in _params.ToString().Split(';'))
            result.Add(part.Split(':').Select(p => int.TryParse(p, out var v) ? v : -1).ToArray());
        return result;
    }

    private void ExecuteCsi(char cmd)
    {
        var prefix = _csiPrefix;
        var parameters = ParseParams();
        var intermediates = _intermediates.ToString();
        int P(int i, int def) => i < parameters.Count && parameters[i][0] > 0 ? parameters[i][0] : def;   // 0/missing = default
        int Raw(int i, int def) => i < parameters.Count && parameters[i][0] >= 0 ? parameters[i][0] : def;

        if (prefix == '?') { ExecutePrivateMode(cmd, parameters); return; }
        if (prefix == '>') { if (cmd == 'c') Respond?.Invoke("\x1b[>0;10;0c"); return; }   // secondary DA; every other '>' sequence is ignored (e.g. CSI > 4 ; 2 m)
        if (prefix != '\0') return;                                                        // '<' and '=' sequences are not supported
        if (intermediates.Length > 0)
        {
            if (intermediates == "!" && cmd == 'p') SoftReset();          // DECSTR
            return;                                                       // cursor style (CSI Ps SP q) etc.: ignored
        }

        switch (cmd)
        {
            case 'A': _y = Math.Max(_y >= _top ? _top : 0, _y - P(0, 1)); _pendingWrap = false; break;
            case 'B': _y = Math.Min(_y <= _bottom ? _bottom : _rows - 1, _y + P(0, 1)); _pendingWrap = false; break;
            case 'C': case 'a': _x = Math.Min(_cols - 1, _x + P(0, 1)); _pendingWrap = false; break;
            case 'D': _x = Math.Max(0, _x - P(0, 1)); _pendingWrap = false; break;
            case 'E': _x = 0; _y = Math.Min(_bottom, _y + P(0, 1)); _pendingWrap = false; break;
            case 'F': _x = 0; _y = Math.Max(_top, _y - P(0, 1)); _pendingWrap = false; break;
            case 'G': case '`': _x = Math.Clamp(P(0, 1) - 1, 0, _cols - 1); _pendingWrap = false; break;
            case 'd': _y = Math.Clamp(P(0, 1) - 1, 0, _rows - 1); _pendingWrap = false; break;
            case 'e': _y = Math.Min(_rows - 1, _y + P(0, 1)); _pendingWrap = false; break;
            case 'H': case 'f': _y = Math.Clamp(P(0, 1) - 1, 0, _rows - 1); _x = Math.Clamp(P(1, 1) - 1, 0, _cols - 1); _pendingWrap = false; break;
            case 'I': for (var n = P(0, 1); n > 0; n--) _x = NextTabStop(_x); _pendingWrap = false; break;
            case 'Z': for (var n = P(0, 1); n > 0; n--) _x = PreviousTabStop(_x); _pendingWrap = false; break;
            case 'J': EraseInDisplay(Raw(0, 0)); break;
            case 'K': EraseInLine(Raw(0, 0)); break;
            case 'X': ClearRange(_y, _x, _x + P(0, 1)); break;
            case 'L': InsertLines(P(0, 1)); break;
            case 'M': DeleteLines(P(0, 1)); break;
            case '@': InsertChars(P(0, 1)); break;
            case 'P': DeleteChars(P(0, 1)); break;
            case 'S': ScrollUp(P(0, 1)); break;
            case 'T': ScrollDown(P(0, 1)); break;
            case 'b': for (var n = Math.Min(P(0, 1), 4096); n > 0 && _lastPrinted != 0; n--) Print(_lastPrinted); break;
            case 'g': if (Raw(0, 0) == 3) Array.Clear(_tabStops); else if (Raw(0, 0) == 0) _tabStops[Math.Clamp(_x, 0, _cols - 1)] = false; break;
            case 'r':
                var top = Math.Clamp(P(0, 1) - 1, 0, _rows - 1); var bottom = Math.Clamp(P(1, _rows) - 1, 0, _rows - 1);
                if (top < bottom) { _top = top; _bottom = bottom; }
                _x = 0; _y = 0; _pendingWrap = false; break;
            case 's': SaveCursor(); break;
            case 'u': RestoreCursor(); break;
            case 'h': SetAnsiMode(parameters, true); break;
            case 'l': SetAnsiMode(parameters, false); break;
            case 'm': ApplySgr(parameters); break;
            case 'n':
                if (Raw(0, 0) == 5) Respond?.Invoke("\x1b[0n");
                else if (Raw(0, 0) == 6) Respond?.Invoke($"\x1b[{_y + 1};{_x + 1}R");
                break;
            case 'c': if (Raw(0, 0) == 0) Respond?.Invoke("\x1b[?1;2c"); break;
        }
    }

    private void SoftReset()
    {
        ResetAttributes(); _autowrap = true; _insertMode = false; _originMode = false; _top = 0; _bottom = _rows - 1;
        CursorVisible = true; ApplicationCursorKeys = false; _g0 = _g1 = Charset.Ascii; _shifted = false; _pendingWrap = false;
    }

    private void SetAnsiMode(List<int[]> parameters, bool on)
    {
        foreach (var p in parameters)
        {
            if (p[0] == 4) _insertMode = on;
            else if (p[0] == 20) _newlineMode = on;
        }
    }

    private void ExecutePrivateMode(char cmd, List<int[]> parameters)
    {
        if (cmd is not ('h' or 'l')) return;
        var on = cmd == 'h';
        foreach (var p in parameters)           // every mode in "CSI ? 1 ; 25 h" is honoured, not just the first
        {
            switch (p[0])
            {
                case 1: ApplicationCursorKeys = on; break;
                case 6: _originMode = on; _x = 0; _y = 0; break;
                case 7: _autowrap = on; if (!on) _pendingWrap = false; break;
                case 25: CursorVisible = on; break;
                case 47: case 1047: SwitchScreen(on, clear: false, save: false); break;
                case 1048: if (on) SaveCursor(); else RestoreCursor(); break;
                case 1049: SwitchScreen(on, clear: true, save: true); break;
                case 2004: BracketedPaste = on; break;
                case 1000: case 1002: case 1003: case 1006: MouseReporting = on; break;
            }
        }
    }

    private void SwitchScreen(bool toAlternate, bool clear, bool save)
    {
        if (toAlternate == UsingAlternateScreen) return;
        if (toAlternate)
        {
            if (save) _savedForAltSwitch = Capture();
            _hasSavedForAlt = save;
            UsingAlternateScreen = true; _grid = _alt;
            if (clear) Array.Fill(_grid, BlankCell());
            _x = clear ? 0 : _x; _y = clear ? 0 : _y;
        }
        else
        {
            UsingAlternateScreen = false; _grid = _main;
            if (_hasSavedForAlt) { Apply(_savedForAltSwitch); _hasSavedForAlt = false; }
        }
        _pendingWrap = false; _top = 0; _bottom = _rows - 1; MarkAllDirty();
    }

    private void EraseInDisplay(int mode)
    {
        switch (mode)
        {
            case 0: ClearRange(_y, _x, _cols); for (var r = _y + 1; r < _rows; r++) ClearRange(r, 0, _cols); break;
            case 1: for (var r = 0; r < _y; r++) ClearRange(r, 0, _cols); ClearRange(_y, 0, _x + 1); break;
            case 2: case 3: for (var r = 0; r < _rows; r++) ClearRange(r, 0, _cols); break;
        }
    }

    private void EraseInLine(int mode)
    {
        switch (mode)
        {
            case 0: ClearRange(_y, _x, _cols); break;
            case 1: ClearRange(_y, 0, _x + 1); break;
            case 2: ClearRange(_y, 0, _cols); break;
        }
    }

    // ------------------------------------------------------------------ SGR

    private void ApplySgr(List<int[]> parameters)
    {
        if (parameters.Count == 0) { ResetAttributes(); return; }
        for (var i = 0; i < parameters.Count; i++)
        {
            var code = parameters[i][0] < 0 ? 0 : parameters[i][0];
            switch (code)
            {
                case 0: ResetAttributes(); break;
                case 1: _flags |= CellFlags.Bold; break;
                case 2: _flags |= CellFlags.Dim; break;
                case 3: _flags |= CellFlags.Italic; break;
                case 4: if (parameters[i].Length > 1 && parameters[i][1] == 0) _flags &= ~CellFlags.Underline; else _flags |= CellFlags.Underline; break;
                case 5: case 6: break;                                            // blink: ignored
                case 7: _flags |= CellFlags.Inverse; break;
                case 8: _flags |= CellFlags.Hidden; break;
                case 9: _flags |= CellFlags.Strike; break;
                case 21: _flags |= CellFlags.Underline; break;
                case 22: _flags &= ~(CellFlags.Bold | CellFlags.Dim); break;
                case 23: _flags &= ~CellFlags.Italic; break;
                case 24: _flags &= ~CellFlags.Underline; break;
                case 25: break;
                case 27: _flags &= ~CellFlags.Inverse; break;
                case 28: _flags &= ~CellFlags.Hidden; break;
                case 29: _flags &= ~CellFlags.Strike; break;
                case >= 30 and <= 37: _fg = TermPalette.Ansi16[code - 30]; break;
                case 39: _fg = TermPalette.DefaultFg; break;
                case >= 40 and <= 47: _bg = TermPalette.Ansi16[code - 40]; break;
                case 49: _bg = TermPalette.DefaultBg; break;
                case >= 90 and <= 97: _fg = TermPalette.Ansi16[code - 90 + 8]; break;
                case >= 100 and <= 107: _bg = TermPalette.Ansi16[code - 100 + 8]; break;
                case 38: case 48:
                    if (TryExtendedColor(parameters, ref i, out var color)) { if (code == 38) _fg = color; else _bg = color; }
                    break;
            }
        }
    }

    /// <summary>Handles both "38;2;r;g;b" / "38;5;n" (semicolons) and "38:2::r:g:b" / "38:5:n" (colons).</summary>
    private static bool TryExtendedColor(List<int[]> parameters, ref int i, out uint color)
    {
        color = 0;
        var head = parameters[i];
        if (head.Length > 1)       // colon form: everything is inside this one parameter
        {
            var mode = head[1];
            if (mode == 5 && head.Length >= 3 && head[2] >= 0) { color = TermPalette.Ansi256(head[2]); return true; }
            if (mode == 2 && head.Length >= 5)
            {
                var rgb = head.Skip(head.Length - 3).ToArray();         // an optional colour-space ID may precede r:g:b
                if (rgb.All(v => v >= 0)) { color = TermPalette.Rgb(rgb[0], rgb[1], rgb[2]); return true; }
            }
            return false;
        }
        if (i + 1 >= parameters.Count) return false;
        var m = parameters[i + 1][0];
        if (m == 5 && i + 2 < parameters.Count && parameters[i + 2][0] >= 0) { color = TermPalette.Ansi256(parameters[i + 2][0]); i += 2; return true; }
        if (m == 2 && i + 4 < parameters.Count && parameters[i + 2][0] >= 0 && parameters[i + 3][0] >= 0 && parameters[i + 4][0] >= 0)
        { color = TermPalette.Rgb(parameters[i + 2][0], parameters[i + 3][0], parameters[i + 4][0]); i += 4; return true; }
        return false;
    }

    // ------------------------------------------------------------------ grid helpers

    private static TermCell[] NewGrid(int cols, int rows)
    {
        var grid = new TermCell[cols * rows];
        Array.Fill(grid, new TermCell { Cp = ' ', Fg = TermPalette.DefaultFg, Bg = TermPalette.DefaultBg });
        return grid;
    }

    private static bool[] DefaultTabs(int cols)
    {
        var tabs = new bool[cols];
        for (var c = 8; c < cols; c += 8) tabs[c] = true;
        return tabs;
    }

    private static TermCell[] Reflow(TermCell[] old, int oldCols, int oldRows, int newCols, int newRows, int dropTopRows)
    {
        var grid = NewGrid(newCols, newRows);
        for (var r = 0; r < newRows; r++)
        {
            var sourceRow = r + dropTopRows;
            if (sourceRow < 0 || sourceRow >= oldRows) continue;
            for (var c = 0; c < Math.Min(oldCols, newCols); c++) grid[r * newCols + c] = old[sourceRow * oldCols + c];
            // A wide character cut in half by the new right edge must not leave an orphan head.
            if (newCols < oldCols && newCols > 0)
            {
                ref var edge = ref grid[r * newCols + newCols - 1];
                if (edge.Cp != 0 && TerminalWidth.Of(edge.Cp) == 2 && !edge.Flags.HasFlag(CellFlags.WideTail))
                    edge = new TermCell { Cp = ' ', Fg = TermPalette.DefaultFg, Bg = TermPalette.DefaultBg };
            }
        }
        return grid;
    }
}
