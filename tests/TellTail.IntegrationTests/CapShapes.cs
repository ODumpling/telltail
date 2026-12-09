using System.Globalization;
using TellTail.Data.Signals;
using TellTail.Query;
using TellTail.Query.Sql;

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

    /// <summary>
    /// Filters at the length limit (<paramref name="max"/> characters) whose bound values take the most URL as ClickHouse's
    /// driver sends them (<see cref="ClickHouseDialect.UrlLength"/>), the value kinds each: three-byte characters (nine
    /// characters a character), backslashes in a <c>like</c> pattern (escaped twice, then percent-encoded: twelve),
    /// alone and in lists or among many terms, and lists of times, ids and long numbers.
    /// </summary>
    public static IEnumerable<string> LongValues(int max) =>
    [
        $"@Message = '{new string('界', max - "@Message = ''".Length)}'",
        Backslashes(max),
        "@Message in [" + string.Join(", ", Enumerable.Repeat($"'{new string('界', 11)}'", TqlParser.MaxListLength)) + "]",
        SignalFilterTests.UpToTheLimit(i => $"a{i} like '\\\\\\\\'", max),
        SignalFilterTests.UpToTheLimit(i => $"界{i} = '界界界'", max),
        Times(max),
        Listed("@Id", max, i => $"'{new Guid(i, 0x1234, 0x5678, [1, 2, 3, 4, 5, 6, 7, 8])}'"),
        Listed("a", max, i => (-1.2345678901234567e-300 * (i + 1)).ToString("R", CultureInfo.InvariantCulture)),
    ];

    /// <summary><c>@Message like</c> a pattern of backslashes, <paramref name="max"/> characters in all.</summary>
    public static string Backslashes(int max) => $"@Message like '{new string('\\', max - "@Message like ''".Length)}'";

    /// <summary><c>@Timestamp in</c> a list of days, as long as fits in <paramref name="max"/> characters.</summary>
    public static string Times(int max) =>
        Listed("@Timestamp", max, i => $"'{new DateOnly(2026, 1, 1).AddDays(i):yyyy-MM-dd}'");

    /// <summary>
    /// Both caps reached at once, for the most URL selected signals and a search's filter can take together as
    /// ClickHouse's driver sends them: the filter a <c>like</c> of backslashes at the length limit (not, so it matches)
    /// beside a computed field whose definition is another (<see cref="PackedFields"/>), referenced as often as the
    /// expansion limit lets (four times), and signals in one group (ORed): <c>@Level = 'Error'</c>, comparisons dense in terms up to 1,000 short of the
    /// term cap, then as many of each of <see cref="LongValues"/> in turn as the caps let run, up to
    /// <see cref="Signal.MaxSelected"/>. The search matches the error events.
    /// </summary>
    public static (IReadOnlyList<Signal> Signals, Predicate Filter) Packed()
    {
        const string start = "$bs + $bs + $bs + $bs = 0 and not ()";
        var own = TqlParser.Parse(
            $"$bs + $bs + $bs + $bs = 0 and not ({Backslashes(TqlParser.MaxLength - start.Length)})", computed: PackedFields);
        var signals = new List<Signal> { Grouped(1, "@Level = 'Error'") };
        var dense = SignalFilterTests.UpToTheLimit(i => $"a{i} = {i}", Signal.MaxFilterLength);
        while (SignalFilter.Combine([.. signals, Grouped(signals.Count + 1, dense)], own) is { TooLarge: false, Filter: { } next }
            && next.Size() <= SignalFilter.MaxCombinedSize - 1_000)
        {
            signals.Add(Grouped(signals.Count + 1, dense));
        }

        foreach (var shape in LongValues(Signal.MaxFilterLength))
        {
            while (signals.Count < Signal.MaxSelected
                && SignalFilter.Combine([.. signals, Grouped(signals.Count + 1, shape)], own) is { TooLarge: false } next)
            {
                Assert.Null(next.Error);
                signals.Add(Grouped(signals.Count + 1, shape));
            }
        }

        return (signals, own);
    }

    /// <summary>
    /// The computed field <see cref="Packed"/>'s filter uses: 1 for a message like a pattern of backslashes, else 0, its
    /// definition at the length limit (<see cref="ComputedFields.MaxDefinitionLength"/>; four references to it are as many
    /// as a query may expand, <see cref="ComputedFields.MaxExpansion"/>).
    /// </summary>
    public static readonly ComputedFields PackedFields = new([
        ("bs", $"if {Backslashes(ComputedFields.MaxDefinitionLength - "if  then 1 else 0".Length)} then 1 else 0"),
    ]);

    private static Signal Grouped(int id, string filter) => new() { Id = id, Title = $"Packed {id}", Filter = filter, Group = "Packed" };

    // property in [value(0), value(1), ...], as many values as fit in max characters (at most an in list's).
    private static string Listed(string property, int max, Func<int, string> value)
    {
        var values = new List<string>();
        while (values.Count < TqlParser.MaxListLength
            && $"{property} in [{string.Join(", ", values.Append(value(values.Count)))}]".Length <= max)
        {
            values.Add(value(values.Count));
        }

        return $"{property} in [{string.Join(", ", values)}]";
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
