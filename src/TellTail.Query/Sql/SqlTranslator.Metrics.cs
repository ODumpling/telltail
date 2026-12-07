using System.Text;

namespace TellTail.Query.Sql;

/// <summary>
/// What the columns after the group keys of a <see cref="SqlTranslator.TranslateMetric"/> statement hold, which the
/// caller turns into the query's one aggregate value (see <c>MetricResults</c>).
/// </summary>
public enum MetricRawShape
{
    /// <summary><c>r0</c> is the value.</summary>
    Value,

    /// <summary><c>r0</c> is an increase; the value is it per second of the bucket (or the range).</summary>
    PerSecond,

    /// <summary><c>r0 / r1</c> (a histogram's sum over its count).</summary>
    Ratio,

    /// <summary>
    /// <c>r0</c>: summed bucket counts; <c>r1</c>: their bounds (also a group key: rows of one group with other bounds
    /// follow); <c>r2</c>, <c>r3</c>: the smallest and largest observations recorded, if known. The value is a percentile.
    /// </summary>
    Buckets,
}

/// <summary>A metric query's SQL: the group keys <c>g0</c>.., then the raw columns <see cref="Shape"/> describes.</summary>
public sealed record MetricStatement(string Sql, IReadOnlyList<SqlParameter> Parameters, MetricRawShape Shape);

public static partial class SqlTranslator
{
    /// <summary>
    /// Translates a metric query over <paramref name="source"/> (a relation with the logical metric points schema:
    /// <c>timestamp</c>, <c>start_time</c>, <c>name</c>, <c>type</c>, <c>temporality</c>, <c>monotonic</c>,
    /// <c>series_id</c>, <c>value</c>, <c>hist_count</c>, <c>hist_sum</c>, <c>hist_min</c>, <c>hist_max</c>,
    /// <c>bounds</c>, <c>bucket_counts</c>, <c>service</c>, <c>environment</c>, <c>attributes</c>, <c>resource</c>,
    /// <c>ingested_at</c>) to the points of <paramref name="type"/> named by the query. Rows are ordered by the time
    /// bucket, then the other group keys; at most <paramref name="limit"/> of them.
    /// </summary>
    /// <remarks>
    /// Increases (and so rates, and every histogram aggregate but min and max) come from each series' consecutive points
    /// (<c>series_id</c>, in time order): a delta point is its own increase; a cumulative one is the difference from the
    /// series' previous point in the range, or its whole value after a reset (another start time, a smaller count, other
    /// bucket bounds, or a monotonic sum that went down). A series' first point in the range only sets its baseline.
    /// </remarks>
    /// <param name="conditions">Extra SQL conditions (e.g. the time range); their parameters are the caller's.</param>
    /// <param name="limit">Placeholder (or number) for the row limit.</param>
    /// <exception cref="ArgumentException">The query's function doesn't apply to <paramref name="type"/>.</exception>
    public static MetricStatement TranslateMetric(
        MetricQuery query, MetricType type, ISqlDialect dialect, string source, IReadOnlyList<string> conditions, string limit,
        string parameterPrefix = "tql", DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(dialect);
        if (!query.Supports(type))
        {
            throw new ArgumentException($"{query.Function.ToString().ToLowerInvariant()}() doesn't apply to a {type.ToString().ToLowerInvariant()} metric.", nameof(query));
        }

        var context = new Context(dialect, parameterPrefix, TqlTarget.Metrics, null, now ?? DateTimeOffset.UtcNow);
        var keys = query.GroupBy.Select((g, i) => $"{context.GroupKey(g)} AS g{i}").ToList();
        var where = new List<string>(conditions)
        {
            $"name = {context.BindValue(query.Metric, SqlType.String)}",
            $"type = {context.BindValue(type.ToString(), SqlType.String)}",
        };
        if (query.Where is not null)
        {
            var filter = new StringBuilder();
            context.Write(query.Where, filter);
            where.Add(filter.ToString());
        }

        var groups = Enumerable.Range(0, keys.Count).Select(i => $"g{i}").ToList();
        var (sql, shape) = (query.Function, type) switch
        {
            (MetricFunction.Last, _) => (Last(dialect, source, keys, groups, where), MetricRawShape.Value),
            (MetricFunction.Min or MetricFunction.Max, MetricType.Histogram) =>
                (Plain(source, keys, groups, where, $"{query.Function.ToString().ToLowerInvariant()}(hist_{query.Function.ToString().ToLowerInvariant()}) AS r0"), MetricRawShape.Value),
            (MetricFunction.Avg or MetricFunction.Min or MetricFunction.Max or MetricFunction.Sum, _) when type != MetricType.Histogram =>
                (Plain(source, keys, groups, where, $"{query.Function.ToString().ToLowerInvariant()}(value) AS r0"), MetricRawShape.Value),
            (MetricFunction.Count, _) when type != MetricType.Histogram => (Plain(source, keys, groups, where, "count(value) AS r0"), MetricRawShape.Value),
            _ => Windowed(dialect, query.Function, type, source, keys, groups, where),
        };

        var time = query.GroupBy.Select((g, i) => (g, i)).Where(k => k.g is TimeBucket).Select(k => $"g{k.i} ASC");
        var order = time.Concat(query.GroupBy.Select((g, i) => (g, i)).Where(k => k.g is not TimeBucket).Select(k => $"g{k.i} ASC NULLS LAST")).ToList();
        if (shape == MetricRawShape.Buckets)
        {
            order.Add("r1 ASC");
        }

        var statement = new StringBuilder(sql);
        if (order.Count > 0)
        {
            statement.Append(" ORDER BY ").AppendJoin(", ", order);
        }

        statement.Append(" LIMIT ").Append(limit);
        return new MetricStatement(statement.ToString(), context.Parameters, shape);
    }

