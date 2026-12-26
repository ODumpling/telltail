using System.Reflection;
using System.Text.RegularExpressions;
using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>
/// <see cref="OperandExtensions.ToQueryText(TqlNode)"/>: a query printed to parse again (the resolved text a panel opens
/// elsewhere, a drilldown's where) parses back to the same query: the same columns, of the same names, and the same SQL,
/// within <see cref="TqlParser.MaxDepth"/> wherever the query itself was (#412).
/// </summary>
public sealed partial class QueryTextTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    // The issue's cases: a column named by its text with a run of and grouped on its right (fields without as, a select
    // query's keys and aggregates, and the order by and having that name them) is named the same when printed and parsed again.
    [Theory]
    [InlineData("| stats count(*) as n by @Service | fields if n > 1 and (n > 2 and n > 3) then 1 else 0")]
    [InlineData("| fields if Bytes > 1 and (Bytes > 2 and Bytes > 3) then 1 else 0, if (Bytes > 1 and Bytes > 2) and Bytes > 3 then 1 else 0")]
    [InlineData("| fields if Bytes > 1 or (Bytes > 2 or Bytes > 3) then 'a' else 'b' as x, Bytes")]
    [InlineData("select count(*) group by if a = 1 and (b = 2 and c = 3) then 'x' else 'y', if (a = 1 and b = 2) and c = 3 then 'x' else 'y'")]
    [InlineData("select sum(if a = 1 and (b = 2 and c = 3) then 1 else 0), sum(if (a = 1 and b = 2) and c = 3 then 1 else 0)")]
    [InlineData("select count(*) group by if a = 1 or (b = 2 or c = 3) then 'x' else 'y' order by if a = 1 or (b = 2 or c = 3) then 'x' else 'y'")]
    [InlineData("select count(*) group by @Service having sum(if a = 1 and (b = 2 and c = 3) then 1 else 0) > 1 order by sum(if a = 1 and (b = 2 and c = 3) then 1 else 0) desc")]
    [InlineData("| eval x = if a = 1 and (b = 2 and c = 3) then 1 else 0 | stats sum(x), sum(if a = 1 and (b = 2 and c = 3) then x else 0) by @Service | sort sum(x)")]
    public void Columns_named_by_their_text_keep_their_names(string tql)
    {
        var query = TqlParser.ParseAggregate(tql);
        var printed = query.ToQueryText();
        var again = TqlParser.ParseAggregate(printed);

        Assert.Equal(query.ToString(), again.ToString());
        Assert.Equal(query.Columns, again.Columns);
        Assert.Equal(printed, again.ToQueryText());
    }

    // Printed with only the parentheses precedence and associativity need: no deeper than as written (#412: a run's own
    // pair, and each comparison's, took an aggregate whose if nests right-hand groups to the limit past it).
    [Theory]
    [InlineData("select sum(if a = 0 and (a = 1 and (a = 2 and a = 3)) then 1 else 0)", "select sum(if a = 0 and (a = 1 and (a = 2 and a = 3)) then 1 else 0)")]
    [InlineData("select count(*) where a = 0 and (a = 1 and (a = 2 and a = 3))", "select count(*) where a = 0 and a = 1 and a = 2 and a = 3")]
    [InlineData("select count(*) where a = 1 or b = 2 and not c = 3", "select count(*) where a = 1 or b = 2 and not c = 3")]
    [InlineData("select count(*) where (a = 1 or b = 2) and not (c = 3 or d = 4)", "select count(*) where (a = 1 or b = 2) and not (c = 3 or d = 4)")]
    [InlineData("select count(*) where not not a = 1", "select count(*) where not not a = 1")]
    [InlineData("select sum(a - (b - c) * -d / (e % 2)), sum(-(a + b)), sum(- -a)", "select sum(a - (b - c) * -d / (e % 2)), sum(-(a + b)), sum(- -a)")]
    [InlineData("select sum((a + b) + (c + d)), sum((a * b) * (c * d))", "select sum(a + b + (c + d)), sum(a * b * (c * d))")]
    [InlineData("select sum(if a = 1 then if b = 1 then 1 else 2 else if c = 1 then 3 else 4)", "select sum(if a = 1 then if b = 1 then 1 else 2 else if c = 1 then 3 else 4)")]
    [InlineData("select sum((if a = 1 then 1 else 2) + 1), sum(1 + (if a = 1 then 1 else 2) - 3)", "select sum((if a = 1 then 1 else 2) + 1), sum(1 + (if a = 1 then 1 else 2) - 3)")]
    [InlineData("select sum(1 + (if a = 1 then 1 else 2)), sum(-(if a = 1 then 1 else 2)), sum(-(if a = 1 then 1 else 2) * 2)", "select sum(1 + if a = 1 then 1 else 2), sum(-if a = 1 then 1 else 2), sum(-(if a = 1 then 1 else 2) * 2)")]
    [InlineData("select sum((1 + (if a = 1 then 1 else 2)) * 2), sum(1 + (2 + (if a = 1 then 1 else 2)))", "select sum((1 + if a = 1 then 1 else 2) * 2), sum(1 + (2 + if a = 1 then 1 else 2))")]
    [InlineData("select count(*) where (if a = 1 then 1 else 0) > 0 and @Timestamp > now() - 1h", "select count(*) where if a = 1 then 1 else 0 > 0 and @Timestamp > now() - 1h")]
    [InlineData("select sum(if (then = 1) then 1 else 0), sum(if (`else`.x = 1) then 1 else 0), sum(if (not `in` = 1) then 1 else 0), sum(if (Like = 'a') then 1 else 0)", "select sum(if `then` = 1 then 1 else 0), sum(if else.x = 1 then 1 else 0), sum(if not `in` = 1 then 1 else 0), sum(if `Like` = 'a' then 1 else 0)")]
    [InlineData("select sum(if then[?] = 'a' then 1 else 0), sum(if not `in`[0] = 1 then 1 else 0)", "select sum(if then[?] = 'a' then 1 else 0), sum(if not in.`0` = 1 then 1 else 0)")]
    [InlineData("select count(*) group by lower(if a = 1 then @Service else @Environment), Bytes / 1024", "select count(*) group by lower(if a = 1 then @Service else @Environment), Bytes / 1024")]
    [InlineData("select count(*) where Tags[?] = 'a' or not Items[*].Qty > 0", "select count(*) where Tags[?] = 'a' or not Items[*].Qty > 0")]
    public void Prints_only_the_parentheses_it_needs(string tql, string printed)
    {
        var query = TqlParser.ParseAggregate(tql);
        Assert.Equal(printed, query.ToQueryText());
        RoundTrips(query, null);
    }

    // Each shape nested as deeply as the parser takes it, written with only the parentheses it needs: printed, it still
    // parses (#412: a right-hand run of and nested to the limit in an aggregate's if didn't).
    [Theory]
    [InlineData("select sum(if {0} then 1 else 0)", "a = {0} and ({1})", "a = 99")]
    [InlineData("select sum(if {0} then 1 else 0)", "a = {0} or ({1})", "a = 99")]
    [InlineData("select sum(if {0} then 1 else 0)", "a = {0} and (a = 1 or {1})", "a = 99")]
    [InlineData("select count(*) where {0}", "a = {0} and ({1})", "a = 99")]
    [InlineData("select count(*) where {0}", "a = {0} or b = 1 and ({1})", "a = 99")]
    [InlineData("select count(*) where {0}", "not {1}", "a = 99")]
    [InlineData("select sum({0})", "a{0} - ({1})", "b")]
    [InlineData("select sum({0})", "a{0} / ({1})", "b")]
    [InlineData("select sum({0})", "-{1}", "b")]
    [InlineData("select sum({0})", "if a = {0} then 1 else {1}", "0")]
    [InlineData("select sum({0})", "if a = {0} then {1} else 0", "0")]
    [InlineData("select sum({0})", "(if a = {0} then 1 else 0) + ({1})", "0")]
    [InlineData("select sum({0})", "-{1}", "if a = 1 then 1 else 0")]
    [InlineData("select sum({0})", "if {1} > {0} then 1 else 0", "a")]
    [InlineData("select sum({0})", "a{0} * 2 + if a = {0} then 1 else {1}", "0")]
    [InlineData("select count(*) where {0}", "not {1}", "if a = 1 then 1 else 0 = 1")]
    [InlineData("| stats count(*) as n by @Service | stats sum(if {0} then 1 else 0)", "n = {0} and ({1})", "n = 99")]
    [InlineData("| stats count(*) as n by @Service | fields if {0} then 1 else 0", "n = {0} and ({1})", "n = 99")]
    [InlineData("| stats sum(if {0} then 1 else 0) | join (| stats count(*) as n by svc) on svc = sum(if {0} then 1 else 0)", "a = {0} and ({1})", "a = 99")]
    [InlineData("| join (| stats sum(if {0} then 1 else 0) by @Service | stats count(*) as m by sum(if {0} then 1 else 0)) on sum(if {0} then 1 else 0) = Bytes", "a = {0} and ({1})", "a = 99")]
    public void The_deepest_query_of_a_shape_prints_to_parse_again(string query, string level, string innermost)
    {
        string Nest(int levels)
        {
            var text = innermost;
            for (var i = levels; i > 0; i--)
            {
                text = string.Format(System.Globalization.CultureInfo.InvariantCulture, level, i, text);
            }

            return string.Format(System.Globalization.CultureInfo.InvariantCulture, query, text);
        }

        // The deepest that parses (each level nests one deeper than the one before, up to the limit).
        var deepest = Enumerable.Range(1, TqlParser.MaxDepth + 2).TakeWhile(n => Parses(Nest(n))).Last();
        Assert.InRange(deepest, TqlParser.MaxDepth / 3, TqlParser.MaxDepth);
        RoundTrips(TqlParser.ParseAggregate(Nest(deepest)), null);
    }

    // A column named by its text with an if condition partly on a variable set to All prints as the side that runs, so it
    // would read as another name (and two such columns, or one and another column, as the same one): printed, it is named
    // with a unique as name (column_1, ...), and each use of it by that name (#412 council round 9 of #409).
    [Theory]
    [InlineData(
        "| stats count(*) as n by @Service, @Level | stats sum(if n > {{v}} and n > 1 then n else 0), sum(if n > 1 then n else 0) by @Service",
        "| stats count(*) as n by @Service, @Level | stats sum(if n > 1 then n else 0) as column_1, sum(if n > 1 then n else 0) by @Service")]
    [InlineData(
        "| stats count(*) as n by @Service, @Level | stats sum(if n > {{v}} and n > 1 then n else 0) by @Service | stats max(sum(if n > {{v}} and n > 1 then n else 0)), count(*) by sum(if n > {{v}} and n > 1 then n else 0) | where max(sum(if n > {{v}} and n > 1 then n else 0)) > 0",
        "| stats count(*) as n by @Service, @Level | stats sum(if n > 1 then n else 0) as column_1 by @Service | stats max(column_1), count(*) by column_1 | where max(column_1) > 0")]
    [InlineData(
        "| stats count(*) as n by @Service, @Level | stats sum(if n > {{v}} and n > 1 then n else 0) by n | stats sum(if n > 1 then n else 0) by sum(if n > {{v}} and n > 1 then n else 0) | stats count(*) by sum(if n > {{v}} and n > 1 then n else 0)",
        "| stats count(*) as n by @Service, @Level | stats sum(if n > 1 then n else 0) as column_1 by n | stats sum(if n > 1 then n else 0) by column_1 | stats count(*) by column_1")]
    [InlineData(
        "| fields if Bytes > {{v}} and Bytes > 1 then 1 else 0, if Bytes > 1 then 1 else 0, if Bytes > {{v}} or Bytes > 2 then 1 else 0 as named",
        "| fields if Bytes > 1 then 1 else 0 as column_1, if Bytes > 1 then 1 else 0, if Bytes > 2 then 1 else 0 as named")]
    [InlineData(
        "| eval column_1 = 1 | stats sum(if Bytes > {{v}} and Bytes > 1 then 1 else 0), sum(column_1)",
        "| eval column_1 = 1 | stats sum(if Bytes > 1 then 1 else 0) as column_2, sum(column_1)")]
    [InlineData(
        "| eval x = 1 | eval x = x + x | eval x = x + x | eval x = x + x | eval x = x + x | eval x = x + x | eval x = x + x | eval x = x + x | eval x = x + x | eval x = x + x | eval x = x + x | eval x = x + x | fields if a > {{v}} and a > 0 then x else x | fields 1",
        null)]
    [InlineData(
        "| stats sum(if a > {{v}} and a > 0 then 1 else 0), count(*) by @Service | join (| stats sum(if b > {{v}} and b > 0 then 1 else 0), count(*) as n by @Service, @Level | stats sum(n) as total by @Service) on @Service",
        "| stats sum(if a > 0 then 1 else 0) as column_1, count(*) by @Service | join (| stats sum(if b > 0 then 1 else 0) as column_1, count(*) as n by @Service, @Level | stats sum(n) as total by @Service) on @Service")]
    [InlineData(
        "| join (| stats sum(if b > {{v}} and b > 0 then 1 else 0) by @Service | stats count(*) as m by sum(if b > {{v}} and b > 0 then 1 else 0)) on sum(if b > {{v}} and b > 0 then 1 else 0) = Bytes",
        "| join (| stats sum(if b > 0 then 1 else 0) as column_1 by @Service | stats count(*) as m by column_1) on column_1 = Bytes")]
    [InlineData("| stats sum(if b > {{v}} and b > 0 then 1 else 0) by @Service | join (| stats sum(if b > {{v}} and b > 0 then 1 else 0) by @Service | stats count(*) as m by sum(if b > {{v}} and b > 0 then 1 else 0)) on sum(if b > {{v}} and b > 0 then 1 else 0)", null)]
    [InlineData("| stats sum(if c > {{v}} and c > 0 then 1 else 0), sum(if b > {{v}} and b > 0 then 1 else 0) by @Service | join (| stats sum(if b > {{v}} and b > 0 then 1 else 0) by @Service | stats count(*) as m by sum(if b > {{v}} and b > 0 then 1 else 0)) on sum(if b > {{v}} and b > 0 then 1 else 0)", null)]
    [InlineData("| join (| stats sum(if b > {{v}} and b > 0 then 1 else 0) by @Service | stats count(*) as m by sum(if b > {{v}} and b > 0 then 1 else 0) | fields sum(if b > {{v}} and b > 0 then 1 else 0) as k, sum(if b > {{v}} and b > 0 then 1 else 0), m) on k = Bytes", "| join (| stats sum(if b > 0 then 1 else 0) as column_1 by @Service | stats count(*) as m by column_1 | fields column_1 as k, column_1, m | fields k, m) on k = Bytes")]
    [InlineData("| eval column_1 = 5 | join (| stats sum(if b > {{v}} and b > 0 then 1 else 0) by @Service | stats count(*) as m by sum(if b > {{v}} and b > 0 then 1 else 0) | fields sum(if b > {{v}} and b > 0 then 1 else 0) as k, sum(if b > {{v}} and b > 0 then 1 else 0), m) on k = Bytes", null)]
    [InlineData(
        "| join (| stats sum(if a > {{v}} and a > 0 then 1 else 0) | stats count(*) as n by sum(if a > {{v}} and a > 0 then 1 else 0) | eval k = sum(if a > {{v}} and a > 0 then 1 else 0)) on k = @Service | fields column_1",
        "| join (| stats sum(if a > 0 then 1 else 0) as column_1 | stats count(*) as n by column_1 | eval k = column_1 | fields k, n) on k = @Service | fields column_1")]
    [InlineData("| eval column_1 = 5 | join (| stats sum(if a > {{v}} and a > 0 then 1 else 0) | stats count(*) as n by sum(if a > {{v}} and a > 0 then 1 else 0) | eval k = sum(if a > {{v}} and a > 0 then 1 else 0)) on k = @Service", null)]
    [InlineData("| join (| stats sum(if a > {{v}} and a > 0 then 1 else 0) | stats count(*) as n by sum(if a > {{v}} and a > 0 then 1 else 0) | eval k = sum(if a > {{v}} and a > 0 then 1 else 0) | sort n | limit 3) on k = @Service", null)]
    public void Columns_renamed_by_all_variables_print_with_a_name_of_their_own(string tql, string? printed)
    {
        var query = TqlParser.ParseAggregate(tql, variables: All(tql));
        if (printed is not null)
        {
            Assert.Equal(printed, query.ToQueryText());
        }

        var again = TqlParser.ParseAggregate(query.ToQueryText());
        Assert.Equal(query.Columns.Select(c => (c.Type, c.Kind)), again.Columns.Select(c => (c.Type, c.Kind)));
        Assert.Equal(again.ToQueryText(), query.ToQueryText());
        Assert.Equal(Sql(query), Sql(again));
    }

    // Lookup stages, and fields from them (as the queries of the tests' facts, which the corpus below doesn't read).
    [Theory]
    [InlineData("| lookup owners on service = @Service | eval label = if @Service = 'api' then team else tier")]
    [InlineData("| lookup owners on service = if @Level = 'Error' then Code else Bytes ci | where team = 'core' or (tier = '1' and team = 'x') | stats count(*) by if team = 'core' then 1 else 0")]
    [InlineData("| eval s = lower(@Service) | lookup owners on service = s ci | fields if s like 'a%' and (team = 'core' and tier = '1') then team else s")]
    public void Lookups_print_to_parse_again(string tql) => RoundTrips(TqlParser.ParseAggregate(tql, Computed, lookups: Owners), null, tql);

    // Every query the TQL tests write (their goldens and cases), and with each dashboard variable it names set to All
    // and to values: printed to parse again, it parses, prints the same again, and is the same query (the same columns,
    // or, under All, of the same types, and the same SQL). Filters too.
    [Fact]
    public void Every_query_of_the_tests_prints_to_parse_again()
    {
        var checkedQueries = 0;
        foreach (var text in TestStrings().Distinct(StringComparer.Ordinal))
        {
            var names = Variable().Matches(text).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            QueryVariables?[] bindings = names.Count == 0
                ? [null]
                :
                [
                    QueryVariables.Of(names.ToDictionary(n => n, _ => (IReadOnlyList<string>?)null)),
                    QueryVariables.Of(names.ToDictionary(n => n, _ => (IReadOnlyList<string>?)["1"])),
                    QueryVariables.Of(names.ToDictionary(n => n, _ => (IReadOnlyList<string>?)["a", "2"])),
                ];
            foreach (var variables in bindings)
            {
                checkedQueries += Check(text, variables) ? 1 : 0;
            }
        }

        // (The corpus is the test assembly's own: if this falls, the reflection lost it.)
        Assert.True(checkedQueries > 1000, $"only {checkedQueries} queries checked");
    }

    private static bool Check(string text, QueryVariables? variables)
    {
        if (TqlParser.IsMetric(text))
        {
            MetricQuery metric;
            try
            {
                metric = TqlParser.ParseMetric(text, variables);
            }
            catch (TqlException)
            {
                return false;
            }

            var printed = metric.ToQueryText();
            if (printed.Contains("{{", StringComparison.Ordinal))
            {
                return false;
            }

            var again = Reparse(text, printed, () => TqlParser.ParseMetric(printed));
            Assert.Equal(printed, again.ToQueryText());
            Assert.Equal(metric.Columns, again.Columns);
            return true;
        }

        if (TqlParser.IsAggregate(text))
        {
            AggregateQuery query;
            try
            {
                query = TqlParser.ParseAggregate(text, Computed, variables, Owners);
            }
            catch (TqlException)
            {
                return false;
            }

            RoundTrips(query, variables, text);
            return true;
        }

        Predicate filter;
        try
        {
            filter = TqlParser.Parse(text, TqlTarget.Events, Computed);
        }
        catch (TqlException)
        {
            return false;
        }

        var where = filter.ToQueryText();
        var parsed = Reparse(text, where, () => TqlParser.Parse(where, TqlTarget.Events, Computed));
        Assert.Equal(where, parsed.ToQueryText());
        Assert.Equal(SqlTranslator.Translate(filter, DuckDbDialect.Instance, now: Now).Sql, SqlTranslator.Translate(parsed, DuckDbDialect.Instance, now: Now).Sql);
        return true;
    }

    private static void RoundTrips(AggregateQuery query, QueryVariables? variables, string? text = null)
    {
        var printed = query.ToQueryText();

        // An if kept on All prints with the variable (it doesn't parse without them); a select query can't name its
        // columns, so two that differ only in their variables print as the same one (no link is offered then).
        if (printed.Contains("{{", StringComparison.Ordinal))
        {
            return;
        }

        if (variables is not null && query.Pipeline is null && query.Columns.Select(c => c.Name).Distinct().Count() == query.Columns.Count)
        {
            try
            {
                _ = TqlParser.ParseAggregate(printed, Computed, lookups: Owners);
            }
            catch (TqlException ex) when (ex.Message.Contains("listed twice", StringComparison.Ordinal))
            {
                return;
            }
        }

        var again = Reparse(text ?? query.ToString(), printed, () => TqlParser.ParseAggregate(printed, Computed, lookups: Owners));
        Assert.Equal(printed, again.ToQueryText());
        if (variables is null)
        {
            Assert.Equal(query.Columns, again.Columns);
        }
        else
        {
            Assert.Equal(query.Columns.Select(c => (c.Type, c.Kind)), again.Columns.Select(c => (c.Type, c.Kind)));
        }

        Assert.Equal(Sql(query), Sql(again));
    }

    private static T Reparse<T>(string text, string printed, Func<T> parse)
    {
        try
        {
            return parse();
        }
        catch (TqlException ex)
        {
            Assert.Fail($"{text}\nprinted as\n{printed}\ndoesn't parse: {ex.Message}");
            throw;
        }
    }

    private static string Sql(AggregateQuery query)
    {
        try
        {
            return SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "1", now: Now).Sql;
        }
        catch (Exception ex) when (ex is TqlException or InvalidOperationException or NotSupportedException)
        {
            return ex.GetType().Name;
        }
    }

    private static QueryVariables All(string text) =>
        QueryVariables.Of(Variable().Matches(text).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(n => n, _ => (IReadOnlyList<string>?)null));

    private static bool Parses(string text)
    {
        try
        {
            _ = TqlParser.ParseAggregate(text);
            return true;
        }
        catch (TqlException)
        {
            return false;
        }
    }

    // The computed fields the tests name ($kb, $route, ...), as those tests define them.
    // The lookup table the tests' lookup stages name (PipelineTests).
    private static readonly QueryLookups Owners = new QueryLookups().Add("owners", ["service", "team", "tier"], [["api", "core", "1"]]);

    private static readonly ComputedFields Computed = new([("kb", "Bytes / 1024"), ("route", "Http.Route"), ("slow", "Elapsed > 1000"), ("svc", "@Service")]);

    // Every string the test assembly's theories are given (inline, or by a member), that is not this class's.
    private static IEnumerable<string> TestStrings()
    {
        var methods = typeof(QueryTextTests).Assembly.GetTypes()
            .Where(t => t != typeof(QueryTextTests))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Select(m => (Type: t, Method: m)));
        foreach (var (type, method) in methods)
        {
            foreach (var inline in method.GetCustomAttributes<InlineDataAttribute>())
            {
                foreach (var text in Strings(inline.Data))
                {
                    yield return text;
                }
            }

            foreach (var member in method.GetCustomAttributes<MemberDataAttribute>())
            {
                var owner = member.MemberType ?? type;
                var value = owner.GetProperty(member.MemberName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
                    ?? owner.GetField(member.MemberName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
                    ?? owner.GetMethod(member.MemberName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes)?.Invoke(null, null);
                if (value is not System.Collections.IEnumerable rows)
                {
                    continue;
                }

                foreach (var row in rows)
                {
                    var data = row switch
                    {
                        object?[] array => array,
                        ITheoryDataRow theoryRow => theoryRow.GetData(),
                        _ => [row],
                    };
                    foreach (var text in Strings(data))
                    {
                        yield return text;
                    }
                }
            }
        }
    }

    private static IEnumerable<string> Strings(IEnumerable<object?> data) => data.SelectMany(d => d switch
    {
        string s => [s],
        IEnumerable<string?> many => many.OfType<string>(),
        _ => [],
    });

    [GeneratedRegex(@"\{\{\s*([A-Za-z_][A-Za-z0-9_]*)\s*\}\}")]
    private static partial Regex Variable();
}
