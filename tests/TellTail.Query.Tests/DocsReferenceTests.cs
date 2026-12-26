using System.Reflection;
using TellTail.Docs;

namespace TellTail.Query.Tests;

/// <summary>
/// The query language reference (<c>docs-site/query/reference.md</c>) covers everything the parser accepts, and every
/// TQL example in the docs parses. A new built-in, aggregate, operator or keyword fails here until it is documented.
/// </summary>
public sealed class DocsReferenceTests
{
    private const string Page = "query/reference.md";

    private static readonly string Reference = DocsSite.Read(Page);

    private static readonly string[][] Rows = [.. DocsSite.TableRows(Reference)];

    [Fact]
    public void Every_built_in_has_a_row_with_its_type_and_target()
    {
        var rows = Rows.Where(r => r[0].StartsWith("`@", StringComparison.Ordinal)).ToDictionary(r => DocsSite.CodeSpans(r[0])[0]);
        foreach (var field in Enum.GetValues<BuiltIn>())
        {
            var name = "@" + field;
            Assert.True(rows.TryGetValue(name, out var row), $"{Page}: no row for {name} in the built-ins table.");
            string[] targets = [.. Enum.GetValues<TqlTarget>().Where(t => field.AppliesTo(t)).Select(t => t.ToString().ToLowerInvariant())];
            var target = targets.Length == Enum.GetValues<TqlTarget>().Length ? "all" : string.Join(", ", targets);
            Assert.True(row[2] == target, $"{Page}: {name} applies to '{target}', the table says '{row[2]}'.");
            Assert.True(field.IsText() == (row[1] == "text"), $"{Page}: {name} is {(field.IsText() ? "" : "not ")}text, the table says '{row[1]}'.");
        }

        Assert.Contains("@Resource.<key>", rows.Keys);
        var unknown = rows.Keys.Where(k => k != "@Resource.<key>" && !Enum.TryParse<BuiltIn>(k[1..], out _)).ToList();
        Assert.True(unknown.Count == 0, $"{Page}: rows for built-ins that don't exist: {string.Join(", ", unknown)}.");
    }

    [Fact]
    public void Every_aggregate_function_has_a_row()
    {
        var documented = Rows.Select(r => r[0]).Where(c => c.StartsWith('`')).Select(c => DocsSite.CodeSpans(c)[0]).ToList();
        foreach (var function in Enum.GetValues<AggregateFunction>())
        {
            var prefix = function == AggregateFunction.CountDistinct ? "count(distinct " : function.ToString().ToLowerInvariant() + "(";
            Assert.True(documented.Any(d => d.StartsWith(prefix, StringComparison.Ordinal)), $"{Page}: no aggregates row for {prefix}...).");
        }
    }

