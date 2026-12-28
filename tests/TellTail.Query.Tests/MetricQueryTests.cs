using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>Metric queries: <c>metric rate(http.server.requests) where ... group by ...</c>, parsed and translated.</summary>
public sealed class MetricQueryTests
{
    [Theory]
    [InlineData("metric rate(http.server.requests)", "metric rate(http.server.requests)")]
    [InlineData("METRIC Increase(requests) WHERE route = '/a' GROUP BY time(1m), @Service",
        "metric increase(requests) where (route = '/a') group by time(1m), @Service")]
    [InlineData("metric percentile(http.server.request.duration, 99.5) group by @Resource.host.name",
        "metric percentile(http.server.request.duration, 99.5) group by @Resource.host.name")]
    [InlineData("metric avg('queue-depth') where @Name = 'x'", "metric avg('queue-depth') where (@Name = 'x')")]
    [InlineData("metric last(cpu) where @Environment = 'prod' and host in ['a', 'b']",
        "metric last(cpu) where ((@Environment = 'prod') and (host in ['a', 'b']))")]
    [InlineData("metric count(`2xx`)", "metric count('2xx')")]
    public void Parses_to_canonical_text(string tql, string canonical)
    {
        Assert.Equal(canonical, TqlParser.ParseMetric(tql).ToString());
        Assert.Equal(canonical, TqlParser.ParseMetric(canonical).ToString());
        Assert.True(TqlParser.IsMetric(tql));
    }

    [Theory]
    [InlineData("metric")]
    [InlineData("metric = 1")]
    [InlineData("metric(x)")]
    [InlineData("metric like ('x')")]
    [InlineData("metric CI_CONTAINS ('x')")]
    [InlineData("metric matches ('x')")]
    [InlineData("metric in ('x')")]
    [InlineData("select count(*)")]
    [InlineData("@Level = 'Error'")]
    public void Only_metric_queries_are_metric_queries(string tql) => Assert.False(TqlParser.IsMetric(tql));

    [Fact]
    public void A_filter_on_an_attribute_called_metric_is_still_a_filter()
    {
        Assert.Equal("(metric = 1)", TqlParser.Parse("metric = 1").ToString());
        Assert.Equal("(metric like 'x')", TqlParser.Parse("metric like ('x')").ToString());
    }

    [Theory]
    [InlineData("metric median(x)", "median")]
    [InlineData("metric rate()", "Name the metric")]
    [InlineData("metric rate(x, 5)", "Unexpected ','")]
    [InlineData("metric percentile(x, 101)", "The percentile is a number from 0 to 100")]
    [InlineData("metric rate(x) group by @Service having rate(x) > 1", "Metric queries end after group by")]
    [InlineData("metric rate(x) limit 5", "Metric queries end after group by")]
    [InlineData("metric rate(x) where @Level = 'Error'", "@Level")]
    [InlineData("metric rate(x) where @Duration > 5", "@Duration")]
    [InlineData("metric rate(x) where @ErrorGroup = '0123456789abcdef'", "@ErrorGroup")]
    [InlineData("metric rate(x) group by @ErrorGroup", "@ErrorGroup")]
    [InlineData("metric rate(x) where @Pattern = '0123456789abcdef'", "@Pattern")]
    [InlineData("metric rate(x) group by @Pattern", "@Pattern")]
    [InlineData("metric rate(x) group by time(1m), time(5m)", "time")]
    public void Invalid_metric_queries_say_why(string tql, string message) =>
        Assert.Contains(message, Assert.Throws<TqlException>(() => TqlParser.ParseMetric(tql)).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData(MetricFunction.Rate, MetricType.Gauge, false)]
    [InlineData(MetricFunction.Increase, MetricType.Sum, true)]
    [InlineData(MetricFunction.Percentile, MetricType.Sum, false)]
    [InlineData(MetricFunction.Percentile, MetricType.Histogram, true)]
    [InlineData(MetricFunction.Last, MetricType.Histogram, false)]
    [InlineData(MetricFunction.Avg, MetricType.Histogram, true)]
    public void Functions_apply_to_some_types(MetricFunction function, MetricType type, bool supported) =>
        Assert.Equal(supported, (TqlParser.ParseMetric("metric avg(x)") with { Function = function, Percentile = 50 }).Supports(type));

    [Fact]
    public void Columns_are_the_groups_then_the_aggregate()
    {
        var query = TqlParser.ParseMetric("metric rate(requests) group by time(1m), route");

        Assert.Equal(
            [("time(1m)", ColumnType.Time), ("route", ColumnType.Json), ("rate(requests)", ColumnType.Number)],
            query.Columns.Select(c => (c.Name, c.Type)));
    }

