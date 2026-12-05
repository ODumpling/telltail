using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>Golden tests for aggregate queries: TQL → canonical text, result columns and DuckDB SQL.</summary>
public sealed class AggregateTests
{
    [Theory]
    [InlineData("select count(*)", "select count(*)")]
    [InlineData("SELECT COUNT( * )", "select count(*)")]
    [InlineData("select count(*) group by time(5m), @service", "select count(*) group by time(5m), @Service")]
    [InlineData(
        "select percentile(Elapsed, 95) where @Service = 'api' group by time(1m)",
        "select percentile(Elapsed, 95) where (@Service = 'api') group by time(1m)")]
    [InlineData(
        "select count(*), sum(Bytes), avg(Elapsed), min(Elapsed), max(Elapsed), percentile(Elapsed, 99.9), count(distinct UserId), count(Customer.Tier)",
        "select count(*), sum(Bytes), avg(Elapsed), min(Elapsed), max(Elapsed), percentile(Elapsed, 99.9), count(distinct UserId), count(Customer.Tier)")]
    [InlineData("select count(distinct @TraceId)", "select count(distinct @TraceId)")]
    [InlineData("select count(distinct)", "select count(distinct)")] // an attribute called distinct
    [InlineData("select count(*) where 'timeout' and Elapsed > 5", "select count(*) where ((@Message ci_contains 'timeout') and (Elapsed > 5))")]
    [InlineData("select count(*) where group = 1 group by group", "select count(*) where (group = 1) group by group")]
    [InlineData("select count(*) group by time(90s)", "select count(*) group by time(90s)")]
    [InlineData("select count(*) group by time(120m)", "select count(*) group by time(2h)")]
    [InlineData("select count(*) group by time(24h)", "select count(*) group by time(1d)")]
    [InlineData("select count(*) group by @Level, Http.Status, time(1h)", "select count(*) group by @Level, Http.Status, time(1h)")]
    [InlineData("select count(*) group by time", "select count(*) group by time")] // an attribute called time
    [InlineData("select avg(`http.duration`), count(distinct @Resource.host.name) where `http.method` = 'GET' group by `http.route`, @Resource.`k8s-pod`",
        "select avg(`http.duration`), count(distinct @Resource.host.name) where (`http.method` = 'GET') group by `http.route`, @Resource.`k8s-pod`")]
    [InlineData("select count(`distinct`), count(`*`) group by `time`", "select count(distinct), count(`*`) group by time")]
    public void Parses_to_canonical_text(string tql, string canonical)
    {
        Assert.True(TqlParser.IsAggregate(tql));
        Assert.Equal(canonical, TqlParser.ParseAggregate(tql).ToString());
    }

    [Theory]
    [InlineData("select = 1")]
    [InlineData("select like 'ok'")]
    [InlineData("select CI_CONTAINS 'ok'")]
    [InlineData("select matches 'ok'")]
    [InlineData("select IN ['ok']")]
    [InlineData("select not in ['ok']")]
    [InlineData("select")]
    [InlineData("selected = 1")]
    [InlineData("@Level = 'Error'")]
    [InlineData("'select count(*)'")]
    [InlineData("select 'x'")]
    [InlineData("")]
    [InlineData("a = 'unterminated")]
    public void Filters_are_not_aggregates(string tql) => Assert.False(TqlParser.IsAggregate(tql));

