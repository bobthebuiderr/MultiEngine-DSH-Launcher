using System.Diagnostics;
using System.Text;
namespace DSHLauncher.Tests;

public class VtScreenTests
{
    private static VtScreen Screen(int cols = 20, int rows = 6) => new(cols, rows);
    private static VtScreen Fed(string text, int cols = 20, int rows = 6) { var s = Screen(cols, rows); s.Feed(text); return s; }
    private const string E = "\x1b";

    // ---------------------------------------------------------------- basics
    [Test] public void PlainTextAndNewlines()
    {
        var s = Fed("hello\r\nworld");
        Assert.Equal("hello", s.GetLine(0)); Assert.Equal("world", s.GetLine(1));
        Assert.Equal(5, s.CursorX); Assert.Equal(1, s.CursorY);
    }
    [Test] public void LineFeedAloneKeepsColumn() { var s = Fed("ab\ncd"); Assert.Equal("ab", s.GetLine(0)); Assert.Equal("  cd", s.GetLine(1)); }
    [Test] public void BackspaceAndTab()
    {
        var s = Fed("abc\b\bX\tY");
        Assert.Equal("aXc     Y", s.GetLine(0));
    }
    [Test] public void AutowrapAtRightMarginIsDeferred()
    {
        var s = Fed("1234567890", 10, 3);
        Assert.Equal(9, s.CursorX); Assert.Equal(0, s.CursorY);          // pending wrap: still on the last column
        s.Feed("X");
        Assert.Equal("1234567890", s.GetLine(0)); Assert.Equal("X", s.GetLine(1));
    }
    [Test] public void DisablingAutowrapOverwritesLastColumn()
    {
        var s = Fed(E + "[?7l" + "1234567890AB", 10, 3);
        Assert.Equal("123456789B", s.GetLine(0)); Assert.Equal("", s.GetLine(1));
    }
    [Test] public void ScrollingPushesTopLineOff()
    {
        var s = Fed("1\r\n2\r\n3\r\n4", 5, 3);
        Assert.Equal("2", s.GetLine(0)); Assert.Equal("3", s.GetLine(1)); Assert.Equal("4", s.GetLine(2));
    }

    // ---------------------------------------------------------------- cursor movement
    [Test] public void CursorPositioning()
    {
        var s = Fed(E + "[3;5HX" + E + "[1;1HY");
        Assert.Equal("Y", s.GetLine(0)); Assert.Equal("    X", s.GetLine(2));
    }
    [Test] public void RelativeCursorMoves()
    {
        var s = Fed(E + "[2;2H" + E + "[2CA" + E + "[2DB" + E + "[1AC" + E + "[1BD");
        Assert.Equal("   C", s.GetLine(0));
        Assert.Equal("  BAD", s.GetLine(1));
    }
    [Test] public void CursorMovesAreClampedToTheScreen()
    {
        var s = Fed(E + "[999;999H");
        Assert.Equal(19, s.CursorX); Assert.Equal(5, s.CursorY);
        s.Feed(E + "[999A" + E + "[999D"); Assert.Equal(0, s.CursorX); Assert.Equal(0, s.CursorY);
    }
    [Test] public void ColumnAndRowAbsolute()
    {
        var s = Fed(E + "[5GX" + E + "[3dY");
        Assert.Equal("    X", s.GetLine(0));
        Assert.Equal("     Y", s.GetLine(2));
    }
    [Test] public void SaveAndRestoreCursorKeepsPositionAndAttributes()
    {
        var s = Fed(E + "[2;3H" + E + "[31m" + E + "7" + E + "[5;5H" + E + "[0m" + E + "8X");
        Assert.Equal("  X", s.GetLine(1));
        Assert.Equal(TermPalette.Ansi16[1], s.GetCell(1, 2).Fg);
    }
    [Test] public void NextAndPreviousLine()
    {
        var s = Fed("abc" + E + "[2E" + "X" + E + "[1F" + "Y");
        Assert.Equal("abc", s.GetLine(0)); Assert.Equal("Y", s.GetLine(1)); Assert.Equal("X", s.GetLine(2));
    }

