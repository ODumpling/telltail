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
    [InlineData("@Service = {{service}} or @Level = 'Error'", null)]
    [InlineData("(@Service = {{service}} and Elapsed > {{service}}) or @Level = 'Error'", null)]
    [InlineData("not (@Service = {{service}}) or @Level = 'Error'", "(@Level = 'Error')")]
    [InlineData("not (@Service = {{service}})", "(1 = 0)")]
    [InlineData("@Message ci_contains {{service}} and has(Elapsed)", "has(Elapsed)")]
    public void All_leaves_the_comparison_out(string condition, string? expected)
    {
        Assert.Equal(expected, Where($"select count(*) where {condition}", Vars(("service", null))));
        Assert.Equal(expected, Where($"select count(*) where {condition}", Vars(("service", []))));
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

    [Fact]
    public void A_constant_translates_with_parameters()
    {
        var where = TqlParser.ParseAggregate("select count(*) where not (@Service = {{v}})", variables: Vars(("v", null))).Where!;
        var result = SqlTranslator.Translate(where, DuckDbDialect.Instance);
        Assert.Equal([1.0, 0.0], result.Parameters.Select(p => p.Value));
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
