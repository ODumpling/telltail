using TellTail.Query.Rollups;
using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>Piped queries' <c>join</c> stage: parsing, printing, columns, errors, limits and SQL on both dialects.</summary>
public sealed class JoinTests
{
    private const string Deploys = "(@EventType = 1 | stats count(*) as deploys by @Service)";

    [Theory]
    [InlineData($"@Level = 'Error' | join {Deploys} on @Service | where deploys > 0", "(@Level = 'Error') | join ((@EventType = 1) | stats count(*) as deploys by @Service) on @Service | where (deploys > 0)")]
    [InlineData($"| JOIN LEFT {Deploys} ON @Service", "| join ((@EventType = 1) | stats count(*) as deploys by @Service) on @Service")]
    [InlineData($"| join inner {Deploys} on @Service = @Service", "| join inner ((@EventType = 1) | stats count(*) as deploys by @Service) on @Service = @Service")]
    [InlineData("| join (| stats count(*) as total) | eval share = 1 / total", "| join (| stats count(*) as total) | eval share = 1 / total")]
    [InlineData("| stats count(*) as n by @Service | join (| stats count(*) as total) | eval share = n / total", "| stats count(*) as n by @Service | join (| stats count(*) as total) | eval share = n / total")]
    [InlineData("| join (| stats count(*) as n by Code) on Code = StatusCode", "| join (| stats count(*) as n by Code) on Code = to_text(StatusCode)")]
    [InlineData("| join (| stats count(*) as n by Code) on Code", "| join (| stats count(*) as n by Code) on Code")]
    [InlineData("| join (| stats count(*) as n by @EventType as t) on t = @EventType", "| join (| stats count(*) as n by @EventType as t) on t = to_text(@EventType)")]
    [InlineData(
        "| stats count(*) as errors by time(1h), @Service | join (| stats count(*) as all by time(1h), @Service) on time(1h), @Service | eval rate = errors / all",
        "| stats count(*) as errors by time(1h), @Service | join (| stats count(*) as all by time(1h), @Service) on time(1h), @Service | eval rate = errors / all")]
    [InlineData(
        "| join (| eval kb = Bytes / 1024 | where kb > 1 | stats sum(kb) as kb, max(Elapsed) as slowest by @Service as s | where kb > 0 | sort kb desc | limit 5 | fields s, kb) on s = @Service",
        "| join (| eval kb = Bytes / 1024 | where (kb > 1) | stats sum(kb) as kb, max(Elapsed) as slowest by @Service as s | where (kb > 0) | sort kb desc | limit 5 | fields s, kb) on s = @Service")]
    [InlineData(
        "| join ('timeout' | parse @Message 'took (\\d+)ms' as ms | stats count(*) as slow by @Service, Host) on @Service, Host | join (| stats count(*) as all) | where slow > 0",
        "| join ((@Message ci_contains 'timeout') | parse @Message 'took (\\d+)ms' as ms | stats count(*) as slow by @Service, Host) on @Service, Host | join (| stats count(*) as all) | where (slow > 0)")]
    [InlineData("| join (| stats count(*) as n by @Service | stats count(*) as services, max(n) as top) | fields top, services", "| join (| stats count(*) as n by @Service | stats count(*) as services, max(n) as top) | fields top, services")]
    [InlineData($"| join {Deploys} on @Service | stats sum(deploys) by @Service", "| join ((@EventType = 1) | stats count(*) as deploys by @Service) on @Service | stats sum(deploys) by @Service")]
    [InlineData($"| eval deploy = 1 | join (| stats count(*) as Code by @Service) on @Service | where Code > 1", "| eval deploy = 1 | join (| stats count(*) as Code by @Service) on @Service | where (Code > 1)")]
    public void Prints_back_as_it_parses(string tql, string canonical)
    {
        Assert.True(TqlParser.IsPipeline(tql));
        var query = TqlParser.ParseAggregate(tql);
        Assert.Equal(canonical, query.ToString());
        Assert.Equal(canonical, TqlParser.ParseAggregate(canonical).ToString());
        Assert.Equal(canonical, TqlParser.ParseAggregate(query.ToQueryText()).ToString());
    }