    // ---------------------------------------------------------------- erase / edit
    [Test] public void EraseInLineAllThreeModes()
    {
        Assert.Equal("abc", Fed("abcdef" + E + "[3D" + E + "[0K").GetLine(0));
        Assert.Equal("    ef", Fed("abcdef" + E + "[3D" + E + "[1K").GetLine(0));
        Assert.Equal("", Fed("abcdef" + E + "[2K").GetLine(0));
    }
    [Test] public void EraseInDisplayModes()
    {
        var all = Fed("a\r\nb\r\nc" + E + "[2J"); Assert.Equal("", all.GetText());
        var below = Fed("a\r\nb\r\nc" + E + "[2;1H" + E + "[0J"); Assert.Equal("a", below.GetText());
        var above = Fed("a\r\nb\r\nc" + E + "[2;1H" + E + "[1J"); Assert.Equal("\n\nc", above.GetText());
    }
    [Test] public void EraseCharsInsertDeleteChars()
    {
        Assert.Equal("a  d", Fed("abcd" + E + "[2G" + E + "[2X").GetLine(0));
        Assert.Equal("a  bcd", Fed("abcd" + E + "[2G" + E + "[2@").GetLine(0));
        Assert.Equal("ad", Fed("abcd" + E + "[2G" + E + "[2P").GetLine(0));
    }
    [Test] public void InsertAndDeleteLines()
    {
        var s = Fed("1\r\n2\r\n3\r\n4" + E + "[2;1H" + E + "[1L", 5, 5);
        Assert.Equal("1\n\n2\n3\n4", s.GetText());
        s.Feed(E + "[2;1H" + E + "[2M");
        Assert.Equal("1\n3\n4", s.GetText());
    }
    [Test] public void RepeatPreviousCharacter() => Assert.Equal("xxxx", Fed("x" + E + "[3b").GetLine(0));
    [Test] public void InsertModeShiftsText() =>
        Assert.Equal("abXcd", Fed("abcd\r" + E + "[2C" + E + "[4h" + "X" + E + "[4l").GetLine(0));
    // ---------------------------------------------------------------- scroll regions
    [Test] public void ScrollRegionConfinesScrolling()
    {
        var s = Fed("H\r\n1\r\n2\r\n3\r\nF", 5, 5);
        s.Feed(E + "[2;4r" + E + "[4;1H" + "\n" + "N");
        Assert.Equal("H", s.GetLine(0)); Assert.Equal("F", s.GetLine(4), "line outside the region must not move");
        Assert.Equal("2", s.GetLine(1)); Assert.Equal("3", s.GetLine(2)); Assert.Equal("N", s.GetLine(3));
    }
    [Test] public void ReverseIndexAtTopOfRegionScrollsDown()
    {
        var s = Fed("a\r\nb\r\nc" + E + "[1;1H" + E + "M", 5, 3);
        Assert.Equal("\na\nb", s.GetText());
    }
    [Test] public void ExplicitScrollUpAndDown()
    {
        var s = Fed("a\r\nb\r\nc" + E + "[1S", 5, 3); Assert.Equal("b\nc", s.GetText());
        s.Feed(E + "[1T"); Assert.Equal("\nb\nc", s.GetText());
    }
    [Test] public void InvalidRegionIsIgnored()
    {
        var s = Fed(E + "[5;2r" + "a\r\nb\r\nc\r\nd\r\ne\r\nf\r\ng", 5, 6);
        Assert.Equal("g", s.GetLine(5));
    }

