using TellTail.Data.Signals;
using TellTail.Query;

namespace TellTail.IntegrationTests;

/// <summary>
/// Filters at the length limit whose SQL grows fastest with their size (<see cref="TqlTree.Size"/>), beyond
/// <see cref="StorageConformanceTests{TBackend}.ExtremeExpressions"/>: computed fields in lists, nested extracts, ifs and
/// remainders, long paths compared as exact integers (#206). Each is ORed up to the length limit, then combined with
/// as many signals of itself as <see cref="SignalFilter.MaxCombinedSize"/> lets run (<see cref="AtTheCap"/>).
/// </summary>
internal static class CapShapes
{
    /// <summary>The computed fields the shapes use: a number, an extract and an if.</summary>
    public static readonly ComputedFields Fields = new([
        ("kb", "Bytes / 1024"),
        ("ext", @"extract(@Message, 'n=(\d+)')"),
        ("pick", "if a = b then upper(a) else lower(b)"),
    ]);

    public static TheoryData<string> Heavy() => new()
    {
        Ored(_ => "$kb in [" + string.Join(", ", Enumerable.Range(0, 100)) + "]"),
        Ored(_ => "$ext in [" + string.Join(", ", Enumerable.Range(0, 100).Select(v => $"'{v}'")) + "]"),
        Ored(_ => "$pick in [" + string.Join(", ", Enumerable.Range(0, 100).Select(v => $"'{v}'")) + "]"),
        Ored(_ => string.Concat(Enumerable.Repeat("extract(", 30)) + "@Message" + string.Concat(Enumerable.Repeat(", 'a(b)')", 30)) + " = 'x'"),
        Ored(i => string.Join(".", Enumerable.Repeat("a", 40)) + $".k{i} = 9007199254740993"),
        Ored(_ => Nested(20, "upper(a)", e => $"if {e} = b then upper(a) else lower(b)") + " = c"),
        Ored(_ => $"ends_with({Nested(15, "a", e => $"if ends_with({e}, 'x') then a else b")}, 'x')"),
        Ored(_ => Nested(15, "a % 7", e => $"if ({e}) % 2 = 1 then a % 3 else b % 5") + " = 1"),
        Ored(_ => Nested(20, "a", e => $"({e}) % a") + " = 1"),
    };

    /// <summary>An aggregate query at the length limit: <c>first</c> of nested ifs.</summary>
    public static string FirstOfIfs() =>
        $"select first({Nested(58, "upper(a)", e => $"if {e} = b then upper(a) else lower(b)")})";

    /// <summary>
    /// <paramref name="shape"/> as the filter with as many signals of it (up to <see cref="Signal.MaxSelected"/>) as the size
    /// cap lets run together; the combination and how many signals it has.
    /// </summary>
    public static (Predicate Combined, int Signals) AtTheCap(string shape)
    {
        var own = TqlParser.Parse(shape, computed: Fields);
        var signals = new List<Signal>();
        var combined = own;
        while (signals.Count < Signal.MaxSelected
            && SignalFilter.Combine([.. signals, Shape(signals.Count + 1, shape)], own, Fields) is { TooLarge: false } next)
        {
            Assert.Null(next.Error);
            signals.Add(Shape(signals.Count + 1, shape));
            combined = next.Filter!;
        }

        return (combined, signals.Count);
    }

    private static Signal Shape(int id, string filter) => new() { Id = id, Title = $"Shape {id}", Filter = filter };

    private static string Nested(int depth, string start, Func<string, string> wrap)
    {
        var expression = start;
        for (var i = 0; i < depth; i++)
        {
            expression = wrap(expression);
        }

        return expression;
    }

    private static string Ored(Func<int, string> term) => SignalFilterTests.UpToTheLimit(term, TqlParser.MaxLength);
}