    [Fact]
    public void Filters_still_parse_names_like_select_and_durations_are_rejected()
    {
        Assert.Equal("(select = 1)", TqlParser.Parse("select = 1").ToString());
        Assert.Equal("(select like 'ok')", TqlParser.Parse("select like 'ok'").ToString());
        Assert.Equal("((where = 1) and (group = 2))", TqlParser.Parse("where = 1 and group = 2").ToString());
        Assert.Contains("A duration such as 1h goes after now()", Assert.Throws<TqlException>(() => TqlParser.Parse("a = 5m")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_select_is_not_a_filter()
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.Parse("select count(*)"));

        Assert.Contains("not a filter", error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(0, 6), error.Span);
    }

    [Fact]
    public void Columns_are_group_keys_then_aggregates_with_types()
    {
        var query = TqlParser.ParseAggregate("select count(*), avg(Elapsed) group by time(5m), @Service, @EventType, Http.Status, @Resource.host.name");

        Assert.Equal(
            [
                new ResultColumn("time(5m)", ColumnType.Time, ColumnKind.Group),
                new ResultColumn("@Service", ColumnType.String, ColumnKind.Group),
                new ResultColumn("@EventType", ColumnType.Number, ColumnKind.Group),
                new ResultColumn("Http.Status", ColumnType.Json, ColumnKind.Group),
                new ResultColumn("@Resource.host.name", ColumnType.String, ColumnKind.Group),
                new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate),
                new ResultColumn("avg(Elapsed)", ColumnType.Number, ColumnKind.Aggregate),
            ],
            query.Columns);
        Assert.Equal(TimeSpan.FromMinutes(5), query.TimeBucket!.Width);
    }

