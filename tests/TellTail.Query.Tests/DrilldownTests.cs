namespace TellTail.Query.Tests;

/// <summary>
/// <see cref="Drilldown"/>: what a clicked result row filters by. The web writes <c>where and key = literal ...</c>; these
/// check what the server gives it, and that every such filter parses back to the comparisons meant.
/// </summary>
public sealed class DrilldownTests
{
    private static readonly ComputedFields Computed = new([("kb", "Bytes / 1024"), ("route", "Http.Route")]);

    [Theory]
    // No where, a plain comparison (its pair dropped), an and run (flat, no pair), an or and a not (kept in their pair).
    [InlineData("select count(*) group by @Service", null)]
    [InlineData("select count(*) where @Level = 'Error' group by @Service", "@Level = 'Error'")]
    [InlineData("select count(*) where @Level = 'Error' and Elapsed > 100 and not has(x) group by @Service", "(@Level = 'Error') and (Elapsed > 100) and (not has(x))")]
    [InlineData("select count(*) where @Level = 'Error' or @Level = 'Fatal'", "((@Level = 'Error') or (@Level = 'Fatal'))")]
    [InlineData("select count(*) where not @Level = 'Error'", "(not (@Level = 'Error'))")]
    [InlineData("select count(*) where 'time''out'", "@Message ci_contains 'time''out'")]
    [InlineData("select count(*) where Tags[?] = 'a'", "Tags[?] = 'a'")]
    [InlineData("select count(*) where @Service in ['a', 'b']", "@Service in ['a', 'b']")]
    [InlineData("select count(*) where has(x)", "has(x)")]
    [InlineData("select count(*) where Bytes / 2 > 10", "(Bytes / 2) > 10")]
    public void Where_is_the_querys_printed_to_take_more_conditions(string query, string? where)
    {
        var drilldown = Drilldown.Of(TqlParser.ParseAggregate(query))!;

        Assert.Equal(where, drilldown.Where);
        if (where is not null)
        {
            // Followed by and, it still reads as the where and the condition.
            var parsed = TqlParser.Parse(where + " and @Service = 'x'");
            var and = Assert.IsType<AndPredicate>(parsed);
            Assert.Equal(TqlParser.ParseAggregate(query).Where!.ToQueryText(), Unwrap(and).ToQueryText());
        }
    }

    [Theory]
    [InlineData("select count(*) group by @Service, @Level", new[] { "@Service", "@Level", null })]
    [InlineData("select count(*), sum(Bytes) group by time(5m), Http.Route", new[] { null, "Http.Route", null, null })]
    [InlineData("select count(*) group by `http.method`, @Resource.`k8s pod`, @Resource.service.version", new[] { "`http.method`", "@Resource.`k8s pod`", "@Resource.service.version", null })]
    [InlineData("select count(*) group by `not`, `if`, `in`", new[] { "`not`", "`if`", "in", null })]
    [InlineData("select count(*) group by @EventType, @Pattern, @ErrorGroup", new[] { "@EventType", "@Pattern", "@ErrorGroup", null })]
    [InlineData("select count(*) group by Elapsed - Elapsed % 100", new[] { "(Elapsed - (Elapsed % 100))", null })]
    [InlineData("select count(*) group by -Elapsed", new[] { "(-Elapsed)", null })]
    [InlineData("select count(*) group by if @Level = 'Error' then 'bad' else 'ok'", new[] { "(if (@Level = 'Error') then 'bad' else 'ok')", null })]
    [InlineData("select count(*) group by lower(@Service), length(Name), substring(Name, 1, 2), typeof(x), extract(@Message, 'id=(\\d+)')", new[] { "lower(@Service)", "length(Name)", "substring(Name, 1, 2)", "typeof(x)", "extract(@Message, 'id=(\\d+)')", null })]
    [InlineData("select count(*) group by hour_of_day(@Timestamp), day_of_week(@Timestamp)", new[] { "hour_of_day(@Timestamp)", "day_of_week(@Timestamp)", null })]
    [InlineData("select count(*) group by $kb, $route", new[] { "$kb", "$route", null })]
    public void Keys_are_each_group_keys_text_to_compare(string query, string?[] keys)
    {
        var drilldown = Drilldown.Of(TqlParser.ParseAggregate(query, Computed), Computed)!;

        Assert.Equal(keys, drilldown.Keys);
        Assert.Null(drilldown.Metric);
    }