    [Theory]
    [InlineData($"| join {Deploys} on @Service", "@Timestamp:time:group, @Level:string:group, @Message:string:group, deploys:number:group")]
    [InlineData($"| stats count(*) as n by @Service | join {Deploys} on @Service", "@Service:string:group, n:number:aggregate, deploys:number:aggregate")]
    [InlineData("| stats count(*) as n by @Service | join (| stats count(*) as total, last(Http) as h, first(@Level) as l) | eval share = n / total", "@Service:string:group, n:number:aggregate, total:number:aggregate, h:json:group, l:string:group, share:number:aggregate")]
    [InlineData("| join (| stats count(*) as n by @Service | eval tag = 'x') on @Service | eval m = n * 2", "@Timestamp:time:group, @Level:string:group, @Message:string:group, n:number:group, tag:string:group, m:number:group")]
    public void Columns_are_named_and_typed(string tql, string columns) =>
        Assert.Equal(
            columns,
            string.Join(", ", TqlParser.ParseAggregate(tql).Columns.Select(c => $"{c.Name}:{c.Type.ToString().ToLowerInvariant()}:{c.Kind.ToString().ToLowerInvariant()}")));

    // A joined time column keeps its buckets' width: a stats key of it is its time(w), bucketed again by whole ones (Sol r2).
    [Fact]
    public void A_joined_time_column_keeps_its_buckets_width()
    {
        var grouped = TqlParser.ParseAggregate("| join (| stats count(*) as n by time(1h) as t | fields t, t as h) on t = @Timestamp | stats count(*) by h");
        var twice = TqlParser.ParseAggregate(
            "| stats count(*) as n by time(1h) | join (| stats count(*) as m by time(2h) as t | fields t, t as h) on t = time(1h) | stats count(*) by h | stats count(*) by time(4h)");

        Assert.Equal("time(1h)", grouped.Columns[0].Of);
        Assert.Equal(ColumnType.Time, twice.Columns[0].Type);
        var refused = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(
            "| stats count(*) as n by time(1h) | join (| stats count(*) as m by time(2h) as t | fields t, t as h) on t = time(1h) | stats count(*) by h | stats count(*) by time(3h)"));
        Assert.Contains("time(3h) isn't a whole number of the time(2h) buckets", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_joined_column_says_what_it_holds_and_orders_a_level_by_severity()
    {
        var query = TqlParser.ParseAggregate("| stats count(*) as n by @Service | join (| stats count(*) as total, max(Elapsed) as slowest, first(@Level) as l) | where l >= 'Warning'");

        Assert.Equal(["@Service:", "n:count(*)", "total:count(*)", "slowest:max(Elapsed)", "l:first(@Level)"], query.Columns.Select(c => $"{c.Name}:{c.Of}"));
        Assert.Contains("tql_q0_2", SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "1").Sql.Split(" WHERE ")[^1], StringComparison.Ordinal);
        Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| join (| stats count(*) as total, first(@Level) as l) | where l >= 'Loud'"));
    }

