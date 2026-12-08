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

    // The and run as written: its last condition is the one appended.
    private static Predicate Unwrap(AndPredicate and) => and.Left;
}