    [Theory]
    [InlineData("select count(*) group by time(5m)", 300_000L)]
    [InlineData("select count(*) group by @Service, time(1d)", 86_400_000L)]
    [InlineData("select count(*) group by time(1s)", 1000L)]
    [InlineData("select count(*) group by @Service", null)]
    public void Bucket_is_the_time_buckets_width(string query, long? bucket) =>
        Assert.Equal(bucket, Drilldown.Of(TqlParser.ParseAggregate(query))!.Bucket);

    // Each key = each kind of literal the web writes for a value its column can hold (text with a quote, numbers,
    // booleans, null): parses to a comparison of that key with that value, for every kind of key a query can group by.
    [Theory]
    [InlineData("select count(*) where @Level = 'Error' group by @Service, Http.Route, Elapsed - Elapsed % 100, if x = 1 then 'a' else 'b', lower(Name), $kb, $route, @EventType")]
    public void Every_key_compares_with_every_literal_its_values_take(string query)
    {
        var parsedQuery = TqlParser.ParseAggregate(query, Computed);
        var drilldown = Drilldown.Of(parsedQuery, Computed)!;
        string[] text = ["'O''Brien'", "''", "'é ☕'"];
        string[] numbers = ["-3", "1.5", "1e+21", "5e-7", "12345678901234567890"];
        for (var i = 0; i < drilldown.Keys.Count; i++)
        {
            if (drilldown.Keys[i] is not { } key)
            {
                continue;
            }

            string[] literals = parsedQuery.Columns[i].Type switch
            {
                ColumnType.String => [.. text, "null"],
                ColumnType.Number => [.. numbers, "null"],
                _ => [.. text, .. numbers, "true", "false", "null"],
            };
            foreach (var literal in literals)
            {
                var filter = $"{drilldown.Where} and {key} = {literal}";
                var parsed = TqlParser.Parse(filter, TqlTarget.Events, Computed);

                var and = Assert.IsType<AndPredicate>(parsed);
                Assert.Equal("(@Level = 'Error')", and.Left.ToString());
                var right = and.Right switch
                {
                    Comparison c => (c.Property.ToString(), c.Operator, c.Value.ToString()),
                    ValueComparison v => (v.Left.ToString(), v.Operator, v.Right.ToString()),
                    var other => throw new InvalidOperationException(other.ToString()),
                };
                Assert.Equal(ComparisonOperator.Equal, right.Item2);
                Assert.Equal(TqlParser.Parse(key + " = null", TqlTarget.Events, Computed) switch
                {
                    Comparison c => c.Property.ToString(),
                    ValueComparison v => v.Left.ToString(),
                    _ => "",
                }, right.Item1);
            }
        }
    }

    [Fact]
    public void Variables_and_filters_are_written_into_where()
    {
        var variables = QueryVariables.Of(new Dictionary<string, IReadOnlyList<string>?> { ["svc"] = ["api", "it's"], ["lvl"] = null });
        var query = TqlParser.ParseAggregate("select count(*) where @Service = {{svc}} and @Level = {{lvl}} group by @Level", variables: variables);

        Assert.Equal("@Service in ['api', 'it''s']", Drilldown.Of(query)!.Where);
    }

    [Fact]
    public void An_if_kept_on_a_variable_set_to_all_has_no_drilldown()
    {
        // All leaves sum(if ... then 1 else 0) as is, printed with the variable: no filter can stand for it.
        var variables = QueryVariables.Of(new Dictionary<string, IReadOnlyList<string>?> { ["v"] = null });
        var query = TqlParser.ParseAggregate("select count(*) where (if @Service = {{v}} then 1 else 0) > 0 group by @Level", variables: variables);
        Assert.Contains("{{v}}", query.Where!.ToQueryText(), StringComparison.Ordinal);

        Assert.Null(Drilldown.Of(query));
    }