    [Theory]
    [InlineData("| join", "Expected the query to join, in parentheses")]
    [InlineData("| join @Service", "Expected ( and the query to join")]
    [InlineData("| join outer (| stats count(*))", "Expected ( and the query to join")]
    [InlineData("| join ()", "A joined query needs a stats stage: join matches rows to its groups.")]
    [InlineData("| join (@Level = 'Error')", "A joined query needs a stats stage: join matches rows to its groups.")]
    [InlineData("| join (| eval x = 1)", "A joined query needs a stats stage: join matches rows to its groups.")]
    [InlineData("| join (| stats count(*) as n", "Query ends too early; expected the ) that closes the joined query.")]
    [InlineData("| join (select count(*) group by @Service) on @Service", "A joined query is piped, not a select")]
    [InlineData("| join (| lookup owners on service = @Service | stats count(*) as n)", "A joined query can't have a lookup or join of its own.")]
    [InlineData("| join (| join (| stats count(*) as a) | stats count(*) as n)", "A joined query can't have a lookup or join of its own.")]
    [InlineData("| join (| stats count(*) as c by Host | fields c) on Host", "The joined query's fields leave out its key Host: keep it in fields to join on it.")]
    [InlineData("| join (| stats count(*) as c by Host | fields c)", "The joined query's fields leave out its key Host: keep it in fields to join on it.")]
    [InlineData("| join (| stats count(*) as n by @Service, Host) on @Service", "join matches on all the keys of the joined query's stats: add Host, or drop it from by.")]
    [InlineData("| join (| stats count(*) as n by @Service)", "join matches on all the keys of the joined query's stats: add @Service, or drop it from by.")]
    [InlineData("| join (| stats count(*) as n) on @Service", "The joined query's stats has no keys (no by), so its one row joins every row: leave out on.")]
    [InlineData("| join (| stats count(*) as n by @Service) on n = @Service", "n isn't a key of the joined query's stats; join on its keys: @Service.")]
    [InlineData("| join (| stats count(*) as n by @Service) on Host = @Service", "Host isn't a column of the rows stats gives")]
    [InlineData("| join (| stats count(*) as n by @Service | fields n) on @Service", "The joined query's fields leave out its key @Service: keep it in fields to join on it.")]
    [InlineData("| join (| stats count(*) as n by @Service) on @Service, @Service", "@Service is matched twice")]
    [InlineData("| join (| stats count(*) by @Service) on @Service", "Name count(*) with as to join it.")]
    [InlineData("| join (| stats count(*) as n, sum(Bytes) by @Service) on @Service", "Name sum(Bytes) with as to join it.")]
    [InlineData("| eval n = 1 | join (| stats count(*) as n by @Service) on @Service", "The rows already have n; name the joined column otherwise with as.")]
    [InlineData("| stats count(*) as n by @Service | join (| stats count(*) as n by @Service) on @Service", "The rows already have n; name the joined column otherwise with as.")]
    [InlineData("| join (| stats count(*) as a) | join (| stats count(*) as a)", "The rows already have a; name the joined column otherwise with as.")]
    [InlineData("| join (| stats count(*) as n by @Service) on @Service = 'api'", "join matches a value of each row, such as @Service; this one is the same for all of them.")]
    [InlineData("| join (| stats count(*) as n by @Service) on @Service = lower('API')", "join matches a value of each row, such as @Service; this one is the same for all of them.")]
    [InlineData("| join (| stats count(*) as n by time(1h)) on time(1h) | stats count(*) by n", "time(1h) is a time: join it on a time of these rows, such as on time(1h) = @Timestamp.")]
    [InlineData("| join (| stats count(*) as n by lower(@Service))", "name lower(@Service) with as there, and list it in on.")]
    [InlineData("| join (| stats count(*) as n by lower(@Service) as s, Host) on s", "add Host, or drop it from by.")]
    [InlineData("| join (| stats count(*) as n by @Service) on @Service = @Level = 'Error'", "Expected a comma, | and the next stage")]
    [InlineData("| join (| stats count(*) as n by time(1h)) on time(1h) = @Service", "time(1h) is a time: join it on a time, such as @Timestamp or a time(...) column of stats.")]
    [InlineData("| join (| stats count(*) as n by @Service) on @Service = @Timestamp", "@Timestamp is a time: join it on a time(...) key of the joined query.")]
    [InlineData("| join (| stats count(*) as n by @Service) on @Service = @Id", "join matches a number, text or an attribute, such as @Service.")]
    [InlineData("| join (| stats count(*) as n by @Service) on", "Expected a key of the joined query after on")]
    [InlineData("| join (| stats count(*) as n by @Service) on @Service =", "Expected the value to match after =")]
    [InlineData("| stats count(*) as n by @Service | join (| stats count(*) as m by Host) on Host", "Host isn't a column of the rows stats gives")]
    [InlineData("| join (| stats count(*) as n by time(1h) | fields n, time(1h) as t, time(1h)) on time(1h) = @Timestamp", "")]
    [InlineData("| limit 5 | join (| stats count(*) as n)", "join can't follow limit: join the rows, then limit them.")]
    [InlineData("| join (| stats count(*) as a) | join (| stats count(*) as b) | join (| stats count(*) as c)", "Too many join stages (over 2).")]
    [InlineData("| join (| stats count(*) as n by @Service) on @Service | where @Service = deploy", "")]
    [InlineData("| join (| stats count(*) as n by @Service) on @Service | stats count(*) by @Service | where n > 0", "n isn't a column of the rows stats gives")]
    [InlineData("| join (@Service = n | stats count(*) as n by @Service) on @Service", "")]
    public void Rejects_what_a_join_cant_do(string tql, string message)
    {
        if (message.Length == 0)
        {
            TqlParser.ParseAggregate(tql); // parses: a name the joined query (or its rows) can't see is an attribute
            return;
        }

        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(tql));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    // A key matched by another of its names: its @ name, which can't be a field, is left out (Opus r4), and so is one fields
    // lists without as (#412: printed to parse again, a name of text can read as a plain one); one named with as joins.
    [Fact]
    public void A_key_matched_by_another_name_leaves_out_its_at_name()
    {
        var evaluated = TqlParser.ParseAggregate("| join (| stats count(*) as n by @Service | eval svc = @Service) on svc");
        var projected = TqlParser.ParseAggregate("| join (| stats count(*) as total by @Service | fields @Service, @Service as svc, total) on svc");
        var plain = TqlParser.ParseAggregate("| join (| stats count(*) as total by @Service as s | fields s, s as t, total) on s");
        var bare = TqlParser.ParseAggregate("| join (| stats count(*) as total by team | fields team as t, team, total) on t");

        Assert.Equal(["n"], evaluated.Pipeline!.Joins.Single().Fields.Select(f => f.Name));
        Assert.Equal(["total"], projected.Pipeline!.Joins.Single().Fields.Select(f => f.Name));
        Assert.Equal(["t", "total"], plain.Pipeline!.Joins.Single().Fields.Select(f => f.Name));
        Assert.Equal(["total"], bare.Pipeline!.Joins.Single().Fields.Select(f => f.Name));
    }