    // ---------------------------------------------------------------- SGR colours
    [Test] public void BasicAndBrightColours()
    {
        var s = Fed(E + "[31;42mA" + E + "[91;104mB" + E + "[0mC");
        Assert.Equal(TermPalette.Ansi16[1], s.GetCell(0, 0).Fg); Assert.Equal(TermPalette.Ansi16[2], s.GetCell(0, 0).Bg);
        Assert.Equal(TermPalette.Ansi16[9], s.GetCell(0, 1).Fg); Assert.Equal(TermPalette.Ansi16[12], s.GetCell(0, 1).Bg);
        Assert.Equal(TermPalette.DefaultFg, s.GetCell(0, 2).Fg);
    }
    [Test] public void Colour256()
    {
        var s = Fed(E + "[38;5;196mA" + E + "[48;5;21mB" + E + "[38;5;244mC" + E + "[38;5;3mD");
        Assert.Equal(TermPalette.Rgb(255, 0, 0), s.GetCell(0, 0).Fg);
        Assert.Equal(TermPalette.Rgb(0, 0, 255), s.GetCell(0, 1).Bg);
        Assert.Equal(TermPalette.Rgb(128, 128, 128), s.GetCell(0, 2).Fg);
        Assert.Equal(TermPalette.Ansi16[3], s.GetCell(0, 3).Fg);
    }
    [Test] public void TrueColourSemicolonAndColonForms()
    {
        var s = Fed(E + "[38;2;10;20;30mA" + E + "[48;2;40;50;60mB" + E + "[38:2::70:80:90mC" + E + "[38:2:1:2:3mD");
        Assert.Equal(TermPalette.Rgb(10, 20, 30), s.GetCell(0, 0).Fg); Assert.Equal(TermPalette.Rgb(40, 50, 60), s.GetCell(0, 1).Bg);
        Assert.Equal(TermPalette.Rgb(70, 80, 90), s.GetCell(0, 2).Fg); Assert.Equal(TermPalette.Rgb(1, 2, 3), s.GetCell(0, 3).Fg);
    }
    [Test] public void ColoursOutOfRangeAreClamped() =>
        Assert.Equal(TermPalette.Rgb(255, 5, 255), Fed(E + "[38;2;999;5;300mA").GetCell(0, 0).Fg);
    [Test] public void TextAttributes()
    {
        var s = Fed(E + "[1;3;4;7;9mA" + E + "[22;23;24;27;29mB");
        var a = s.GetCell(0, 0).Flags; var b = s.GetCell(0, 1).Flags;
        Assert.True(a.HasFlag(CellFlags.Bold) && a.HasFlag(CellFlags.Italic) && a.HasFlag(CellFlags.Underline) && a.HasFlag(CellFlags.Inverse) && a.HasFlag(CellFlags.Strike));
        Assert.Equal(CellFlags.None, b);
    }
    [Test] public void BareSgrResets() => Assert.Equal(CellFlags.None, Fed(E + "[1m" + E + "[mA").GetCell(0, 0).Flags);
    [Test] public void BackgroundColourErase()
    {
        var s = Fed(E + "[44m" + E + "[2K");
        Assert.Equal(TermPalette.Ansi16[4], s.GetCell(0, 5).Bg);
    }
    [Test] public void XtermPrivateSgrSequencesDoNotResetAttributes()
    {
        // Regression: "CSI > 4 ; 2 m" (modifyOtherKeys) used to be parsed as SGR and reset the colours.
        var s = Fed(E + "[31m" + E + "[>4;2m" + "A");
        Assert.Equal(TermPalette.Ansi16[1], s.GetCell(0, 0).Fg);
    }

    // ---------------------------------------------------------------- alternate screen
    [Test] public void AlternateScreenPreservesMainScreenAndCursor()
    {
        var s = Fed("main text" + E + "[?1049h" + E + "[2JALT" + E + "[?1049l");
        Assert.False(s.UsingAlternateScreen);
        Assert.Equal("main text", s.GetLine(0)); Assert.Equal(9, s.CursorX);
    }
    [Test] public void AlternateScreenStartsBlank()
    {
        var s = Fed("main" + E + "[?1049h");
        Assert.True(s.UsingAlternateScreen); Assert.Equal("", s.GetText());
    }
    [Test] public void Mode47DoesNotClear()
    {
        var s = Fed(E + "[?47hX" + E + "[?47l" + E + "[?47h");
        Assert.Equal("X", s.GetLine(0));
    }
    [Test] public void MultipleModesInOneSequenceAreAllApplied()
    {
        var s = Fed(E + "[?1;25;2004h");
        Assert.True(s.ApplicationCursorKeys); Assert.True(s.CursorVisible); Assert.True(s.BracketedPaste);
        s.Feed(E + "[?25;2004l"); Assert.False(s.CursorVisible); Assert.False(s.BracketedPaste); Assert.True(s.ApplicationCursorKeys);
    }
    [Test] public void LeavingAlternateScreenRestoresColours()
    {
        var s = Fed(E + "[32m" + E + "[?1049h" + E + "[0m" + E + "[?1049l" + "A");
        Assert.Equal(TermPalette.Ansi16[2], s.GetCell(0, 0).Fg);
    }