    [Fact]
    public void A_key_whose_comparison_wouldnt_parse_is_left_out()
    {
        // An if kept on All prints with the variable: the key can't be compared, the rest still can.
        var variables = QueryVariables.Of(new Dictionary<string, IReadOnlyList<string>?> { ["v"] = null });
        var query = TqlParser.ParseAggregate("select count(*) group by @Service, if @Service = {{v}} then 'a' else 'b'", variables: variables);

        Assert.Equal(["@Service", null, null], Drilldown.Of(query)!.Keys);
    }

    [Fact]
    public void A_key_with_an_all_variables_part_is_compared_as_it_runs()
    {
        // All drops its side of the and: the key prints (and compares) as the side that runs.
        var variables = QueryVariables.Of(new Dictionary<string, IReadOnlyList<string>?> { ["v"] = null });
        var query = TqlParser.ParseAggregate("select count(*) group by if @Service = {{v}} and @Level = 'Error' then 'a' else 'b'", variables: variables);

        Assert.Equal(["(if (@Level = 'Error') then 'a' else 'b')", null], Drilldown.Of(query)!.Keys);
    }

    // A long run in an if's condition, every other comparison on All (Opus r3: the now() checks walked both sides of
    // each part as well as the side that runs, 2^130 visits for 65 parts, and hung the request): it is walked as it runs.
    [Fact]
    public void A_long_run_partly_on_all_is_walked_once()
    {
        var variables = QueryVariables.Of(new Dictionary<string, IReadOnlyList<string>?> { ["v"] = null });
        var terms = string.Concat(Enumerable.Range(1000, 65).Select(i => $" and @Service = {{{{v}}}} and Status != {i}"));
        var now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        var signals = TqlParser.Parse("@Timestamp > now() - 1h");
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var where = Drilldown.Of(TqlParser.ParseAggregate($"select count(*) where (if @Level = 'Error'{terms} then 1 else 0) = 1", variables: variables), now: now, signals: signals);
        var key = Drilldown.Of(TqlParser.ParseAggregate($"select count(*) group by if @Level = 'Error'{terms} then 'a' else 'b'", variables: variables), now: now, signals: signals);

        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.NotNull(where);
        Assert.StartsWith("(@Timestamp > '2026-12-03T09:00:00.0000000Z') and ((if ((@Level = 'Error') and (Status != 1000) and ", where.Where, StringComparison.Ordinal);
        Assert.StartsWith("(if ((@Level = 'Error') and (Status != 1000) and ", key!.Keys[0], StringComparison.Ordinal);
    }

    // A number expression's group of no value holds its NaN and ±infinity (results hold neither), which "= null" alone
    // misses for infinity; keys that can't overflow have none.
    [Fact]
    public void Nulls_of_number_expressions_that_can_overflow_take_infinity_too()
    {
        var query = TqlParser.ParseAggregate(
            "select count(*) group by @Service, N * 10, -(N * 10), length(Name), $kb, $route, if x = 1 then N * 2 else 0, if x = 1 then 'a' else 'b'", Computed);
        var drilldown = Drilldown.Of(query, Computed)!;

        const string max = "1.7976931348623157E+308";
        string Overflow(string key) => $"({key} = null or {key} > {max} or {key} < -{max})";
        Assert.Equal(
            [null, Overflow("(N * 10)"), Overflow("(-(N * 10))"), null, Overflow("$kb"), null, Overflow("(if (x = 1) then (N * 2) else 0)"), null, null],
            drilldown.Nulls);
        foreach (var filter in drilldown.Nulls!.OfType<string>())
        {
            Assert.IsType<OrPredicate>(TqlParser.Parse(filter, TqlTarget.Events, Computed));
        }

        Assert.Null(Drilldown.Of(TqlParser.ParseAggregate("select count(*) group by @Service, length(Name)"))!.Nulls);
    }