    // What the editor offers after on (Sol r4): a built-in's name in any case, a key named by an eval of itself, a time
    // key matched by @Timestamp; a key a parse names anew is no longer one, and a column needs a plain name to join.
    [Fact]
    public void Joins_the_editor_offers_parse()
    {
        Assert.Equal(2, TqlParser.ParseAggregate("| join (| stats count(*) as n by @Service, Host) on @service, Host").Pipeline!.Joins.Single().Keys.Count);
        Assert.Single(TqlParser.ParseAggregate("| join (| stats count(*) as n by svc | eval svc = svc) on svc").Pipeline!.Joins);
        Assert.Single(TqlParser.ParseAggregate("| join (| stats count(*) as n by time(1h) as t) on t = @Timestamp").Pipeline!.Joins);
        Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| join (| stats count(*) as n by time(1h)) on time(1h) = @Service"));
        Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| join (| stats count(*) as n, max(Elapsed) by @Service) on @Service"));

        // After stats, a time key's value is a time column of the rows, by its as name (Opus r6).
        Assert.Single(TqlParser.ParseAggregate("| stats count(*) as c by time(1h) as w, @Service | join (| stats count(*) as n by time(1h) as t | stats sum(n) as s by t) on t = w").Pipeline!.Joins);
        Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("| stats count(*) as c by time(1h) as w | join (| stats count(*) as n by time(1h)) on time(1h) = c"));