    // ---------------------------------------------------------------- unicode & width
    [Test] public void SurrogatePairsBecomeOneCell()
    {
        var s = Fed("a😀b");
        Assert.Equal("a😀b", s.GetLine(0));
        Assert.Equal(0x1F600, s.GetCell(0, 1).Cp);
        Assert.Equal(4, s.CursorX, "a(1) + emoji(2) + b(1)");
    }
    [Test] public void WideCharactersOccupyTwoCells()
    {
        var s = Fed("世界");
        Assert.Equal(4, s.CursorX);
        Assert.True(s.GetCell(0, 1).Flags.HasFlag(CellFlags.WideTail)); Assert.Equal("世界", s.GetLine(0));
    }
    [Test] public void WideCharacterAtRightMarginWrapsWhole()
    {
        var s = Fed("abc世", 4, 3);
        Assert.Equal("abc", s.GetLine(0)); Assert.Equal("世", s.GetLine(1));
    }
    [Test] public void OverwritingHalfOfAWideCharacterErasesTheOtherHalf()
    {
        var s = Fed("世" + E + "[1;2HX");
        Assert.Equal(" X", s.GetLine(0));
        var t = Fed("世" + E + "[1;1HX");
        Assert.Equal("X", t.GetLine(0));
        Assert.Equal(' ', (char)t.GetCell(0, 1).Cp);
    }
    [Test] public void CombiningMarksAttachToThePreviousCharacter()
    {
        var s = Fed("e\u0301x");
        Assert.Equal(2, s.CursorX); Assert.Equal("e\u0301x", s.GetLine(0)); Assert.Equal("\u0301", s.GetCell(0, 0).Combining);
    }
    [Test] public void ZeroWidthJoinerDoesNotAdvanceTheCursor() => Assert.Equal(1, Fed("a\u200D").CursorX);
    [Test] public void SurrogatePairSplitAcrossFeedsIsReassembled()
    {
        var s = Screen(); s.Feed("\uD83D"); s.Feed("\uDE00");
        Assert.Equal(0x1F600, s.GetCell(0, 0).Cp);
    }
    [Test] public void LoneSurrogatesAreDroppedNotCrashed()
    {
        var s = Fed("\uDE00\uD83Dx");
        Assert.Equal("x", s.GetLine(0));
    }
    [Test] public void DecLineDrawingCharacters()
    {
        var s = Fed(E + "(0lqk\r\nx x\r\nmqj" + E + "(B" + "q");
        Assert.Equal("┌─┐", s.GetLine(0)); Assert.Equal("│ │", s.GetLine(1)); Assert.Equal("└─┘q", s.GetLine(2));
    }
    [Test] public void ShiftOutSelectsG1()
    {
        var s = Fed(E + ")0" + "a\x0e" + "q\x0f" + "q");
        Assert.Equal("a─q", s.GetLine(0));
    }

    // ---------------------------------------------------------------- escape-string handling
    [Test] public void OscTitleIsCapturedWithBothTerminators()
    {
        var s = Screen(); string? title = null; s.TitleChanged += t => title = t;
        s.Feed(E + "]0;First title\a"); Assert.Equal("First title", title);
        s.Feed(E + "]2;Second" + E + "\\"); Assert.Equal("Second", title);
        Assert.Equal("", s.GetText());
    }
    [Test] public void DcsAndApcStringsAreSwallowedNotPrinted()
    {
        Assert.Equal("ok", Fed(E + "Pq#0;2;0;0;0" + E + "\\ok").GetLine(0));
        Assert.Equal("ok", Fed(E + "_Gi=1;data" + E + "\\ok").GetLine(0));
    }
    [Test] public void OscHyperlinksAndOtherCodesAreIgnored() =>
        Assert.Equal("link", Fed(E + "]8;;http://x" + E + "\\link" + E + "]8;;" + E + "\\").GetLine(0));
    [Test] public void ControlCharactersInsideSequencesAreExecutedNotConsumed()
    {
        var s = Fed(E + "[3\n;5HX");       // LF inside a CSI is executed, and the sequence continues
        Assert.True(s.CursorY >= 1);
    }
    [Test] public void CancelAbortsASequence() => Assert.Equal("x", Fed(E + "[31\x18x").GetLine(0));
    [Test] public void UnknownSequencesAreIgnoredSafely() =>
        Assert.Equal("ab", Fed("a" + E + "[?9999z" + E + "[=1c" + E + "[<1;2M" + E + "[ q" + E + "[99999999999999999mb").GetLine(0));
    [Test] public void OverlongParametersDoNotOverflow()
    {
        var s = Fed(E + "[" + new string('1', 5000) + "m" + "ok");
        Assert.Equal("ok", s.GetLine(0));
    }

