using System.Globalization;
using System.Text;

namespace TellTail.Query.Sql;

public static partial class SqlTranslator
{
    private sealed partial class Context
    {
        // The events a piped query reads (its source and the caller's conditions), which each of its joined queries reads too.
        private (string Source, IReadOnlyList<string> Conditions)? _events;

        // A piped query (see Pipeline) as one statement. The events: the source, each lookup's rows joined on the text of
        // its value (at most one row a key, or a lower-cased key with ci) and each join's query's rows on its keys (see
        // Joined), in order, filtered by the caller's conditions, the query's filter and the where stages before stats.
        // Without stats, its columns of those, sorted (by the last sort, then newest first) and limited. With it, the last
        // stats' rows (see StatsRows) in a subquery, whose rows the stages after it join, filter (an outer WHERE), sort (by
        // its part's last sort, then its default order) and limit; a field is its definition written out where it is used,
        // a column of the stats rows (or of a join) read from its alias. With joins, a source that isn't a table is written
        // once, as a common table expression the query and its joined queries read (each with its own conditions).
        public SqlStatement Pipeline(AggregateQuery query, Pipeline pipeline, string source, IReadOnlyList<string> conditions, string limit)
        {
            var with = "";
            if (pipeline.Joins.Any() && !source.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                with = $"WITH {dialect.CommonRelation(SharedSource, $"SELECT * FROM {source}")} ";
                source = SharedSource;
            }

            _events = (source, conditions);
            var from = new StringBuilder(source);
            foreach (var stage in pipeline.Stages.TakeWhile(s => s is not StatsStage))
            {
                if (stage is JoinStage join)
                {
                    from.Append(Joined(join, events: true));
                    continue;
                }

                if (stage is not LookupStage lookup)
                {
                    continue;
                }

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
                return Stats(pipeline, parts, from.ToString(), where, limit, with);
            }

            var sql = new StringBuilder(with).Append("SELECT ");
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
            return Stats(pipeline, parts, source, residual is null ? [] : [Condition(residual).ToString()], limit, "");
        }

        // The last stats' rows (see StatsRows) over the rows of from that meet where, then the stages after it, as the
        // query's columns.
        private SqlStatement Stats(Pipeline pipeline, IReadOnlyList<PipelinePart> parts, string from, List<string> where, string limit, string with) =>
            new(with + StatsQuery(parts, from, where, limit, pipeline.Columns.Select((c, i) => $"{Output(c.Value)} AS tql_o{i}")), Parameters);

        // The last stats' rows over the rows of from that meet where, joined, filtered, sorted and limited by the stages
        // after it, as outputs (each a value AS its alias, enumerated once the rows are written); unordered: in no order
        // (the rows a join reads all of).
        private string StatsQuery(
            IReadOnlyList<PipelinePart> parts, string from, List<string> where, string limit, IEnumerable<string> outputs, bool ordered = true)
        {
            var rows = StatsRows(parts, parts.Count - 1, from, where);
            var last = parts[^1];
            var sql = new StringBuilder("SELECT ");
            sql.AppendJoin(", ", outputs).Append(" FROM (").Append(rows).Append(") AS tql_s").Append(Joins(last));
            Where(sql, [.. last.RowConditions.Select(c => Condition(c).ToString())]);
            if (ordered && (last.Stats.Keys.Count > 0 || last.Order.Count > 0))
            {
                sql.Append(" ORDER BY ").AppendJoin(", ", PartOrder(last));
            }

            sql.Append(" LIMIT ").Append(limit);
            return sql.ToString();
        }

