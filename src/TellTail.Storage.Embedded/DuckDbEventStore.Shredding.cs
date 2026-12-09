using System.Data.Common;
using System.Text;
using DuckDB.NET.Data;
using TellTail.Core.Storage;
using TellTail.Query.Sql;

namespace TellTail.Storage.Embedded;

// Property shredding: an event segment file also holds its most frequent scalar attribute paths (top-level keys, and
// keys of nested objects up to MaxShredDepth keys deep) as typed columns (`__shred0`, ... in catalog key order), each
// one exactly DuckDbDialect.JsonValue of that path as its most common type (NULL when missing, null or of another
// type). The JSON column stays whole, so reads, null checks, other types and the ClickHouse migration never need the
// typed columns; filters and numeric aggregates on a shredded path as its shredded type read the column instead of
// parsing JSON (a comparison with an integer of 2^53 or more in size reads the JSON too, for the exact stored integer).
// The catalog's `shredded_paths` map (the path's JSON Pointer -> type) says which segment has which: `/Client/Ip` is
// key Ip of object Client, `/Client.Ip` the top-level key "Client.Ip". Segments cataloged before paths have it NULL,
// and their `shredded` map keyed by top-level name instead (columns in name order); new segments leave `shredded`
// empty, so an older version reads them from the JSON. Segments with neither (older still, or with shredding off) are
// read from the JSON.
public sealed partial class DuckDbEventStore
{
    // Rows sampled per segment write to pick the properties; the choice only affects speed, never results.
    private const int ShredSampleRows = 10_000;

    /// <summary>How many keys deep a shredded path can be: 1 is top-level attributes only.</summary>
    internal const int MaxShredDepth = 4;

    /// <summary>
    /// How many attribute paths each event segment written from now on shreds into typed columns (0 = none);
    /// see <see cref="StorageOptions.ShreddedProperties"/>.
    /// </summary>
    public int ShreddedProperties { get; set; } = StorageOptions.DefaultShreddedProperties;

    /// <summary>The Parquet column holding the <paramref name="index"/>th of a segment's shredded properties (catalog key order).</summary>
    private static string ShredColumn(int index) => "__shred" + index;

