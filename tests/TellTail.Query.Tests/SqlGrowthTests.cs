using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>
/// The SQL of a filter grows linearly with its size (<see cref="TqlTree.Size"/>) on every dialect, however its parts
/// nest or repeat: each sub-expression the SQL needs more than once is bound once (#206). So the size cap on selected
/// signals bounds their SQL.
/// </summary>
public sealed class SqlGrowthTests
{
    // Far above what any shape writes per node (about 500 bytes at most), far below what doubling per level does.
    private const int MaxPerNode = 600;

    private static readonly ComputedFields Fields = new([
        ("kb", "Bytes / 1024"),
        ("ext", @"extract(@Message, 'n=(\d+)')"),
        ("pick", "if a = b then upper(a) else lower(b)"),
    ]);

    // Each shape, n levels deep or n times over.
    public static TheoryData<string> Shapes() =>
    [
        "computed number in a list",
        "computed extract in a list",
        "computed if in a list",
        "nested extract",
        "deep path compared exactly",
        "deep path in a list compared exactly",
        "nested if in a condition",
        "nested if in a branch",
        "nested if in ends_with",
        "remainder in a nested if",
        "nested remainder",
        "if compared with an if",
        "negated nested if",
    ];

    private static string Build(string shape, int n) => shape switch
    {
        "computed number in a list" => Ored(n, _ => "$kb in [" + string.Join(", ", Enumerable.Range(0, 100)) + "]"),
        "computed extract in a list" => Ored(n, _ => "$ext in [" + string.Join(", ", Enumerable.Range(0, 100).Select(v => $"'{v}'")) + "]"),
        "computed if in a list" => Ored(n, _ => "$pick in [" + string.Join(", ", Enumerable.Range(0, 100).Select(v => $"'{v}'")) + "]"),
        "nested extract" => string.Concat(Enumerable.Repeat("extract(", n)) + "@Message" + string.Concat(Enumerable.Repeat(", 'a(b)')", n)) + " = 'x'",
        "deep path compared exactly" => string.Join(".", Enumerable.Repeat("a", n)) + " = 9007199254740993",
        "deep path in a list compared exactly" => string.Join(".", Enumerable.Repeat("a", n)) + " in [9007199254740993, 'x']",
        "nested if in a condition" => Nested(n, "upper(a)", e => $"if {e} = b then upper(a) else lower(b)") + " = c",
        "nested if in a branch" => Nested(n, "upper(a)", e => $"if a = 1 then {e} else lower(b)") + " = c",
        "nested if in ends_with" => $"ends_with({Nested(n, "a", e => $"if ends_with({e}, 'x') then a else b")}, 'x')",
        "remainder in a nested if" => Nested(n, "a % 7", e => $"if ({e}) % 2 = 1 then a % 3 else b % 5") + " = 1",
        "nested remainder" => Nested(n, "a", e => $"({e}) % a") + " = 1",
        "if compared with an if" => Nested(n, "upper(a)", e => $"if {e} = lower(c) then upper(a) else lower(b)") is var e ? $"{e} = {e}" : "",
        "negated nested if" => Nested(n, "a", e => $"-(if {e} > 0 then a else b)") + " > 0",
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void Sql_grows_linearly_with_the_filters_size(string shape)
    {
        // As far as the parser's length and depth limits let each shape go (4 at least).
        foreach (var n in new[] { 1, 2, 4, 8, 16, 24 })
        {
            Predicate filter;
            try
            {
                filter = TqlParser.Parse(Build(shape, n), computed: Fields);
            }
            catch (TqlException ex) when (n > 4 && ex.Message.Contains("too", StringComparison.Ordinal))
            {
                break;
            }

            foreach (var dialect in new ISqlDialect[] { ClickHouseDialect.Instance, DuckDbDialect.Instance })
            {
                var sql = SqlTranslator.Translate(filter, dialect).Sql;
                Assert.True(sql.Length <= MaxPerNode * filter.Size(), $"{dialect.GetType().Name}, n = {n}: {sql.Length:N0} characters for {filter.Size()} nodes");
            }
        }
    }

    /// <summary><c>first</c> and <c>last</c> write their argument once.</summary>
    [Fact]
    public void First_and_last_write_their_argument_once()
    {
        foreach (var function in new[] { "first", "last" })
        {
            foreach (var n in new[] { 1, 4, 16 })
            {
                var query = TqlParser.ParseAggregate($"select {function}({Nested(n, "upper(a)", e => $"if {e} = b then upper(a) else lower(b)")})", Fields);
                var single = TqlParser.ParseAggregate($"select max({Nested(n, "length(a)", e => $"if {e} = b then length(a) else length(b)")})", Fields);
                foreach (var dialect in new ISqlDialect[] { ClickHouseDialect.Instance, DuckDbDialect.Instance })
                {
                    var sql = SqlTranslator.TranslateAggregate(query, dialect, "events", [], "100").Sql;
                    var max = SqlTranslator.TranslateAggregate(single, dialect, "events", [], "100").Sql;
                    Assert.True(sql.Length <= max.Length + 400, $"{dialect.GetType().Name}, {function}, n = {n}: {sql.Length:N0}, max {max.Length:N0} characters");
                }
            }
        }
    }

    private static string Ored(int n, Func<int, string> term) => string.Join(" or ", Enumerable.Range(0, n).Select(term));

    private static string Nested(int depth, string start, Func<string, string> wrap)
    {
        var expression = start;
        for (var i = 0; i < depth; i++)
        {
            expression = wrap(expression);
        }

        return expression;
    }
}
