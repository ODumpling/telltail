using TellTail.Query.Rollups;
using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>
/// Rollups: which queries define one (<see cref="RollupShape"/>), which queries read one (<see cref="RollupMatcher"/>),
/// and the SQL over their rows. That the rows give the events' results is proven on every store by
/// <c>StorageConformanceTests</c>.
/// </summary>
public sealed class RollupTests
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    [Theory]
    [InlineData("select count(*)")]
    [InlineData("select count(*), sum(Bytes), avg(Elapsed), min(Elapsed), max(Elapsed), count(Elapsed) where @Level = 'Error' group by @Service, Http.Route")]
    [InlineData("select count(*) group by Bytes / 1024, @Resource.host.name, if @Level = 'Error' then 'bad' else 'ok'")]
    [InlineData("select avg(Bytes / 1024) where @Service in ['api', 'web'] and Http.Status >= 500")]
    public void Defines_a_rollup(string query) => Assert.NotNull(RollupShape.Parse(query, Hour));

    [Theory]
    [InlineData("@Level = 'Error'", "select query")]
    [InlineData("| stats count(*) by @Service", "select query")]
    [InlineData("select count(distinct @Service)", "can't be rolled up")]
    [InlineData("select percentile(Elapsed, 95)", "can't be rolled up")]
    [InlineData("select first(@Message)", "can't be rolled up")]
    [InlineData("select count(*) group by time(5m)", "Leave time() out")]
    [InlineData("select count(*) where @Timestamp > now() - 1h", "now()")]
    [InlineData("select sum(if @Timestamp > now() - 1h then 1 else 0)", "now()")]
    [InlineData("select count(*) group by if @Timestamp > now() - 1h then 'recent' else 'old'", "now()")]
    [InlineData("select count(*) group by @Service having count(*) > 1", "no having")]
    [InlineData("select count(*) group by @Service order by count(*)", "no order by")]
    [InlineData("select count(*) limit 5", "no limit")]
    [InlineData("select count(*) group by a, b, c, d, e, f, g, h", "at most 7 group keys")]
    [InlineData("select count(*) where $user = 'x'", "")]
    [InlineData("select count(*) where @Service = {{service}}", "")]
    public void Refuses_what_isnt_a_rollup(string query, string message)
    {
        var ex = Assert.ThrowsAny<TqlException>(() => RollupShape.Parse(query, Hour));
        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0m")]
    [InlineData("30s")]
    [InlineData("90s")]
    [InlineData("2d")]
    public void Refuses_intervals_other_than_whole_minutes_up_to_a_day(string interval)
    {
        var span = interval.EndsWith('s') ? TimeSpan.FromSeconds(int.Parse(interval[..^1], System.Globalization.CultureInfo.InvariantCulture))
            : interval.EndsWith('d') ? TimeSpan.FromDays(int.Parse(interval[..^1], System.Globalization.CultureInfo.InvariantCulture))
            : TimeSpan.FromMinutes(int.Parse(interval[..^1], System.Globalization.CultureInfo.InvariantCulture));
        Assert.NotNull(RollupShape.IntervalProblem(span));
        Assert.Throws<ArgumentException>(() => RollupShape.Parse("select count(*)", span));
    }

    [Fact]
    public void Keeps_each_partial_aggregate_once_in_the_definitions_order()
    {
        var shape = RollupShape.Parse("select avg(Elapsed), count(*), max(Elapsed), count(Bytes), sum(Bytes), min(Bytes) group by Http.Route, Bytes / 10", Hour);

        Assert.Equal(
            ["count(*)", "sum(Elapsed)", "ncount(Elapsed)", "min(Elapsed)", "max(Elapsed)", "count(Bytes)", "sum(Bytes)", "ncount(Bytes)", "min(Bytes)", "max(Bytes)"],
            shape.States.Select(s => s.Key));
        Assert.Equal(["t0", "n0"], shape.Keys.Select(k => k.Column));
        Assert.Equal(["bucket", "t0", "n0", "v0", "v1", "v2", "v3", "v4", "v5", "v6", "v7", "v8", "v9"], shape.Columns);
        Assert.Equal("[t0]", shape.TextList);
        Assert.Equal("[n0]", shape.NumberList);
    }

    [Fact]
    public void The_signature_follows_what_is_stored_not_how_it_is_written()
    {
        var a = RollupShape.Parse("select count(*), sum(Bytes) where @Level='Error' group by @Service", Hour);
        var b = RollupShape.Parse("SELECT sum(Bytes),  COUNT(*) where @Level = 'Error' GROUP BY @Service", Hour);
        var c = RollupShape.Parse("select count(*), sum(Bytes) where @Level = 'Error' group by @Service", TimeSpan.FromMinutes(30));
        var d = RollupShape.Parse("select count(*), sum(Bytes) where @Level = 'Warning' group by @Service", Hour);

        Assert.Equal(a.Signature, b.Signature);
        Assert.NotEqual(a.Signature, c.Signature);
        Assert.NotEqual(a.Signature, d.Signature);
    }

    [Theory]
    // Its keys, aggregates and filter, or fewer.
    [InlineData("select count(*)")]
    [InlineData("select count(*) group by @Service")]
    [InlineData("select avg(Elapsed), count(*), sum(Elapsed), min(Elapsed), max(Elapsed), count(Elapsed) group by @Level, @Service")]
    [InlineData("select count(*) group by time(1h), @Level")]
    [InlineData("select count(*) group by time(3h)")]
    [InlineData("select count(*) group by time(1d)")]
    // Conditions on its built-in and resource keys.
    [InlineData("select count(*) where @Service = 'api' group by @Level")]
    [InlineData("select count(*) where @Level >= 'Warning' and not (@Service in ['a', 'b'])")]
    [InlineData("select count(*) where @Resource.host = 'h1'")]
    [InlineData("select count(*) where @Service = null")]
    [InlineData("select count(*) where @Service ci_contains 'ap'")]
    // having, order by and limit.
    [InlineData("select count(*) group by @Service having avg(Elapsed) > 10 order by max(Elapsed) desc limit 3")]
    // Piped: a filter and where stages, then stats, then any stages of its rows.
    [InlineData("| stats count(*) by @Service")]
    [InlineData("@Level = 'Error' | where @Service = 'api' | stats avg(Elapsed), count(*) by time(1h)")]
    [InlineData("| stats count(*) as n by @Service as s, @Level | where n > 1 and s != 'web' | eval twice = n * 2 | sort s desc | limit 3 | fields s, twice")]
    [InlineData("@Resource.host = 'h1' | stats avg(Elapsed) | where avg(Elapsed) > 10")]
    public void Matches_a_query_its_rows_answer(string query)
    {
        var shape = RollupShape.Parse("select count(*), avg(Elapsed), count(Elapsed) group by @Service, @Level, @Resource.host", Hour);
        Assert.NotNull(RollupMatcher.Match(TqlParser.ParseAggregate(query), shape));
    }

    [Theory]
    // Aggregates it doesn't keep.
    [InlineData("select sum(Bytes)")]
    [InlineData("select count(distinct @Service)")]
    [InlineData("select percentile(Elapsed, 50)")]
    [InlineData("select count(Bytes)")]
    [InlineData("select count(*) having sum(Bytes) > 1")]
    [InlineData("select count(*) order by sum(Bytes)")]
    // Keys it doesn't keep.
    [InlineData("select count(*) group by Http.Route")]
    [InlineData("select count(*) group by @Environment")]
    // Buckets it can't make.
    [InlineData("select count(*) group by time(30m)")]
    [InlineData("select count(*) group by time(90m)")]
    // Conditions that aren't on its keys, or that change with time.
    [InlineData("select count(*) where Elapsed > 1")]
    [InlineData("select count(*) where @Message = 'x'")]
    [InlineData("select count(*) where @Timestamp > now() - 1h")]
    [InlineData("select count(*) where @Service = 'api' or Elapsed > 1")]
    [InlineData("select count(*) where Tags[?] = 'x'")]
    // Piped, other than a filter and where stages then stats, or asking what the select it is can't.
    [InlineData("@Level = 'Error' | fields @Timestamp, @Service")]
    [InlineData("| eval s = @Service | stats count(*) by s")]
    [InlineData("| eval e = Elapsed | where @Level = 'Error' | stats count(*)")]
    [InlineData("| parse @Message 'took (\\d+)ms' as ms | stats count(*) by @Service")]
    [InlineData("| where Elapsed > 1 | stats count(*) by @Service")]
    [InlineData("| stats count(*), sum(Bytes) by @Service")]
    [InlineData("| stats count(*) by @Service, Http.Route | sort count(*) desc | limit 1")]
    [InlineData("| where @Message = 'x' | stats count(*)")]
    public void Doesnt_match_a_query_its_rows_cant_answer(string query)
    {
        var shape = RollupShape.Parse("select count(*), avg(Elapsed), count(Elapsed) group by @Service, @Level, @Resource.host", Hour);
        Assert.Null(RollupMatcher.Match(TqlParser.ParseAggregate(query), shape));
    }

    [Fact]
    public void A_piped_stats_query_is_the_select_of_its_filter_and_stats()
    {
        var piped = TqlParser.ParseAggregate("@Level = 'Error' | where @Service = 'api' | stats count(*) as n, avg(Elapsed) by time(1h), @Resource.host as host | sort n desc | limit 2");
        var selected = RollupMatcher.Selected(piped);
        Assert.NotNull(selected);
        Assert.Null(selected.Pipeline);
        Assert.Equal(
            TqlParser.ParseAggregate("select count(*), avg(Elapsed) where @Level = 'Error' and @Service = 'api' group by time(1h), @Resource.host").ToString(),
            selected.ToString());

        Assert.Null(RollupMatcher.Selected(TqlParser.ParseAggregate("select count(*)")));
        Assert.Null(RollupMatcher.Selected(TqlParser.ParseAggregate("@Level = 'Error' | sort @Timestamp")));
        Assert.Null(RollupMatcher.Selected(TqlParser.ParseAggregate("| eval kb = Bytes / 1024 | stats sum(kb)")));
    }

    [Fact]
    public void A_filtered_rollup_answers_queries_with_its_filter_only()
    {
        var shape = RollupShape.Parse("select count(*) where @Level = 'Error' and Http.Status >= 500 group by @Service", Hour);

        var match = RollupMatcher.Match(TqlParser.ParseAggregate("select count(*) where Http.Status >= 500 and @Service = 'api' and @Level = 'Error'"), shape);
        Assert.NotNull(match);
        Assert.Equal("(@Service = 'api')", match.Residual!.ToString());

        Assert.Null(RollupMatcher.Match(TqlParser.ParseAggregate("select count(*) where @Level = 'Error'"), shape));
        Assert.Null(RollupMatcher.Match(TqlParser.ParseAggregate("select count(*) where @Level = 'Error' and Http.Status > 500"), shape));
        Assert.Null(RollupMatcher.Match(TqlParser.ParseAggregate("select count(*)"), shape));
    }

    [Fact]
    public void A_variable_on_all_is_no_condition()
    {
        var shape = RollupShape.Parse("select count(*) group by @Service", Hour);
        var all = TqlParser.ParseAggregate(
            "select count(*) where @Service = {{v}} and @Level = 'Error'",
            variables: QueryVariables.Of(new Dictionary<string, IReadOnlyList<string>?> { ["v"] = null }));
        Assert.Null(RollupMatcher.Match(all, shape)); // @Level isn't a key

        var keyOnly = TqlParser.ParseAggregate(
            "select count(*) where @Service = {{v}}",
            variables: QueryVariables.Of(new Dictionary<string, IReadOnlyList<string>?> { ["v"] = null }));
        var match = RollupMatcher.Match(keyOnly, shape);
        Assert.NotNull(match);
        Assert.Null(match.Residual);
    }

    [Theory]
    [InlineData("duckdb")]
    [InlineData("clickhouse")]
    public void Reads_rows_as_sums_of_their_partial_aggregates(string dialectName)
    {
        ISqlDialect dialect = dialectName == "duckdb" ? DuckDbDialect.Instance : ClickHouseDialect.Instance;
        var shape = RollupShape.Parse("select count(*), avg(Elapsed) group by @Service, @Level", TimeSpan.FromMinutes(5));
        var query = TqlParser.ParseAggregate("select count(*), avg(Elapsed), min(Elapsed) where @Level = 'Error' group by time(1h), @Service");
        var match = RollupMatcher.Match(query, shape)!;

        var sql = SqlTranslator.TranslateRollupAggregate(query, match, dialect, "SELECT * FROM stored", null, "10").Sql;
        Assert.Contains("FROM (SELECT * FROM stored) AS r", sql, StringComparison.Ordinal);
        Assert.Contains("coalesce(sum(v0), 0) AS a0", sql, StringComparison.Ordinal);
        Assert.Contains("(sum(v1) / ", sql, StringComparison.Ordinal);
        Assert.Contains("min(v3) AS a2", sql, StringComparison.Ordinal);
        Assert.Contains("t1 = ", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("level", sql, StringComparison.Ordinal);

        var states = SqlTranslator.TranslateRollupStates(shape, dialect, new RollupEvents("events", ["timestamp >= $f"])).Sql;
        Assert.Contains("AS bucket", states, StringComparison.Ordinal);
        Assert.Contains("GROUP BY bucket, t0, t1", states, StringComparison.Ordinal);
        Assert.Contains("WHERE timestamp >= $f", states, StringComparison.Ordinal);
    }

    // A piped query's stats rows from the rollup's, the stages after it over them as over the events.
    [Theory]
    [InlineData("duckdb")]
    [InlineData("clickhouse")]
    public void Reads_a_piped_querys_stats_rows_from_a_rollups(string dialectName)
    {
        ISqlDialect dialect = dialectName == "duckdb" ? DuckDbDialect.Instance : ClickHouseDialect.Instance;
        var shape = RollupShape.Parse("select count(*), avg(Elapsed) group by @Service, @Level", TimeSpan.FromMinutes(5));
        var query = TqlParser.ParseAggregate("@Level = 'Error' | stats count(*) as n, avg(Elapsed) by time(1h), @Service as s | where n > 2 | sort s | limit 5");
        var match = RollupMatcher.Match(query, shape)!;

        var sql = SqlTranslator.TranslateRollupAggregate(query, match, dialect, "SELECT * FROM stored", null, "10").Sql;
        Assert.Contains("FROM (SELECT * FROM stored) AS r", sql, StringComparison.Ordinal);
        Assert.Contains("coalesce(sum(v0), 0) AS tql_c2", sql, StringComparison.Ordinal);
        Assert.Contains("(sum(v1) / ", sql, StringComparison.Ordinal);
        Assert.Contains("t0 AS tql_c1", sql, StringComparison.Ordinal);
        Assert.Contains("t1 = ", sql, StringComparison.Ordinal);
        Assert.Contains(") AS tql_s WHERE ", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("level", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("FROM events", sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("@Service = 'debug'", "@Service = 'payments'", true)]
    [InlineData("@Service = 'debug'", "@Service in ['api', 'web'] and @Level = 'Error'", true)]
    [InlineData("@Level in ['Debug', 'Verbose']", "@Level = 'Error' and Status = 500", true)]
    [InlineData("Status = 500", "Status = '500'", true)]
    [InlineData("Status = 0", "Status = -0", false)]
    [InlineData("@Service = 'debug'", "@Service = 'Debug'", true)]
    [InlineData("@Service = 'debug'", "@Service = 'debug' and @Level = 'Error'", false)]
    [InlineData("@Service = 'debug'", "@Service in ['debug', 'web']", false)]
    [InlineData("@Service = 'debug'", "@Level = 'Error'", false)]
    [InlineData("@Service = 'debug' or @Service = 'x'", "@Service = 'payments'", false)]
    [InlineData("not (@Service = 'debug')", "@Service = 'debug'", false)]
    [InlineData("@Service != 'debug'", "@Service = 'debug'", false)]
    [InlineData("@Service = 'debug'", null, false)]
    public void Two_filters_are_disjoint_only_when_their_equalities_show_it(string a, string? b, bool disjoint)
    {
        var left = TqlParser.Parse(a);
        var right = b is null ? null : TqlParser.Parse(b);
        Assert.Equal(disjoint, PredicateOverlap.Disjoint(left, right));
        Assert.Equal(disjoint, PredicateOverlap.Disjoint(right, left));
    }
}