    [Fact]
    public void A_function_that_doesnt_apply_is_refused_by_the_translator() =>
        Assert.Throws<ArgumentException>(() => SqlTranslator.TranslateMetric(
            TqlParser.ParseMetric("metric rate(cpu)"), MetricType.Gauge, DuckDbDialect.Instance, "metric_points", [], "$limit"));

    // A filter on service or environment partitions by them too (redaction can store one series id with more than one):
    // it keeps or drops whole partitions. Without one, series_id alone, read in ClickHouse's sort order (council r2).
    [Theory]
    [InlineData("metric increase(requests) where @Environment = 'prod'", "series_id, service, environment")]
    [InlineData("metric rate(requests) where not (@Service in ['api'])", "series_id, service, environment")]
    [InlineData("metric increase(requests) where @Resource.region = 'eu' group by @Service", "series_id")]
    [InlineData("metric increase(requests)", "series_id")]
    public void Increases_partition_by_service_and_environment_only_when_filtered_on_them(string query, string partition)
    {
        var result = SqlTranslator.TranslateMetric(
            TqlParser.ParseMetric(query), MetricType.Sum, ClickHouseDialect.Instance, "metric_points", [], "{limit:UInt32}");

        Assert.Contains($"row_number() OVER (PARTITION BY {partition} ORDER BY ", result.Sql, StringComparison.Ordinal);
        Assert.Contains($"lagInFrame(value, 1) OVER (PARTITION BY {partition} ORDER BY ", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Increases_come_from_each_series_consecutive_points_on_duckdb()
    {
        var result = SqlTranslator.TranslateMetric(
            TqlParser.ParseMetric("metric increase(requests) where route = '/a' group by time(1m), @Service"),
            MetricType.Sum, DuckDbDialect.Instance, "metric_points", ["timestamp >= $from"], "$limit");

        Assert.StartsWith(
            "SELECT g0, g1, sum(CASE WHEN m_temp <> 'Cumulative' THEN m_v WHEN m_st >= m_ts THEN NULL WHEN m_rn = 1 THEN NULL "
            + "WHEN m_st <> m_pst OR (m_mono AND m_v < m_pv) THEN m_v ELSE m_v - m_pv END) AS r0 FROM (SELECT ",
            result.Sql);
        Assert.Contains("lag(value) OVER (PARTITION BY series_id ORDER BY timestamp, ingested_at, start_time, value) AS m_pv", result.Sql, StringComparison.Ordinal);
        Assert.Contains(" FROM metric_points WHERE timestamp >= $from AND name = $tql1 AND type = $tql2 AND ", result.Sql, StringComparison.Ordinal);
        Assert.EndsWith(" GROUP BY g0, g1 ORDER BY g0 ASC, g1 ASC NULLS LAST LIMIT $limit", result.Sql);
        Assert.Equal([60000L, "requests", "Sum", "/route", "/a"], result.Parameters.Select(p => p.Value));
        Assert.Equal(MetricRawShape.Value, result.Shape);
    }

    [Fact]
    public void Percentiles_sum_bucket_increases_per_bounds_on_clickhouse()
    {
        var result = SqlTranslator.TranslateMetric(
            TqlParser.ParseMetric("metric percentile(latency, 95) group by @Resource.host.name"),
            MetricType.Histogram, ClickHouseDialect.Instance, "metric_points", [], "{limit:UInt32}");

        Assert.StartsWith(
            "SELECT g0, tql_sum AS r0, m_b AS r1, tql_min AS r2, tql_max AS r3 FROM (SELECT g0, m_b, sumForEach(arrayMap(tql_x -> toFloat64(tql_x), "
            + "CASE WHEN m_temp <> 'Cumulative' THEN m_bc WHEN m_st >= m_ts THEN arrayMap(tql_i -> m_bc[tql_i] - m_bc[tql_i], arrayEnumerate(m_bc)) "
            + "WHEN m_rn = 1 THEN arrayMap(tql_i -> m_bc[tql_i] - m_bc[tql_i], arrayEnumerate(m_bc)) "
            + "WHEN m_st <> m_pst OR m_c < m_pc OR m_b <> m_pb THEN m_bc ELSE arrayMap(tql_i -> m_bc[tql_i] - m_pbc[tql_i], arrayEnumerate(m_bc)) END)) AS tql_sum, "
            + "min(m_min) AS tql_min, max(m_max) AS tql_max FROM (SELECT ",
            result.Sql);
        Assert.Contains(
            "lagInFrame(bucket_counts, 1) OVER (PARTITION BY series_id ORDER BY timestamp, ingested_at, start_time, hist_count, hist_sum, bounds, bucket_counts ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) AS m_pbc",
            result.Sql,
            StringComparison.Ordinal);
        // The row numbers in the same window (the same frame), which holds a series' previous point and no more (#320).
        Assert.Contains(
            "row_number() OVER (PARTITION BY series_id ORDER BY timestamp, ingested_at, start_time, hist_count, hist_sum, bounds, bucket_counts ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) AS m_rn",
            result.Sql,
            StringComparison.Ordinal);
        Assert.EndsWith(" GROUP BY g0, m_b) ORDER BY g0 ASC NULLS LAST, r1 ASC LIMIT {limit:UInt32}", result.Sql);
        Assert.Equal(MetricRawShape.Buckets, result.Shape);
    }

    [Fact]
    public void Percentiles_sum_bucket_increases_per_position_on_duckdb()
    {
        var result = SqlTranslator.TranslateMetric(
            TqlParser.ParseMetric("metric percentile(latency, 95)"), MetricType.Histogram, DuckDbDialect.Instance, "metric_points", [], "$limit");

        // Unnested with positions and summed per group, bounds and position: memory bounded by groups × buckets, not
        // points. The bounds are numbered per group (tql_id), not unnested, and joined back.
        Assert.StartsWith(
            "SELECT tql_sum AS r0, m_b AS r1, tql_min AS r2, tql_max AS r3 FROM (WITH tql_p AS MATERIALIZED (SELECT m_b, m_min AS tql_lo, m_max AS tql_hi, CASE ",
            result.Sql);
        Assert.Contains(
            " AS tql_a, dense_rank() OVER (ORDER BY m_b) AS tql_id FROM (SELECT ",
            result.Sql,
            StringComparison.Ordinal);
        Assert.EndsWith(
            "SELECT tql_l.m_b, tql_g.tql_sum, tql_l.tql_min, tql_l.tql_max FROM (SELECT tql_id, list(coalesce(tql_s, 0) ORDER BY tql_i) FILTER (WHERE tql_i > 0) AS tql_sum "
            + "FROM (SELECT tql_id, tql_i, CAST(sum(tql_v) AS DOUBLE) AS tql_s FROM (SELECT tql_id, unnest(range(len(tql_a) + 1)) AS tql_i, "
            + "unnest(list_prepend(NULL, tql_a)) AS tql_v FROM tql_p) GROUP BY tql_id, tql_i) GROUP BY tql_id) AS tql_g "
            + "JOIN (SELECT tql_id, any_value(m_b) AS m_b, min(tql_lo) AS tql_min, max(tql_hi) AS tql_max FROM tql_p GROUP BY tql_id) AS tql_l "
            + "ON tql_g.tql_id = tql_l.tql_id) ORDER BY r1 ASC LIMIT $limit",
            result.Sql);
    }

    [Fact]
    public void Grouped_percentiles_number_bounds_per_group_on_duckdb()
    {
        var result = SqlTranslator.TranslateMetric(
            TqlParser.ParseMetric("metric percentile(latency, 95) group by host"), MetricType.Histogram, DuckDbDialect.Instance, "metric_points", [], "$limit");

        Assert.Contains(" dense_rank() OVER (PARTITION BY g0 ORDER BY m_b) AS tql_id ", result.Sql, StringComparison.Ordinal);
        Assert.Contains(
            "SELECT tql_g.g0, tql_l.m_b, tql_g.tql_sum, tql_l.tql_min, tql_l.tql_max FROM (SELECT g0, tql_id, list(",
            result.Sql,
            StringComparison.Ordinal);
        // A NULL group key (no host) joins its own row.
        Assert.EndsWith(
            "FROM tql_p GROUP BY g0, tql_id) AS tql_l ON tql_g.tql_id = tql_l.tql_id AND tql_g.g0 IS NOT DISTINCT FROM tql_l.g0) ORDER BY g0 ASC NULLS LAST, r1 ASC LIMIT $limit",
            result.Sql);
    }

    [Theory]
    [InlineData("metric increase(requests)", true)]
    [InlineData("metric percentile(latency, 50)", true)]
    [InlineData("metric sum(requests)", false)]
    [InlineData("metric last(requests)", false)]
    public void Queries_of_increases_read_baselines_before_the_range(string tql, bool baseline)
    {
        var query = TqlParser.ParseMetric(tql);
        var type = query.Function == MetricFunction.Percentile ? MetricType.Histogram : MetricType.Sum;

        var result = SqlTranslator.TranslateMetric(
            query, type, DuckDbDialect.Instance, "metric_points", ["timestamp < $to"], "$limit",
            start: new MetricRangeStart("timestamp >= $from", "timestamp >= $baseline"));

        Assert.Equal(baseline, query.UsesIncreases(type));
        if (baseline)
        {
            // Read from the baseline's start; counted from the range's.
            Assert.Contains(" FROM metric_points WHERE timestamp < $to AND timestamp >= $baseline AND name = ", result.Sql, StringComparison.Ordinal);
            Assert.Contains(", (timestamp >= $from) AS m_in, ", result.Sql, StringComparison.Ordinal);
            Assert.Contains(") WHERE m_in)", result.Sql, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains(" WHERE timestamp < $to AND timestamp >= $from AND name = ", result.Sql, StringComparison.Ordinal);
            Assert.DoesNotContain("$baseline", result.Sql, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Last_adds_up_each_series_latest_value()
    {
        var result = SqlTranslator.TranslateMetric(
            TqlParser.ParseMetric("metric last(cpu)"), MetricType.Gauge, ClickHouseDialect.Instance, "metric_points", [], "{limit:UInt32}");

        Assert.Equal(
            "SELECT sum(m_last) AS r0 FROM (SELECT series_id AS m_series, argMaxIf(toNullable(value), (timestamp, ingested_at, start_time, isNaN(value), value), value IS NOT NULL) AS m_last "
            + "FROM metric_points WHERE name = {tql0:String} AND type = {tql1:String} GROUP BY m_series) LIMIT {limit:UInt32}",
            result.Sql);
    }

    [Fact]
    public void Last_on_DuckDB_orders_NaN_above_every_number_as_on_ClickHouse()
    {
        var result = SqlTranslator.TranslateMetric(
            TqlParser.ParseMetric("metric last(cpu)"), MetricType.Gauge, DuckDbDialect.Instance, "metric_points", [], "$limit");

        Assert.Equal(
            "SELECT sum(m_last) AS r0 FROM (SELECT series_id AS m_series, arg_max(value, (timestamp, ingested_at, start_time, isnan(value), value)) AS m_last "
            + "FROM metric_points WHERE name = $tql0 AND type = $tql1 GROUP BY m_series) LIMIT $limit",
            result.Sql);
    }

    [Fact]
    public void Histogram_averages_divide_the_sum_by_the_count()
    {
        var result = SqlTranslator.TranslateMetric(
            TqlParser.ParseMetric("metric avg(latency)"), MetricType.Histogram, DuckDbDialect.Instance, "metric_points", [], "$limit");

        Assert.StartsWith("SELECT sum(CASE WHEN m_temp <> 'Cumulative' THEN m_s ", result.Sql);
        Assert.Contains(" ELSE m_c - m_pc END AS DOUBLE)) AS r1 FROM (", result.Sql, StringComparison.Ordinal);
        Assert.Equal(MetricRawShape.Ratio, result.Shape);
    }

    [Fact]
    public void Histogram_counts_are_added_up_as_doubles_on_clickhouse()
    {
        // ClickHouse's sum of Int64 is Int64, which wraps.
        var result = SqlTranslator.TranslateMetric(
            TqlParser.ParseMetric("metric count(latency)"), MetricType.Histogram, ClickHouseDialect.Instance, "metric_points", [], "{limit:UInt32}");

        Assert.StartsWith("SELECT sum(toFloat64(CASE WHEN m_temp <> 'Cumulative' THEN m_c ", result.Sql);
        Assert.Contains(" ELSE m_c - m_pc END)) AS r0 FROM (", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void A_series_started_after_reading_starts_counts_its_first_point_in_full_unless_zero_width()
    {
        var from = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

        var result = SqlTranslator.TranslateMetric(
            TqlParser.ParseMetric("metric increase(requests)"), MetricType.Sum, DuckDbDialect.Instance, "metric_points", [], "$limit",
            start: new MetricRangeStart("timestamp >= $from", "timestamp >= $baseline", from));

        // Its start time is known (after the epoch), at or after reading starts and before the point; a zero-width point
        // (start time = time) is a reset with an unknown start, only a baseline.
        Assert.Contains(
            "CASE WHEN m_temp <> 'Cumulative' THEN m_v WHEN m_st >= m_ts THEN NULL WHEN m_rn = 1 AND m_st >= $tql0 AND m_st > $tql1 AND m_st < m_ts THEN m_v WHEN m_rn = 1 THEN NULL ",
            result.Sql,
            StringComparison.Ordinal);
        Assert.Equal([from, DateTimeOffset.UnixEpoch], result.Parameters.Take(2).Select(p => p.Value));
    }
}
