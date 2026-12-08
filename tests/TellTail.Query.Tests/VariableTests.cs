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

    // Each shape with v set to All, printed back: it parses again without variables, to the same query.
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
    [InlineData("select count(*) group by @Service having count(*) > 1 and not (@Service = {{v}})", "select count(*) group by @Service having (count(*) > 1)")]
    [InlineData("select max(Elapsed * (if @Service = {{v}} then 2 else 1))", "select max(Elapsed * 2)")]
    public void All_prints_a_query_that_parses_again(string query, string expected)
    {
        var printed = TqlParser.ParseAggregate(query, variables: Vars(("v", null))).ToString();
        Assert.Equal(expected, printed);
        Assert.Equal(expected, TqlParser.ParseAggregate(printed).ToString());
    }

    // An if left with no condition is its then value; where TQL doesn't take that value on its own, the error says why.
    [Theory]
    [InlineData("select sum(if @Service = {{v}} then 1 else 0)", "sum() takes a property or an expression")]
    [InlineData("select count(*) group by if @Service = {{v}} then 'a' else 'b'", "Group by time(...)")]
    [InlineData("select count(*) where (if @Service = {{v}} then 1 else 0) > 5", "Compare a property with a value")]
    public void All_refuses_an_if_that_leaves_a_lone_value(string query, string message)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(query, variables: Vars(("v", null))));
        Assert.StartsWith("{{v}} is All (no filter), so the comparison on it is left out and this if is always its then value: " + message, error.Message, StringComparison.Ordinal);

        // With a value it runs.
        _ = TqlParser.ParseAggregate(query, variables: Vars(("v", ["api"])));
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
    [InlineData("Tags[?]", "=", "beta", "(Tags[?] = 'beta')")]
    [InlineData("@Service", "=", "{{x}}", "(@Service = '{{x}}')")]
    public void Ad_hoc_filters_bind_their_value(string property, string op, string value, string expected) =>
        Assert.Equal(expected, TqlParser.ParseFilterCondition(property, op, value).ToString());

    [Theory]
    [InlineData("@Service = 'x' or 1 = 1", "=", "Enter one property, such as @Service, Http.Route or `http.method`.")]
    [InlineData("lower(Path)", "=", "Enter one property, such as @Service, Http.Route or `http.method`.")]
    [InlineData("", "=", "Enter one property, such as @Service, Http.Route or `http.method`.")]
    [InlineData("'x'", "=", "Enter one property, such as @Service, Http.Route or `http.method`.")]
    [InlineData("@Service", "in", "Choose one of =, !=, <, <=, >, >=, like, ci_contains, matches.")]
    [InlineData("@Service", "= 'x' or", "Choose one of =, !=, <, <=, >, >=, like, ci_contains, matches.")]
    [InlineData("@EventType", ">", "@EventType is a number; compare it with one, such as @EventType = 3735928559.")]
    [InlineData("$nope", "=", "Computed fields such as $nope can't be used here; use the property or expression itself.")]
    [InlineData("@Service", "matches", "Unmatched ')'")]
    public void Ad_hoc_filter_errors(string property, string op, string message)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseFilterCondition(property, op, op == "matches" ? "a)" : "x"));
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
