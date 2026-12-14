using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>
/// Dashboard variables (<c>{{name}}</c>) and ad-hoc filters: binding their values as literals, All, errors, and SQL on
/// both dialects (values only ever as parameters).
/// </summary>
public sealed class VariableTests
{
    private static QueryVariables Vars(params (string Name, string[]? Values)[] values) =>
        QueryVariables.Of(values.ToDictionary(v => v.Name, v => (IReadOnlyList<string>?)v.Values));

    private static string? Where(string query, QueryVariables variables) =>
        TqlParser.ParseAggregate(query, variables: variables).Where?.ToString();

    [Theory]
    [InlineData("@Service = {{service}}", new[] { "api" }, "(@Service = 'api')")]
    [InlineData("@Service = {{ service }}", new[] { "api" }, "(@Service = 'api')")]
    [InlineData("@Service = {{SERVICE}}", new[] { "api" }, "(@Service = 'api')")]
    [InlineData("@Service = {{service}}", new[] { "api", "web" }, "(@Service in ['api', 'web'])")]
    [InlineData("@Service != {{service}}", new[] { "api", "web" }, "(@Service not in ['api', 'web'])")]
    [InlineData("@Service in {{service}}", new[] { "api" }, "(@Service in ['api'])")]
    [InlineData("@Service not in {{service}}", new[] { "api", "web" }, "(@Service not in ['api', 'web'])")]
    [InlineData("StatusCode = {{service}}", new[] { "500" }, "(StatusCode in [500, '500'])")]
    [InlineData("StatusCode in {{service}}", new[] { "500", "x" }, "(StatusCode in [500, '500', 'x'])")]
    [InlineData("Enabled = {{service}}", new[] { "true" }, "(Enabled in [true, 'true'])")]
    [InlineData("Elapsed > {{service}}", new[] { "-1.5" }, "(Elapsed > -1.5)")]
    [InlineData("Elapsed > {{service}}", new[] { "abc" }, "(Elapsed > 'abc')")]
    [InlineData("@EventType >= {{service}}", new[] { "250" }, "(@EventType >= 250)")]
    [InlineData("Bytes / 1024 = {{service}}", new[] { "1", "2" }, "(((Bytes / 1024) = 1) or ((Bytes / 1024) = 2))")]
    [InlineData("Bytes / 1024 != {{service}}", new[] { "1", "2" }, "(((Bytes / 1024) != 1) and ((Bytes / 1024) != 2))")]
    [InlineData("@Resource.host = {{service}}", new[] { "500" }, "(@Resource.host = '500')")]
    [InlineData("@Message ci_contains {{service}}", new[] { "a", "b" }, "((@Message ci_contains 'a') or (@Message ci_contains 'b'))")]
    [InlineData("Path like {{service}}", new[] { "/api/%" }, "(Path like '/api/%')")]
    [InlineData("Tags[?] = {{service}}", new[] { "beta" }, "(Tags[?] = 'beta')")]
    [InlineData("@Level >= {{service}}", new[] { "warning" }, "(@Level >= 'Warning')")]
    [InlineData("@Service = {{service}} and @Level = 'Error'", new[] { "api" }, "((@Service = 'api') and (@Level = 'Error'))")]
    public void Values_become_literals(string condition, string[] values, string expected)
    {
        Assert.Equal(expected, Where($"select count(*) where {condition}", Vars(("service", values))));

        // The literal-written query it stands for parses back to the same.
        Assert.Equal(expected, TqlParser.Parse(expected).ToString());
    }

    [Theory]
    [InlineData("@Service = {{service}}", null)]
    [InlineData("@Service in {{service}} and @Level = 'Error'", "(@Level = 'Error')")]
    [InlineData("@Level = 'Error' and @Service not in {{service}}", "(@Level = 'Error')")]
    [InlineData("@Service = {{service}} or @Level = 'Error'", "(@Level = 'Error')")]
    [InlineData("(@Service = {{service}} and Elapsed > {{service}}) or @Level = 'Error'", "(@Level = 'Error')")]
    [InlineData("not (@Service = {{service}}) or @Level = 'Error'", "(@Level = 'Error')")]
    [InlineData("not (@Service = {{service}})", null)]
    [InlineData("not not (@Service = {{service}})", null)]
    [InlineData("@Service != {{service}}", null)]
    [InlineData("not (@Service = {{service}} or @Level = 'Error')", "(not (@Level = 'Error'))")]
    [InlineData("@Service != {{service}} and not @Level = 'Error'", "(not (@Level = 'Error'))")]
    [InlineData("not (@Service = {{service}} and @Level = 'Error')", "(not (@Level = 'Error'))")]
    [InlineData("@Service != {{service}} or not @Level = 'Error'", "(not (@Level = 'Error'))")]
    [InlineData("@Message ci_contains {{service}} and has(Elapsed)", "has(Elapsed)")]
    [InlineData("Tags[?] = {{service}} and Tags[?] in {{service}}", null)]
    public void All_leaves_the_comparison_out(string condition, string? expected)
    {
        Assert.Equal(expected, Where($"select count(*) where {condition}", Vars(("service", null))));
        Assert.Equal(expected, Where($"select count(*) where {condition}", Vars(("service", []))));
    }

    // Each shape with v set to All, printed back (as the query that ran is echoed): it parses again without variables,
    // to the same query.
    [Theory]
    [InlineData("select count(*) where not (@Service = {{v}})", "select count(*)")]
    [InlineData("select sum(if @Service = {{v}} then Elapsed else 0)", "select sum(Elapsed + 0)")]
    [InlineData("select sum(if @Service = {{v}} and @Level = 'Error' then 1 else 0)", "select sum(if (@Level = 'Error') then 1 else 0)")]
    [InlineData("select sum(if not (@Service = {{v}}) then Elapsed else 0)", "select sum(Elapsed + 0)")]
    [InlineData("select count(*) where (if @Service = {{v}} then Elapsed else 0) > 5", "select count(*) where ((Elapsed + 0) > 5)")]
    [InlineData("select count(*) where (if @Service = {{v}} then @EventType else 0) > 5", "select count(*) where (@EventType > 5)")]
    [InlineData("select count(*) group by if @Service = {{v}} then @Service else 'other'", "select count(*) group by @Service")]
    [InlineData("select count(*) group by if Name = {{v}} then Name else 'other'", "select count(*) group by substring(Name, 0)")]
    [InlineData("select count(*) group by @Service order by sum(if @Service = {{v}} then Elapsed else 0) desc", "select count(*) group by @Service order by sum(Elapsed + 0) desc")]
    [InlineData("select count(*) group by @Service having count(*) > 1 and not (count(*) = {{v}})", "select count(*) group by @Service having (count(*) > 1)")]
    [InlineData("select max(Elapsed * (if @Service = {{v}} then 2 else 1))", "select max(Elapsed * 2)")]
    public void All_prints_a_query_that_parses_again(string query, string expected)
    {
        var printed = TqlParser.ParseAggregate(query, variables: Vars(("v", null))).ToQueryText();
        Assert.Equal(expected, printed);
        Assert.Equal(expected, TqlParser.ParseAggregate(printed).ToQueryText());
    }