        // The rows of the stats of parts[at]: its keys and aggregates (columns tql_cN, numbered across the query) over the
        // rows of from that meet where (the events: those conditions are theirs) for the first; for a later one, over the
        // rows of the part before, joined by its join stages, filtered by its where stages and, when it has a limit, only
        // its first rows in its order (its sort, then its default order: the same rows on every store), as the subquery
        // tql_sN.
        private StringBuilder StatsRows(IReadOnlyList<PipelinePart> parts, int at, string from, List<string> where)
        {
            var stats = parts[at].Stats;
            if (at > 0)
            {
                var before = parts[at - 1];
                var rows = StatsRows(parts, at - 1, from, where);
                var joins = Joins(before);
                var conditions = before.RowConditions.Select(c => Condition(c).ToString()).ToList();
                var name = "tql_s" + at;
                if (before.Limit is { } count)
                {
                    var top = new StringBuilder("SELECT * FROM (").Append(rows).Append(") AS ").Append(name).Append("_r").Append(joins);
                    Where(top, conditions);
                    top.Append(" ORDER BY ").AppendJoin(", ", PartOrder(before)).Append(" LIMIT ").Append(Bind((long)count, SqlType.Integer));
                    (from, where) = ($"({top}) AS {name}", []);
                }
                else
                {
                    (from, where) = ($"({rows}) AS {name}{joins}", conditions);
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

        // The joins of a part (its stages after its stats), over its stats rows.
        private string Joins(PipelinePart part) => string.Concat(part.Stages.OfType<JoinStage>().Select(j => Joined(j, events: false)));

        // A join's query's rows (see JoinedRows), joined on its keys: each the rows' value (its text, or a time) equal to the
        // key's column there (null equal to nothing); without keys, on true (its one row, if it gives one, joins every row).
        // events: joined to the events, whose time keeps a key that a constant condition leaves constant the event's (see
        // ISqlDialect.LookupKey).
        private string Joined(JoinStage join, bool events)
        {
            var name = JoinedName(join.Join);
            var relation = JoinedRows(join);
            var on = join.Keys.Count == 0
                ? ["true"]
                : join.Keys.Select((key, i) =>
                {
                    var value = JoinKeyValue(key.Value);
                    var keyed = events && !IsTime(key.Value) ? dialect.LookupKey(value.ToString(), Column(BuiltIn.Timestamp).Column) : value.ToString();
                    return $"{keyed} = {name}.{name}_k{i}";
                }).ToList();
            return $" {(join.Inner ? "INNER" : "LEFT")} JOIN {relation} ON {string.Join(" AND ", on)}";
        }

        // A join's query's rows as the subquery tql_qN: its keys (tql_qN_kI, as text or a time) and the columns it joins
        // (tql_qN_I, each nullable, so a row no row matches has them null), over the same events as the query it is in
        // (its source and the caller's conditions: the time range), with its own filter and stages. At most
        // TqlParser.MaxJoinRows rows: of more (one more is read), the statement fails with JoinRowsMarker.
        private string JoinedRows(JoinStage join)
        {
            var (source, conditions) = _events ?? throw new InvalidOperationException("A join is translated with the events of the query it is in.");
            var query = join.Query;
            var pipeline = query.Pipeline ?? throw new InvalidOperationException("A joined query is piped.");
            var name = JoinedName(join.Join);
            var where = new List<string>(conditions);
            if (query.Where is not null)
            {
                where.Add(Condition(query.Where).ToString());
            }

            where.AddRange(pipeline.EventConditions.Select(c => Condition(c).ToString()));
            // Counted without a limit of its own (a limit is at most TqlParser.MaxLimit, under the cap: the test guards a
            // larger one).
            var capped = query.Limit is not { } limit || limit > TqlParser.MaxJoinRows;
            var count = capped ? TqlParser.MaxJoinRows + 1 : query.Limit!.Value;
            var outputs = join.Keys.Select((key, i) => $"{JoinKeyValue(key.Inner)} AS {name}_k{i}")
                .Concat(join.Values.Select((value, i) => $"{dialect.Nullable(Output(value).ToString())} AS {name}_{i}"));
            var rows = StatsQuery(pipeline.Parts, source, where, count.ToString(CultureInfo.InvariantCulture), outputs, ordered: !capped);

            // Groups whose keys have the same text (the number 1 and the text '1'; numbers to_text rounds alike) are one
            // row of them, so no row matches more than one (Sol r1). Each row numbered: one past the most fails the
            // statement (never joins only some of them).
            var keyed = join.Keys.Count > 0;
            if (capped || keyed)
            {
                var numbers = new List<string>(2);
                if (capped)
                {
                    numbers.Add($"row_number() OVER () AS {name}_n");
                }

                if (keyed)
                {
                    numbers.Add($"row_number() OVER (PARTITION BY {string.Join(", ", join.Keys.Select((_, i) => $"{name}_k{i}"))}) AS {name}_m");
                }

                var one = keyed ? $"{name}_m = 1" : "true";
                var most = TqlParser.MaxJoinRows.ToString(CultureInfo.InvariantCulture);
                rows = $"SELECT * FROM (SELECT *, {string.Join(", ", numbers)} FROM ({rows}) AS {name}_r) AS {name}_c "
                    + $"WHERE {(capped ? dialect.Fail($"{name}_n > {most}", JoinRowsMarker, one) : one)}";
            }

            return $"({rows}) AS {name}";
        }

        // A join key's value: a time as it is (the time column, or a time key's), anything else its text (to_text).
        private SqlFragment JoinKeyValue(Operand value) => Unaliased(value) switch
        {
            BuiltInProperty { Field: BuiltIn.Timestamp } => Column(BuiltIn.Timestamp).Column,
            TableColumn { Type: ColumnType.Time } column => ColumnAlias(column),
            _ => Text(value),
        };

        private static bool IsTime(Operand value) =>
            Unaliased(value) is BuiltInProperty { Field: BuiltIn.Timestamp } or TableColumn { Type: ColumnType.Time };

        // The common table expression a piped query with joins reads its source through.
        private const string SharedSource = "tql_e";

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

        private static string JoinedName(int join) => "tql_q" + join;

        // A column of the stats rows or of a join's rows, by its alias.
        private static string ColumnAlias(TableColumn column) => column switch
        {
            StatsColumn stats => StatsAlias(stats),
            JoinColumn joined => $"{JoinedName(joined.Join)}_{joined.Column}",
            _ => throw new ArgumentOutOfRangeException(nameof(column)),
        };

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
        private SqlFragment? StatsValue(TableColumn column, SqlType type)
        {
            var alias = ColumnAlias(column);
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
            TableColumn column => ColumnAlias(column),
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
                TableColumn column => ColumnOrder(ColumnAlias(column), column.Type, direction),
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
