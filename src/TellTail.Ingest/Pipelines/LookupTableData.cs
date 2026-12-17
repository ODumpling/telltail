using System.Buffers;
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
/// A lookup table, parsed: its <see cref="Columns"/> (the CSV's header) and <see cref="RowCount"/> rows, each as many cells
/// as columns. Immutable and thread-safe.
/// </summary>
/// <remarks>
/// Held compactly, as every node keeps every table pipelines use: the file's UTF-8 bytes, and per key column looked up
/// in (and case setting) an open-addressed index of the rows' positions, built once (<see cref="Prepare"/>, or the first
/// lookup). A row is found by hashing the key; its cells are read from the bytes only when it matches, and strings are
/// built only for the cells asked for. So a table takes about its file's size, plus <see cref="IndexBytesPerRow"/> bytes
/// per row for each index (<see cref="MemoryBytes"/>), not a string per cell.
/// <para>
/// A table parsed with <c>indexOnFirstLookup: false</c> (a node's held tables) builds indexes only in
/// <see cref="Prepare"/>: a lookup by any other column is <see cref="NotIndexed"/>, so ingest never builds one, and the
/// table holds only the indexes its owner asked for. Work for one request (a pipeline's test, a save's warnings) uses a
/// <see cref="Temporary"/> view, whose other indexes are its own and freed with it.
/// </para>
/// </remarks>
public sealed class LookupTableData
{
    /// <summary>The most an index takes per row with a key: a 4-byte slot at a load of at most 3/4.</summary>
    public const double IndexBytesPerRow = 4 * 4 / 3.0;

    // An index slot: 0 when free, else the row's byte position + 1 (low 24 bits) and 8 bits of its key's hash, so most
    // slots holding another key are passed over without reading that row.
    private const int PositionBits = 24;
    private const uint PositionMask = (1u << PositionBits) - 1;

    /// <summary>The largest file (UTF-8, without a byte order mark) a slot can point into: every row's position + 1 fits in <see cref="PositionBits"/>.</summary>
    private const int MaxDataBytes = (int)PositionMask - 1;

    /// <summary>What <see cref="Find"/> returns when the table builds no index on lookup and has none for the column.</summary>
    public const int NotIndexed = -2;

    private readonly byte[] _data;
    private readonly int _firstRow;
    private readonly Dictionary<string, int> _columns;
    private readonly bool _indexOnFirstLookup;
    private readonly ConcurrentDictionary<(int Column, bool IgnoreCase), Lazy<Index>> _indexes = new();