    // now() is the instant the query ran: opened later, the where still means the same events.
    [Fact]
    public void Now_is_written_in_as_the_instant_the_query_ran()
    {
        var now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        var query = TqlParser.ParseAggregate("select count(*) where @Timestamp > now() - 1h and @Timestamp <= now() group by @Service");

        var where = Drilldown.Of(query, now: now)!.Where!;

        Assert.Equal("(@Timestamp > '2026-12-03T09:00:00.0000000Z') and (@Timestamp <= '2026-12-03T10:00:00.0000000Z')", where);
        var parsed = Assert.IsType<AndPredicate>(TqlParser.Parse(where));
        Assert.Equal(now.AddHours(-1), Assert.IsType<TimestampLiteral>(Assert.IsType<Comparison>(parsed.Left).Value).Value);
        Assert.Equal("((@Timestamp > (now() - 1h)) and (@Timestamp <= now()))", query.Where!.ToString());
        Assert.Equal("@Timestamp > (now() - 1h)", Drilldown.Of(TqlParser.ParseAggregate("select count(*) where @Timestamp > now() - 1h"))!.Where);
        Assert.Equal(
            "metric max(cpu) where @Timestamp > '2026-12-03T09:00:00.0000000Z'",
            $"metric max(cpu) where {Drilldown.Of(TqlParser.ParseMetric("metric max(cpu) where @Timestamp > now() - 1h"), now)?.Where}");
    }

    // A group key's now() is the instant too: opened later, the row 'new' still means the events it counted. Its
    // overflow filter is built from that text, so it has none either.
    [Fact]
    public void Now_in_a_group_key_is_written_in_as_the_instant_the_query_ran()
    {
        var now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        var query = TqlParser.ParseAggregate(
            "select count(*) group by if @Timestamp > now() - 1h then 'new' else 'old', if @Timestamp > now() then N * 2 else 0, @Service");

        var drilldown = Drilldown.Of(query, now: now)!;

        Assert.Equal(
            ["(if (@Timestamp > '2026-12-03T09:00:00.0000000Z') then 'new' else 'old')", "(if (@Timestamp > '2026-12-03T10:00:00.0000000Z') then (N * 2) else 0)", "@Service", null],
            drilldown.Keys);
        Assert.DoesNotContain(drilldown.Keys.Concat(drilldown.Nulls!), k => k is not null && k.Contains("now()", StringComparison.Ordinal));
        Assert.Contains("'2026-12-03T10:00:00.0000000Z'", drilldown.Nulls![1], StringComparison.Ordinal);
        Assert.Equal(now, drilldown.Now);
        Assert.IsType<ValueComparison>(TqlParser.Parse(drilldown.Keys[0] + " = 'new'"));

        // Without the instant, now() stays (and Now is left out).
        var unpinned = Drilldown.Of(query)!;
        Assert.Equal("(if (@Timestamp > (now() - 1h)) then 'new' else 'old')", unpinned.Keys[0]);
        Assert.Null(unpinned.Now);
    }

    // A computed field defined with now() prints as $recent, which reads now() again when opened: as a key it is left
    // out (the filter is wider, and says so), and in the where there is no drilldown.
    [Fact]
    public void A_computed_field_defined_with_now_is_not_read_again()
    {
        var computed = new ComputedFields([("recent", "if @Timestamp > now() - 1h then 'new' else 'old'"), ("kb", "Bytes / 1024")]);
        var now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

        var grouped = Drilldown.Of(TqlParser.ParseAggregate("select count(*) group by $recent, $kb, if $recent = 'new' then 1 else 0", computed), computed, now)!;
        Assert.Equal([null, "$kb", null, null], grouped.Keys);
        // Left out for reading now() again, which the web says (not that no filter stands for it).
        Assert.Equal([true, false, true, false], grouped.ReadsNow);
        Assert.Null(Drilldown.Of(TqlParser.ParseAggregate("select count(*) group by $kb, Tags", computed), computed, now)!.ReadsNow);
        Assert.Null(Drilldown.Of(TqlParser.ParseAggregate("select count(*) where $recent = 'new' group by @Service", computed), computed, now));
        Assert.Null(Drilldown.Of(TqlParser.ParseAggregate("select count(*) where @Level = 'Error' and (if $recent = 'new' then 1 else 0) > 0", computed), computed, now));
        Assert.Equal("$kb > 1", Drilldown.Of(TqlParser.ParseAggregate("select count(*) where $kb > 1", computed), computed, now)!.Where);
    }