    // An if left with no condition is its then value; where TQL doesn't take that value on its own (sum(1)), or it is
    // null, the if stays with a condition that is always true: it runs (true in SQL), and prints with the variable (so
    // it doesn't parse without the variables).
    [Theory]
    [InlineData("select sum(if @Service = {{v}} then 1 else 0)", "select sum(if (@Service = {{v}}) then 1 else 0)")]
    [InlineData("select count(*), sum(if @Service = {{v}} then 1 else 0)", "select count(*), sum(if (@Service = {{v}}) then 1 else 0)")]
    [InlineData("select count(*) group by if @Service = {{v}} then 'a' else 'b'", "select count(*) group by if (@Service = {{v}}) then 'a' else 'b'")]
    [InlineData("select count(*) where (if @Service = {{v}} then 1 else 0) > 5", "select count(*) where ((if (@Service = {{v}}) then 1 else 0) > 5)")]
    [InlineData("select count(if @Service = {{v}} then null else 'a')", "select count(if (@Service = {{v}}) then null else 'a')")]
    [InlineData("select count(*) group by if @Service = {{v}} then null else 'a'", "select count(*) group by if (@Service = {{v}}) then null else 'a'")]
    [InlineData("select count(*) where (if @Service = {{v}} then null else 'a') = 'a'", "select count(*) where ((if (@Service = {{v}}) then null else 'a') = 'a')")]
    [InlineData("select sum(if @Service = {{v}} then null else 0)", "select sum(if (@Service = {{v}}) then null else 0)")]
    [InlineData("select count(*) where (if @Service = {{v}} then Tag else Items[?]) = 1", "select count(*) where ((if (@Service = {{v}}) then Tag else Items[?]) = 1)")]
    public void All_keeps_an_if_that_folding_would_leave_a_lone_value(string query, string printed)
    {
        var parsed = TqlParser.ParseAggregate(query, variables: Vars(("v", null)));
        Assert.Equal(printed, parsed.ToString());
        Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(parsed.ToString()));
        foreach (var dialect in new ISqlDialect[] { DuckDbDialect.Instance, ClickHouseDialect.Instance })
        {
            var sql = SqlTranslator.TranslateAggregate(parsed, dialect, "events", [], "100");
            Assert.Contains("WHEN true THEN", sql.Sql, StringComparison.Ordinal);
        }

