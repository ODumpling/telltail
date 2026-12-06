using System.Text;

namespace TellTail.Cli;

/// <summary>
/// A plain text table: columns padded to their widest cell, two spaces apart; long cells cut with <c>...</c>; control
/// characters escaped (<see cref="TerminalText"/>).
/// </summary>
public static class Table
{
    public const int MaxCellWidth = 60;

    public static void Write(TextWriter output, IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string>> rows)
    {
        headers = [.. headers.Select(h => TerminalText.Escape(h))];
        var cells = rows.Select(r => r.Select(Cell).ToArray()).ToList();
        var widths = headers.Select((h, i) => Math.Max(h.Length, cells.Count == 0 ? 0 : cells.Max(r => i < r.Length ? r[i].Length : 0))).ToArray();
        WriteRow(output, headers, widths);
        foreach (var row in cells)
        {
            WriteRow(output, row, widths);
        }
    }

    private static string Cell(string value)
    {
        value = TerminalText.Escape(value.ReplaceLineEndings(" "));
        return value.Length > MaxCellWidth ? value[..(MaxCellWidth - 3)] + "..." : value;
    }

    private static void WriteRow(TextWriter output, IReadOnlyList<string> row, int[] widths)
    {
        var line = new StringBuilder();
        for (var i = 0; i < widths.Length; i++)
        {
            var cell = i < row.Count ? row[i] : "";
            line.Append(i == widths.Length - 1 ? cell : cell.PadRight(widths[i] + 2));
        }

        output.WriteLine(line.ToString().TrimEnd());
    }
}
