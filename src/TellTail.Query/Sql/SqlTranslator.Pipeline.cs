using System.Text;

namespace TellTail.Query.Sql;

public static partial class SqlTranslator
{
    private sealed partial class Context
    {
        // A piped query (see Pipeline) as one statement. The events: the source, each lookup's rows joined on the text of
        // its value (at most one row a key, or a lower-cased key with ci), filtered by the caller's conditions, the query's
        // filter and the where stages before stats. Without stats, its columns of those, sorted (by the last sort, then
        // newest first) and limited. With it, the last stats' rows (see StatsRows) in a subquery, whose rows the stages
        // after it filter (an outer WHERE), sort (by its part's last sort, then its default order) and limit; a field is
        // its definition written out where it is used, a column of the stats rows read from its alias.
        public SqlStatement Pipeline(AggregateQuery query, Pipeline pipeline, string source, IReadOnlyList<string> conditions, string limit)
        {
            var from = new StringBuilder(source);
            foreach (var lookup in pipeline.Lookups)
            {
                var rows = lookup.Rows ?? throw new InvalidOperationException($"The lookup of {lookup.Table} was parsed without the table's rows.");
                var name = JoinName(lookup.Join);
                var chunks = rows.Chunks.Select(c => Bind(c, SqlType.String)).ToList();
                // ci: both sides lower-cased by the store (the relation its keys), never in .NET.
                var value = Text(lookup.Value);
                from.Append(" LEFT JOIN ").Append(dialect.LookupRelation(chunks, rows.Columns.Count, name, lookup.IgnoreCase))
                    .Append(" ON ").Append(name).Append('.').Append(name).Append("_k = ")
                    .Append(dialect.LookupKey((lookup.IgnoreCase ? dialect.ToLower(value) : value).ToString(), Column(BuiltIn.Timestamp).Column));
            }

            var where = new List<string>(conditions);
            if (query.Where is not null)
            {
                where.Add(Condition(query.Where).ToString());
            }

            where.AddRange(pipeline.EventConditions.Select(c => Condition(c).ToString()));
            if (pipeline.Parts is { Count: > 0 } parts)
            {
                return Stats(pipeline, parts, from.ToString(), where, limit);
            }

            var sql = new StringBuilder("SELECT ");
            sql.AppendJoin(", ", pipeline.Columns.Select((c, i) => $"{Output(c.Value)} AS tql_o{i}")).Append(" FROM ").Append(from);
            Where(sql, where);
            var order = pipeline.Order.SelectMany(SortKey)
                .Append($"{Column(BuiltIn.Timestamp).Column} DESC")
                .Append($"{dialect.UuidOrder(Column(BuiltIn.Id).Column)} DESC");
            sql.Append(" ORDER BY ").AppendJoin(", ", order).Append(" LIMIT ").Append(limit);
            return new SqlStatement(sql.ToString(), Parameters);
        }

        // A piped query (one RollupMatcher.Selected gives a select of) over a rollup's rows, source: its stats stage's rows
        // made of theirs (as a select of its keys and aggregates reads them, with the conditions the rollup doesn't apply
        // itself on their keys), then the stages after it, as over the events.
        public SqlStatement RollupPipeline(AggregateQuery query, Pipeline pipeline, string source, Predicate? residual, string limit)
        {
            if (pipeline.Parts is not [_] parts)
            {
                throw new InvalidOperationException("Only a piped query of one stats is read from a rollup.");
            }

            Query(query);
            return Stats(pipeline, parts, source, residual is null ? [] : [Condition(residual).ToString()], limit);
        }

