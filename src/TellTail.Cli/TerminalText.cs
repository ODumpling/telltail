using System.Globalization;
using System.Text;

namespace TellTail.Cli;

/// <summary>
/// Makes text from the server or a log (messages, exceptions, table cells, error details) safe to print on a terminal:
/// control characters that could move the cursor, rewrite the screen, change the window title or reorder text are shown
/// as visible escapes such as <c>\u001b</c>. That covers C0 controls (except, in multi-line text, line feed and tab), DEL,
/// C1 controls and the Unicode bidirectional overrides and isolates. Only the <c>text</c> and table outputs and
/// messages are escaped; <c>json</c>, <c>csv</c> and <c>clef</c> output keep the data exactly.
/// </summary>
public static class TerminalText
{
    /// <summary>
    /// <paramref name="text"/> with unsafe characters escaped. <paramref name="multiline"/> keeps line feeds (a CR LF pair
    /// becomes a line feed) and tabs; otherwise they are escaped too.
    /// </summary>
    public static string Escape(string? text, bool multiline = false)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var first = -1;
        for (var i = 0; i < text.Length; i++)
        {
            if (IsUnsafe(text[i], multiline))
            {
                first = i;
                break;
            }
        }

        if (first < 0)
        {
            return text;
        }

        var result = new StringBuilder(text.Length + 16).Append(text, 0, first);
        for (var i = first; i < text.Length; i++)
        {
            var c = text[i];
            if (multiline && c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                continue;
            }

            if (IsUnsafe(c, multiline))
            {
                result.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                result.Append(c);
            }
        }

        return result.ToString();
    }

    private static bool IsUnsafe(char c, bool multiline) => c switch
    {
        '\n' or '\t' => !multiline,
        < ' ' => true,
        >= '\u007f' and <= '\u009f' => true,
        '\u061c' or '\u200e' or '\u200f' => true,
        >= '\u202a' and <= '\u202e' => true,
        >= '\u2066' and <= '\u2069' => true,
        _ => false,
    };
}
