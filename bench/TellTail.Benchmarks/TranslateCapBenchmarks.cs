using BenchmarkDotNet.Attributes;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Benchmarks;

/// <summary>
/// TQL translation of filters at the term cap (10,000 nodes, what selected signals and a search's filter may be together):
/// each <see cref="Shape"/> ORed up to the length limit, then ORed with more of itself, as signals are, up to the cap.
/// Translation allocates about linearly in the SQL however deeply the shape nests (#322).
/// </summary>
[MemoryDiagnoser]
public class TranslateCapBenchmarks
{
    // SignalFilter.MaxCombinedSize.
    private const int MaxSize = 10_000;

    private Predicate _filter = null!;
    private ISqlDialect _dialect = null!;

    [Params("% chain", "nested if", "a = b", "a = 1", "array match")]
    public string Shape { get; set; } = "";

    [Params("ClickHouse", "DuckDB")]
    public string Dialect { get; set; } = "";

    [GlobalSetup]
    public void Setup()
    {
        _dialect = Dialect == "ClickHouse" ? ClickHouseDialect.Instance : DuckDbDialect.Instance;
        _filter = AtTheCap(Term(Shape));
    }

    [Benchmark(Description = "TQL translate at the term cap")]
    public SqlFilter Translate() => SqlTranslator.Translate(_filter, _dialect);

    /// <summary>A term of the shape (a <c>%</c> chain 60 deep, an <c>if</c> nested 20 deep, ...).</summary>
    public static Func<int, string> Term(string shape) => shape switch
    {
        "% chain" => i => string.Join(" % ", Enumerable.Repeat("a", 61)) + $" = b{i}",
        "nested if" => _ => Nested(20, "upper(a)", e => $"if {e} = b then upper(a) else lower(b)") + " = c",
        "a = b" => i => $"a{i} = b{i}",
        "a = 1" => i => $"a{i} = {i}",
        "array match" => i => $"a{i}[*][?].b[*][?] = 1",
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
    };

    /// <summary>The term ORed up to the length limit (a signal), ORed with more such signals while within the term cap.</summary>
    public static Predicate AtTheCap(Func<int, string> term)
    {
        var text = term(0);
        for (var i = 1; text.Length + " or ".Length + term(i).Length <= TqlParser.MaxLength; i++)
        {
            text += " or " + term(i);
        }

        var combined = TqlParser.Parse(text);
        while (new OrPredicate(combined, TqlParser.Parse(text), default) is var next && next.Size() <= MaxSize)
        {
            combined = next;
        }

        return combined;
    }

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
