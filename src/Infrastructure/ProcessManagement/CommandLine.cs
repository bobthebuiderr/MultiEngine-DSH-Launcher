using System.Text;

namespace DSHLauncher;

/// <summary>Thrown when a value cannot be passed to a program or shell without changing its meaning.</summary>
internal sealed class UnsafeCommandException : InvalidOperationException
{
    public UnsafeCommandException(string message) : base(message) { }
}

/// <summary>
/// Windows command-line construction. Two different parsers are involved and they have different rules:
///  * programs started directly parse their command line with the MSVCRT / CommandLineToArgvW rules;
///  * cmd.exe additionally expands %VARIABLES% (even inside quotes), treats CR/LF as command terminators, and
///    cannot represent a literal double quote inside a quoted argument.
/// Quoting that is correct for the first is NOT sufficient for the second, so shell-bound values are validated and rejected
/// instead of "escaped" when they cannot be represented safely.
/// </summary>
internal static class CommandLine
{
    /// <summary>Quotes one argument for CommandLineToArgvW-style parsing (what .NET's ArgumentList does).</summary>
    public static string QuoteArgument(string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"')) return argument;
        var result = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var ch in argument)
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

    public static string Join(IEnumerable<string> arguments) => string.Join(" ", arguments.Select(QuoteArgument));

    /// <summary>Builds a full command line (program first) for CreateProcess, as used by the ConPTY terminal.</summary>
    public static string Build(string program, IEnumerable<string> arguments)
    {
        var rest = Join(arguments);
        return QuoteArgument(program) + (rest.Length == 0 ? "" : " " + rest);
    }

    /// <summary>Why <paramref name="value"/> cannot safely pass through cmd.exe, or null if it can.</summary>
    public static string? CmdUnsafeReason(string value)
    {
        foreach (var ch in value)
        {
            if (ch == '"') return "it contains a double quote";
            if (ch == '%') return "it contains '%' (cmd.exe would expand it as an environment variable)";
            if (ch == '\r' || ch == '\n') return "it contains a line break";
            if (ch < 0x20) return "it contains a control character";
        }
        return null;
    }

    /// <summary>
    /// Quotes a value for cmd.exe. Inside double quotes cmd treats &amp; | &lt; &gt; ^ ( ) literally, so the value is quoted
    /// whenever it contains anything outside a conservative safe set. Values cmd cannot represent are rejected.
    /// </summary>
    public static string QuoteForCmd(string value)
    {
        var reason = CmdUnsafeReason(value);
        if (reason != null) throw new UnsafeCommandException($"Refusing to pass '{SecretRedactor.Redact(value)}' through cmd.exe because {reason}.");
        if (value.Length > 0 && value.All(IsCmdBareSafe)) return value;
        // Double trailing backslashes so the target program's parser does not read \" as an escaped quote.
        var trailing = 0;
        for (var i = value.Length - 1; i >= 0 && value[i] == '\\'; i--) trailing++;
        return "\"" + value + new string('\\', trailing) + "\"";
    }

    private static bool IsCmdBareSafe(char ch) => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or ':' or '\\' or '/' or '+' or '@';

    /// <summary>
    /// The argument string for cmd.exe: <c>/d /v:off /s /c "command"</c>. Delayed expansion is switched off explicitly,
    /// AutoRun is skipped (/d) and /s makes the outer quotes unambiguous.
    /// </summary>
    public static string BuildCmdArguments(string script, IEnumerable<string> arguments, string? stdoutPath = null, string? stderrPath = null)
    {
        var command = new StringBuilder(QuoteForCmd(script));
        foreach (var argument in arguments) command.Append(' ').Append(QuoteForCmd(argument));
        if (stdoutPath != null) command.Append(" > ").Append(QuoteForCmd(stdoutPath));
        if (stderrPath != null) command.Append(" 2> ").Append(QuoteForCmd(stderrPath));
        return "/d /v:off /s /c \"" + command + "\"";
    }
}