    // Signals with now() are written into the where as they ran (and the row opens without them); others are opened
    // again by id, as they hold the same events whenever they are read.
    [Fact]
    public void Signals_with_now_are_written_in_as_they_ran()
    {
        var computed = new ComputedFields([("recent", "if @Timestamp > now() - 1h then 'new' else 'old'")]);
        var now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        var query = TqlParser.ParseAggregate("select count(*) where @Level = 'Error' group by @Service", computed);

        var recent = Drilldown.Of(query, computed, now, TqlParser.Parse("@Timestamp >= now() - 30m or @Service = 'api'"))!;
        Assert.True(recent.SignalsInWhere);
        Assert.Equal("((@Timestamp >= '2026-12-03T09:30:00.0000000Z') or (@Service = 'api')) and (@Level = 'Error')", recent.Where);
        var alone = Drilldown.Of(TqlParser.ParseAggregate("select count(*)"), computed, now, TqlParser.Parse("@Timestamp >= now() - 30m"))!;
        Assert.Equal("@Timestamp >= '2026-12-03T09:30:00.0000000Z'", alone.Where);

        var plain = Drilldown.Of(query, computed, now, TqlParser.Parse("@Service = 'api'"))!;
        Assert.False(plain.SignalsInWhere);
        Assert.Equal("@Level = 'Error'", plain.Where);

        // One whose computed field reads now() can't be written in.
        Assert.Null(Drilldown.Of(query, computed, now, TqlParser.Parse("$recent = 'new'", computed: computed)));
    }

    [Theory]
    [InlineData("metric rate(http.server.requests)", "metric rate(http.server.requests)", null, null, new string?[] { null }, null)]
    [InlineData("metric avg(cpu) where host = 'a' or host = 'b' group by time(1m), host", "metric avg(cpu)", "((host = 'a') or (host = 'b'))", "time(1m), host", new[] { null, "host", null }, 60_000L)]
    [InlineData("metric percentile('a-b', 95) where @Service = 'api' group by @Resource.`k8s pod`", "metric percentile('a-b', 95)", "@Service = 'api'", "@Resource.`k8s pod`", new[] { "@Resource.`k8s pod`", null }, null)]
    public void Metric_queries_open_in_the_explorer(string query, string metric, string? where, string? groupBy, string?[] keys, long? bucket)
    {
        var drilldown = Drilldown.Of(TqlParser.ParseMetric(query))!;

        Assert.Equal(metric, drilldown.Metric);
        Assert.Equal(where, drilldown.Where);
        Assert.Equal(groupBy, drilldown.GroupBy);
        Assert.Equal(keys, drilldown.Keys);
        Assert.Equal(bucket, drilldown.Bucket);

        // As the web writes it, with each key equal to a value: a metric query.
        var conditions = string.Join(" and ", new[] { where }.Concat(keys.OfType<string>().Select(k => $"{k} = 'x'")).OfType<string>());
        var written = metric + (conditions.Length > 0 ? " where " + conditions : "") + (groupBy is null ? "" : " group by " + groupBy);
        Assert.Equal(TqlParser.ParseMetric(query).GroupBy.Count, TqlParser.ParseMetric(written).GroupBy.Count);
    }

    // A metric's number expression key overflows into its group of no value too (Gemini r4: it opened "= null" alone),
    // and the filter for it is a metric query's where.
    [Fact]
    public void Metric_nulls_of_number_expressions_take_infinity_too()
    {
        var drilldown = Drilldown.Of(TqlParser.ParseMetric("metric max(cpu) group by time(1m), N * 10, host"))!;

        const string max = "1.7976931348623157E+308";
        Assert.Equal([null, $"((N * 10) = null or (N * 10) > {max} or (N * 10) < -{max})", null, null], drilldown.Nulls);
        Assert.Equal([null, "(N * 10)", "host", null], drilldown.Keys);
        Assert.Null(drilldown.ReadsNow);
        TqlParser.ParseMetric($"{drilldown.Metric} where {drilldown.Nulls![1]} group by {drilldown.GroupBy}");
        Assert.Null(Drilldown.Of(TqlParser.ParseMetric("metric max(cpu) group by host"))!.Nulls);
    }

    // The and run as written: its last condition is the one appended.
    private static Predicate Unwrap(AndPredicate and) => and.Left;
}
