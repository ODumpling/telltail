using System.Text;
using DuckDB.NET.Data;
using TellTail.Core.Storage;
using TellTail.Query.Sql;

namespace TellTail.Storage.Embedded;

// Property shredding: an event segment file also holds its most frequent top-level attributes as typed columns
// (`__shred0`, ... in property-name order), each one exactly DuckDbDialect.JsonValue of that attribute as its most
// common type (NULL when missing, null or of another type). The JSON column stays whole, so reads, null checks, other
// types and the ClickHouse migration never need the typed columns; filters and numeric aggregates on a shredded
// attribute as its shredded type read the column instead of parsing JSON (a comparison with an integer of 2^53 or more
// in size reads the JSON too, for the exact stored integer). The catalog's `shredded` map (property -> type) says
// which segment has which; segments without it (older, or with shredding off) are read from the JSON.
public sealed partial class DuckDbEventStore
{
    // Rows sampled per segment write to pick the properties; the choice only affects speed, never results.
    private const int ShredSampleRows = 10_000;

    /// <summary>
    /// How many top-level attributes each event segment written from now on shreds into typed columns (0 = none);
    /// see <see cref="StorageOptions.ShreddedProperties"/>.
    /// </summary>
    public int ShreddedProperties { get; set; } = StorageOptions.DefaultShreddedProperties;

    /// <summary>The Parquet column holding the <paramref name="index"/>th of a segment's shredded properties (by name).</summary>
    private static string ShredColumn(int index) => "__shred" + index;

    /// <summary>
    /// The top-level attributes most often holding a scalar (as their most frequent scalar type) in a sample of the rows
    /// of <paramref name="source"/> matching <paramref name="where"/>, at most <see cref="ShreddedProperties"/>, sorted by name.
    /// </summary>
    private async Task<IReadOnlyList<ShreddedProperty>> ChooseShreddedAsync(
        DuckDBConnection connection, Signal signal, string source, string? where, IReadOnlyList<SqlParameter> parameters,
        CancellationToken cancellationToken)
    {
        if (signal != EventSignal || ShreddedProperties <= 0)
        {
            return [];
        }

        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT name, kind FROM (
                SELECT name, kind, sum(count(*)) OVER (PARTITION BY name) AS n, row_number() OVER (PARTITION BY name ORDER BY count(*) DESC, kind) AS rank
                FROM (
                    SELECT j.key AS name, CASE j.type
                        WHEN 'VARCHAR' THEN 'String' WHEN 'BOOLEAN' THEN 'Boolean'
                        WHEN 'BIGINT' THEN 'Number' WHEN 'UBIGINT' THEN 'Number' WHEN 'DOUBLE' THEN 'Number' END AS kind
                    FROM (
                        SELECT attributes FROM (SELECT attributes FROM {source}{(where is null ? "" : " WHERE " + where)})
                        USING SAMPLE {ShredSampleRows} ROWS
                    ) s, json_each(s.attributes) j
                )
                WHERE kind IS NOT NULL
                GROUP BY name, kind
            )
            WHERE rank = 1
            ORDER BY n DESC, name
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
            chosen.Add(new ShreddedProperty(reader.GetString(0), Enum.Parse<SqlType>(reader.GetString(1))));
        }

        return [.. chosen.OrderBy(p => p.Name, StringComparer.Ordinal)];
    }

    /// <summary>The extra select-list items writing <paramref name="shredded"/>, with their parameters.</summary>
    private static (string Sql, IEnumerable<DuckDBParameter> Parameters) ShredColumns(IReadOnlyList<ShreddedProperty> shredded)
    {
        var sql = new StringBuilder();
        var parameters = new List<DuckDBParameter>(shredded.Count);
        for (var i = 0; i < shredded.Count; i++)
        {
            var path = $"shred_path{i}";
            parameters.Add(new DuckDBParameter(path, DuckDbDialect.Instance.JsonPath([shredded[i].Name])));
            sql.Append(", ").Append(DuckDbDialect.Instance.JsonValue(SqlTranslator.AttributesColumn, "$" + path, shredded[i].Type))
                .Append(" AS ").Append(ShredColumn(i));
        }

        return (sql.ToString(), parameters);
    }

    private static IReadOnlyList<ShreddedProperty> ReadShredded(Dictionary<string, string>? catalog) =>
        catalog is null
            ? []
            : [.. catalog.Select(p => new ShreddedProperty(p.Key, Enum.Parse<SqlType>(p.Value))).OrderBy(p => p.Name, StringComparer.Ordinal)];

    /// <summary>The top-level attributes (and types) translating <paramref name="translate"/>'s query would read from the JSON.</summary>
    private static List<(string Key, SqlType Type)> AttributesRead(Action<AttributeColumns> translate)
    {
        var read = new List<(string, SqlType)>();
        translate((key, type) =>
        {
            read.Add((key, type));
            return null;
        });
        return read;
    }

    /// <summary>
    /// The relation a query reads (the hot table and/or segment files, columns <see cref="Columns"/>), plus a typed column
    /// <c>__v&lt;i&gt;</c> per attribute read that some of the segments shred as that type: each segment group gives its
    /// shredded column, the rest the JSON value. <see cref="Column"/> is the translator's <see cref="AttributeColumns"/>.
    /// </summary>
    private sealed class QuerySource
    {
        private readonly List<(string Key, SqlType Type)> _columns;

        public QuerySource(IEnumerable<(string Key, SqlType Type)> read, IReadOnlyList<SegmentFile> segments) =>
            _columns = [.. read.Distinct().Where(a => segments.Any(s => s.Shredded.Contains(new ShreddedProperty(a.Key, a.Type))))];

        /// <summary>No segment shreds anything the query reads: translate without columns.</summary>
        public bool IsEmpty => _columns.Count == 0;

        public string? Column(string key, SqlType type)
        {
            var index = _columns.IndexOf((key, type));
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
                ? [.. _columns.Select((c, i) => new DuckDBParameter($"v_path{i}", DuckDbDialect.Instance.JsonPath([c.Key])))]
                : [];
            return ($"({string.Join(" UNION ALL ", branches)}) AS e", parameters);
        }

        private static string? ColumnOf(SegmentFile segment, (string Key, SqlType Type) attribute)
        {
            for (var i = 0; i < segment.Shredded.Count; i++)
            {
                if (segment.Shredded[i] == new ShreddedProperty(attribute.Key, attribute.Type))
                {
                    return ShredColumn(i);
                }
            }

            return null;
        }
    }
}

/// <summary>A top-level attribute a segment also stores as a typed column.</summary>
public sealed record ShreddedProperty(string Name, SqlType Type);