    // ---------------------------------------------------------------- responses
    [Test] public void CursorPositionReportAndDeviceStatus()
    {
        var replies = new List<string>(); var s = Screen(); s.Respond = replies.Add;
        s.Feed("ab" + E + "[6n" + E + "[5n" + E + "[c" + E + "[>c");
        Assert.Equal("\x1b[1;3R", replies[0]); Assert.Equal("\x1b[0n", replies[1]);
        Assert.Contains("?1;2c", replies[2]); Assert.Contains(">0;", replies[3]);
    }

    // ---------------------------------------------------------------- tabs & resets
    [Test] public void CustomTabStops()
    {
        var s = Fed(E + "[3g" + E + "[5G" + E + "H" + "\r\t" + "X");     // clear all stops, set one at column 5, tab to it
        Assert.Equal("    X", s.GetLine(0));
        s.Feed("\r\t\tY");                                              // no further stops: tab runs to the last column
        Assert.Equal(19, s.CursorX);
        Assert.Equal((int)'Y', s.GetCell(0, 19).Cp);
    }
    [Test] public void BackTab() { var s = Fed("\t\t" + E + "[1Z" + "X"); Assert.Equal(9, s.CursorX); }
    [Test] public void FullResetClearsEverything()
    {
        var s = Fed(E + "[31mhello" + E + "[?25l" + E + "c");
        Assert.Equal("", s.GetText()); Assert.True(s.CursorVisible); Assert.Equal(0, s.CursorX);
    }
    [Test] public void SoftResetRestoresModes()
    {
        var s = Fed(E + "[?1h" + E + "[1m" + E + "[!p" + "A");
        Assert.False(s.ApplicationCursorKeys); Assert.Equal(CellFlags.None, s.GetCell(0, 0).Flags);
    }

    // ---------------------------------------------------------------- resize
    [Test] public void GrowingKeepsContent()
    {
        var s = Fed("one\r\ntwo", 10, 4); s.Resize(20, 8);
        Assert.Equal("one", s.GetLine(0)); Assert.Equal("two", s.GetLine(1)); Assert.Equal(20, s.Cols); Assert.Equal(8, s.Rows);
    }
    [Test] public void ShrinkingKeepsTheCursorLineVisible()
    {
        var s = Fed("1\r\n2\r\n3\r\n4\r\n5", 10, 5); s.Resize(10, 3);
        Assert.Equal("3\n4\n5", s.GetText()); Assert.Equal(2, s.CursorY);
    }
    [Test] public void ShrinkingWidthDoesNotLeaveAHalfWideCharacter()
    {
        var s = Fed("ab世", 4, 2); s.Resize(3, 2);
        Assert.Equal("ab", s.GetLine(0));
    }
    [Test] public void ResizeResetsScrollRegionAndClampsCursor()
    {
        var s = Fed(E + "[2;3r" + E + "[6;20H", 20, 6); s.Resize(10, 4);
        Assert.True(s.CursorX < 10 && s.CursorY < 4);
        s.Feed("\r\n\r\n\r\n\r\nz"); Assert.Equal("z", s.GetLine(3));
    }
    [Test] public void ResizeWhileOnAlternateScreenIsSafe()
    {
        var s = Fed(E + "[?1049hX", 10, 5); s.Resize(6, 3); s.Feed("Y"); s.Resize(12, 8);
        Assert.True(s.UsingAlternateScreen);
    }
    [Test] public void TinyScreensDoNotCrash()
    {
        var s = new VtScreen(1, 1); s.Feed("abc\r\nxyz" + E + "[5;5H" + E + "[1L" + "世");
        s.Resize(1, 1); s.Resize(2, 2); Assert.True(true);
    }

    // ---------------------------------------------------------------- dirty rows
    [Test] public void DirtyRowTrackingCoversOnlyChangedRows()
    {
        var s = Screen(10, 10); s.TakeDirtyRows(out _, out _);
        s.Feed(E + "[4;1Hx" + E + "[7;1Hy");
        Assert.True(s.TakeDirtyRows(out var first, out var last));
        Assert.Equal(3, first); Assert.Equal(6, last);
        Assert.False(s.TakeDirtyRows(out _, out _));
    }
    [Test] public void ScrollingDirtiesTheRegion()
    {
        var s = Screen(10, 5); s.TakeDirtyRows(out _, out _);
        s.Feed("\n\n\n\n\n");
        Assert.True(s.TakeDirtyRows(out var f, out var l)); Assert.Equal(0, f); Assert.Equal(4, l);
    }