    [Theory]
    [InlineData("count(*) group by x", "Aggregate queries start with select", 0, 5)]
    [InlineData("", "Enter a query", 0, 0)]
    [InlineData("select = 1", "Unexpected '='. Expected an aggregate", 7, 1)]
    [InlineData("select", "expected an aggregate", 6, 0)]
    [InlineData("select median(x)", "Expected an aggregate: count, sum", 7, 6)]
    [InlineData("select count", "Expected '(' after count", 12, 0)]
    [InlineData("select count(", "expected a property", 13, 0)]
    [InlineData("select count(*", "Missing ')'", 12, 1)]
    [InlineData("select sum(*)", "Expected a property", 11, 1)]
    [InlineData("select sum(@Level)", "sum() takes a numeric attribute", 11, 6)]
    [InlineData("select percentile(@EventType, 50)", "percentile() takes a numeric attribute", 18, 10)]
    [InlineData("select count(distinct *)", "Expected a property", 22, 1)]
    [InlineData("select percentile(Elapsed)", "percentile() takes a property and a percentile", 25, 1)]
    [InlineData("select percentile(Elapsed, 101)", "number from 0 to 100", 27, 3)]
    [InlineData("select percentile(Elapsed, -1)", "number from 0 to 100", 27, 1)]
    [InlineData("select percentile(Elapsed, '95')", "number from 0 to 100", 27, 4)]
    [InlineData("select sum(a b)", "Expected ')' to close sum(", 13, 1)]
    [InlineData("select count(*) count(*)", "Expected a comma, where, group by", 16, 5)]
    [InlineData("select count(*),", "expected an aggregate", 16, 0)]
    [InlineData("select count(*) where", "expected a condition after where", 21, 0)]
    [InlineData("select count(*) where a = 1 b", "Expected and/or, group by", 28, 1)]
    [InlineData("select count(*) where a = 1)", "Unmatched ')'", 27, 1)]
    [InlineData("select count(*) group x", "Expected by after group", 22, 1)]
    [InlineData("select count(*) group by", "expected time(...) or a property", 24, 0)]
    [InlineData("select count(*) group by 'x'", "Group by time(...) or a property", 25, 3)]
    [InlineData("select count(*) group by time(5)", "bucket width such as 30s", 30, 1)]
    [InlineData("select count(*) group by time(5ms)", "Invalid number '5ms'", 30, 3)]
    [InlineData("select count(*) group by time(1.5m)", "Invalid number '1.5m'", 30, 4)]
    [InlineData("select count(*) group by time(0s)", "1s to 366d", 30, 2)]
    [InlineData("select count(*) group by time(367d)", "1s to 366d", 30, 4)]
    [InlineData("select count(*) group by time(5m", "Missing ')'", 29, 1)]
    [InlineData("select count(*) group by time(5m), time(1m)", "one time(...) only", 35, 8)]
    [InlineData("select count(*) group by @Timestamp", "not @Timestamp", 25, 10)]
    [InlineData("select count(*) group by @Id", "@Id is unique", 25, 3)]
    [InlineData("select count(*) group by a, a", "a is listed twice", 28, 1)]
    [InlineData("select count(*), count( * )", "count(*) is listed twice", 17, 10)]
    [InlineData("select count(*) group by a b", "Expected a comma, having, order by, limit or the end", 27, 1)]
    [InlineData("select count(*) where select count(*)", "Expected a comparison for select", 22, 6)]
    [InlineData("select sum(@Resource.x)", "sum() takes a numeric attribute", 11, 11)]
    [InlineData("select `count`(*)", "Expected an aggregate", 7, 7)]
    public void Reports_errors_with_their_position(string tql, string message, int start, int length)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(tql));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(start, length), error.Span);
    }

    [Fact]
    public void Limits_aggregates_and_group_keys()
    {
        var aggregates = string.Join(", ", Enumerable.Range(0, TqlParser.MaxAggregates + 1).Select(i => $"sum(a{i})"));
        Assert.Contains("Too many aggregates", Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("select " + aggregates)).Message, StringComparison.Ordinal);

        var keys = string.Join(", ", Enumerable.Range(0, TqlParser.MaxGroupKeys + 1).Select(i => $"k{i}"));
        Assert.Contains("Too many group by keys", Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("select count(*) group by " + keys)).Message, StringComparison.Ordinal);
    }

    private const string Num = "CASE WHEN json_type(attributes, $tql0) IN ('BIGINT', 'UBIGINT', 'DOUBLE') THEN CAST(json_extract_string(attributes, $tql0) AS DOUBLE) END";
    private const string Bucket = "time_bucket(to_milliseconds($tql0), timestamp, TIMESTAMPTZ '1970-01-01 00:00:00+00')";

    /// <summary>DuckDB's group / distinct key of the attribute at path parameter <paramref name="path"/>.</summary>
    internal static string JsonText(string path)
    {
        var d = $"CAST(json_extract_string(attributes, {path}) AS DOUBLE)";
        return $"CASE json_type(attributes, {path}) WHEN 'DOUBLE' THEN "
            + $"CASE WHEN isinf({d}) THEN CASE WHEN {d} > 0 THEN '1.7976931348623157e308' ELSE '-1.7976931348623157e308' END "
            + $"WHEN {d} = trunc({d}) AND {d} >= -9.223372036854775808e18 AND {d} < 9.223372036854775808e18 THEN CAST(CAST({d} AS BIGINT) AS VARCHAR) "
            + $"WHEN {d} = trunc({d}) AND {d} >= 0 AND {d} < 1.8446744073709551616e19 THEN CAST(CAST({d} AS UBIGINT) AS VARCHAR) "
            + $"ELSE CAST({d} AS VARCHAR) END "
            + $"ELSE nullif(CAST(json_extract(attributes, {path}) AS VARCHAR), 'null') END";
    }

    public static TheoryData<string, string, object[]> Golden => new()
    {
        { "select count(*)", "SELECT count(*) AS a0 FROM events LIMIT $limit", [] },
        {
            "select count(*) group by time(5m)",
            $"SELECT {Bucket} AS g0, count(*) AS a0 FROM events GROUP BY g0 ORDER BY g0 ASC, a0 DESC NULLS LAST LIMIT $limit",
            [300_000L]
        },
        {
            "select count(*) group by time(1m), @Service",
            $"SELECT {Bucket} AS g0, service AS g1, count(*) AS a0 FROM events GROUP BY g0, g1 ORDER BY g0 ASC, a0 DESC NULLS LAST, g1 ASC NULLS LAST LIMIT $limit",
            [60_000L]
        },
        {
            "select count(*) group by Http.Status, time(1h)",
            $"SELECT {JsonText("$tql0")} AS g0, {Bucket.Replace("tql0", "tql1")} AS g1, count(*) AS a0 FROM events "
            + "GROUP BY g0, g1 ORDER BY g1 ASC, a0 DESC NULLS LAST, g0 ASC NULLS LAST LIMIT $limit",
            ["/Http/Status", 3_600_000L]
        },
        {
            "select percentile(Elapsed, 95) where @Service = 'api' group by time(1m)",
            $"SELECT {Bucket} AS g0, quantile_cont({Num.Replace("tql0", "tql1")}, $tql2) AS a0 FROM events WHERE coalesce(service = $tql3, false) "
            + "GROUP BY g0 ORDER BY g0 ASC, list_filter([CAST(a0 AS DOUBLE)], lambda v: isfinite(v))[1] DESC NULLS LAST LIMIT $limit",
            [60_000L, "/Elapsed", 0.95, "api"]
        },
        {
            "select sum(a), avg(a), min(a), max(a)",
            "SELECT sum(N0) AS a0, avg(N1) AS a1, min(N2) AS a2, max(N3) AS a3 FROM events LIMIT $limit"
                .Replace("N0", Num).Replace("N1", Num.Replace("tql0", "tql1")).Replace("N2", Num.Replace("tql0", "tql2")).Replace("N3", Num.Replace("tql0", "tql3")),
            ["/a", "/a", "/a", "/a"]
        },
        {
            "select count(UserId), count(distinct UserId), count(@Exception), count(distinct @Level)",
            $"SELECT count({JsonText("$tql0")}) AS a0, "
            + $"count(DISTINCT {JsonText("$tql1")}) AS a1, count(exception) AS a2, count(DISTINCT level) AS a3 FROM events LIMIT $limit",
            ["/UserId", "/UserId"]
        },
        {
            "select count(*) group by @Level, @EventType",
            "SELECT level AS g0, template_hash AS g1, count(*) AS a0 FROM events GROUP BY g0, g1 ORDER BY a0 DESC NULLS LAST, g0 ASC NULLS LAST, g1 ASC NULLS LAST LIMIT $limit",
            []
        },
    };

    [Theory]
    [MemberData(nameof(Golden))]
    public void Translates_to_the_expected_sql(string tql, string sql, object[] values)
    {
        var result = SqlTranslator.TranslateAggregate(TqlParser.ParseAggregate(tql), DuckDbDialect.Instance, "events", [], "$limit");

        Assert.Equal(sql, result.Sql);
        Assert.Equal(values, result.Parameters.Select(p => p.Value));
        Assert.Equal(Enumerable.Range(0, values.Length).Select(i => $"tql{i}"), result.Parameters.Select(p => p.Name));
    }

    [Fact]
    public void Extra_conditions_are_anded_before_the_where_filter()
    {
        var result = SqlTranslator.TranslateAggregate(
            TqlParser.ParseAggregate("select count(*) where @Level = 'Error' or @Level = 'Fatal'"),
            DuckDbDialect.Instance, "src", ["timestamp >= $from", "timestamp < $to"], "$limit");

        Assert.Equal(
            "SELECT count(*) AS a0 FROM src WHERE timestamp >= $from AND timestamp < $to AND ((level = $tql0) OR (level = $tql1)) LIMIT $limit",
            result.Sql);
    }

    [Theory]
    [InlineData("select sum(x) where Name = 'x'' OR 1=1 --'", "x' OR 1=1 --")]
    [InlineData("select count(*) where @Level = ''';DROP TABLE events;--'", "';DROP TABLE events;--")]
    [InlineData("select count(distinct DROP.TABLE.events)", "/DROP/TABLE/events")]
    [InlineData("select percentile(Na_me, 50) group by \"x\"", null)]
    public void User_text_only_reaches_sql_as_parameters(string tql, string? value)
    {
        if (value is null)
        {
            Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(tql));
            return;
        }

        var result = SqlTranslator.TranslateAggregate(TqlParser.ParseAggregate(tql), DuckDbDialect.Instance, "events", [], "$limit");

        Assert.Contains(value, result.Parameters.Select(p => p.Value));
        foreach (var fragment in new[] { "'x", "OR 1", "DROP", "--", ";" })
        {
            Assert.DoesNotContain(fragment, result.Sql, StringComparison.Ordinal);
        }
    }
}