    private LookupTableData(string[] columns, byte[] data, int firstRow, int rows, bool indexOnFirstLookup)
    {
        Columns = columns;
        _data = data;
        _firstRow = firstRow;
        RowCount = rows;
        _indexOnFirstLookup = indexOnFirstLookup;
        _columns = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < columns.Length; i++)
        {
            _columns[columns[i]] = i;
        }
    }

    /// <summary>The same table (its bytes shared, not copied) with those of <paramref name="source"/>'s built indexes <paramref name="keep"/> takes.</summary>
    private LookupTableData(LookupTableData source, bool indexOnFirstLookup, Func<(int Column, bool IgnoreCase), bool> keep)
    {
        Columns = source.Columns;
        _data = source._data;
        _firstRow = source._firstRow;
        RowCount = source.RowCount;
        _columns = source._columns;
        _indexOnFirstLookup = indexOnFirstLookup;
        foreach (var (key, index) in source._indexes)
        {
            if (index.IsValueCreated && keep(key))
            {
                var value = index.Value;
                var built = new Lazy<Index>(() => value);
                _ = built.Value;
                _indexes[key] = built;
            }
        }
    }

    public IReadOnlyList<string> Columns { get; }

    /// <summary>Rows, the header not counted.</summary>
    public int RowCount { get; }

    /// <summary>Its file's size in bytes (UTF-8, without a byte order mark).</summary>
    public long FileBytes => _data.Length;

    /// <summary>What the table holds in memory, in bytes: its file and the indexes built so far.</summary>
    public long MemoryBytes => _data.Length + _indexes.Values.Where(i => i.IsValueCreated).Sum(i => 4L * i.Value.Slots.Length);

    /// <summary>The column's position, or -1 when the table has no such column.</summary>
    public int ColumnIndex(string column) => _columns.GetValueOrDefault(column, -1);

    /// <summary>The (column, case setting) pairs indexed so far.</summary>
    public IEnumerable<(int Column, bool IgnoreCase)> Indexed => _indexes.Where(i => i.Value.IsValueCreated).Select(i => i.Key);

    /// <summary>Whether the index for looking keys up in <paramref name="column"/> is built.</summary>
    public bool IsIndexed(int column, bool ignoreCase) => _indexes.TryGetValue((column, ignoreCase), out var index) && index.IsValueCreated;

    /// <summary>
    /// A view of this table for one request (a pipeline's test, a save's warnings): it shares the bytes and the indexes
    /// built so far, and builds any other index on its first lookup for itself only, so this table never holds it.
    /// </summary>
    public LookupTableData Temporary() => new(this, indexOnFirstLookup: true, _ => true);

    /// <summary>
    /// This table, as held (building no index on lookup), with only the indexes in <paramref name="used"/>, to drop those
    /// no lookup uses any more: this one when it has no others.
    /// </summary>
    public LookupTableData Keeping(IReadOnlySet<(int Column, bool IgnoreCase)> used) =>
        !_indexOnFirstLookup && Indexed.All(used.Contains) ? this : new(this, indexOnFirstLookup: false, used.Contains);

    /// <summary>
    /// Builds the index for looking keys up in <paramref name="column"/> now (instead of at the first lookup): the only way
    /// a table parsed with <c>indexOnFirstLookup: false</c> gets one.
    /// </summary>
    public void Prepare(int column, bool ignoreCase)
    {
        if (column >= 0 && column < Columns.Count)
        {
            _ = Build(column, ignoreCase);
        }
    }

    /// <summary>
    /// The row whose cell in <paramref name="column"/> is <paramref name="key"/> (the first such row), to read with
    /// <see cref="Cell"/> or <see cref="Read"/>; -1 when none. Empty cells never match. <see cref="NotIndexed"/> when the
    /// table builds no index on lookup and has none for the column (and nothing is built).
    /// </summary>
    public int Find(int column, string key, bool ignoreCase)
    {
        if (key.Length is 0 or > LookupTables.MaxCellLength || column < 0 || column >= Columns.Count)
        {
            return -1;
        }

        if (IndexOf(column, ignoreCase) is not { } index)
        {
            return NotIndexed;
        }

        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var hash = string.GetHashCode(key, comparison);
        var slots = index.Slots;
        var buffer = ArrayPool<char>.Shared.Rent(LookupTables.MaxCellLength);
        try
        {
            for (var at = Home(hash, slots.Length); ; at = at + 1 == slots.Length ? 0 : at + 1)
            {
                var slot = slots[at];
                if (slot == 0)
                {
                    return -1;
                }

                var row = (int)(slot & PositionMask) - 1;
                if (slot >> PositionBits == Tag(hash) && KeyOf(row, column, buffer).Equals(key, comparison))
                {
                    return row;
                }
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    /// <summary>The cell of a row <see cref="Find"/> returned (empty when the row has fewer cells).</summary>
    public string Cell(int row, int column)
    {
        Span<CsvCell> cells = stackalloc CsvCell[LookupTables.MaxColumns];
        var count = CellsOf(row, cells);
        return column < count ? Decode(cells[column]) : "";
    }

    /// <summary>The cells of a row <see cref="Find"/> returned in <paramref name="columns"/> (strings built for those only).</summary>
    public void Read(int row, ReadOnlySpan<int> columns, Span<string> values)
    {
        Span<CsvCell> cells = stackalloc CsvCell[LookupTables.MaxColumns];
        var count = CellsOf(row, cells);
        for (var i = 0; i < columns.Length; i++)
        {
            values[i] = columns[i] >= 0 && columns[i] < count ? Decode(cells[columns[i]]) : "";
        }
    }

    /// <summary>The first <paramref name="count"/> rows, every cell (for previews and tests).</summary>
    public IReadOnlyList<string[]> FirstRows(int count)
    {
        var rows = new List<string[]>();
        Span<CsvCell> cells = stackalloc CsvCell[LookupTables.MaxColumns];
        var reader = new CsvReader(_data, _firstRow);
        while (rows.Count < count && reader.NextRecord(cells, out var read, out _))
        {
            if (!IsBlank(cells[..read]))
            {
                rows.Add(Row(cells[..read]));
            }
        }

        return rows;
    }

    /// <summary>How many rows have the same non-empty <paramref name="column"/> cell as a row before them (they never match).</summary>
    /// <remarks>
    /// On a table that builds no index on lookup and has none for the column, the count is made with an index built for it
    /// and dropped (a <see cref="Temporary"/> view keeps it for the request instead).
    /// </remarks>
    public int Duplicates(int column, bool ignoreCase) => (IndexOf(column, ignoreCase) ?? Fill(column, ignoreCase)).Duplicates;

    /// <summary>
    /// Parses a CSV file (RFC 4180): cells separated by commas, rows by CRLF, LF or CR; a cell in double quotes may hold
    /// commas, line breaks and quotes (doubled: <c>""</c>). The first row is the header: column names, trimmed, unique, not
    /// empty and not starting with <c>@</c> (which would name built-in properties). A leading byte order mark and blank
    /// lines are ignored; a row with fewer cells than the header has empty ones at its end, one with more is refused. Cells
    /// are kept as written (not trimmed), but for white space around a quoted cell's quotes.
    /// </summary>
    /// <exception cref="CsvException">It isn't a CSV file a lookup table can be, or is over the limits in <see cref="LookupTables"/>.</exception>
    /// <param name="csv">The file.</param>
    /// <param name="indexOnFirstLookup">
    /// Whether a lookup by a column not indexed yet builds its index (else only <see cref="Prepare"/> builds one, and such a
    /// lookup is <see cref="NotIndexed"/>).
    /// </param>
    public static LookupTableData Parse(string csv, bool indexOnFirstLookup = true)
    {
        var data = Encoding.UTF8.GetBytes(csv.StartsWith('﻿') ? csv[1..] : csv);

        // Uploads over LookupTables.MaxBytes are refused before this; here, a row's position must fit in an index slot.
        if (data.Length > MaxDataBytes)
        {
            throw new CsvException($"The file is {data.Length:N0} bytes as UTF-8; a lookup table can be at most {MaxDataBytes:N0} bytes.", 1);
        }

        string[]? header = null;
        var firstRow = 0;
        var rows = 0;
        Span<CsvCell> cells = stackalloc CsvCell[LookupTables.MaxColumns];
        var reader = new CsvReader(data, 0);
        while (reader.NextRecord(cells, out var count, out var line))
        {
            var record = cells[..count];
            if (IsBlank(record))
            {
                continue;
            }

            if (header is null)
            {
                header = Header(data, record, line);
                firstRow = reader.Position;
                continue;
            }

            if (count > header.Length)
            {
                throw new CsvException($"Line {line} has {count} cells, but the header has {header.Length} columns.", line);
            }

            if (rows == LookupTables.MaxRows)
            {
                throw new CsvException($"A lookup table can have at most {LookupTables.MaxRows:N0} rows.", line);
            }

            for (var i = 0; i < count; i++)
            {
                if (CharCount(data, record[i]) > LookupTables.MaxCellLength)
                {
                    throw new CsvException($"Line {line}, column {header[i]}: a cell can be at most {LookupTables.MaxCellLength} characters.", line);
                }
            }

            rows++;
        }

        return header is null
            ? throw new CsvException("The file is empty: the first row must name the columns.", 1)
            : new LookupTableData(header, data, firstRow, rows, indexOnFirstLookup);
    }

    /// <summary>
    /// The first <paramref name="count"/> rows of a CSV file a lookup table was read from (as <see cref="FirstRows"/>),
    /// reading no more of it than they take.
    /// </summary>
    public static IReadOnlyList<string[]> Preview(string csv, int count)
    {
        if (csv.StartsWith('﻿'))
        {
            csv = csv[1..];
        }

        Span<CsvCell> cells = stackalloc CsvCell[LookupTables.MaxColumns];
        for (var length = 64 * 1024; ; length *= 4)
        {
            var take = Math.Min(length, csv.Length);
            if (take < csv.Length && char.IsHighSurrogate(csv[take - 1]))
            {
                take--;
            }

            var whole = take == csv.Length;
            var data = Encoding.UTF8.GetBytes(csv, 0, take);
            var rows = new List<string[]>();
            var reader = new CsvReader(data, 0);
            var columns = -1;
            try
            {
                // A record that reaches the end of what was read may go on past it: read more.
                while (rows.Count < count && reader.NextRecord(cells, out var read, out _) && (whole || reader.Position < data.Length))
                {
                    if (IsBlank(cells[..read]))
                    {
                        continue;
                    }

                    if (columns < 0)
                    {
                        columns = read;
                    }
                    else
                    {
                        rows.Add(Row(cells[..read], data, columns));
                    }
                }
            }
            catch (CsvException) when (!whole)
            {
                continue;
            }

            if (whole || rows.Count == count)
            {
                return rows;
            }
        }
    }

    private static int Home(int hash, int slots) => (int)(((ulong)(uint)hash * (ulong)slots) >> 32);

    private static uint Tag(int hash) => (uint)hash & 0xFF;

    private static bool IsBlank(ReadOnlySpan<CsvCell> record) => record.Length == 1 && record[0].Length == 0 && !record[0].Quoted;

    /// <summary>The column's index: built on first use when the table indexes on lookup, else only once <see cref="Prepare"/> built it (or null).</summary>
    private Index? IndexOf(int column, bool ignoreCase) =>
        _indexOnFirstLookup ? Build(column, ignoreCase)
        : _indexes.TryGetValue((column, ignoreCase), out var index) && index.IsValueCreated ? index.Value : null;

    /// <summary>The column's index, built (once, when several ask together) and kept.</summary>
    private Index Build(int column, bool ignoreCase) =>
        _indexes.GetOrAdd((column, ignoreCase), key => new Lazy<Index>(() => Fill(key.Column, key.IgnoreCase))).Value;

    /// <summary>
    /// Indexes the rows by their (non-empty) <paramref name="column"/> cell, the first row of each key only. Sized for the
    /// rows with a key, then again for the distinct keys when far fewer.
    /// </summary>
    private Index Fill(int column, bool ignoreCase)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var keyed = 0;
        ForEachKey(column, (_, _) => keyed++);
        var index = Slots(keyed);
        return index.Distinct * 2 < keyed ? Slots(index.Distinct) : index;

        Index Slots(int keys)
        {
            var slots = new uint[Math.Max(4, (int)Math.Min(int.MaxValue, (keys * 4L / 3) + 1))];
            var distinct = 0;
            var duplicates = 0;
            var buffer = ArrayPool<char>.Shared.Rent(LookupTables.MaxCellLength);
            try
            {
                ForEachKey(column, (row, key) =>
                {
                    var hash = string.GetHashCode(key, comparison);
                    for (var at = Home(hash, slots.Length); ; at = at + 1 == slots.Length ? 0 : at + 1)
                    {
                        var slot = slots[at];
                        if (slot == 0)
                        {
                            slots[at] = (Tag(hash) << PositionBits) | (uint)(row + 1);
                            distinct++;
                            return;
                        }

                        if (slot >> PositionBits == Tag(hash) && KeyOf((int)(slot & PositionMask) - 1, column, buffer).Equals(key, comparison))
                        {
                            duplicates++;
                            return;
                        }

                        // A table can't fill its index: there are more slots than keys.
                    }
                });
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buffer);
            }

            return new Index(slots, distinct, duplicates);
        }
    }

    private delegate void KeyAction(int row, ReadOnlySpan<char> key);

    /// <summary>Calls <paramref name="action"/> with each row's position and non-empty <paramref name="column"/> cell, in order.</summary>
    private void ForEachKey(int column, KeyAction action)
    {
        Span<CsvCell> cells = stackalloc CsvCell[LookupTables.MaxColumns];
        var buffer = ArrayPool<char>.Shared.Rent(LookupTables.MaxCellLength);
        try
        {
            var reader = new CsvReader(_data, _firstRow);
            while (true)
            {
                var row = reader.Position;
                if (!reader.NextRecord(cells, out var count, out _))
                {
                    return;
                }

                if (column < count && !IsBlank(cells[..count]) && cells[column].Length > 0)
                {
                    action(row, Chars(_data, cells[column], buffer));
                }
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    /// <summary>The row's <paramref name="column"/> cell, decoded into <paramref name="buffer"/>.</summary>
    private ReadOnlySpan<char> KeyOf(int row, int column, char[] buffer)
    {
        var reader = new CsvReader(_data, row);
        CsvCell cell = default;
        for (var i = 0; i <= column; i++)
        {
            var more = reader.NextCell(out cell);
            if (!more && i < column)
            {
                return [];
            }
        }

        return Chars(_data, cell, buffer);
    }

    private int CellsOf(int row, Span<CsvCell> cells)
    {
        var reader = new CsvReader(_data, row);
        return reader.NextRecord(cells, out var count, out _) ? count : 0;
    }

    private string[] Row(ReadOnlySpan<CsvCell> cells) => Row(cells, _data, Columns.Count);

    /// <summary>The cells as text, as many as <paramref name="columns"/> (empty ones added at the end).</summary>
    private static string[] Row(ReadOnlySpan<CsvCell> cells, byte[] data, int columns)
    {
        var row = new string[Math.Max(columns, cells.Length)];
        for (var i = 0; i < row.Length; i++)
        {
            row[i] = i < cells.Length ? Decode(data, cells[i]) : "";
        }

        return row;
    }

    private string Decode(CsvCell cell) => Decode(_data, cell);

    private static string Decode(byte[] data, CsvCell cell)
    {
        if (cell.Length == 0)
        {
            return "";
        }

        var text = Encoding.UTF8.GetString(data, cell.Start, cell.Length);
        return cell.Quoted && text.Contains('"', StringComparison.Ordinal) ? text.Replace("\"\"", "\"", StringComparison.Ordinal) : text;
    }

    /// <summary>The cell's text in <paramref name="buffer"/> (large enough for <see cref="LookupTables.MaxCellLength"/> characters).</summary>
    private static ReadOnlySpan<char> Chars(byte[] data, CsvCell cell, char[] buffer)
    {
        var bytes = data.AsSpan(cell.Start, cell.Length);
        if (!cell.Quoted || bytes.IndexOf((byte)'"') < 0)
        {
            return buffer.AsSpan(0, Encoding.UTF8.GetChars(bytes, buffer));
        }

        // A quoted cell with doubled quotes: one of each pair.
        var written = 0;
        while (bytes.Length > 0)
        {
            var quote = bytes.IndexOf((byte)'"');
            var part = quote < 0 ? bytes : bytes[..(quote + 1)];
            written += Encoding.UTF8.GetChars(part, buffer.AsSpan(written));
            bytes = quote < 0 ? [] : bytes[(quote + 2)..];
        }

        return buffer.AsSpan(0, written);
    }

    /// <summary>How many characters the cell is (a doubled quote is one).</summary>
    private static int CharCount(byte[] data, CsvCell cell)
    {
        var bytes = data.AsSpan(cell.Start, cell.Length);
        var count = Encoding.UTF8.GetCharCount(bytes);
        return cell.Quoted ? count - (bytes.Count((byte)'"') / 2) : count;
    }

    private static string[] Header(byte[] data, ReadOnlySpan<CsvCell> cells, int line)
    {
        var names = new string[cells.Length];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < cells.Length; i++)
        {
            var name = Decode(data, cells[i]).Trim();
            if (name.Length == 0 || name.Length > Pipeline.MaxNameLength)
            {
                throw new CsvException(
                    $"The first row names the columns: column {i + 1} needs a name of 1–{Pipeline.MaxNameLength} characters.", line);
            }

            if (name.StartsWith('@'))
            {
                throw new CsvException($"The first row names the columns: {name} can't start with @, which names built-in properties.", line);
            }

            if (!seen.Add(name))
            {
                throw new CsvException($"The first row names the columns: {name} is there twice.", line);
            }

            names[i] = name;
        }

        return names;
    }

    /// <param name="Slots">See <see cref="PositionBits"/>.</param>
    private sealed record Index(uint[] Slots, int Distinct, int Duplicates);

    /// <summary>A cell's bytes in the file: inside its quotes when <see cref="Quoted"/> (doubled quotes still doubled).</summary>
    private readonly record struct CsvCell(int Start, int Length, bool Quoted);

    /// <summary>Reads records (or cells) from a position in UTF-8 CSV bytes, counting lines (for errors).</summary>
    private ref struct CsvReader(ReadOnlySpan<byte> data, int position)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _line = 1;

        /// <summary>Where the next record starts.</summary>
        public int Position { get; private set; } = position;

        /// <summary>Reads a record into <paramref name="cells"/>; false at the end. <paramref name="line"/> is where it starts.</summary>
        public bool NextRecord(scoped Span<CsvCell> cells, out int count, out int line)
        {
            count = 0;
            line = _line;
            if (Position >= _data.Length)
            {
                return false;
            }

            bool more;
            do
            {
                if (count == cells.Length)
                {
                    throw new CsvException(
                        $"Line {_line} has more than {LookupTables.MaxColumns} cells: a lookup table can have at most {LookupTables.MaxColumns} columns.", _line);
                }

                more = NextCell(out cells[count++]);
            }
            while (more);

            return true;
        }

        /// <summary>Reads a cell; returns whether a comma followed it (the record goes on).</summary>
        public bool NextCell(out CsvCell cell)
        {
            var start = Position;
            while (start < _data.Length && _data[start] is (byte)' ' or (byte)'\t')
            {
                start++;
            }

            // A quoted cell (white space before its opening quote and after its closing one is ignored).
            if (start < _data.Length && _data[start] == '"')
            {
                var opened = _line;
                var at = start + 1;
                while (true)
                {
                    if (at >= _data.Length)
                    {
                        throw new CsvException($"A quoted cell that starts on line {opened} isn't closed.", opened);
                    }

                    var c = _data[at++];
                    if (c == '"')
                    {
                        if (at < _data.Length && _data[at] == '"')
                        {
                            at++;
                            continue;
                        }

                        break;
                    }

                    Check(c);
                    if (c == '\n' || (c == '\r' && (at >= _data.Length || _data[at] != '\n')))
                    {
                        _line++;
                    }
                }

                cell = new CsvCell(start + 1, at - start - 2, Quoted: true);
                while (at < _data.Length && _data[at] is (byte)' ' or (byte)'\t')
                {
                    at++;
                }

                if (at < _data.Length && _data[at] is not ((byte)',' or (byte)'\r' or (byte)'\n'))
                {
                    throw new CsvException($"Line {_line}: a quoted cell must end at a comma or the end of the line.", _line);
                }

                Position = at;
            }
            else
            {
                var at = Position;
                while (at < _data.Length && _data[at] is not ((byte)',' or (byte)'\r' or (byte)'\n'))
                {
                    Check(_data[at++]);
                }

                cell = new CsvCell(Position, at - Position, Quoted: false);
                Position = at;
            }

            if (Position >= _data.Length)
            {
                return false;
            }

            var separator = _data[Position++];
            if (separator == ',')
            {
                return true;
            }

            if (separator == '\r' && Position < _data.Length && _data[Position] == '\n')
            {
                Position++;
            }

            _line++;
            return false;
        }

        private readonly void Check(byte c)
        {
            if (c == 0)
            {
                throw new CsvException($"Line {_line} has a NUL character.", _line);
            }
        }
    }
}