    // ---------------------------------------------------------------- bursts / robustness
    [Test] public void LargeOutputBurstIsFastAndCorrect()
    {
        var s = new VtScreen(120, 40);
        var sb = new StringBuilder();
        for (var i = 0; i < 100_000; i++) sb.Append("line ").Append(i).Append(" \x1b[32mgreen\x1b[0m text 世界\r\n");
        var watch = Stopwatch.StartNew();
        s.Feed(sb.ToString());
        watch.Stop();
        Assert.True(watch.ElapsedMilliseconds < 5000, $"took {watch.ElapsedMilliseconds} ms");
        Assert.Contains("line 99999", s.GetText());
    }
    [Test] public void RandomGarbageNeverThrows()
    {
        var rng = new Random(12345);
        var s = new VtScreen(30, 10);
        var pool = "\x1b[]();:?>0123456789mHJKABCDfrsuhl@PXLMST \r\n\t\b\a\x18\x1a世😀e\u0301\uD800\uDC00abc\\".ToCharArray();
        for (var round = 0; round < 300; round++)
        {
            var chars = new char[rng.Next(1, 400)];
            for (var i = 0; i < chars.Length; i++) chars[i] = pool[rng.Next(pool.Length)];
            s.Feed(chars);
            if (round % 50 == 0) s.Resize(rng.Next(1, 60), rng.Next(1, 30));
            Assert.True(s.CursorX >= 0 && s.CursorX < s.Cols && s.CursorY >= 0 && s.CursorY < s.Rows, $"cursor out of range after round {round}");
            _ = s.GetText();
        }
    }
    [Test] public void ProgramLikeOutputRenders()
    {
        // A shape typical of a TUI: alt screen, clear, positioned boxed header, colour status line.
        var s = Screen(30, 6);
        s.Feed(E + "[?1049h" + E + "[2J" + E + "[1;1H" + E + "(0lqqqqqqqk" + E + "(B" + E + "[2;1H" + E + "(0x" + E + "(B " + E + "[1;32mReady" + E + "[0m " + E + "(0x" + E + "(B" + E + "[?25l");
        Assert.Equal("┌───────┐", s.GetLine(0)); Assert.Equal("│ Ready │", s.GetLine(1)); Assert.False(s.CursorVisible);
    }
}

public class TerminalWidthTests
{
    [Test] public void AsciiAndLatin() { Assert.Equal(1, TerminalWidth.Of('a')); Assert.Equal(1, TerminalWidth.Of('é')); Assert.Equal(1, TerminalWidth.Of(0x2500)); }
    [Test] public void CjkAndFullwidthAreWide()
    {
        foreach (var cp in new[] { 0x4E16, 0x754C, 0x3042, 0xAC00, 0xFF21, 0x3000 + 0x41 }) Assert.Equal(2, TerminalWidth.Of(cp), $"U+{cp:X}");
    }
    [Test] public void HalfwidthKatakanaIsNarrow() => Assert.Equal(1, TerminalWidth.Of(0xFF71));
    [Test] public void EmojiAreWide() { foreach (var cp in new[] { 0x1F600, 0x1F680, 0x1F9E0, 0x2705, 0x2B50 }) Assert.Equal(2, TerminalWidth.Of(cp), $"U+{cp:X}"); }
    [Test] public void CombiningAndJoinersAreZeroWidth()
    {
        foreach (var cp in new[] { 0x0301, 0x200D, 0xFE0F, 0x20E3, 0x1F3FD }) Assert.Equal(0, TerminalWidth.Of(cp), $"U+{cp:X}");
    }
    [Test] public void ControlCharactersHaveNoWidth() { Assert.Equal(0, TerminalWidth.Of(0)); Assert.Equal(0, TerminalWidth.Of(0x1B)); Assert.Equal(0, TerminalWidth.Of(0x7F)); }
}