        // The last stats' rows (see StatsRows) over the rows of from that meet where, then the stages after it.
        private SqlStatement Stats(Pipeline pipeline, IReadOnlyList<PipelinePart> parts, string from, List<string> where, string limit)
        {
            var rows = StatsRows(parts, parts.Count - 1, from, where);
            var last = parts[^1];
            var sql = new StringBuilder("SELECT ");
            sql.AppendJoin(", ", pipeline.Columns.Select((c, i) => $"{Output(c.Value)} AS tql_o{i}")).Append(" FROM (").Append(rows).Append(") AS tql_s");
            Where(sql, [.. last.RowConditions.Select(c => Condition(c).ToString())]);
            if (last.Stats.Keys.Count > 0 || last.Order.Count > 0)
            {
                sql.Append(" ORDER BY ").AppendJoin(", ", PartOrder(last));
            }

            sql.Append(" LIMIT ").Append(limit);
            return new SqlStatement(sql.ToString(), Parameters);
        }

        // The rows of the stats of parts[at]: its keys and aggregates (columns tql_cN, numbered across the query) over the
        // rows of from that meet where (the events: those conditions are theirs) for the first; for a later one, over the
        // rows of the part before, filtered by its where stages and, when it has a limit, only its first rows in its order
        // (its sort, then its default order: the same rows on every store), as the subquery tql_sN.
        private StringBuilder StatsRows(IReadOnlyList<PipelinePart> parts, int at, string from, List<string> where)
        {
            var stats = parts[at].Stats;
            if (at > 0)
            {
                var before = parts[at - 1];
                var rows = StatsRows(parts, at - 1, from, where);
                var conditions = before.RowConditions.Select(c => Condition(c).ToString()).ToList();
                var name = "tql_s" + at;
                if (before.Limit is { } count)
                {
                    var top = new StringBuilder("SELECT * FROM (").Append(rows).Append(") AS ").Append(name).Append("_r");
                    Where(top, conditions);
                    top.Append(" ORDER BY ").AppendJoin(", ", PartOrder(before)).Append(" LIMIT ").Append(Bind((long)count, SqlType.Integer));
                    (from, where) = ($"({top}) AS {name}", []);
                }
                else
                {
                    (from, where) = ($"({rows}) AS {name}", conditions);
                }
            }

            var keys = stats.Keys.Select((k, i) => $"{GroupKey(k)} AS {StatsAlias(stats.Index + i)}");
            var aggregates = stats.Aggregates.Select((a, i) => $"{Aggregate(a)} AS {StatsAlias(stats.Index + stats.Keys.Count + i)}");
            var sql = new StringBuilder("SELECT ").AppendJoin(", ", keys.Concat(aggregates)).Append(" FROM ").Append(from);
            Where(sql, where);
            if (stats.Keys.Count > 0)
            {
                sql.Append(" GROUP BY ").AppendJoin(", ", Enumerable.Range(stats.Index, stats.Keys.Count).Select(StatsAlias));
            }

            return sql;
        }

        // A part's row order: its last sort, then its stats' default order, which breaks ties: the time bucket (oldest
        // first), the first aggregate (largest first), the other keys as they are, as a select orders them (an attribute's
        // JSON by its text: Sol r5, so | limit 1 gives the row select ... limit 1 does; sort by a key orders its numbers by
        // value). The first aggregate as a select orders it too: an attribute's JSON (first(), last()) by its number, then
        // its text (Opus r6: not by the exact integer sort uses, or rows tied as doubles would swap).
        private List<string> PartOrder(PipelinePart part)
        {
            var stats = part.Stats;
            var keys = Enumerable.Range(stats.Index, stats.Keys.Count).ToList();
            var time = keys.Where(i => stats.Keys[i - stats.Index].Type == ColumnType.Time).ToList();
            var first = StatsAlias(stats.Index + stats.Keys.Count);
            IEnumerable<string> firstOrder = stats.Aggregates[0].Type == ColumnType.Json
                ? [$"{dialect.JsonTextNumber(first)} DESC NULLS LAST", $"{first} DESC NULLS LAST"]
                : ColumnOrder(first, stats.Aggregates[0].Type, "DESC NULLS LAST");
            return
            [
                .. part.Order.SelectMany(SortKey),
                .. time.Select(i => $"{StatsAlias(i)} ASC"),
                .. firstOrder,
                .. keys.Except(time).Select(i => $"{StatsAlias(i)} ASC NULLS LAST"),
            ];
        }

