using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>Golden tests for storage usage breakdowns: the event size estimate, groups and filters, on both dialects.</summary>
public sealed class UsageTranslatorTests
{
    private const string DuckDbBytes =
        "(36 + CAST(strlen(CAST(level AS VARCHAR)) AS BIGINT) + CAST(strlen(CAST(message_template AS VARCHAR)) AS BIGINT)"
        + " + CAST(strlen(CAST(message AS VARCHAR)) AS BIGINT) + coalesce(CAST(strlen(CAST(exception AS VARCHAR)) AS BIGINT), 0)"
        + " + coalesce(CAST(strlen(CAST(service AS VARCHAR)) AS BIGINT), 0) + coalesce(CAST(strlen(CAST(environment AS VARCHAR)) AS BIGINT), 0)"
        + " + coalesce(CAST(strlen(CAST(trace_id AS VARCHAR)) AS BIGINT), 0) + coalesce(CAST(strlen(CAST(span_id AS VARCHAR)) AS BIGINT), 0)"
        + " + coalesce(CAST(strlen(CAST(error_group AS VARCHAR)) AS BIGINT), 0)"
        + " + coalesce(CAST(strlen(CAST(pattern AS VARCHAR)) AS BIGINT), 0)"
        + " + CAST(strlen(CAST(attributes AS VARCHAR)) AS BIGINT)"
        + " + CAST(coalesce(list_sum(list_transform(map_entries(resource), lambda tql_m: strlen(tql_m.key) + strlen(tql_m.value))), 0) AS BIGINT))";

    private const string ClickHouseBytes =
        "(36 + toInt64(length(level)) + toInt64(length(message_template)) + toInt64(length(message))"
        + " + coalesce(toInt64(length(exception)), 0) + coalesce(toInt64(length(service)), 0) + coalesce(toInt64(length(environment)), 0)"
        + " + coalesce(toInt64(length(trace_id)), 0) + coalesce(toInt64(length(span_id)), 0) + coalesce(toInt64(length(error_group)), 0)"
        + " + coalesce(toInt64(length(pattern)), 0)"
        + " + toInt64(length(attributes))"
        + " + toInt64(arraySum(tql_k -> length(tql_k), mapKeys(resource)) + arraySum(tql_v -> length(tql_v), mapValues(resource))))";

    [Fact]
    public void Event_bytes_count_every_text_column_plus_the_fixed_width_ones()
    {
        Assert.Equal(DuckDbBytes, SqlTranslator.EventBytes(DuckDbDialect.Instance));
        Assert.Equal(ClickHouseBytes, SqlTranslator.EventBytes(ClickHouseDialect.Instance));
    }

    [Fact]
    public void Groups_by_a_column_largest_first_with_totals_before_the_limit()
    {
        var result = SqlTranslator.TranslateUsage(
            UsageGroup.Service, byEvents: false, ClickHouseDialect.Instance, "events", ["timestamp >= {from:DateTime64(9, 'UTC')}"], "{limit:UInt32}");

        Assert.Equal(
            "SELECT u_key, u_events, u_bytes, CAST(sum(u_events) OVER () AS BIGINT) AS u_total_events, CAST(sum(u_bytes) OVER () AS BIGINT) AS u_total_bytes, "
            + "CAST(count(*) OVER () AS BIGINT) AS u_groups FROM (SELECT service AS u_key, CAST(count(*) AS BIGINT) AS u_events, "
            + $"CAST(sum({ClickHouseBytes}) AS BIGINT) AS u_bytes FROM events WHERE timestamp >= {{from:DateTime64(9, 'UTC')}} GROUP BY u_key) AS u "
            + "ORDER BY u_bytes DESC, u_events DESC, u_key ASC NULLS LAST LIMIT {limit:UInt32}",
            result.Sql);
        Assert.Empty(result.Parameters);
    }

    [Fact]
    public void Event_types_are_labeled_with_their_smallest_template_and_rank_by_events()
    {
        var result = SqlTranslator.TranslateUsage(UsageGroup.EventType, byEvents: true, DuckDbDialect.Instance, "events", [], "$limit");

        Assert.Equal(
            "SELECT u_key, u_events, u_bytes, CAST(sum(u_events) OVER () AS BIGINT) AS u_total_events, CAST(sum(u_bytes) OVER () AS BIGINT) AS u_total_bytes, "
            + "CAST(count(*) OVER () AS BIGINT) AS u_groups, u_label FROM (SELECT template_hash AS u_key, CAST(count(*) AS BIGINT) AS u_events, "
            + $"CAST(sum({DuckDbBytes}) AS BIGINT) AS u_bytes, min(message_template) AS u_label FROM events GROUP BY u_key) AS u "
            + "ORDER BY u_events DESC, u_bytes DESC, u_key ASC NULLS LAST LIMIT $limit",
            result.Sql);
    }