public class KeyEncoderTests
{
    [Test] public void ArrowsNormalApplicationAndModified()
    {
        Assert.Equal("\x1b[A", KeyEncoder.Encode(TermKey.Up, KeyMods.None, false));
        Assert.Equal("\x1bOA", KeyEncoder.Encode(TermKey.Up, KeyMods.None, true));
        Assert.Equal("\x1b[1;5C", KeyEncoder.Encode(TermKey.Right, KeyMods.Ctrl, false));
        Assert.Equal("\x1b[1;2D", KeyEncoder.Encode(TermKey.Left, KeyMods.Shift, true));
        Assert.Equal("\x1b[1;7A", KeyEncoder.Encode(TermKey.Up, KeyMods.Ctrl | KeyMods.Alt, false));
    }
    [Test] public void NavigationKeys()
    {
        Assert.Equal("\x1b[5~", KeyEncoder.Encode(TermKey.PageUp, KeyMods.None, false));
        Assert.Equal("\x1b[3;5~", KeyEncoder.Encode(TermKey.Delete, KeyMods.Ctrl, false));
        Assert.Equal("\x1b[2~", KeyEncoder.Encode(TermKey.Insert, KeyMods.None, false));
        Assert.Equal("\x1b[H", KeyEncoder.Encode(TermKey.Home, KeyMods.None, false));
        Assert.Equal("\x1bOF", KeyEncoder.Encode(TermKey.End, KeyMods.None, true));
    }
    [Test] public void FunctionKeys()
    {
        Assert.Equal("\x1bOP", KeyEncoder.Encode(TermKey.F1, KeyMods.None, false));
        Assert.Equal("\x1b[1;2S", KeyEncoder.Encode(TermKey.F4, KeyMods.Shift, false));
        Assert.Equal("\x1b[15~", KeyEncoder.Encode(TermKey.F5, KeyMods.None, false));
        Assert.Equal("\x1b[24~", KeyEncoder.Encode(TermKey.F12, KeyMods.None, false));
        Assert.Equal("\x1b[20;3~", KeyEncoder.Encode(TermKey.F9, KeyMods.Alt, false));
    }
    [Test] public void EditingKeys()
    {
        Assert.Equal("\r", KeyEncoder.Encode(TermKey.Enter, KeyMods.None, false));
        Assert.Equal("\x1b[Z", KeyEncoder.Encode(TermKey.Tab, KeyMods.Shift, false));
        Assert.Equal("\x7f", KeyEncoder.Encode(TermKey.Backspace, KeyMods.None, false));
        Assert.Equal("\x08", KeyEncoder.Encode(TermKey.Backspace, KeyMods.Ctrl, false));
        Assert.Equal("\0", KeyEncoder.Encode(TermKey.Space, KeyMods.Ctrl, false));
        Assert.Equal(null, KeyEncoder.Encode(TermKey.None, KeyMods.None, false));
    }
    [Test] public void ControlCharacters()
    {
        Assert.Equal("\x03", KeyEncoder.EncodeControlChar('c')); Assert.Equal("\x01", KeyEncoder.EncodeControlChar('A'));
        Assert.Equal("\x1a", KeyEncoder.EncodeControlChar('z')); Assert.Equal("\x1b", KeyEncoder.EncodeControlChar('['));
        Assert.Equal("\x1c", KeyEncoder.EncodeControlChar('\\')); Assert.Equal(null, KeyEncoder.EncodeControlChar('1'));
    }
    [Test] public void AltPrefixesEscape() => Assert.Equal("\u001b" + "b", KeyEncoder.EncodeAlt("b"));   // "\x1bb" would be parsed as one hex escape
    [Test] public void PasteStripsEscapesAndNormalisesNewlines()
    {
        Assert.Equal("a\rb\rc", KeyEncoder.PrepareForPaste("a\r\nb\nc", false));
        Assert.Equal("x", KeyEncoder.PrepareForPaste("\x1bx", false));
    }
    [Test] public void BracketedPasteCannotBeEscapedByPastedText()
    {
        var payload = "safe\x1b[201~; rm -rf /";
        var result = KeyEncoder.PrepareForPaste(payload, true);
        Assert.True(result.StartsWith("\x1b[200~") && result.EndsWith("\x1b[201~"));
        var inner = result[6..^6];
        Assert.DoesNotContain("\x1b", inner);
    }
    [Test] public void ExitCodeDescriptions()
    {
        Assert.Contains("success", ExitCodes.Describe(0));
        Assert.Contains("DLL was not found", ExitCodes.Describe(unchecked((int)0xC0000135)));
        Assert.Contains("0xC0000005", ExitCodes.Describe(unchecked((int)0xC0000005)));
        Assert.Contains("exit code 42", ExitCodes.Describe(42));
    }
}

public class LogTailerTests
{
    private static void Append(string path, string text) => File.AppendAllText(path, text);