    [Fact]
    public void Every_function_has_a_row()
    {
        var documented = Rows.Select(r => r[0]).Where(c => c.StartsWith('`')).Select(c => DocsSite.CodeSpans(c)[0]).ToList();
        var names = Enum.GetValues<TqlFunction>().Select(f => f.Name())
            .Concat(Enum.GetValues<TextTestOperator>().Select(op => op.Name()))
            .Append("now");
        foreach (var name in names)
        {
            Assert.True(documented.Any(d => d.StartsWith(name + "(", StringComparison.Ordinal)), $"{Page}: no functions row for {name}(...).");

            // Each one parses as documented.
            Assert.DoesNotContain("Unknown function", Record.Exception(() => TqlParser.Parse($"{name}("))?.Message ?? "", StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Every_operator_and_keyword_is_documented()
    {
        var operators = Rows.SelectMany(r => DocsSite.CodeSpans(r[0])).ToHashSet();
        foreach (var op in Enum.GetValues<ComparisonOperator>())
        {
            Assert.True(operators.Contains(op.Symbol()), $"{Page}: no comparisons row for {op.Symbol()}.");
        }

        foreach (var op in Enum.GetValues<ArithmeticOperator>())
        {
            Assert.True(operators.Contains(op.Symbol()), $"{Page}: no arithmetic row for {op.Symbol()}.");
        }

        Assert.Contains("<>", operators);
        Assert.Contains("p like 'pattern'", operators);
        Assert.Contains("p ci_contains 'text'", operators);
        Assert.Contains("p matches 'regex'", operators);
        Assert.Contains("p search 'words'", operators);
        Assert.Contains("p in [v1, v2, ...]", operators);
        Assert.Contains("p not in [v1, v2, ...]", operators);
        Assert.Contains("`{{name}}`", Reference, StringComparison.Ordinal);

        // TqlNames.Keywords is what the lexer treats as reserved words.
        var keywords = (string[])typeof(TqlNames).GetField("Keywords", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        foreach (var keyword in keywords.Concat(["like", "ci_contains", "matches", "search", "in", "has", "if", "then", "else", "select", "where", "group", "by", "time", "distinct", "having", "order", "asc", "desc", "limit", .. TqlParser.PipeStages, "as", "on", "left", "inner"]))
        {
            Assert.True(Reference.Contains($"`{keyword}`", StringComparison.Ordinal), $"{Page}: keyword `{keyword}` isn't mentioned.");
        }
    }

    [Fact]
    public void Value_names_are_listed()
    {
        foreach (var name in BuiltInExtensions.LevelsBySeverity.Concat(BuiltInExtensions.SpanKinds).Concat(BuiltInExtensions.SpanStatuses))
        {
            Assert.True(Reference.Contains($"`{name}`", StringComparison.Ordinal), $"{Page}: `{name}` isn't listed.");
        }
    }

    [Fact]
    public void Limits_match_the_parser()
    {
        var limits = Rows.Where(r => r.Length == 2).ToDictionary(r => r[0], r => r[1]);
        Assert.Equal($"{TqlParser.MaxLength} characters", limits["Query length"]);
        Assert.Equal($"{TqlParser.MaxDepth} levels", limits["Nesting of parentheses, `not`, `if`, function calls and a leading `-`"]);
        Assert.Equal($"{TqlParser.MaxDepth} levels", limits["Nesting of arithmetic, `if`, functions and their conditions (`a + b + c` is two levels; a `not`, or an `and` inside an `or`, is one more)"]);
        Assert.Equal($"{NowLiteral.MaxOffset.TotalDays:0} days either way", limits["`now()` offset"]);
        Assert.Equal($"{TqlParser.MaxAggregates}", limits["Aggregates in one `select`"]);
        Assert.Equal($"{TqlParser.MaxGroupKeys}", limits["`group by` keys"]);
        Assert.Equal($"{TqlParser.MaxOrderKeys}", limits["`order by` keys"]);
        Assert.Equal($"1 to {TqlParser.MaxLimit}", limits["`limit`"]);
        Assert.Equal($"{TqlParser.MaxListLength}", limits["Values in one `in [...]` list"]);
        Assert.Equal($"{QueryVariables.MaxValues}", limits["Values of one dashboard variable (a query is given)"]);
        Assert.Equal($"{TqlParser.MaxElementSteps}", limits["`[?]` and `[*]` in one property path"]);
        Assert.Equal($"{TqlParser.MaxPipelineSize}", limits["Terms of a piped query as it runs (each field counted at each use)"]);
        Assert.Equal($"{TqlParser.MaxPipelineReads}", limits["Attribute reads of a piped query as it runs (each field counted at each use)"]);
        Assert.Equal($"{TqlParser.MaxColumns}", limits["Columns of a piped query"]);
        Assert.Equal($"{TqlParser.MaxParseGroups}", limits["Capturing groups of a `parse` stage's regular expression"]);
        Assert.Equal($"{TqlParser.MaxStats}", limits["`stats` stages in one query"]);
        Assert.Equal($"{QueryLookups.MaxLookups}", limits["`lookup` stages in one query"]);
        Assert.Equal($"{TqlParser.MaxJoins}", limits["`join` stages in one query"]);
        Assert.Equal($"{TqlParser.MaxJoinRows}", limits["Rows of a joined query (more fail the query)"]);
        Assert.Equal($"{QueryLookups.MaxRows}", limits["Rows of a table a query looks up"]);
        Assert.Equal($"{QueryLookups.MaxTableBytes / 1024 / 1024} MB", limits["Size of a table a query looks up (as uploaded)"]);
        Assert.Equal($"{QueryLookups.MaxLength / 1024} KB", limits["Lookup table rows one query sends"]);
        Assert.Equal($"{SearchQuery.MaxTerms}", limits["Terms in one `search`"]);
        Assert.Equal($"{TqlParser.MinBucket.TotalSeconds:0}s to {TqlParser.MaxBucket.TotalDays:0}d", limits["`time()` bucket width"]);
        Assert.Equal($"{ComputedFields.MaxDefinitionLength} characters", limits["Computed field definition"]);
        Assert.Equal($"{ComputedFields.MaxCount}", limits["Computed fields"]);
        Assert.Equal(
            $"{ComputedFields.MaxExpansion} characters",
            limits["Computed field definitions one query's references add (each reference counts its definition's length)"]);
    }

    /// <summary>
    /// Every line of every <c>```tql</c> block on every page is a valid filter (events or spans), aggregate or metric query;
    /// one naming dashboard variables (<c>{{name}}</c>) is an aggregate or metric query that parses with them.
    /// </summary>
    [Fact]
    public void Every_tql_example_in_the_docs_parses()
    {
        var failures = new List<string>();
        var count = 0;
        foreach (var page in DocsSite.Pages())
        {
            foreach (var line in DocsSite.CodeBlocks(DocsSite.Read(page), "tql").SelectMany(b => b).Where(l => l.Trim().Length > 0))
            {
                count++;
                if (Parses(line) is { } error)
                {
                    failures.Add($"{page}: {line}\n    {error}");
                }
            }
        }

        Assert.True(failures.Count == 0, "TQL examples that don't parse:\n" + string.Join('\n', failures));
        Assert.True(count > 20, $"Only {count} TQL examples found; is docs-site copied to the test output?");
    }

    /// <summary>The computed fields the docs' examples name (every page uses these, as defined on the computed fields page).</summary>
    private static readonly ComputedFields Computed = new(
    [
        ("user", ComputedFields.RegexDefinition("@Message", @"user=(\w+)")),
        ("order_id", ComputedFields.RegexDefinition("@Message", @"order (\d+)")),
        ("kb", "Bytes / 1024"),
        ("route", "Http.Route"),
        ("outcome", "if StatusCode >= 500 then 'error' else 'ok'"),
    ]);

    private static string? Parses(string query)
    {
        // Dashboard variables, as a dashboard naming them would check the query.
        var variables = TqlParser.VariableReferences(query) is { Count: > 0 } names ? QueryVariables.Named(names) : null;
        if (TqlParser.IsMetric(query))
        {
            return Try(() => TqlParser.ParseMetric(query, variables));
        }

        if (TqlParser.IsAggregate(query))
        {
            return Try(() => TqlParser.ParseAggregate(query, Computed, variables));
        }

        return Try(() => TqlParser.Parse(query, computed: Computed)) is { } eventsError && Try(() => TqlParser.Parse(query, TqlTarget.Spans)) is not null
            ? eventsError
            : null;
    }

    private static string? Try(Action parse)
    {
        try
        {
            parse();
            return null;
        }
        catch (TqlException ex)
        {
            return ex.Message;
        }
    }
}
