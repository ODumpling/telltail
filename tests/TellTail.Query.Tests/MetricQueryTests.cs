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
    [InlineData("select count(*)")]
    [InlineData("@Level = 'Error'")]
    public void Only_metric_queries_are_metric_queries(string tql) => Assert.False(TqlParser.IsMetric(tql));

    [Fact]
    public void A_filter_on_an_attribute_called_metric_is_still_a_filter() =>
        Assert.Equal("(metric = 1)", TqlParser.Parse("metric = 1").ToString());

    [Theory]
    [InlineData("metric median(x)", "median")]
    [InlineData("metric rate()", "Name the metric")]
    [InlineData("metric rate(x, 5)", "Unexpected ','")]
    [InlineData("metric percentile(x, 101)", "The percentile is a number from 0 to 100")]
    [InlineData("metric rate(x) group by @Service having rate(x) > 1", "Metric queries end after group by")]
    [InlineData("metric rate(x) limit 5", "Metric queries end after group by")]
    [InlineData("metric rate(x) where @Level = 'Error'", "@Level")]
    [InlineData("metric rate(x) where @Duration > 5", "@Duration")]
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

    [Fact]
    public void Increases_come_from_each_series_consecutive_points_on_duckdb()
    {
        var result = SqlTranslator.TranslateMetric(
            TqlParser.ParseMetric("metric increase(requests) where route = '/a' group by time(1m), @Service"),
            MetricType.Sum, DuckDbDialect.Instance, "metric_points", ["timestamp >= $from"], "$limit");

        Assert.StartsWith(
            "SELECT g0, g1, sum(CASE WHEN m_temp <> 'Cumulative' THEN m_v WHEN m_rn = 1 THEN NULL "
            + "WHEN m_st <> m_pst OR (m_mono AND m_v < m_pv) THEN m_v ELSE m_v - m_pv END) AS r0 FROM (SELECT ",
            result.Sql);
        Assert.Contains("lag(value) OVER (PARTITION BY series_id ORDER BY timestamp, ingested_at) AS m_pv", result.Sql, StringComparison.Ordinal);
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
            "SELECT g0, sumForEach(CASE WHEN m_temp <> 'Cumulative' THEN m_bc WHEN m_rn = 1 THEN arrayMap(tql_i -> m_bc[tql_i] - m_bc[tql_i], arrayEnumerate(m_bc)) "
            + "WHEN m_st <> m_pst OR m_c < m_pc OR m_b <> m_pb THEN m_bc ELSE arrayMap(tql_i -> m_bc[tql_i] - m_pbc[tql_i], arrayEnumerate(m_bc)) END) AS r0, "
            + "m_b AS r1, min(m_min) AS r2, max(m_max) AS r3 FROM (SELECT ",
            result.Sql);
        Assert.Contains(
            "lagInFrame(bucket_counts, 1) OVER (PARTITION BY series_id ORDER BY timestamp, ingested_at ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS m_pbc",
            result.Sql,
            StringComparison.Ordinal);
        Assert.EndsWith(" GROUP BY g0, m_b ORDER BY g0 ASC NULLS LAST, r1 ASC LIMIT {limit:UInt32}", result.Sql);
        Assert.Equal(MetricRawShape.Buckets, result.Shape);
    }

    [Fact]
    public void Last_adds_up_each_series_latest_value()
    {
        var result = SqlTranslator.TranslateMetric(
            TqlParser.ParseMetric("metric last(cpu)"), MetricType.Gauge, ClickHouseDialect.Instance, "metric_points", [], "{limit:UInt32}");

        Assert.Equal(
            "SELECT sum(m_last) AS r0 FROM (SELECT series_id AS m_series, argMaxIf(toNullable(value), (timestamp, ingested_at), value IS NOT NULL) AS m_last "
            + "FROM metric_points WHERE name = {tql0:String} AND type = {tql1:String} GROUP BY m_series) LIMIT {limit:UInt32}",
            result.Sql);
    }

    [Fact]
    public void Histogram_averages_divide_the_sum_by_the_count()
    {
        var result = SqlTranslator.TranslateMetric(
            TqlParser.ParseMetric("metric avg(latency)"), MetricType.Histogram, DuckDbDialect.Instance, "metric_points", [], "$limit");

        Assert.StartsWith("SELECT sum(CASE WHEN m_temp <> 'Cumulative' THEN m_s ", result.Sql);
        Assert.Contains(" ELSE m_c - m_pc END) AS r1 FROM (", result.Sql, StringComparison.Ordinal);
        Assert.Equal(MetricRawShape.Ratio, result.Shape);
    }
}