    /// <summary>
    /// The attribute paths (top-level keys, and keys of nested objects up to <see cref="MaxShredDepth"/> keys deep) most
    /// often holding a scalar (as their most frequent scalar type) in a sample of the rows of <paramref name="source"/>
    /// matching <paramref name="where"/>, at most <see cref="ShreddedProperties"/>, in column order (<see cref="SortShredded"/>).
    /// Ties go to the shallower path, then in key order, so where frequencies tie a top-level key keeps the column it got
    /// before nested paths were shredded too.
    /// </summary>
    private async Task<IReadOnlyList<ShreddedProperty>> ChooseShreddedAsync(
        DuckDBConnection connection, Signal signal, string source, string? where, IReadOnlyList<SqlParameter> parameters,
        CancellationToken cancellationToken)
    {
        if (signal != EventSignal || ShreddedProperties <= 0)
        {
            return [];
        }

        // Each depth's members with their key path and JSON type; the next depth walks the objects among them, so only
        // an object's value is carried (NULL for others: a large string or array is never copied), and the deepest
        // carries none. Materialized, so every depth reads the same sample, once.
        string Value(int depth) => depth < MaxShredDepth ? "CASE WHEN j.type = 'OBJECT' THEN j.value END" : "NULL::JSON";
        var levels = new StringBuilder($"l1 AS MATERIALIZED (SELECT [j.key] AS path, j.type, {Value(1)} AS value FROM s, json_each(s.attributes) j)");
        for (var depth = 2; depth <= MaxShredDepth; depth++)
        {
            levels.Append($", l{depth} AS MATERIALIZED (SELECT list_append(p.path, j.key) AS path, j.type, {Value(depth)} AS value FROM l{depth - 1} p, json_each(p.value) j WHERE p.value IS NOT NULL)");
        }

        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            WITH s AS MATERIALIZED (
                SELECT attributes FROM (SELECT attributes FROM {source}{(where is null ? "" : " WHERE " + where)})
                USING SAMPLE {ShredSampleRows} ROWS
            ), {levels}
            SELECT path, kind FROM (
                SELECT path, kind, sum(count(*)) OVER (PARTITION BY path) AS n, row_number() OVER (PARTITION BY path ORDER BY count(*) DESC, kind) AS rank
                FROM (
                    SELECT path, CASE type
                        WHEN 'VARCHAR' THEN 'String' WHEN 'BOOLEAN' THEN 'Boolean'
                        WHEN 'BIGINT' THEN 'Number' WHEN 'UBIGINT' THEN 'Number' WHEN 'DOUBLE' THEN 'Number' END AS kind
                    FROM ({string.Join(" UNION ALL ", Enumerable.Range(1, MaxShredDepth).Select(d => $"SELECT path, type FROM l{d}"))})
                )
                WHERE kind IS NOT NULL
                GROUP BY path, kind
            )
            WHERE rank = 1
            ORDER BY n DESC, len(path), path
            LIMIT $shred_limit
            """;
        command.Parameters.Add(new DuckDBParameter("shred_limit", ShreddedProperties));
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
        }

        var chosen = new List<ShreddedProperty>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            chosen.Add(new ShreddedProperty(reader.GetFieldValue<List<string>>(0), Enum.Parse<SqlType>(reader.GetString(1))));
        }

        return SortShredded(chosen);
    }

    /// <summary>Shredded paths in column order: by catalog key (their JSON Pointers, ordinal).</summary>
    private static IReadOnlyList<ShreddedProperty> SortShredded(IEnumerable<ShreddedProperty> shredded) =>
        [.. shredded.OrderBy(p => p.Pointer, StringComparer.Ordinal)];

    /// <summary>The extra select-list items writing <paramref name="shredded"/>, with their parameters.</summary>
    private static (string Sql, IEnumerable<DuckDBParameter> Parameters) ShredColumns(IReadOnlyList<ShreddedProperty> shredded)
    {
        var sql = new StringBuilder();
        var parameters = new List<DuckDBParameter>(shredded.Count);
        for (var i = 0; i < shredded.Count; i++)
        {
            var path = $"shred_path{i}";
            parameters.Add(new DuckDBParameter(path, shredded[i].Pointer));
            sql.Append(", ").Append(DuckDbDialect.Instance.JsonValue(SqlTranslator.AttributesColumn, "$" + path, shredded[i].Type))
                .Append(" AS ").Append(ShredColumn(i));
        }

        return (sql.ToString(), parameters);
    }

    /// <summary>
    /// A catalog row's shredded properties, in column order: from <paramref name="paths"/> (<c>shredded_paths</c>: JSON
    /// Pointer -> type) when the row has it, else from <paramref name="names"/> (<c>shredded</c>, as cataloged before
    /// paths: top-level name -> type, columns in name order).
    /// </summary>
    private static IReadOnlyList<ShreddedProperty> ReadShredded(Dictionary<string, string>? names, Dictionary<string, string>? paths) =>
        paths is not null
            ? SortShredded(paths.Select(p => new ShreddedProperty(ShreddedProperty.ParsePointer(p.Key), Enum.Parse<SqlType>(p.Value))))
            : names is null
                ? []
                : [.. names.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new ShreddedProperty([p.Key], Enum.Parse<SqlType>(p.Value)))];

    /// <summary>The shredded properties of the catalog row <paramref name="reader"/> is on: its <c>shredded</c> at <paramref name="names"/>, <c>shredded_paths</c> at <paramref name="paths"/>.</summary>
    private static IReadOnlyList<ShreddedProperty> ReadShredded(DbDataReader reader, int names, int paths) =>
        ReadShredded(
            reader.IsDBNull(names) ? null : reader.GetFieldValue<Dictionary<string, string>>(names),
            reader.IsDBNull(paths) ? null : reader.GetFieldValue<Dictionary<string, string>>(paths));

    /// <summary>The attribute paths (and types) translating <paramref name="translate"/>'s query would read from the JSON.</summary>
    private static List<ShreddedProperty> AttributesRead(Action<AttributeColumns> translate)
    {
        var read = new List<ShreddedProperty>();
        translate((path, type) =>
        {
            read.Add(new ShreddedProperty([.. path], type));
            return null;
        });
        return read;
    }

    /// <summary>
    /// The relation a query reads (the hot table and/or segment files, columns <see cref="Columns"/>), plus a typed column
    /// <c>__v&lt;i&gt;</c> per attribute path read that some of the segments shred as that type: each segment group gives
    /// its shredded column, the rest the JSON value. <see cref="Column"/> is the translator's <see cref="AttributeColumns"/>.
    /// </summary>
    private sealed class QuerySource
    {
        private readonly List<ShreddedProperty> _columns;

        public QuerySource(IEnumerable<ShreddedProperty> read, IReadOnlyList<SegmentFile> segments) =>
            _columns = [.. read.Distinct().Where(a => segments.Any(s => s.Shredded.Contains(a)))];

        /// <summary>No segment shreds anything the query reads: translate without columns.</summary>
        public bool IsEmpty => _columns.Count == 0;

        public string? Column(IReadOnlyList<string> path, SqlType type)
        {
            var index = _columns.IndexOf(new ShreddedProperty(path, type));
            return index < 0 ? null : "__v" + index;
        }

        public (string Sql, IReadOnlyList<DuckDBParameter> Parameters) Relation(
            DuckDbEventStore store, bool hot, IReadOnlyList<SegmentFile> segments)
        {
            string Files(IEnumerable<SegmentFile> files) => store.SegmentRows(EventSignal, files.Select(f => (f.Path, f.Format)));

            if (IsEmpty)
            {
                return (hot, segments.Count) switch
                {
                    (true, 0) => ("events", []),
                    (false, _) => (Files(segments) + " AS e", []),
                    _ => ($"(SELECT {Columns} FROM events UNION ALL SELECT {Columns} FROM {Files(segments)}) AS e", []),
                };
            }

            var json = false;
            string Select(string from, string columns, IReadOnlyList<string?> shredded)
            {
                var select = new StringBuilder("SELECT ").Append(columns);
                for (var i = 0; i < _columns.Count; i++)
                {
                    json |= shredded[i] is null;
                    select.Append(", ")
                        .Append(shredded[i] ?? DuckDbDialect.Instance.JsonValue(SqlTranslator.AttributesColumn, $"$v_path{i}", _columns[i].Type))
                        .Append(" AS __v").Append(i);
                }

                return select.Append(" FROM ").Append(from).ToString();
            }

            var branches = new List<string>();
            if (hot)
            {
                branches.Add(Select("events", Columns, new string?[_columns.Count]));
            }

            // Segments that keep the same columns, and are of the same format, read together.
            foreach (var group in segments.GroupBy(s => (Format: Math.Min(s.Format, SegmentInfo.CurrentFormat), Columns: string.Join('\0', _columns.Select(c => ColumnOf(s, c))))))
            {
                var files = $"read_parquet([{string.Join(", ", group.Select(f => Literal(store.FullPath(f.Path))))}])";
                branches.Add(Select(files, EventSignal.ReadColumns(group.Key.Format), [.. _columns.Select(c => ColumnOf(group.First(), c))]));
            }

            IReadOnlyList<DuckDBParameter> parameters = json
                ? [.. _columns.Select((c, i) => new DuckDBParameter($"v_path{i}", c.Pointer))]
                : [];
            return ($"({string.Join(" UNION ALL ", branches)}) AS e", parameters);
        }

        private static string? ColumnOf(SegmentFile segment, ShreddedProperty attribute)
        {
            for (var i = 0; i < segment.Shredded.Count; i++)
            {
                if (segment.Shredded[i] == attribute)
                {
                    return ShredColumn(i);
                }
            }

            return null;
        }
    }
}

/// <summary>
/// An attribute path a segment also stores as a typed column: <c>["Client", "Ip"]</c> is key <c>Ip</c> of object
/// <c>Client</c>, <c>["Client.Ip"]</c> the top-level key <c>Client.Ip</c>. Equal when their keys and types are.
/// </summary>
public sealed record ShreddedProperty(IReadOnlyList<string> Path, SqlType Type)
{
    /// <summary>The path as a JSON Pointer (<see cref="DuckDbDialect.JsonPath"/>): its catalog key, and what its column is read from.</summary>
    public string Pointer => DuckDbDialect.Instance.JsonPath(Path);

    /// <summary>The keys of a JSON Pointer written by <see cref="DuckDbDialect.JsonPath"/>.</summary>
    internal static IReadOnlyList<string> ParsePointer(string pointer) =>
        pointer.StartsWith('/')
            ? [.. pointer[1..].Split('/').Select(k => k.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal))]
            : throw new FormatException($"Not a JSON Pointer: '{pointer}'.");

    public bool Equals(ShreddedProperty? other) =>
        other is not null && Type == other.Type && Path.SequenceEqual(other.Path, StringComparer.Ordinal);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Type);
        foreach (var key in Path)
        {
            hash.Add(key, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    public override string ToString() => $"{Pointer} ({Type})";
}