    [Fact]
    public void Time_buckets_bind_their_width_and_come_oldest_first()
    {
        var duckDb = SqlTranslator.TranslateUsage(UsageGroup.Time, false, DuckDbDialect.Instance, "events", [], "$limit", TimeSpan.FromMinutes(5));
        var clickHouse = SqlTranslator.TranslateUsage(UsageGroup.Time, false, ClickHouseDialect.Instance, "events", [], "{limit:UInt32}", TimeSpan.FromMinutes(5));

        Assert.Contains("FROM (SELECT time_bucket(to_milliseconds($tql0), timestamp, TIMESTAMPTZ '1970-01-01 00:00:00+00') AS u_key,", duckDb.Sql, StringComparison.Ordinal);
        Assert.Contains("FROM (SELECT toStartOfInterval(timestamp, toIntervalMillisecond({tql0:Int64})) AS u_key,", clickHouse.Sql, StringComparison.Ordinal);
        Assert.EndsWith(" ORDER BY u_key ASC LIMIT $limit", duckDb.Sql, StringComparison.Ordinal);
        Assert.Equal([300_000L], duckDb.Parameters.Select(p => p.Value));
        Assert.Equal([300_000L], clickHouse.Parameters.Select(p => p.Value));
        Assert.Throws<ArgumentNullException>(() => SqlTranslator.TranslateUsage(UsageGroup.Time, false, DuckDbDialect.Instance, "events", [], "$limit"));
        Assert.Throws<ArgumentOutOfRangeException>(() => SqlTranslator.TranslateUsage(UsageGroup.Filter, false, DuckDbDialect.Instance, "events", [], "$limit"));
    }

    [Fact]
    public void Count_only_breakdowns_read_no_text_for_bytes()
    {
        var duckDb = SqlTranslator.TranslateUsage(
            UsageGroup.Time, false, DuckDbDialect.Instance, "events", [], "$limit", TimeSpan.FromMinutes(5), includeBytes: false);
        var clickHouse = SqlTranslator.TranslateUsage(
            UsageGroup.EventType, true, ClickHouseDialect.Instance, "events", [], "{limit:UInt32}", includeBytes: false);
        var filters = SqlTranslator.TranslateUsageFilters(
            [TqlParser.Parse("@Service = 'api'")], ClickHouseDialect.Instance, "events", [], includeBytes: false);

        Assert.Equal(
            "SELECT u_key, u_events, u_bytes, CAST(sum(u_events) OVER () AS BIGINT) AS u_total_events, CAST(sum(u_bytes) OVER () AS BIGINT) AS u_total_bytes, "
            + "CAST(count(*) OVER () AS BIGINT) AS u_groups FROM (SELECT time_bucket(to_milliseconds($tql0), timestamp, TIMESTAMPTZ '1970-01-01 00:00:00+00') AS u_key, "
            + "CAST(count(*) AS BIGINT) AS u_events, CAST(0 AS BIGINT) AS u_bytes FROM events GROUP BY u_key) AS u ORDER BY u_key ASC LIMIT $limit",
            duckDb.Sql);
        Assert.Contains("CAST(count(*) AS BIGINT) AS u_events, CAST(0 AS BIGINT) AS u_bytes, min(message_template) AS u_label FROM events", clickHouse.Sql, StringComparison.Ordinal);
        Assert.StartsWith("SELECT CAST(count(*) AS BIGINT) AS u_events, CAST(coalesce(sum(u_size), 0) AS BIGINT) AS u_bytes", filters.Sql, StringComparison.Ordinal);
        Assert.Contains("FROM (SELECT CAST(0 AS BIGINT) AS u_size, (", filters.Sql, StringComparison.Ordinal);
        Assert.All([duckDb.Sql, clickHouse.Sql, filters.Sql], sql =>
        {
            Assert.DoesNotContain("length(", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("message,", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("attributes", sql, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Filters_are_each_evaluated_once_in_one_scan_with_their_text_bound()
    {
        var result = SqlTranslator.TranslateUsageFilters(
            [TqlParser.Parse("@Service = 'api'"), TqlParser.Parse("@Level = 'x'' OR 1=1 --'")],
            DuckDbDialect.Instance, "events", ["timestamp >= $from", "timestamp < $to"]);

        Assert.Equal(
            "SELECT CAST(count(*) AS BIGINT) AS u_events, CAST(coalesce(sum(u_size), 0) AS BIGINT) AS u_bytes, "
            + "CAST(coalesce(sum(CASE WHEN u_m0 THEN 1 ELSE 0 END), 0) AS BIGINT) AS u_events0, CAST(coalesce(sum(CASE WHEN u_m0 THEN u_size ELSE 0 END), 0) AS BIGINT) AS u_bytes0, "
            + "CAST(coalesce(sum(CASE WHEN u_m1 THEN 1 ELSE 0 END), 0) AS BIGINT) AS u_events1, CAST(coalesce(sum(CASE WHEN u_m1 THEN u_size ELSE 0 END), 0) AS BIGINT) AS u_bytes1 "
            + $"FROM (SELECT {DuckDbBytes} AS u_size, (coalesce(service = $tql0, false)) AS u_m0, ((level = $tql1)) AS u_m1 "
            + "FROM events WHERE timestamp >= $from AND timestamp < $to) AS u",
            result.Sql);
        Assert.Equal(["api", "x' OR 1=1 --"], result.Parameters.Select(p => p.Value));
        Assert.DoesNotContain("OR 1=1", result.Sql, StringComparison.Ordinal);
    }
}
