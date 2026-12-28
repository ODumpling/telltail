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

/// <summary>
/// Where a metric query's range starts, for <see cref="SqlTranslator.TranslateMetric"/>: <paramref name="Condition"/>
/// keeps the points at or after the start (e.g. <c>timestamp &gt;= $from</c>). <paramref name="Baseline"/>, a condition
/// that starts earlier (e.g. <c>timestamp &gt;= $baseline</c>), keeps the points a query of increases reads too: a
/// cumulative series' last point before the start is the baseline of its first increase in the range, and isn't
/// counted otherwise. Null reads none (a series' first point in the range is then its baseline).
/// <paramref name="ReadFrom"/> is where reading starts (<paramref name="Baseline"/>'s time, else the range's start): a
/// cumulative series whose first point read has a known start time (after the epoch) at or after it, and before the
/// point's own time, started after it with no point before: all of that point is growth since the series' start, so it
/// counts in full, as an increase from a baseline read there would. Null treats every series as started before it.
/// </summary>
public sealed record MetricRangeStart(string Condition, string? Baseline = null, DateTimeOffset? ReadFrom = null);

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
    /// Increases (and so rates, and every histogram aggregate but min and max; see <see cref="MetricQuery.UsesIncreases"/>)
    /// come from each series' consecutive points (<c>series_id</c>, in time order): a delta point is its own increase; a
    /// cumulative one is the difference from the series' previous point, or its whole value after a reset (another start
    /// time, a smaller count, other bucket bounds, or a monotonic sum that went down). A series' first point in the range
    /// takes the difference from its last point before it, when <paramref name="start"/> reads one
    /// (<see cref="MetricRangeStart.Baseline"/>); without one, it counts in full when the series started after reading
    /// starts (<see cref="MetricRangeStart.ReadFrom"/>), else it only sets the baseline. A cumulative point whose start
    /// time is at (or after) its own time is a reset with an unknown start (the OpenTelemetry data model): wherever it
    /// is, it only sets the baseline.
    /// </remarks>
    /// <param name="conditions">Extra SQL conditions (e.g. the range's end); their parameters are the caller's.</param>
    /// <param name="limit">Placeholder (or number) for the row limit.</param>
    /// <param name="start">Where the range starts (its parameters are the caller's); null for no start.</param>
    /// <exception cref="ArgumentException">The query's function doesn't apply to <paramref name="type"/>.</exception>
    public static MetricStatement TranslateMetric(
        MetricQuery query, MetricType type, ISqlDialect dialect, string source, IReadOnlyList<string> conditions, string limit,
        string parameterPrefix = "tql", DateTimeOffset? now = null, MetricRangeStart? start = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(dialect);
        if (!query.Supports(type))
        {
            throw new ArgumentException($"{query.Function.ToString().ToLowerInvariant()}() doesn't apply to a {type.ToString().ToLowerInvariant()} metric.", nameof(query));
        }

        var context = new Context(dialect, parameterPrefix, TqlTarget.Metrics, null, now ?? DateTimeOffset.UtcNow);
        var keys = query.GroupBy.Select((g, i) => $"{context.GroupKey(g)} AS g{i}").ToList();
        var increases = query.UsesIncreases(type);
        // A query of increases reads from the baseline's start, and counts only the points from the range's start.
        var inRange = increases && start is { Baseline: not null } ? start.Condition : null;
        // A series whose (known) start time is after reading starts, and before its first point, started there: all of
        // that point is growth since (as an increase from a baseline read there would be).
        var started = increases && start is { ReadFrom: { } readFrom }
            ? $"m_st >= {context.BindValue(readFrom, SqlType.Timestamp)} AND m_st > {context.BindValue(DateTimeOffset.UnixEpoch, SqlType.Timestamp)} AND m_st < m_ts"
            : null;
        var where = new List<string>(conditions);
        if (start is not null)
        {
            where.Add(inRange is null ? start.Condition : start.Baseline!);
        }

        where.Add($"name = {context.BindValue(query.Metric, SqlType.String)}");
        where.Add($"type = {context.BindValue(type.ToString(), SqlType.String)}");
        if (query.Where is not null)
        {
            var filter = new StringBuilder();
            context.Write(query.Where, filter);
            where.Add(filter.ToString());
        }

        var groups = Enumerable.Range(0, keys.Count).Select(i => $"g{i}").ToList();
        var (sql, shape) = (query.Function, type) switch
        {
            _ when increases => Windowed(dialect, query.Function, type, source, keys, groups, where, inRange, started, SplitsSeries(query.Where)),
            (MetricFunction.Last, _) => (Last(dialect, source, keys, groups, where), MetricRawShape.Value),
            (MetricFunction.Min or MetricFunction.Max, MetricType.Histogram) =>
                (Plain(source, keys, groups, where, $"{query.Function.ToString().ToLowerInvariant()}(hist_{query.Function.ToString().ToLowerInvariant()}) AS r0"), MetricRawShape.Value),
            (MetricFunction.Count, _) => (Plain(source, keys, groups, where, "count(value) AS r0"), MetricRawShape.Value),
            _ => (Plain(source, keys, groups, where, $"{query.Function.ToString().ToLowerInvariant()}(value) AS r0"), MetricRawShape.Value),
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

    // Each series' latest value in the group (by time, then ingest time, then start time, then the larger value, NaN
    // above every number: as the windows below order a series' points, where both stores sort NaN last), added up over
    // the series. IsNaN comes before the value to make that order explicit rather than leave it to each store's
    // comparison of tuples (both already put NaN above every number), so the two stores agree by construction.
    private static string Last(ISqlDialect dialect, string source, IReadOnlyList<string> keys, IReadOnlyList<string> groups, IReadOnlyList<string> where) =>
        $"SELECT {Select(groups, "sum(m_last) AS r0")} FROM ("
        + $"SELECT {Select(keys, $"series_id AS m_series, {dialect.FirstValue("value", $"(timestamp, ingested_at, start_time, {dialect.IsNaN("value")}, value)", last: true, "m_value")} AS m_last")} "
        + $"FROM {source}{Where(where)}{GroupBy(groups, "m_series")}"
        + $"){GroupBy(groups)}";

    // Increases from each series' consecutive points: the inner query reads each point with the series' previous one
    // (aliases m_*, which no column of the source has), the outer one adds up what the function needs. With inRange,
    // the inner query also reads the points before the range (baselines), which the outer one leaves out. A series'
    // first point read counts in full when started (a condition) says the series started after reading starts.
    // row_number() ignores its frame: it takes ISqlDialect.PreviousFrame so that, on ClickHouse, it is one window with
    // the previous values' (one pass over the sorted points), whose frame lets it release the rows before it.
    // A series' points at one time are in ingest order; those ingested together too are in order of start time, then
    // value (a histogram's count, sum, bounds, then bucket counts), smaller first, as a counter's would be (#320): any order
    // is a guess, but one guess on every store, so a query's result doesn't hang on the order the rows were read in.
    // Arrays compare element by element on both (a prefix first).
    // Whether a filter reads what one series id can be stored with more than one of (SeriesId hashes the resource and
    // attributes as stored, but service and environment are taken from the resource as sent, then redacted on their own).
    private static bool SplitsSeries(Predicate? where) =>
        where is not null && where.Properties().Any(r => r.Property is BuiltInProperty { Field: BuiltIn.Service or BuiltIn.Environment });

    private static (string Sql, MetricRawShape Shape) Windowed(
        ISqlDialect dialect, MetricFunction function, MetricType type, string source, IReadOnlyList<string> keys, IReadOnlyList<string> groups,
        IReadOnlyList<string> where, string? inRange, string? started, bool splits)
    {
        // With a filter on service or environment, they partition too: redaction re-derives them from a series' resource,
        // so one series id can be stored with more than one (a dropped deployment.environment.name, a kept
        // deployment.environment). The filter (an access policy's) then keeps or drops whole partitions, never a point whose
        // increase reads one it can't see. Without one, series_id alone, the prefix of ClickHouse's sort key (name,
        // series_id, timestamp): a series' points are read in order, not sorted.
        var partition = splits ? "series_id, service, environment" : "series_id";
        var order = type == MetricType.Histogram
            ? "timestamp, ingested_at, start_time, hist_count, hist_sum, bounds, bucket_counts"
            : "timestamp, ingested_at, start_time, value";
        string Previous(string column) => dialect.Previous(column, partition, order);
        var columns = new List<string>(keys)
        {
            $"row_number() OVER (PARTITION BY {partition} ORDER BY {order} {ISqlDialect.PreviousFrame}) AS m_rn",
            "temporality AS m_temp",
            "timestamp AS m_ts",
            "start_time AS m_st",
            $"{Previous("start_time")} AS m_pst",
        };
        if (inRange is not null)
        {
            columns.Add($"({inRange}) AS m_in");
        }

        // A delta point is its own increase; a cumulative one is the difference from the previous point, or its value
        // after a reset; the first point read has none, unless the series started after reading starts. A zero-width
        // cumulative point (start time = its time) is a reset with an unknown start: only a baseline. Ingest stores a
        // start time after the point's time as unknown (the epoch), so >= only matches = on stored data: it's a guard.
        string Delta(string current, string previous, string reset, string first = "NULL") =>
            $"CASE WHEN m_temp <> 'Cumulative' THEN {current} WHEN m_st >= m_ts THEN {first} "
            + (started is null ? "" : $"WHEN m_rn = 1 AND {started} THEN {current} ")
            + $"WHEN m_rn = 1 THEN {first} WHEN {reset} THEN {current} ELSE {previous} END";

        string Points() => inRange is null
            ? $"(SELECT {string.Join(", ", columns)} FROM {source}{Where(where)})"
            : $"(SELECT * FROM (SELECT {string.Join(", ", columns)} FROM {source}{Where(where)}) WHERE m_in)";

        if (type != MetricType.Histogram)
        {
            columns.AddRange(["value AS m_v", $"{Previous("value")} AS m_pv", "monotonic AS m_mono"]);
            var increase = $"sum({Delta("m_v", "m_v - m_pv", "m_st <> m_pst OR (m_mono AND m_v < m_pv)")}) AS r0";
            return ($"SELECT {Select(groups, increase)} FROM {Points()}{GroupBy(groups)}",
                function == MetricFunction.Rate ? MetricRawShape.PerSecond : MetricRawShape.Value);
        }

        columns.AddRange([
            "hist_count AS m_c", $"{Previous("hist_count")} AS m_pc",
            "hist_sum AS m_s", $"{Previous("hist_sum")} AS m_ps",
            "bounds AS m_b", $"{Previous("bounds")} AS m_pb",
        ]);
        const string Reset = "m_st <> m_pst OR m_c < m_pc OR m_b <> m_pb";
        if (function == MetricFunction.Percentile)
        {
            // Per group and bounds, the bucket counts' increases added up (by the dialect, without holding every point's
            // array), and the extremes. A first point's increase is no count at all: zeros, as an array can't be NULL on
            // every backend.
            columns.AddRange(["bucket_counts AS m_bc", $"{Previous("bucket_counts")} AS m_pbc", "hist_min AS m_min", "hist_max AS m_max"]);
            var buckets = Delta("m_bc", dialect.SubtractArrays("m_bc", "m_pbc"), Reset, first: dialect.SubtractArrays("m_bc", "m_bc"));
            var summed = dialect.SumArrays(Points(), groups, "m_b", buckets, "m_min", "m_max");
            return ($"SELECT {Select(groups, "tql_sum AS r0, m_b AS r1, tql_min AS r2, tql_max AS r3")} FROM ({summed})", MetricRawShape.Buckets);
        }

        // Counts are added up as doubles: a 64-bit sum (ClickHouse's sum of Int64) would wrap.
        var count = $"sum({dialect.Double(Delta("m_c", "m_c - m_pc", Reset))})";
        var sum = $"sum({Delta("m_s", "m_s - m_ps", Reset)})";
        var (aggregates, shape) = function switch
        {
            MetricFunction.Sum => ($"{sum} AS r0", MetricRawShape.Value),
            MetricFunction.Avg => ($"{sum} AS r0, {count} AS r1", MetricRawShape.Ratio),
            MetricFunction.Rate => ($"{count} AS r0", MetricRawShape.PerSecond),
            _ => ($"{count} AS r0", MetricRawShape.Value), // count, increase
        };
        return ($"SELECT {Select(groups, aggregates)} FROM {Points()}{GroupBy(groups)}", shape);
    }
}
