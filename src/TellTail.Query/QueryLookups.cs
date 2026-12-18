using System.Text.Encodings.Web;
using System.Text.Json;
using TellTail.Query.Sql;

namespace TellTail.Query;

/// <summary>
/// The lookup tables a piped query's <c>lookup</c> stages can name (<see cref="TqlParser.LookupReferences"/> lists
/// them), with their rows. A query binds a table's rows into its SQL, so a table it looks up has at most
/// <see cref="MaxRows"/> rows, and a query's lookups at most <see cref="MaxLength"/> characters as sent.
/// </summary>
public sealed class QueryLookups
{
    /// <summary>Most <c>lookup</c> stages in a query.</summary>
    public const int MaxLookups = 4;

    /// <summary>Most rows of a table a query looks up.</summary>
    public const int MaxRows = 10_000;

    /// <summary>Most characters the rows of a query's lookups take as sent to the store (see <see cref="LookupRows.Length"/>).</summary>
    public const int MaxLength = 256 * 1024;

    /// <summary>Most characters a chunk of rows (and so one row) takes as sent (under ClickHouse's limit for one value).</summary>
    public const int MaxChunkLength = 32 * 1024;

    /// <summary>
    /// Most bytes of a table (as uploaded: its CSV) a query reads: four times <see cref="MaxLength"/>. A table's rows as sent
    /// take at least their size as CSV, so a larger one fits only if most of its rows are left out (a key repeated, or
    /// empty), and isn't read and parsed for each query only to be refused.
    /// </summary>
    public const int MaxTableBytes = 4 * MaxLength;

    private readonly Dictionary<string, Table> _tables = new(StringComparer.Ordinal);

    /// <summary>
    /// Lookups to check queries with (a dashboard panel or saved query as it is saved), not to run them: tables are
    /// added by their columns only (<see cref="AddColumns"/>), so a lookup of one gives its columns as fields, typed as
    /// they run, but binds no rows; a lookup of a table not added is checked as without tables (its fields unknown),
    /// unless <paramref name="complete"/>: every table there is was added (as a query is checked before it runs, so a
    /// table that isn't there is the error before any table's rows are read).
    /// </summary>
    public static QueryLookups ForChecking(bool complete = false) => new() { Checking = true, Complete = complete };

    /// <summary>Whether this only checks queries (see <see cref="ForChecking"/>).</summary>
    public bool Checking { get; private init; }

    /// <summary>Whether a table not added isn't there (see <see cref="ForChecking"/>).</summary>
    public bool Complete { get; private init; }

    /// <summary>Adds a table by its columns (the header), to check queries with (see <see cref="ForChecking"/>).</summary>
    public QueryLookups AddColumns(string name, IReadOnlyList<string> columns)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(columns);
        if (!Checking)
        {
            throw new InvalidOperationException("Only lookups for checking take a table without its rows.");
        }

        _tables[name] = new Table(columns, null, 0);
        return this;
    }

    /// <summary>Adds a table: its columns (the header) and rows (cells by column; a short row's missing cells are empty).</summary>
    public QueryLookups Add(string name, IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);
        _tables[name] = new Table(columns, rows, rows.Count);
        return this;
    }

    /// <summary>
    /// Adds a table too large to look up (more than <see cref="MaxRows"/> rows, or <see cref="MaxTableBytes"/> bytes), for
    /// the error naming it (also when checking, so a query is refused before any table's rows are read).
    /// </summary>
    public QueryLookups AddTooLarge(string name, IReadOnlyList<string> columns, int rows, long bytes = 0)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(columns);
        _tables[name] = new Table(columns, null, rows, bytes, TooLarge: true);
        return this;
    }

    internal Table? Find(string name) => _tables.GetValueOrDefault(name);

    internal sealed record Table(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string>>? Rows, int Count, long Bytes = 0, bool TooLarge = false);

    // A key as an error quotes it: its first 64 characters (not half a pair of them).
    private static string Shortened(string cell) =>
        cell.Length <= 64 ? cell : cell[..(char.IsHighSurrogate(cell[63]) ? 63 : 64)] + "...";

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // The table's rows keyed by column key (its index): key then the other columns, as LookupRows describes. A row
    // longer than a chunk can be is an error at span, naming the table. Past budget characters as sent, it stops: the rows
    // given are then only some, and their Length over budget.
    internal static LookupRows Bind(Table table, int key, string name, TextSpan span, long budget = MaxLength)
    {
        var columns = table.Columns.Where((_, i) => i != key).ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var chunks = new List<string>();
        var chunk = new System.Text.StringBuilder();
        long chunkLength = 0, length = 0;
        var count = 0;
        foreach (var row in table.Rows!)
        {
            var cell = key < row.Count ? row[key] : "";
            if (cell.Length == 0 || !seen.Add(cell))
            {
                continue;
            }

            var values = new string?[columns.Count + 1];
            values[0] = cell;
            for (int i = 0, column = 0; i < table.Columns.Count; i++)
            {
                if (i != key)
                {
                    values[++column] = i < row.Count && row[i].Length > 0 ? row[i] : null;
                }
            }

            var text = JsonSerializer.Serialize(values, Json);
            var sent = ClickHouseDialect.UrlLength([new SqlParameter("", text)]);
            if (sent > MaxChunkLength)
            {
                throw new TqlException(
                    $"The row of {Shortened(cell)} in lookup table {name} is too large to look up (over {MaxChunkLength / 1024} KB as sent).", span);
            }

            if (chunk.Length > 0 && chunkLength + sent > MaxChunkLength)
            {
                chunks.Add(chunk.Append(']').ToString());
                chunk.Clear();
                chunkLength = 0;
            }

            chunk.Append(chunk.Length == 0 ? '[' : ',').Append(text);
            chunkLength += sent;
            length += sent;
            count++;
            if (length > budget)
            {
                break;
            }
        }

        if (chunk.Length > 0)
        {
            chunks.Add(chunk.Append(']').ToString());
        }

        return new LookupRows(columns, count, chunks, length);
    }
}