    [Test] public void ReadsOnlyNewCompleteLines()
    {
        using var t = new TempDir(); var f = t.File("a.log", "one\ntwo\n");
        var tail = new LogTailer(f);
        Assert.Equal("one,two", string.Join(",", tail.ReadNewLines()));
        Assert.Equal(0, tail.ReadNewLines().Count);
        Append(f, "three\nfo");
        Assert.Equal("three", string.Join(",", tail.ReadNewLines()));
        Append(f, "ur\n");
        Assert.Equal("four", string.Join(",", tail.ReadNewLines()), "partial line is completed across polls");
    }
    [Test] public void MissingFileIsNotAnErrorAndAppearsLater()
    {
        using var t = new TempDir(); var f = Path.Combine(t.Path, "later.log");
        var tail = new LogTailer(f);
        Assert.Equal(0, tail.ReadNewLines().Count);
        File.WriteAllText(f, "hello\n");
        Assert.Equal("hello", string.Join(",", tail.ReadNewLines()));
    }
    [Test] public void TruncationRestartsFromTheBeginning()
    {
        using var t = new TempDir(); var f = t.File("a.log", "aaaa\nbbbb\ncccc\n");
        var tail = new LogTailer(f); tail.ReadNewLines();
        File.WriteAllText(f, "new\n");
        var lines = tail.ReadNewLines();
        Assert.True(lines.Any(l => l.Contains("truncated"))); Assert.Contains("new", string.Join(",", lines));
    }
    [Test] public void LargeFilesStartNearTheEnd()
    {
        using var t = new TempDir();
        var f = t.File("big.log", string.Join("\n", Enumerable.Range(0, 200_000).Select(i => "line-" + i)) + "\n");
        var tail = new LogTailer(f, initialBytes: 2048);
        var lines = tail.ReadNewLines();
        Assert.True(lines.Count < 400, "only the tail should be read"); Assert.Equal("line-199999", lines[^1]);
        Assert.True(lines[0].StartsWith("line-"), "must begin on a whole line");
    }
    [Test] public void LinesAreRedacted()
    {
        using var t = new TempDir(); SecretRedactor.Register("tailer-secret-1");
        var f = t.File("a.log", "key tailer-secret-1 done\nAuthorization: Bearer abcdefghijkl\n");
        var text = string.Join("\n", new LogTailer(f).ReadNewLines());
        Assert.DoesNotContain("tailer-secret-1", text); Assert.DoesNotContain("abcdefghijkl", text);
    }
    [Test] public void MultibyteCharactersSplitAcrossReadsAreDecoded()
    {
        using var t = new TempDir(); var f = Path.Combine(t.Path, "u.log");
        var bytes = Encoding.UTF8.GetBytes("世界\n");
        File.WriteAllBytes(f, bytes[..2]);
        var tail = new LogTailer(f);
        Assert.Equal(0, tail.ReadNewLines().Count);
        using (var fs = new FileStream(f, FileMode.Append)) fs.Write(bytes, 2, bytes.Length - 2);
        Assert.Equal("世界", string.Join(",", tail.ReadNewLines()));
    }
    [Test] public void MultipleSourcesAreLabelled()
    {
        using var t = new TempDir(); var a = t.File("o.log", "out1\n"); var b = t.File("e.log", "err1\n");
        var multi = new MultiLogTailer([("stdout", a), ("stderr", b)]);
        Assert.Equal("[stdout] out1,[stderr] err1", string.Join(",", multi.Poll()));
        Assert.Equal("only", string.Join(",", new MultiLogTailer([("x", t.File("c.log", "only\n"))]).Poll()));
    }
    [Test] public void ReplacementByAnotherFileWithLargerContentIsDetected()
    {
        using var t = new TempDir(); var f = t.File("a.log", "old-one\nold-two\n");
        var tail = new LogTailer(f); tail.ReadNewLines();
        File.WriteAllText(f, "brand-new-first-line\nbrand-new-second-line\nand-a-third-line-making-it-longer\n");
        var lines = tail.ReadNewLines();
        Assert.True(lines.Any(l => l.Contains("replaced")), string.Join("|", lines));
        Assert.True(lines.Contains("brand-new-first-line"));
    }
    [Test] public void RunawayLineWithoutNewlineIsBounded()
    {
        using var t = new TempDir(); var f = t.File("r.log", new string('x', 100_000));
        var lines = new LogTailer(f).ReadNewLines();
        Assert.True(lines.All(l => l.Length <= 16_400));
    }
}