        // A key grouping an earlier time column is a time too (Opus r5).
        foreach (var joined in (string[])[
            "| stats count(*) as n by time(1h) as t | stats sum(n) as s by t",
            "| stats count(*) as n by time(1h) as t | eval u = t | stats sum(n) as s by u",
            "| stats count(*) as n by time(1h) as t | fields t as u, n | stats sum(n) as s by u",
        ])
        {
            var key = joined[(joined.LastIndexOf(" by ", StringComparison.Ordinal) + 4)..];
            Assert.Single(TqlParser.ParseAggregate($"| join ({joined}) on {key} = @Timestamp").Pipeline!.Joins);
            Assert.Throws<TqlException>(() => TqlParser.ParseAggregate($"| join ({joined}) on {key} = @Service"));
        }
    }

    [Fact]
    public void A_joined_query_has_its_own_scope()
    {
        // The outer field n isn't the joined query's n: there, n is an attribute of the events.
        var query = TqlParser.ParseAggregate("| eval n = 1 | join (n > 5 | stats count(*) as m by @Service) on @Service");
        var join = query.Pipeline!.Joins.Single();
        Assert.IsType<AttributeProperty>(((Comparison)join.Query.Where!).Property);

        // ... and computed fields and variables are its too.
        var variables = QueryVariables.Of(new Dictionary<string, IReadOnlyList<string>?> { ["svc"] = ["api"] });
        var bound = TqlParser.ParseAggregate("| join (@Service = {{svc}} and $route = '/' | stats count(*) as n by @Service) on @Service", new ComputedFields([("route", "Http.Route")]), variables);
        Assert.Contains("'api'", bound.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Sizes_and_reads_count_the_joined_query()
    {
        var plain = TqlParser.ParseAggregate("| stats count(*) as n by @Service");
        var joined = TqlParser.ParseAggregate("| stats count(*) as n by @Service | join (A = 1 and B = 2 | stats count(*) as m by @Service) on @Service");
        Assert.True(joined.Size() > plain.Size() + 5);
        Assert.Equal(2, joined.PathReads().Reads);
        Assert.Contains(joined.Properties(), p => p.Property is AttributeProperty { Path: ["B"] });

        // Totals are the whole query's: what the joined query and the query read together is refused, each alone not.
        static string Fields(string name) =>
            $"| eval x = a + a + a + a | eval y = x + x + x + x | eval z = y + y + y + y | stats sum(z) as {name}1, max(z) as {name}2, min(z) as {name}3, avg(z) as {name}4 by @Service";
        TqlParser.ParseAggregate($"b = 1 {Fields("j")}");
        TqlParser.ParseAggregate(Fields("s"));
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate($"{Fields("s")} | join (b = 1 {Fields("j")}) on @Service"));
        Assert.Contains("reads attributes too many times as it runs: 513,", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_event_filter_narrows_the_joined_queries_too()
    {
        var query = TqlParser.ParseAggregate($"@Level = 'Error' | join {Deploys} on @Service | join (| stats count(*) as all)");
        var filter = TqlParser.Parse("@Environment = 'prod'");
        var narrowed = query.AndEvents(filter, first: true);

        Assert.Equal(
            "((@Environment = 'prod') and (@Level = 'Error')) | join (((@Environment = 'prod') and (@EventType = 1)) | stats count(*) as deploys by @Service) on @Service "
            + "| join ((@Environment = 'prod') | stats count(*) as all)",
            narrowed.ToString());
        Assert.Equal(query.ToString(), query.WithEventFilter(w => w).ToString());
    }

    [Fact]
    public void A_join_is_never_read_from_a_rollup()
    {
        Assert.NotNull(RollupMatcher.Selected(TqlParser.ParseAggregate("| stats count(*) as n by @Service")));
        Assert.Null(RollupMatcher.Selected(TqlParser.ParseAggregate("| stats count(*) as n by @Service | join (| stats count(*) as total)")));
        Assert.Null(RollupMatcher.Selected(TqlParser.ParseAggregate($"| join {Deploys} on @Service | stats count(*) as n by @Service")));
    }

    // The joined query reads the same events (the caller's conditions: the time range) with its own filter, its rows
    // numbered: one past MaxJoinRows fails the statement, one of each key text joined; the rows' values match its keys' text.
    [Fact]
    public void Translates_a_join_on_duckdb()
    {
        var query = TqlParser.ParseAggregate($"@Level = 'Error' | join {Deploys} on @Service | where deploys > 0 | stats count(*) as n, max(deploys) as d by @Service");
        var statement = SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", ["timestamp >= $from"], "$limit");
        Assert.Equal(
            "SELECT tql_c0 AS tql_o0, tql_c1 AS tql_o1, tql_c2 AS tql_o2 FROM (SELECT service AS tql_c0, count(*) AS tql_c1, max(list_filter([CAST(tql_q0_0 AS DOUBLE)], lambda v: isfinite(v))[1]) AS tql_c2 "
            + "FROM events LEFT JOIN (SELECT * FROM (SELECT *, row_number() OVER () AS tql_q0_n, row_number() OVER (PARTITION BY tql_q0_k0) AS tql_q0_m FROM (SELECT tql_c0 AS tql_q0_k0, tql_c1 AS tql_q0_0 FROM "
            + "(SELECT service AS tql_c0, count(*) AS tql_c1 FROM events WHERE timestamp >= $from AND (template_hash = $tql0) GROUP BY tql_c0) AS tql_s LIMIT 100001) AS tql_q0_r) AS tql_q0_c "
            + "WHERE CASE WHEN tql_q0_n > 100000 THEN error('TELLTAIL_JOIN_ROWS_EXCEEDED') ELSE tql_q0_m = 1 END) AS tql_q0 ON service = tql_q0.tql_q0_k0 "
            + "WHERE timestamp >= $from AND (level = $tql1) AND coalesce(list_filter([CAST(tql_q0_0 AS DOUBLE)], lambda v: isfinite(v))[1] > CAST($tql2 AS DOUBLE), false) GROUP BY tql_c0) AS tql_s "
            + "ORDER BY list_filter([CAST(tql_c1 AS DOUBLE)], lambda v: isfinite(v))[1] DESC NULLS LAST, tql_c0 ASC NULLS LAST LIMIT $limit",
            statement.Sql);
        Assert.Equal([1.0, "Error", 0.0], statement.Parameters.Select(p => p.Value));
    }

    // ClickHouse: the joined columns nullable (a left join fills others with defaults), the events' key kept theirs.
    [Fact]
    public void Translates_a_join_on_clickhouse()
    {
        var query = TqlParser.ParseAggregate($"@Level = 'Error' | join {Deploys} on @Service | where deploys > 0 | stats count(*) as n, max(deploys) as d by @Service");
        var statement = SqlTranslator.TranslateAggregate(query, ClickHouseDialect.Instance, "events", ["timestamp >= {from:DateTime64(9)}"], "{limit:UInt32}");
        Assert.Equal(
            "SELECT tql_c0 AS tql_o0, tql_c1 AS tql_o1, tql_c2 AS tql_o2 FROM (SELECT service AS tql_c0, count(*) AS tql_c1, max(arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_q0_0))])[1]) AS tql_c2 "
            + "FROM events LEFT JOIN (SELECT * FROM (SELECT *, row_number() OVER () AS tql_q0_n, row_number() OVER (PARTITION BY tql_q0_k0) AS tql_q0_m FROM (SELECT tql_c0 AS tql_q0_k0, toNullable(tql_c1) AS tql_q0_0 FROM "
            + "(SELECT service AS tql_c0, count(*) AS tql_c1 FROM events WHERE timestamp >= {from:DateTime64(9)} AND (template_hash = toFloat64({tql0:String})) GROUP BY tql_c0) AS tql_s LIMIT 100001) AS tql_q0_r) AS tql_q0_c "
            + "WHERE throwIf(tql_q0_n > 100000, 'TELLTAIL_JOIN_ROWS_EXCEEDED') = 0 AND (tql_q0_m = 1)) AS tql_q0 ON if(timestamp = timestamp, service, NULL) = tql_q0.tql_q0_k0 "
            + "WHERE timestamp >= {from:DateTime64(9)} AND (level = {tql1:String}) AND coalesce(arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_q0_0))])[1] > toFloat64({tql2:String}), false) GROUP BY tql_c0) AS tql_s "
            + "ORDER BY arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_c1))])[1] DESC NULLS LAST, tql_c0 ASC NULLS LAST LIMIT {limit:UInt32}",
            statement.Sql);
    }

    // After stats, the join is of its rows; without keys, on true.
    [Fact]
    public void Translates_a_join_after_stats_without_keys()
    {
        var query = TqlParser.ParseAggregate("| stats count(*) as n by @Service | join inner (| stats count(*) as total) | eval share = n / total");
        Assert.Equal(
            "SELECT tql_c0 AS tql_o0, tql_c1 AS tql_o1, tql_q0_0 AS tql_o2, (list_filter([(list_filter([CAST(tql_c1 AS DOUBLE)], lambda v: isfinite(v))[1] / "
            + "list_filter([list_filter([CAST(tql_q0_0 AS DOUBLE)], lambda v: isfinite(v))[1]], lambda v: v <> 0)[1])], lambda v: isfinite(v))[1] + 0) AS tql_o3 "
            + "FROM (SELECT service AS tql_c0, count(*) AS tql_c1 FROM events GROUP BY tql_c0) AS tql_s INNER JOIN (SELECT * FROM (SELECT *, row_number() OVER () AS tql_q0_n FROM "
            + "(SELECT tql_c0 AS tql_q0_0 FROM (SELECT count(*) AS tql_c0 FROM events) AS tql_s LIMIT 100001) AS tql_q0_r) AS tql_q0_c "
            + "WHERE CASE WHEN tql_q0_n > 100000 THEN error('TELLTAIL_JOIN_ROWS_EXCEEDED') ELSE true END) AS tql_q0 ON true "
            + "ORDER BY list_filter([CAST(tql_c1 AS DOUBLE)], lambda v: isfinite(v))[1] DESC NULLS LAST, tql_c0 ASC NULLS LAST LIMIT 1",
            SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "1").Sql);
        Assert.Equal(
            "SELECT tql_c0 AS tql_o0, tql_c1 AS tql_o1, tql_q0_0 AS tql_o2, (arrayFilter(v -> isFinite(v), [toNullable((arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_c1))])[1] / "
            + "nullIf(arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_q0_0))])[1], 0)))])[1] + 0) AS tql_o3 "
            + "FROM (SELECT service AS tql_c0, count(*) AS tql_c1 FROM events GROUP BY tql_c0) AS tql_s INNER JOIN (SELECT * FROM (SELECT *, row_number() OVER () AS tql_q0_n FROM "
            + "(SELECT toNullable(tql_c0) AS tql_q0_0 FROM (SELECT count(*) AS tql_c0 FROM events) AS tql_s LIMIT 100001) AS tql_q0_r) AS tql_q0_c "
            + "WHERE throwIf(tql_q0_n > 100000, 'TELLTAIL_JOIN_ROWS_EXCEEDED') = 0) AS tql_q0 ON true "
            + "ORDER BY arrayFilter(v -> isFinite(v), [toNullable(toFloat64(tql_c1))])[1] DESC NULLS LAST, tql_c0 ASC NULLS LAST LIMIT 1",
            SqlTranslator.TranslateAggregate(query, ClickHouseDialect.Instance, "events", [], "1").Sql);
    }

    // A time key matches the time itself; a number (or an attribute's JSON) its text. A joined query with a limit (of at
    // most TqlParser.MaxLimit rows) keeps its order and needs no count; groups of the same key text are one row.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Translates_time_and_number_keys(bool clickHouse)
    {
        var query = TqlParser.ParseAggregate(
            "| stats count(*) as n by time(1h), StatusCode | join (| stats count(*) as all by time(1h), StatusCode as s | sort all desc | limit 10) on time(1h), s = StatusCode");
        var sql = SqlTranslator.TranslateAggregate(query, clickHouse ? ClickHouseDialect.Instance : DuckDbDialect.Instance, "events", [], "1").Sql;

        Assert.Contains("AS tql_q0_k1, " + (clickHouse ? "toNullable(tql_c2)" : "tql_c2") + " AS tql_q0_0 FROM", sql, StringComparison.Ordinal);
        Assert.Contains(") AS tql_q0 ON tql_c0 = tql_q0.tql_q0_k0 AND coalesce(", sql, StringComparison.Ordinal);
        Assert.Contains("DESC NULLS LAST, tql_c0 ASC, ", sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT 10) AS tql_q0_r) AS tql_q0_c WHERE tql_q0_m = 1) AS tql_q0 ON", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("tql_q0_n", sql, StringComparison.Ordinal);
    }

    // A source that isn't a table (the embedded store's segments and hot table) is written once, read by each query.
    [Fact]
    public void A_source_that_isnt_a_table_is_written_once()
    {
        const string Source = "(SELECT * FROM events UNION ALL SELECT * FROM read_parquet(['a'])) AS e";
        var query = TqlParser.ParseAggregate($"| join {Deploys} on @Service | stats count(*) as n by @Service");
        var sql = SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, Source, ["timestamp >= $from"], "1").Sql;

        Assert.StartsWith($"WITH tql_e AS NOT MATERIALIZED (SELECT * FROM {Source}) SELECT ", sql, StringComparison.Ordinal);
        Assert.Single(sql.Split("read_parquet")[1..]);
        Assert.Contains("FROM tql_e LEFT JOIN (SELECT * FROM (SELECT *, row_number() OVER () AS tql_q0_n, row_number() OVER (PARTITION BY tql_q0_k0) AS tql_q0_m FROM (SELECT tql_c0 AS tql_q0_k0, tql_c1 AS tql_q0_0 FROM (SELECT service AS tql_c0, count(*) AS tql_c1 FROM tql_e WHERE timestamp >= $from AND", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("WITH", SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "1").Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("WITH", SqlTranslator.TranslateAggregate(TqlParser.ParseAggregate("| stats count(*)"), DuckDbDialect.Instance, Source, [], "1").Sql, StringComparison.Ordinal);
    }
}