        // With a value it runs too.
        _ = TqlParser.ParseAggregate(query, variables: Vars(("v", ["api"])));
    }

    // A comparison on a variable set to All is left out once it is one that some value makes: with every value these
    // fail, so they fail with All too (as the dashboard is saved).
    [Theory]
    [InlineData("select count(*) where @Timestamp like {{v}}", "@Timestamp isn't text")]
    [InlineData("select count(*) where @EventType ci_contains {{v}}", "@EventType isn't text")]
    [InlineData("select count(*) where 'abc' = {{v}}", "Compare a property with a value")]
    [InlineData("select count(*) where 1 = {{v}}", "Compare a property with a value")]
    [InlineData("select count(*) where now() = {{v}}", "Compare a property with a value")]
    [InlineData("select count(*) where 1h = {{v}}", "A duration such as 1h goes after now()")]
    [InlineData("select count(*) group by @Service having @Service = {{v}}", "having tests aggregates; @Service is a property of events")]
    [InlineData("select count(*) group by @Service having count(*) > 1 and @Service != {{v}}", "having tests aggregates; @Service is a property of events")]
    [InlineData("select count(*) group by @Service having count(*) like {{v}}", "like tests a property")]
    [InlineData("select count(*) where Tags[?] + Items[?] = {{v}}", "A condition can name one array element")]
    [InlineData("select count(*) where (if @Service = {{v}} then Tags[?] else Items[?]) = 1", "A condition can name one array element")]
    [InlineData("select count(*) where @Service in {{v}} + 1", "{{v}} stands for its values on its own")]
    [InlineData("metric rate(x) where service.name like {{v}} and 1 = {{v}}", "Compare a property with a value")]
    public void All_checks_the_comparison_it_leaves_out(string query, string message)
    {
        foreach (var values in new string[]?[] { null, ["api"], ["0"], ["2026-01-01T00:00:00Z"], ["00000000-0000-0000-0000-000000000000"] })
        {
            var error = Assert.Throws<TqlException>(() => _ = TqlParser.IsMetric(query)
                ? (object)TqlParser.ParseMetric(query, Vars(("v", values)))
                : TqlParser.ParseAggregate(query, variables: Vars(("v", values))));
            if (values is null)
            {
                Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
            }
        }
    }

    // Shapes that some value makes: left out with All.
    [Theory]
    [InlineData("@Timestamp > {{v}}")]
    [InlineData("@Id = {{v}}")]
    [InlineData("@Level >= {{v}}")]
    [InlineData("@EventType = {{v}}")]
    [InlineData("(if @Level = 'Error' then true else false) = {{v}}")]
    [InlineData("Path matches {{v}}")]
    [InlineData("@Timestamp in {{v}}")]
    public void All_leaves_out_what_some_value_makes(string condition) =>
        Assert.Null(Where($"select count(*) where {condition}", Vars(("v", null))));

    [Fact]
    public void A_boolean_compares_with_true_or_false_only()
    {
        Assert.Equal(
            "((if (@Level = 'Error') then true else false) = true)",
            Where("select count(*) where (if @Level = 'Error' then true else false) = {{v}}", Vars(("v", ["true"]))));
        Assert.Equal(
            "((if (@Level = 'Error') then true else false) != false)",
            Where("select count(*) where (if @Level = 'Error' then true else false) != {{v}}", Vars(("v", ["false"]))));

        // An attribute can hold either.
        Assert.Equal("(Enabled in [true, 'true'])", Where("select count(*) where Enabled = {{v}}", Vars(("v", ["true"]))));
    }

    // Errors elsewhere in a query whose if is folded keep their own message.
    [Theory]
    [InlineData("select sum(if @Service = {{v}} then Elapsed else 0) where @Service = {{x}}", "Unknown variable {{x}}")]
    [InlineData("select sum(if @Service = {{v}} then Elapsed else 0) where Elapsed > 'a' + 1", "+ works on numbers")]
    [InlineData("select sum(if @Service = {{v}} then Elapsed else nope())", "Unknown function nope")]
    public void Errors_near_a_folded_if_keep_their_message(string query, string message)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(query, variables: Vars(("v", null))));
        Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
    }

    // A folded if must be one that runs unfolded too: an ordering on @Level in the else branch fails with every value.
    [Fact]
    public void A_folded_if_is_checked_as_written()
    {
        const string Query = "select count(*) where (if @Service = {{v}} then Name else @Level) > 'Warning'";
        Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(Query, variables: Vars(("v", ["api"]))));
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(Query, variables: Vars(("v", null))));
        Assert.StartsWith("@Level > compares severity", error.Message, StringComparison.Ordinal);
    }

    // Whatever parses translates on both dialects (a translator error would be a 500).
    [Fact]
    public void Every_query_that_parses_translates()
    {
        string[] shapes =
        [
            "select count(if @Service = {{v}} then null else 'a')",
            "select count(*) group by if @Service = {{v}} then null else 'a'",
            "select count(*) where (if @Service = {{v}} then null else 'a') = 'a'",
            "select sum(if @Service = {{v}} then null else 0)",
            "select sum(if @Service = {{v}} then Elapsed else 0)",
            "select max(if @Service = {{v}} then Name else 'x')",
            "select count(*) group by if Name = {{v}} then Name else 'other'",
            "select count(*) group by if @Service = {{v}} then lower(Name) else null",
            "select count(*) where (if @Service = {{v}} then true else false) = {{v}}",
            "select count(*) where (if @Service = {{v}} then Enabled else false) = true",
            "select count(*) where (if @Service = {{v}} then @Timestamp else @Timestamp) > '2026-01-01'",
            "select avg(if @Service in {{v}} then Elapsed * 2 else null)",
            "select count(*) where Elapsed > {{v}} and Path like {{v}} and Tags[?] in {{v}}",
            "select count(*) group by @Service having sum(if @Service = {{v}} then 1 else 0) > {{v}}",
            "select count(*) group by @Service order by sum(if @Service = {{v}} then null else Elapsed) desc",
        ];
        foreach (var shape in shapes)
        {
            foreach (var values in new string[]?[] { null, ["api"], ["1", "2"], ["true"], ["2026-01-01T00:00:00Z"] })
            {
                AggregateQuery query;
                try
                {
                    query = TqlParser.ParseAggregate(shape, variables: Vars(("v", values)));
                }
                catch (TqlException)
                {
                    continue;
                }

                foreach (var dialect in new ISqlDialect[] { DuckDbDialect.Instance, ClickHouseDialect.Instance })
                {
                    var exception = Record.Exception(() => SqlTranslator.TranslateAggregate(query, dialect, "events", [], "100"));
                    Assert.True(exception is null, $"{shape} with {(values is null ? "All" : string.Join(", ", values))}: {exception}");
                }
            }
        }
    }

    [Fact]
    public void A_computed_field_counts_each_time_it_is_written_out()
    {
        // An expression field in an in list is written out once for each value.
        var definition = $"if a = '{new string('x', 880)}' then 1 else 2";
        var computed = new ComputedFields([("big", definition)]);
        string[] values = [.. Enumerable.Range(0, 100).Select(i => $"v{i}")];
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("select count(*) where $big in {{v}}", computed, Vars(("v", values))));
        Assert.StartsWith("The variables' values make this query too large", error.Message, StringComparison.Ordinal);
        Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("select count(*) where $big + 1 = {{v}}", computed, Vars(("v", values))));

        // A few values fit.
        _ = TqlParser.ParseAggregate("select count(*) where $big in {{v}}", computed, Vars(("v", ["1", "2"])));

        // A field that is a property is named once.
        var alias = new ComputedFields([("route", "Http.Route")]);
        _ = TqlParser.ParseAggregate("select count(*) where $route in {{v}}", alias, Vars(("v", values)));
    }

    // A long run of conditions prints flat to parse again (each and would be a level of parentheses); ToString (result
    // column names, which alert groups are keyed by) is as before.
    [Fact]
    public void A_long_run_of_conditions_prints_flat()
    {
        var query = "select count(*) where " + string.Join(" and ", Enumerable.Repeat("@Service = {{v}}", 100));
        Assert.True(query.Length < TqlParser.MaxLength);
        var parsed = TqlParser.ParseAggregate(query, variables: Vars(("v", ["api"])));
        var printed = parsed.ToQueryText();
        Assert.Equal(printed, TqlParser.ParseAggregate(printed).ToQueryText());
        Assert.StartsWith("select count(*) where ((@Service = 'api') and (@Service = 'api') and", printed, StringComparison.Ordinal);
        Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(parsed.ToString()));

        Assert.Equal("(((a = 1) and (b = 2)) and (c = 3))", TqlParser.Parse("a = 1 and b = 2 and c = 3").ToString());
        Assert.Equal("((a = 1) and (b = 2) and (c = 3))", TqlParser.Parse("a = 1 and b = 2 and c = 3").ToQueryText());
        Assert.Equal("((a = 1) or ((b = 2) and (c = 3) and (d = 4)) or (e = 5))", TqlParser.Parse("a = 1 or b = 2 and c = 3 and d = 4 or e = 5").ToQueryText());
    }

    [Fact]
    public void Many_values_print_shallow()
    {
        string[] values = [.. Enumerable.Range(0, QueryVariables.MaxValues).Select(i => $"v{i}")];
        var printed = TqlParser.ParseAggregate("select count(*) where @Message ci_contains {{v}}", variables: Vars(("v", values))).ToString();
        Assert.Equal(printed, TqlParser.ParseAggregate(printed).ToString());
    }

    [Fact]
    public void Variables_add_a_bounded_amount()
    {
        // 254 uses of a variable holding 100 values of 1000 characters, in a query of 4082: refused at once.
        var query = "select count(*) where " + string.Join(" or ", Enumerable.Repeat("x like {{v}}", 254));
        Assert.Equal(4082, query.Length);
        string[] values = [.. Enumerable.Range(0, 100).Select(i => new string((char)('a' + (i % 26)), 1000))];
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(query, variables: Vars(("v", values))));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), watch.Elapsed.ToString());
        Assert.StartsWith($"The variables' values make this query too large: they can add at most {QueryVariables.MaxBoundValues} values and {QueryVariables.MaxBoundLength} characters", error.Message, StringComparison.Ordinal);

        // Values count each time they are used: 100 short values in five places fit, a 1000-value total doesn't.
        string[] short100 = [.. Enumerable.Range(0, 100).Select(i => $"value-{i}")];
        _ = TqlParser.ParseAggregate("select count(*) where " + string.Join(" or ", Enumerable.Repeat("@Service in {{v}}", 5)), variables: Vars(("v", short100)));
        Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(
            "select count(*) where " + string.Join(" or ", Enumerable.Repeat("StatusCode in {{v}}", 6)),
            variables: Vars(("v", [.. Enumerable.Range(0, 100).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture))]))));
    }

    // A comparison on a variable set to All adds nothing to the query, so checking it (with probe values) counts nothing:
    // the other variables can still add the whole amount.
    [Fact]
    public void All_takes_none_of_the_bound_amount()
    {
        // Exactly the characters a query can be given, then a comparison on All.
        string[] values = [.. Enumerable.Range(0, 32).Select(i => new string((char)('a' + i % 26), 1000)), new string('z', 768)];
        Assert.Equal(QueryVariables.MaxBoundLength, values.Sum(v => v.Length));
        _ = TqlParser.ParseAggregate("select count(*) where @Service in {{a}}", variables: Vars(("a", values)));
        _ = TqlParser.ParseAggregate("select count(*) where @Service in {{a}} and @Environment = {{b}}", variables: Vars(("a", values), ("b", null)));
        _ = TqlParser.ParseAggregate("select count(*) where @Environment = {{b}} and @Service in {{a}}", variables: Vars(("a", values), ("b", null)));

        // 33 characters under: the probes that don't suit @Id (each failing) count nothing either, nor does the one that does.
        string[] under = [.. values[..^1], new string('z', 768 - 33)];
        _ = TqlParser.ParseAggregate("select count(*) where @Service in {{a}} and @Id = {{b}}", variables: Vars(("a", under), ("b", null)));

        // Exactly the values a query can be given (10 × 100 + 24), then a comparison on All.
        string[] hundred = [.. Enumerable.Range(0, 100).Select(i => $"v{i}")];
        string[] rest = [.. Enumerable.Range(0, 24).Select(i => $"w{i}")];
        var query = "select count(*) where " + string.Join(" or ", Enumerable.Repeat("@Service in {{a}}", 10)) + " or @Service in {{c}}";
        _ = TqlParser.ParseAggregate(query + " or @Environment = {{b}}", variables: Vars(("a", hundred), ("b", null), ("c", rest)));
        Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(query + " or @Environment = {{b}}", variables: Vars(("a", hundred), ("b", ["x"]), ("c", rest))));
    }

    // In order by, an expression may be a group key, which a property can be part of: a comparison on a variable set to
    // All is checked as of aggregates only once the key isn't one (as with a value).
    [Theory]
    [InlineData("select count(*) group by @Service, if @Level = {{v}} then 'hit' else 'miss' order by if @Level = {{v}} then 'hit' else 'miss'")]
    [InlineData("select count(*) group by if @Service = {{v}} then @Service else 'x' order by if @Service = {{v}} then @Service else 'x'")]
    [InlineData("select count(*) group by if @Service = {{v}} then 'a' else 'b' order by if @Service = {{v}} then 'a' else 'b' desc")]
    [InlineData("select count(*) group by if not (@Service = {{v}} or @Level = {{v}}) then 'a' else 'b' order by if not (@Service = {{v}} or @Level = {{v}}) then 'a' else 'b'")]
    public void All_orders_by_a_group_key_with_a_variable(string query)
    {
        foreach (var values in new string[]?[] { null, ["Error"], ["Error", "Warning"] })
        {
            var parsed = TqlParser.ParseAggregate(query, variables: Vars(("v", values)));
            Assert.IsAssignableFrom<GroupKey>(parsed.OrderBy[0].Key);
        }
    }

    [Theory]
    [InlineData("select count(*) group by @Level order by count(*) + (if count(*) > 0 and @Service = {{v}} then 1 else 0)", "order by takes a group key or aggregates; @Service is neither")]
    [InlineData("select count(*) group by @Level order by if @Service = {{v}} then count(*) else 0", "order by takes a group key or aggregates; @Service is neither")]
    [InlineData("select count(*) group by @Service order by if @Service = {{v}} then count(*) else 0", "order by takes a group key on its own")]
    public void All_in_order_by_is_checked_when_the_key_is_no_group_key(string query, string message)
    {
        foreach (var values in new string[]?[] { null, ["api"] })
        {
            var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(query, variables: Vars(("v", values))));
            Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
        }
    }

    // An if kept under All prints its condition as written (with the variable), in column names and messages: never as a
    // constant (1 = 1, which TQL doesn't take), and two kept ifs on different variables are different columns.
    [Fact]
    public void A_kept_if_prints_its_condition_as_written()
    {
        var all = Vars(("service", null), ("env", null));
        var query = TqlParser.ParseAggregate("select sum(if @Service = {{service}} then 1 else 0), sum(if @Environment = {{env}} then 1 else 0)", variables: all);
        Assert.Equal(["sum(if (@Service = {{service}}) then 1 else 0)", "sum(if (@Environment = {{env}}) then 1 else 0)"], query.Columns.Select(c => c.Name));

        query = TqlParser.ParseAggregate("select sum(if not (@Service in {{service}} and @Environment != {{env}}) then 1 else 0)", variables: all);
        Assert.Equal("sum(if (not ((@Service in {{service}}) and (@Environment != {{env}}))) then 1 else 0)", query.Columns[0].Name);

        // Still listed twice where it is.
        var twice = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("select sum(if @Service = {{service}} then 1 else 0), sum(if @Service = {{service}} then 1 else 0)", variables: all));
        Assert.Equal("sum(if (@Service = {{service}}) then 1 else 0) is listed twice.", twice.Message);
    }

    [Theory]
    [InlineData("select count(*) group by if @Service = {{v}} then @Service else 'x' order by @Service", "Order by if (@Service = {{v}}) then @Service else 'x'")]
    [InlineData("select count(*) where (if @Service = {{v}} then 1 else 0) = 'abc'", "if (@Service = {{v}}) then 1 else 0 is a number and 'abc' is text")]
    public void Errors_name_a_kept_if_as_written(string query, string message)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(query, variables: Vars(("v", null))));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("1 = 1", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void All_in_having_leaves_it_out()
    {
        var query = TqlParser.ParseAggregate("select count(*) group by @Service having count(*) > {{min}}", variables: Vars(("min", null)));
        Assert.Null(query.Having);

        query = TqlParser.ParseAggregate("select count(*) group by @Service having count(*) > {{min}}", variables: Vars(("min", ["10"])));
        Assert.Equal("(count(*) > 10)", query.Having!.ToString());
    }

    [Fact]
    public void Metric_queries_take_variables()
    {
        var query = TqlParser.ParseMetric("metric rate(http.server.requests) where service.name = {{service}} group by time(1m)", Vars(("service", ["api"])));
        Assert.Equal("(service.name = 'api')", query.Where!.ToString());

        Assert.Null(TqlParser.ParseMetric("metric rate(http.server.requests) where service.name in {{service}}", Vars(("service", null))).Where);
    }

    [Fact]
    public void Named_checks_names_only()
    {
        var variables = QueryVariables.Named(["service", "env"]);
        Assert.Null(Where("select count(*) where @Service = {{service}} and Environment in {{env}}", variables));

        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("select count(*) where @Service = {{svc}}", variables: variables));
        Assert.Equal("Unknown variable {{svc}}; use one of {{service}}, {{env}}, or add it to the dashboard's variables.", error.Message);
        Assert.Equal(new TextSpan(33, 7), error.Span);
    }

    [Theory]
    [InlineData("select count(*) where Elapsed > {{v}}", "{{v}} holds 2 values; > compares with one. Use =, != or in to match several.", 32, 5)]
    [InlineData("select count(*) where Elapsed = {{v}} + 1", "{{v}} stands for its values on its own; it can't be part of arithmetic.", 38, 1)]
    [InlineData("select count(*) where {{v}} = Elapsed", "Put {{v}} after a comparison or in, such as @Service = {{v}} or @Service in {{v}}.", 22, 5)]
    [InlineData("select count(*) where starts_with(Path, {{v}})", "Put {{v}} after a comparison or in, such as @Service = {{v}} or @Service in {{v}}.", 40, 5)]
    [InlineData("select count(*) where Elapsed > 1 + {{v}}", "Put {{v}} after a comparison or in, such as @Service = {{v}} or @Service in {{v}}.", 36, 5)]
    [InlineData("select count(*) where {{v}}", "Put {{v}} after a comparison or in, such as @Service = {{v}} or @Service in {{v}}.", 22, 5)]
    [InlineData("select sum({{v}})", "Unexpected '{{v}}'. Expected a property.", 11, 5)]
    [InlineData("select count(*) group by {{v}}", "Unexpected '{{v}}'. Group by time(...)", 25, 5)]
    [InlineData("select count(*) where @EventType = {{v}}", "@EventType is a number; compare it with one, such as @EventType = 3735928559.", 35, 5)]
    [InlineData("select count(*) where @Service = {{x}}", "Unknown variable {{x}}; use one of {{v}}, or add it to the dashboard's variables.", 33, 5)]
    [InlineData("select count(*) where @Service = {x}", "Unexpected character '{'. Write a variable as {{name}}, such as {{service}}: letters, digits and _, not starting with a digit.", 33, 1)]
    [InlineData("select count(*) where @Service = {{1x}}", "Write a variable as {{name}}, such as {{service}}: letters, digits and _, not starting with a digit.", 33, 6)]
    [InlineData("select count(*) where @Service = {{a-b}}", "Write a variable as {{name}}, such as {{service}}: letters, digits and _, not starting with a digit.", 33, 7)]
    [InlineData("select count(*) where @Service = {{v", "Write a variable as {{name}}, such as {{service}}: letters, digits and _, not starting with a digit.", 33, 2)]
    [InlineData("select count(*) where @Service = {{\tv}}", "Only spaces can pad a variable's name inside the braces, not tabs or line breaks", 33, 6)]
    [InlineData("select count(*) where @Service = {{v\n}}", "Only spaces can pad", 33, 6)]
    public void Errors_say_what_and_where(string query, string message, int start, int length)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(query, variables: Vars(("v", ["a", "b"]))));
        Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(start, length), error.Span);
    }

    // A pattern that isn't valid points at the variable (its value isn't written in the query), not into its name.
    [Theory]
    [InlineData("select count(*) where @Message matches {{v}}", "(")]
    [InlineData("select count(*) where @Message matches {{ v }}", "a(b")]
    [InlineData("select count(*) where @Message search {{v}}", "\"a b")]
    [InlineData("select count(*) where @Message search {{v}}", "--")]
    public void A_bad_pattern_points_at_the_variable(string query, string value)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(query, variables: Vars(("v", [value]))));
        var at = query.IndexOf("{{", StringComparison.Ordinal);
        Assert.Equal(new TextSpan(at, query.Length - at), error.Span);
    }

    // Several values build the same condition in group by and order by, so the order by key is the group key.
    [Fact]
    public void Several_values_order_by_the_group_key()
    {
        const string Key = "if @Service = {{v}} then 'a' else 'b'";
        var query = TqlParser.ParseAggregate($"select count(*) group by {Key} order by {Key}", variables: Vars(("v", ["x", "y"])));
        Assert.Equal("if (@Service in ['x', 'y']) then 'a' else 'b'", Assert.IsAssignableFrom<GroupKey>(query.OrderBy[0].Key).ToString());

        // Printed back, it parses again (an in list may be part of a group key in order by), so it can be opened elsewhere.
        var printed = query.ToQueryText();
        Assert.Equal(printed, TqlParser.ParseAggregate(printed).ToQueryText());

        // Not part of a group key, it is still a property of events.
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("select count(*) group by @Level order by if @Service in ['x'] then count(*) else 0"));
        Assert.StartsWith("order by takes a group key or aggregates; @Service is neither", error.Message, StringComparison.Ordinal);
    }

    // An if whose condition is partly on a variable set to All prints that part as written (AllVariablePart), so two
    // such ifs that differ only in their variables are two columns (or group keys), and runs as the rest of it.
    [Theory]
    [InlineData("select count(*), sum(if @Service = {{v}} and @Level = 'Error' then 1 else 0), sum(if @Environment = {{w}} and @Level = 'Error' then 1 else 0) group by @Level")]
    [InlineData("select count(*), sum(if @Level = 'Error' and @Service = {{v}} then 1 else 0), sum(if @Level = 'Error' and @Environment = {{w}} then 1 else 0) group by @Level")]
    [InlineData("select count(*), sum(if @Service = {{v}} or @Level = 'Error' then 1 else 0), sum(if @Environment = {{w}} or @Level = 'Error' then 1 else 0)")]
    [InlineData("select count(*) group by if @Service = {{v}} and @Level = 'Error' then 'a' else 'b', if @Environment = {{w}} and @Level = 'Error' then 'a' else 'b'")]
    public void Partly_left_out_ifs_stay_distinct(string query)
    {
        var parsed = TqlParser.ParseAggregate(query, variables: Vars(("v", null), ("w", null)));
        var conditions = parsed.Aggregates.Select(a => a.Argument).Concat(parsed.GroupBy.OfType<ExpressionGroup>().Select(g => g.Expression)).OfType<Conditional>().Select(c => c.Condition).ToList();
        Assert.Equal(2, conditions.Count);
        Assert.Contains("{{v}}", conditions[0].ToString(), StringComparison.Ordinal);
        Assert.Contains("{{w}}", conditions[1].ToString(), StringComparison.Ordinal);

        // Each runs as @Level = 'Error' (x or All is x).
        var rest = TqlParser.Parse("@Level = 'Error'");
        foreach (var condition in conditions)
        {
            foreach (var dialect in new ISqlDialect[] { DuckDbDialect.Instance, ClickHouseDialect.Instance })
            {
                Assert.Equal(SqlTranslator.Translate(rest, dialect).Sql, SqlTranslator.Translate(condition, dialect).Sql);
            }
        }

        // Printed to open elsewhere, it is what runs (so the two are the same, listed twice: no link is offered).
        Assert.DoesNotContain("{{", parsed.ToQueryText(), StringComparison.Ordinal);
        Assert.Contains("listed twice", Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(parsed.ToQueryText())).Message, StringComparison.Ordinal);

        // With values, the same query runs.
        _ = TqlParser.ParseAggregate(query, variables: Vars(("v", ["api"]), ("w", ["prod"])));
    }

    // having and order by look at both sides of an if's condition partly left out: a property of events in the other
    // side is refused (a query error, not a database one).
    [Theory]
    [InlineData("select count(*) having (if a = 1 and count(*) > {{v}} then 1 else 0) = 1", "is a property of events")]
    [InlineData("select count(*) having (if count(*) > {{v}} or a = 1 then 1 else 0) = 1", "is a property of events")]
    [InlineData("select count(*) group by OnlyGrouped order by if a = 1 and count(*) > {{v}} then count(*) else 0", "order by takes a group key or aggregates")]
    public void A_partly_left_out_if_is_checked_in_having(string query, string message)
    {
        foreach (var values in new string[]?[] { null, ["1"] })
        {
            var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(query, variables: Vars(("v", values))));
            Assert.Contains(message, error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_partly_left_out_if_prints_as_written_and_opens_as_it_runs()
    {
        var query = TqlParser.ParseAggregate("select sum(if @Service = {{v}} and @Level = 'Error' then 1 else 0)", variables: Vars(("v", null)));
        Assert.Equal("sum(if ((@Service = {{v}}) and (@Level = 'Error')) then 1 else 0)", query.Columns[0].Name);
        Assert.Equal("select sum(if (@Level = 'Error') then 1 else 0)", query.ToQueryText());

        // Outside an if, the part on All is left out as before.
        Assert.Equal("(@Level = 'Error')", Where("select count(*) where @Service = {{v}} and @Level = 'Error'", Vars(("v", null))));
    }

    // A variable prints by the name it was given, however a query writes it: ifs and keys naming it in other cases are
    // the same column (or key) under All, as they are with a value.
    [Theory]
    [InlineData("select count(*) group by if @Service = {{Env}} then 1 else 0 order by if @Service = {{env}} then 1 else 0")]
    [InlineData("select count(*) group by if @Service in {{ENV}} then 'a' else 'b' order by if @Service in {{env}} then 'a' else 'b'")]
    [InlineData("select count(*) group by if @Service = {{eNv}} and @Level = 'Error' then 'a' else 'b' order by if @Service = {{Env}} and @Level = 'Error' then 'a' else 'b'")]
    public void Names_print_as_given_whatever_their_case(string query)
    {
        foreach (var values in new string[]?[] { null, ["api"], ["api", "web"] })
        {
            var parsed = TqlParser.ParseAggregate(query, variables: Vars(("env", values)));
            Assert.IsAssignableFrom<GroupKey>(parsed.OrderBy[0].Key);
            if (values is null)
            {
                Assert.Contains("{{env}}", parsed.GroupBy[0].ToString(), StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("sum(if @Service = {{v}} then 1 else 0), sum(if @Service = {{V}} then 1 else 0)")]
    [InlineData("sum(if @Service in {{v}} then 1 else 0), sum(if @Service in {{V}} then 1 else 0)")]
    public void The_same_if_in_another_case_is_listed_twice_with_and_without_values(string columns)
    {
        foreach (var values in new string[]?[] { null, ["api"] })
        {
            var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate($"select {columns}", variables: Vars(("v", values))));
            Assert.EndsWith("is listed twice.", error.Message, StringComparison.Ordinal);
        }
    }

    // A comparison left out still nests as it does with a value.
    [Fact]
    public void An_if_left_out_nests_as_with_a_value()
    {
        var sum = "a" + string.Concat(Enumerable.Repeat(" + a", TqlParser.MaxDepth));
        var query = $"select count(*) where (if {sum} = {{{{v}}}} then 1 else 0) = 1";
        foreach (var values in new string[]?[] { null, ["1"] })
        {
            var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(query, variables: Vars(("v", values))));
            Assert.StartsWith("Expression is nested too deeply", error.Message, StringComparison.Ordinal);
        }

        // One level less parses either way.
        var shorter = query.Replace(sum, sum[4..], StringComparison.Ordinal);
        _ = TqlParser.ParseAggregate(shorter, variables: Vars(("v", null)));
        _ = TqlParser.ParseAggregate(shorter, variables: Vars(("v", ["1"])));
    }

    // An if's condition partly on All runs and prints as the rest of it, which joins the run of and (or of or) around it:
    // a long run alternating with comparisons on All stays flat (Gemini r5: depth 67 printed, so it didn't parse again,
    // and 215 parentheses in ClickHouse SQL), and the rest keeps its parentheses where its operator differs.
    [Theory]
    [InlineData("and")]
    [InlineData("or")]
    public void A_run_partly_on_all_stays_flat(string op)
    {
        var terms = new List<string>();
        for (var i = 0; "select count(*) where (if  then 1 else 0) = 1".Length + string.Join($" {op} ", terms).Length < TqlParser.MaxLength - 40; i++)
        {
            terms.Add($"a = {i}");
            terms.Add("a = {{v}}");
        }

        var query = $"select count(*) where (if {string.Join($" {op} ", terms)} then 1 else 0) = 1";
        var parsed = TqlParser.ParseAggregate(query, variables: Vars(("v", null)));
        var condition = Assert.IsType<Conditional>(Assert.IsType<ValueComparison>(parsed.Where).Left).Condition;

        // Printed to parse again, it is the run without the comparisons on All, flat.
        var withoutAll = $"select count(*) where (if {string.Join($" {op} ", terms.Where(t => t != "a = {{v}}"))} then 1 else 0) = 1";
        var expected = TqlParser.ParseAggregate(withoutAll);
        Assert.Equal(expected.ToQueryText(), parsed.ToQueryText());
        Assert.Equal(4, Depth(parsed.ToQueryText()));
        _ = TqlParser.ParseAggregate(parsed.ToQueryText());

        var expectedCondition = Assert.IsType<Conditional>(Assert.IsType<ValueComparison>(expected.Where).Left).Condition;
        foreach (var dialect in new ISqlDialect[] { DuckDbDialect.Instance, ClickHouseDialect.Instance })
        {
            var sql = SqlTranslator.Translate(condition, dialect).Sql;
            Assert.Equal(SqlTranslator.Translate(expectedCondition, dialect).Sql, sql);

            // One level past a comparison's own (the run), not one per term.
            var one = Depth(SqlTranslator.Translate(TqlParser.Parse("a = 0"), dialect).Sql);
            Assert.True(Depth(sql) <= one + 1, $"{dialect}: depth {Depth(sql)}, a comparison {one}");
        }

        static int Depth(string text)
        {
            var (depth, max) = (0, 0);
            foreach (var c in text)
            {
                depth += c == '(' ? 1 : c == ')' ? -1 : 0;
                max = Math.Max(max, depth);
            }

            return max;
        }
    }

    // The rest joins the run only when it is one of the same operator; else it keeps its parentheses.
    [Theory]
    [InlineData("(a = 1 or a = 2) and a = {{v}} and a = 3", "(a = 1 or a = 2) and a = 3")]
    [InlineData("a = 3 and (a = 1 or a = 2 or a = {{v}})", "a = 3 and (a = 1 or a = 2)")]
    [InlineData("a = 1 or a = {{v}} and a = 2", "a = 1 or a = 2")]
    [InlineData("(a = 1 or a = {{v}}) and a = 2", "a = 1 and a = 2")]
    [InlineData("(a = 1 and a = {{v}}) or (a = 2 and a = 3)", "a = 1 or (a = 2 and a = 3)")]
    [InlineData("a = 0 and (a = {{v}} or (a = 1 and a = 2))", "a = 0 and a = 1 and a = 2")]
    public void A_rest_keeps_its_precedence(string condition, string runs)
    {
        var parsed = TqlParser.ParseAggregate($"select sum(if {condition} then 1 else 0)", variables: Vars(("v", null)));
        var expected = TqlParser.ParseAggregate($"select sum(if {runs} then 1 else 0)");
        Assert.Equal(expected.ToQueryText(), parsed.ToQueryText());
        foreach (var dialect in new ISqlDialect[] { DuckDbDialect.Instance, ClickHouseDialect.Instance })
        {
            Assert.Equal(
                SqlTranslator.Translate(((Conditional)expected.Aggregates[0].Argument!).Condition, dialect).Sql,
                SqlTranslator.Translate(((Conditional)parsed.Aggregates[0].Argument!).Condition, dialect).Sql);
        }
    }

    // Variables named in quoted text aren't variables: an order by key that differs from a group key there gets the usual
    // message (all three seats, r5).
    [Fact]
    public void Quoted_variable_names_in_an_order_by_key_are_text()
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(
            "select count(*) group by if @Service = {{v}} then '{{a}}' else 'b' order by if @Service = {{v}} then '{{b}}' else 'b'",
            variables: Vars(("v", null))));
        Assert.DoesNotContain("names other variables", error.Message, StringComparison.Ordinal);
        Assert.StartsWith("order by takes a group key", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_order_by_key_naming_other_variables_than_the_group_key_says_so()
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(
            "select count(*) group by if @Service = {{v}} then 'a' else 'b' order by if @Service = {{w}} then 'a' else 'b'",
            variables: Vars(("v", null), ("w", null))));
        Assert.Equal(
            "order by if (@Service = {{w}}) then 'a' else 'b' names other variables than the group key if (@Service = {{v}}) then 'a' else 'b'; order by the group key as written in group by, with the same variables.",
            error.Message);
    }

    [Theory]
    [InlineData("@Service = {{service}}")]
    [InlineData("select count(*) where @Service = {{service}}")]
    [InlineData("metric rate(x) where service.name = {{service}}")]
    public void Variables_are_refused_outside_dashboards(string query)
    {
        var error = Assert.Throws<TqlException>(() =>
        {
            _ = TqlParser.IsMetric(query) ? TqlParser.ParseMetric(query) : TqlParser.IsAggregate(query) ? TqlParser.ParseAggregate(query) : (TqlNode)TqlParser.Parse(query);
        });
        Assert.Equal("Variables such as {{service}} can only be used in dashboard panel queries.", error.Message);
    }

    [Fact]
    public void References_are_listed_without_parsing()
    {
        Assert.Equal(["service", "Env"], TqlParser.VariableReferences("select count(*) where @Service = {{service}} and E in {{ Env }} and x = '{{no}}'"));
        Assert.Equal(["a"], TqlParser.VariableReferences("x = {{a}} and y = {{"));
    }

    [Theory]
    [InlineData("x' OR 1=1 --")]
    [InlineData("') OR ('1'='1")]
    [InlineData("{{other}}")]
    [InlineData("api'; DROP TABLE events; --")]
    [InlineData("$tql0")]
    [InlineData("1 or 1 = 1")]
    public void Values_are_parameters_never_query_text(string value)
    {
        var variables = Vars(("v", [value]), ("other", ["x"]));
        foreach (var condition in new[] { "@Service = {{v}}", "Name in {{v}}", "@Message ci_contains {{v}}", "Path like {{v}}", "Name > {{v}}" })
        {
            var query = TqlParser.ParseAggregate($"select count(*) where {condition}", variables: variables);
            foreach (var dialect in new ISqlDialect[] { DuckDbDialect.Instance, ClickHouseDialect.Instance })
            {
                var result = SqlTranslator.Translate(query.Where!, dialect);
                Assert.Contains(result.Parameters, p => p.Value as string == value || p.Value as string == dialect.LikePattern(value));
                Assert.DoesNotContain("DROP", result.Sql, StringComparison.Ordinal);
                Assert.DoesNotContain("'1'", result.Sql, StringComparison.Ordinal);
                Assert.DoesNotContain("other", result.Sql, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("@Service in {{v}}", "@Service in ['a', 'b']")]
    [InlineData("StatusCode = {{v}}", "StatusCode in [500, '500']")]
    [InlineData("Elapsed > {{v}}", "Elapsed > 500")]
    [InlineData("@Message ci_contains {{v}}", "@Message ci_contains 'a' or @Message ci_contains 'b'")]
    public void Sql_is_the_same_as_for_the_literals(string condition, string literals)
    {
        var values = condition.Contains("StatusCode", StringComparison.Ordinal) || condition.Contains('>', StringComparison.Ordinal) ? new[] { "500" } : ["a", "b"];
        var bound = TqlParser.ParseAggregate($"select count(*) where {condition}", variables: Vars(("v", values))).Where!;
        var written = TqlParser.Parse(literals);
        foreach (var dialect in new ISqlDialect[] { DuckDbDialect.Instance, ClickHouseDialect.Instance })
        {
            var expected = SqlTranslator.Translate(written, dialect);
            var actual = SqlTranslator.Translate(bound, dialect);
            Assert.Equal(expected.Sql, actual.Sql);
            Assert.Equal(expected.Parameters.Select(p => p.Value), actual.Parameters.Select(p => p.Value));
        }
    }

    [Theory]
    [InlineData("@Service", "=", "api", "(@Service = 'api')")]
    [InlineData("StatusCode", ">=", "500", "(StatusCode >= 500)")]
    [InlineData("StatusCode", "!=", "500", "(StatusCode not in [500, '500'])")]
    [InlineData("`http.method`", "=", "GET", "(`http.method` = 'GET')")]
    [InlineData("@Message", "ci_contains", "x' or 1=1", "(@Message ci_contains 'x'' or 1=1')")]
    [InlineData("Path", "like", "/api/%", "(Path like '/api/%')")]
    [InlineData("@Resource.host.name", "matches", "^web", "(@Resource.host.name matches '^web')")]
    [InlineData("@Message", "search", "card \"payment declined\"", "(@Message search 'card \"payment declined\"')")]
    [InlineData("Tags[?]", "=", "beta", "(Tags[?] = 'beta')")]
    [InlineData("@Service", "=", "{{x}}", "(@Service = '{{x}}')")]
    public void Ad_hoc_filters_bind_their_value(string property, string op, string value, string expected) =>
        Assert.Equal(expected, TqlParser.ParseFilterCondition(property, op, value).ToString());

    [Theory]
    [InlineData("@Service = 'x' or 1 = 1", "=", "Enter one property, such as @Service, Http.Route or `http.method`.")]
    [InlineData("lower(Path)", "=", "Enter one property, such as @Service, Http.Route or `http.method`.")]
    [InlineData("", "=", "Enter one property, such as @Service, Http.Route or `http.method`.")]
    [InlineData("'x'", "=", "Enter one property, such as @Service, Http.Route or `http.method`.")]
    [InlineData("@Service", "in", "Choose one of =, !=, <, <=, >, >=, like, ci_contains, matches, search.")]
    [InlineData("@Service", "= 'x' or", "Choose one of =, !=, <, <=, >, >=, like, ci_contains, matches, search.")]
    [InlineData("@EventType", ">", "@EventType is a number; compare it with one, such as @EventType = 3735928559.")]
    [InlineData("$nope", "=", "Computed fields such as $nope can't be used here; use the property or expression itself.")]
    [InlineData("@Service", "matches", "Unmatched ')'")]
    [InlineData("@Service", "search", "This phrase has no closing")]
    public void Ad_hoc_filter_errors(string property, string op, string message)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseFilterCondition(property, op, op switch { "matches" => "a)", "search" => "\"a b", _ => "x" }));
        Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Problems_are_reported()
    {
        Assert.Null(QueryVariables.Problem(new Dictionary<string, IReadOnlyList<string>?> { ["a"] = ["x"], ["b"] = null }));
        Assert.NotNull(QueryVariables.Problem(new Dictionary<string, IReadOnlyList<string>?> { ["1a"] = null }));
        Assert.NotNull(QueryVariables.Problem(new Dictionary<string, IReadOnlyList<string>?> { ["a"] = null, ["A"] = null }));
        Assert.NotNull(QueryVariables.Problem(new Dictionary<string, IReadOnlyList<string>?> { ["a"] = [.. Enumerable.Repeat("x", QueryVariables.MaxValues + 1)] }));
        Assert.NotNull(QueryVariables.Problem(new Dictionary<string, IReadOnlyList<string>?> { ["a"] = ["x\0"] }));
        Assert.NotNull(QueryVariables.Problem(new Dictionary<string, IReadOnlyList<string>?> { ["a"] = [new string('x', QueryVariables.MaxValueLength + 1)] }));
        Assert.Throws<ArgumentException>(() => QueryVariables.Of(new Dictionary<string, IReadOnlyList<string>?> { ["a b"] = null }));
        Assert.True(QueryVariables.IsValidName("_a1"));
        Assert.False(QueryVariables.IsValidName("é"));
        Assert.False(QueryVariables.IsValidName(new string('a', QueryVariables.MaxNameLength + 1)));
    }
}
