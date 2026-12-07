using System.Collections.Concurrent;
using System.Text;
using TellTail.Core.Pipelines;

namespace TellTail.Ingest.Pipelines;

/// <summary>A CSV file that can't be a lookup table: <see cref="Line"/> is where (1 for the header).</summary>
public sealed class CsvException(string message, int line) : Exception(message)
{
    public int Line { get; } = line;
}

/// <summary>
/// A lookup table, parsed: its <see cref="Columns"/> (the CSV's header) and <see cref="Rows"/>, each as many cells as
/// columns. Immutable and thread-safe; indexes by key column are built on first use and kept.
/// </summary>
public sealed class LookupTableData
{
    private readonly Dictionary<string, int> _columns;
    private readonly ConcurrentDictionary<(int Column, bool IgnoreCase), Dictionary<string, int>> _indexes = new();

    private LookupTableData(IReadOnlyList<string> columns, IReadOnlyList<string[]> rows)
    {
        Columns = columns;
        Rows = rows;
        _columns = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < columns.Count; i++)
        {
            _columns[columns[i]] = i;
        }
    }

    public IReadOnlyList<string> Columns { get; }

    public IReadOnlyList<string[]> Rows { get; }

    /// <summary>The column's position, or -1 when the table has no such column.</summary>
    public int ColumnIndex(string column) => _columns.GetValueOrDefault(column, -1);

    /// <summary>
    /// The row whose cell in <paramref name="column"/> is <paramref name="key"/> (the first such row), or null. Empty cells
    /// never match.
    /// </summary>
    public string[]? Find(int column, string key, bool ignoreCase) =>
        key.Length > 0 && Index(column, ignoreCase).TryGetValue(key, out var row) ? Rows[row] : null;

    /// <summary>How many rows have the same non-empty <paramref name="column"/> cell as a row before them (they never match).</summary>
    public int Duplicates(int column, bool ignoreCase)
    {
        var comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        return Rows.Count(row => row[column].Length > 0 && !seen.Add(row[column]));
    }

    private Dictionary<string, int> Index(int column, bool ignoreCase) => _indexes.GetOrAdd((column, ignoreCase), key =>
    {
        var index = new Dictionary<string, int>(Rows.Count, key.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        for (var i = 0; i < Rows.Count; i++)
        {
            var cell = Rows[i][key.Column];
            if (cell.Length > 0)
            {
                index.TryAdd(cell, i);
            }
        }

        return index;
    });

    /// <summary>
    /// Parses a CSV file (RFC 4180): cells separated by commas, rows by CRLF, LF or CR; a cell in double quotes may hold
    /// commas, line breaks and quotes (doubled: <c>""</c>). The first row is the header: column names, trimmed, unique and
    /// not empty. A leading byte order mark and blank lines are ignored; a row with fewer cells than the header has empty
    /// ones at its end, one with more is refused. Cells are kept as written (not trimmed), but for white space around a
    /// quoted cell's quotes.
    /// </summary>
    /// <exception cref="CsvException">It isn't a CSV file a lookup table can be, or is over the limits in <see cref="LookupTables"/>.</exception>
    public static LookupTableData Parse(string csv)
    {
        var reader = new Reader(csv.StartsWith('﻿') ? csv[1..] : csv);
        string[]? header = null;
        var rows = new List<string[]>();
        while (reader.Next(out var cells, out var line))
        {
            if (cells.Count == 1 && cells[0].Length == 0 && !reader.LastQuoted)
            {
                continue;
            }

            if (header is null)
            {
                header = Header(cells, line);
                continue;
            }

            if (cells.Count > header.Length)
            {
                throw new CsvException($"Line {line} has {cells.Count} cells, but the header has {header.Length} columns.", line);
            }

            if (rows.Count == LookupTables.MaxRows)
            {
                throw new CsvException($"A lookup table can have at most {LookupTables.MaxRows:N0} rows.", line);
            }

            var row = new string[header.Length];
            for (var i = 0; i < row.Length; i++)
            {
                var cell = i < cells.Count ? cells[i] : "";
                if (cell.Length > LookupTables.MaxCellLength)
                {
                    throw new CsvException($"Line {line}, column {header[i]}: a cell can be at most {LookupTables.MaxCellLength} characters.", line);
                }

                row[i] = cell;
            }

            rows.Add(row);
        }

        return header is null ? throw new CsvException("The file is empty: the first row must name the columns.", 1) : new LookupTableData(header, rows);
    }

    private static string[] Header(List<string> cells, int line)
    {
        if (cells.Count > LookupTables.MaxColumns)
        {
            throw new CsvException($"A lookup table can have at most {LookupTables.MaxColumns} columns.", line);
        }

        var names = new string[cells.Count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < cells.Count; i++)
        {
            var name = cells[i].Trim();
            if (name.Length == 0 || name.Length > Pipeline.MaxNameLength)
            {
                throw new CsvException(
                    $"The first row names the columns: column {i + 1} needs a name of 1–{Pipeline.MaxNameLength} characters.", line);
            }

            if (!seen.Add(name))
            {
                throw new CsvException($"The first row names the columns: {name} is there twice.", line);
            }

            names[i] = name;
        }

        return names;
    }

    /// <summary>Reads records one by one, counting lines (for errors).</summary>
    private sealed class Reader(string text)
    {
        private readonly StringBuilder _cell = new();
        private int _at;
        private int _line = 1;

        /// <summary>Whether the last record's last cell was quoted (so <c>""</c> alone isn't a blank line).</summary>
        public bool LastQuoted { get; private set; }

        public bool Next(out List<string> cells, out int line)
        {
            cells = [];
            line = _line;
            if (_at >= text.Length)
            {
                return false;
            }

            while (true)
            {
                LastQuoted = false;
                _cell.Clear();
                var start = _at;
                while (start < text.Length && text[start] is ' ' or '\t')
                {
                    start++;
                }

                // A quoted cell (white space before its opening quote and after its closing one is ignored).
                if (start < text.Length && text[start] == '"')
                {
                    _at = start;
                    LastQuoted = true;
                    var opened = _line;
                    _at++;
                    while (true)
                    {
                        if (_at >= text.Length)
                        {
                            throw new CsvException($"A quoted cell that starts on line {opened} isn't closed.", opened);
                        }

                        var c = text[_at++];
                        if (c == '"')
                        {
                            if (_at < text.Length && text[_at] == '"')
                            {
                                _cell.Append('"');
                                _at++;
                                continue;
                            }

                            break;
                        }

                        if (c == '\n' || (c == '\r' && (_at >= text.Length || text[_at] != '\n')))
                        {
                            _line++;
                        }

                        Append(c);
                    }

                    while (_at < text.Length && text[_at] is ' ' or '\t')
                    {
                        _at++;
                    }

                    if (_at < text.Length && text[_at] is not (',' or '\r' or '\n'))
                    {
                        throw new CsvException($"Line {_line}: a quoted cell must end at a comma or the end of the line.", _line);
                    }
                }
                else
                {
                    while (_at < text.Length && text[_at] is not (',' or '\r' or '\n'))
                    {
                        Append(text[_at++]);
                    }
                }

                cells.Add(_cell.ToString());
                if (cells.Count > LookupTables.MaxColumns)
                {
                    throw new CsvException(
                        $"Line {_line} has more than {LookupTables.MaxColumns} cells: a lookup table can have at most {LookupTables.MaxColumns} columns.", _line);
                }

                if (_at >= text.Length)
                {
                    return true;
                }

                var separator = text[_at++];
                if (separator == ',')
                {
                    continue;
                }

                if (separator == '\r' && _at < text.Length && text[_at] == '\n')
                {
                    _at++;
                }

                _line++;
                return true;
            }
        }

        private void Append(char c)
        {
            if (c == '\0')
            {
                throw new CsvException($"Line {_line} has a NUL character.", _line);
            }

            // Past the longest cell: the caller refuses it with its column; stop growing it meanwhile.
            if (_cell.Length <= LookupTables.MaxCellLength)
            {
                _cell.Append(c);
            }
        }
    }
}