        private static void Where(StringBuilder sql, List<string> conditions)
        {
            if (conditions.Count > 0)
            {
                sql.Append(" WHERE ").AppendJoin(" AND ", conditions);
            }
        }

        private static string JoinName(int join) => "tql_j" + join;

        private static string LookupColumnName(LookupColumn column) => $"{JoinName(column.Join)}_{column.Column}";

        private static string StatsAlias(int index) => "tql_c" + index;

        private static string StatsAlias(StatsColumn column) => StatsAlias(column.Index);

        // A field's definition, through the fields it names (eval b = a), when that is a column of the stats rows (or
        // anything else): what the field holds as it is.
        private static Operand Unaliased(Operand operand)
        {
            while (operand is ComputedProperty c)
            {
                operand = c.Value;
            }

            return operand;
        }

        // A column of the stats rows as type: a number or text as it is, a JSON value (an attribute's) read as one is.
        private SqlFragment? StatsValue(StatsColumn column, SqlType type)
        {
            var alias = StatsAlias(column);
            return (column.Type, type) switch
            {
                (ColumnType.Number, SqlType.Number) => dialect.NullIfNotFinite(dialect.Double(alias)),
                (ColumnType.String, SqlType.String) => alias,
                (ColumnType.Json, SqlType.String or SqlType.Number or SqlType.Boolean) => dialect.JsonTextValue(alias, type),
                _ => null,
            };
        }

        // A result column: the value as the column holds it (see PipelineColumn and TqlParser's Column).
        private SqlFragment Output(Operand value) => Unaliased(value) switch
        {
            StatsColumn column => StatsAlias(column),
            BuiltInProperty { Field: BuiltIn.Timestamp } => Column(BuiltIn.Timestamp).Column,
            BuiltInProperty { Field: BuiltIn.Id } => dialect.UuidText(Column(BuiltIn.Id).Column),
            _ => KeyValue(value),
        };

        // A sort key's SQL, nulls last: a column of the stats rows, the time or id, or a value (a JSON value's number first,
        // so numbers order by value, before text; integers a double can't tell apart by their exact value).
        private IEnumerable<string> SortKey(OrderKey key)
        {
            var direction = key.Descending ? "DESC NULLS LAST" : "ASC NULLS LAST";
            var value = (Operand)key.Key;
            return Unaliased(value) switch
            {
                StatsColumn column => ColumnOrder(StatsAlias(column), column.Type, direction),
                BuiltInProperty { Field: BuiltIn.Timestamp } => [$"{Column(BuiltIn.Timestamp).Column} {direction}"],
                BuiltInProperty { Field: BuiltIn.Id } => [$"{dialect.UuidOrder(Column(BuiltIn.Id).Column)} {direction}"],
                _ when KeyValue(value).ToString() is var sql && value.KeyType() == ColumnType.Json => JsonOrder(sql, direction),
                _ => [$"{KeyValue(value)} {direction}"],
            };
        }

        private IEnumerable<string> ColumnOrder(string column, ColumnType type, string direction) => type switch
        {
            ColumnType.Json => JsonOrder(column, direction),
            ColumnType.Number => [$"{dialect.NullIfNotFinite(dialect.Double(column))} {direction}"],
            _ => [$"{column} {direction}"],
        };

        // A JSON value's order: numbers by their double, then those a double ties by their exact value: an integer as
        // itself, any other number as just past the integers on its side (a double ties with an integer of the range only
        // at 2^64, which 2^64 - 1 rounds to, and is the larger), then as text.
        private string[] JsonOrder(string text, string direction)
        {
            var number = dialect.JsonTextNumber(text);
            var exact = $"coalesce({dialect.JsonTextInteger(text)}, CASE WHEN {number} >= 0 THEN {dialect.ExactInteger("'18446744073709551616'")} "
                + $"WHEN {number} < 0 THEN {dialect.ExactInteger("'-9223372036854775809'")} END)";
            return [$"{number} {direction}", $"{exact} {direction}", $"{text} {direction}"];
        }
    }
}
