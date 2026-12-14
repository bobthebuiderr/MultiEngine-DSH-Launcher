using System.Text;

namespace DSHLauncher;

internal enum TermKey
{
    None, Up, Down, Left, Right, Home, End, PageUp, PageDown, Insert, Delete, Tab, Enter, Escape, Backspace, Space,
    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12
}

[Flags] internal enum KeyMods { None = 0, Shift = 1, Alt = 2, Ctrl = 4 }

/// <summary>Translates key presses into the byte sequences an xterm-compatible program expects. Pure: no WinForms types.</summary>
internal static class KeyEncoder
{
    public static string? Encode(TermKey key, KeyMods mods, bool applicationCursorKeys)
    {
        var m = 1 + (mods.HasFlag(KeyMods.Shift) ? 1 : 0) + (mods.HasFlag(KeyMods.Alt) ? 2 : 0) + (mods.HasFlag(KeyMods.Ctrl) ? 4 : 0);
        var modified = m > 1;

        string Cursor(char final) => modified ? $"\x1b[1;{m}{final}" : applicationCursorKeys ? $"\x1bO{final}" : $"\x1b[{final}";
        string Tilde(int code) => modified ? $"\x1b[{code};{m}~" : $"\x1b[{code}~";
        string Function1to4(char final) => modified ? $"\x1b[1;{m}{final}" : $"\x1bO{final}";

        return key switch
        {
            TermKey.Up => Cursor('A'), TermKey.Down => Cursor('B'), TermKey.Right => Cursor('C'), TermKey.Left => Cursor('D'),
            TermKey.Home => Cursor('H'), TermKey.End => Cursor('F'),
            TermKey.PageUp => Tilde(5), TermKey.PageDown => Tilde(6), TermKey.Insert => Tilde(2), TermKey.Delete => Tilde(3),
            TermKey.F1 => Function1to4('P'), TermKey.F2 => Function1to4('Q'), TermKey.F3 => Function1to4('R'), TermKey.F4 => Function1to4('S'),
            TermKey.F5 => Tilde(15), TermKey.F6 => Tilde(17), TermKey.F7 => Tilde(18), TermKey.F8 => Tilde(19),
            TermKey.F9 => Tilde(20), TermKey.F10 => Tilde(21), TermKey.F11 => Tilde(23), TermKey.F12 => Tilde(24),
            TermKey.Tab => mods.HasFlag(KeyMods.Shift) ? "\x1b[Z" : mods.HasFlag(KeyMods.Alt) ? "\x1b\t" : "\t",
            TermKey.Enter => mods.HasFlag(KeyMods.Alt) ? "\x1b\r" : "\r",
            TermKey.Escape => "\x1b",
            TermKey.Backspace => mods.HasFlag(KeyMods.Ctrl) ? "\x08" : mods.HasFlag(KeyMods.Alt) ? "\x1b\x7f" : "\x7f",
            TermKey.Space => mods.HasFlag(KeyMods.Ctrl) ? "\0" : mods.HasFlag(KeyMods.Alt) ? "\x1b " : " ",
            _ => null
        };
    }

    /// <summary>Ctrl+letter and the control punctuation keys. Returns null for characters with no control equivalent.</summary>
    public static string? EncodeControlChar(char c)
    {
        if (c >= 'a' && c <= 'z') return ((char)(c - 'a' + 1)).ToString();
        if (c >= 'A' && c <= 'Z') return ((char)(c - 'A' + 1)).ToString();
        return c switch
        {
            '@' or ' ' or '2' => "\0", '[' or '3' => "\x1b", '\\' or '4' => "\x1c", ']' or '5' => "\x1d",
            '^' or '6' => "\x1e", '_' or '/' or '7' => "\x1f", '?' or '8' => "\x7f", _ => null
        };
    }

    /// <summary>Alt+character sends ESC followed by the character.</summary>
    public static string EncodeAlt(string text) => "\x1b" + text;

    /// <summary>
    /// Prepares pasted text for the program. Escape characters are removed: inside bracketed paste a pasted ESC [ 2 0 1 ~
    /// would end the paste early and let the rest of the clipboard run as typed commands.
    /// Line breaks become carriage returns, which is what Enter sends.
    /// </summary>
    public static string PrepareForPaste(string text, bool bracketedPaste)
    {
        var sb = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\x1b' || ch == '\x03' || ch == '\0') continue;
            if (ch == '\r') { sb.Append('\r'); if (i + 1 < text.Length && text[i + 1] == '\n') i++; continue; }
            if (ch == '\n') { sb.Append('\r'); continue; }
            sb.Append(ch);
        }
        return bracketedPaste ? "\x1b[200~" + sb + "\x1b[201~" : sb.ToString();
    }
}

/// <summary>Human-readable meaning of Windows process exit codes for the terminal's "process exited" message.</summary>
internal static class ExitCodes
{
    public static string Describe(int code)
    {
        var unsigned = unchecked((uint)code);
        var meaning = unsigned switch
        {
            0 => "success",
            1 => "general error",
            0xC0000005 => "access violation (the program crashed)",
            0xC000013A => "terminated by Ctrl+C",
            0xC0000135 => "a required DLL was not found",
            0xC0000142 => "a DLL failed to initialise",
            0xC0000409 => "stack buffer overrun (the program crashed)",
            0xC00000FD => "stack overflow",
            0x40010004 => "terminated by Ctrl+Break",
            0xC0000022 => "access denied",
            9009 => "command not found",
            _ => ""
        };
        return meaning.Length == 0 ? $"exit code {code} (0x{unsigned:X8})" : $"exit code {code} (0x{unsigned:X8}): {meaning}";
    }
}