    private static string GroupBy(IReadOnlyList<string> groups, params string[] more) =>
        groups.Count + more.Length == 0 ? "" : " GROUP BY " + string.Join(", ", groups.Concat(more));

    private static string Where(IReadOnlyList<string> where) => " WHERE " + string.Join(" AND ", where);

    private static string Select(IReadOnlyList<string> columns, string aggregates) =>
        string.Join(", ", columns.Append(aggregates));

    private static string Plain(string source, IReadOnlyList<string> keys, IReadOnlyList<string> groups, IReadOnlyList<string> where, string aggregate) =>
        $"SELECT {Select(keys, aggregate)} FROM {source}{Where(where)}{GroupBy(groups)}";

    // Each series' latest value in the group (by time, then ingest time), added up over the series.
    private static string Last(ISqlDialect dialect, string source, IReadOnlyList<string> keys, IReadOnlyList<string> groups, IReadOnlyList<string> where) =>
        $"SELECT {Select(groups, "sum(m_last) AS r0")} FROM ("
        + $"SELECT {Select(keys, $"series_id AS m_series, {dialect.FirstValue("value", "(timestamp, ingested_at)", last: true)} AS m_last")} "
        + $"FROM {source}{Where(where)}{GroupBy(groups, "m_series")}"
        + $"){GroupBy(groups)}";

    // Increases from each series' consecutive points: the inner query reads each point with the series' previous one
    // (aliases m_*, which no column of the source has), the outer one adds up what the function needs.
    private static (string Sql, MetricRawShape Shape) Windowed(
        ISqlDialect dialect, MetricFunction function, MetricType type, string source, IReadOnlyList<string> keys, IReadOnlyList<string> groups,
        IReadOnlyList<string> where)
    {
        const string Partition = "series_id";
        const string Order = "timestamp, ingested_at";
        string Previous(string column) => dialect.Previous(column, Partition, Order);
        var columns = new List<string>(keys)
        {
            $"row_number() OVER (PARTITION BY {Partition} ORDER BY {Order}) AS m_rn",
            "temporality AS m_temp",
            "start_time AS m_st",
            $"{Previous("start_time")} AS m_pst",
        };

        // A delta point is its own increase; a cumulative one is the difference from the previous point, or its value
        // after a reset; the first point in the range has none.
        string Delta(string current, string previous, string reset, string first = "NULL") =>
            $"CASE WHEN m_temp <> 'Cumulative' THEN {current} WHEN m_rn = 1 THEN {first} WHEN {reset} THEN {current} ELSE {previous} END";

        string aggregates;
        MetricRawShape shape;
        if (type != MetricType.Histogram)
        {
            columns.AddRange(["value AS m_v", $"{Previous("value")} AS m_pv", "monotonic AS m_mono"]);
            aggregates = $"sum({Delta("m_v", "m_v - m_pv", "m_st <> m_pst OR (m_mono AND m_v < m_pv)")}) AS r0";
            shape = function == MetricFunction.Rate ? MetricRawShape.PerSecond : MetricRawShape.Value;
        }
        else
        {
            columns.AddRange([
                "hist_count AS m_c", $"{Previous("hist_count")} AS m_pc",
                "hist_sum AS m_s", $"{Previous("hist_sum")} AS m_ps",
                "bounds AS m_b", $"{Previous("bounds")} AS m_pb",
            ]);
            const string Reset = "m_st <> m_pst OR m_c < m_pc OR m_b <> m_pb";
            var count = $"sum({Delta("m_c", "m_c - m_pc", Reset)})";
            var sum = $"sum({Delta("m_s", "m_s - m_ps", Reset)})";
            (aggregates, shape) = function switch
            {
                MetricFunction.Sum => ($"{sum} AS r0", MetricRawShape.Value),
                MetricFunction.Avg => ($"{sum} AS r0, {count} AS r1", MetricRawShape.Ratio),
                MetricFunction.Rate => ($"{count} AS r0", MetricRawShape.PerSecond),
                MetricFunction.Percentile => (string.Empty, MetricRawShape.Buckets),
                _ => ($"{count} AS r0", MetricRawShape.Value), // count, increase
            };

            if (shape == MetricRawShape.Buckets)
            {
                columns.AddRange(["bucket_counts AS m_bc", $"{Previous("bucket_counts")} AS m_pbc", "hist_min AS m_min", "hist_max AS m_max"]);
                // A first point's increase is no count at all: zeros, as an array can't be NULL on every backend.
                var buckets = Delta("m_bc", dialect.SubtractArrays("m_bc", "m_pbc"), Reset, first: dialect.SubtractArrays("m_bc", "m_bc"));
                aggregates = $"{dialect.SumArrays(buckets)} AS r0, m_b AS r1, min(m_min) AS r2, max(m_max) AS r3";
            }
        }

        var inner = $"SELECT {string.Join(", ", columns)} FROM {source}{Where(where)}";
        var outerGroups = shape == MetricRawShape.Buckets ? GroupBy(groups, "m_b") : GroupBy(groups);
        return ($"SELECT {Select(groups, aggregates)} FROM ({inner}){outerGroups}", shape);
    }
}
