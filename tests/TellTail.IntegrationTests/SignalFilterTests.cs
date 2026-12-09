using System.Globalization;
using TellTail.Core.Events;
using TellTail.Data.Signals;
using TellTail.Query;
using TellTail.Query.Sql;
using TellTail.Storage.ClickHouse;
using SignalLimits = TellTail.Data.Signals.Signal;

namespace TellTail.IntegrationTests;

/// <summary>
/// <see cref="SignalFilter"/> on signals built directly, so groups can differ by case as they could after a race (saving
/// re-spells a group alike): they are still one group, named by its lowest-id signal.
/// </summary>
public sealed class SignalFilterTests
{
    private static Signal Signal(int id, string title, string filter, string? group) =>
        new() { Id = id, Title = title, Filter = filter, Group = group };

    private static readonly Signal Api = Signal(5, "api", "@Service = 'api'", "service");
    private static readonly Signal Web = Signal(3, "web", "@Service = 'web'", "Service");
    private static readonly Signal Error = Signal(4, "Error", "@Level = 'Error'", "Level");
    private static readonly Signal Warning = Signal(9, "Warning", "@Level = 'Warning'", "LEVEL");
    private static readonly Signal Keep = Signal(7, "Keep", "'keep'", null);

    private static LogEvent Event(string message, string service, string level) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = DateTimeOffset.UtcNow,
        IngestedAt = DateTimeOffset.UtcNow,
        Level = level,
        MessageTemplate = message,
        Message = message,
        TemplateHash = 0,
        Service = service,
    };

    private static readonly LogEvent[] Events =
    [
        Event("keep 1", "api", "Error"),
        Event("keep 2", "web", "Warning"),
        Event("keep 3", "db", "Error"),
        Event("drop", "api", "Information"),
    ];

    private static string[] Matching(IEnumerable<Signal> signals, string? filter = null)
    {
        var (combined, error, _) = SignalFilter.Combine(signals, filter is null ? null : TqlParser.Parse(filter));
        Assert.Null(error);
        return [.. Events.Where(EventPredicate.Compile(combined!)).Select(e => e.Message)];
    }

    [Fact]
    public void Groups_that_differ_only_by_case_are_ored_as_one_group()
    {
        Assert.Equal(["keep 1", "keep 2", "drop"], Matching([Api, Web]));
        Assert.Equal(["keep 1", "keep 2", "keep 3"], Matching([Error, Warning]));
        Assert.Equal(["keep 1", "keep 2"], Matching([Api, Web, Error, Warning]));
        Assert.Equal(["keep 1", "keep 2"], Matching([Keep, Api, Web, Warning, Error]));
        Assert.Equal(["keep 2"], Matching([Api, Web, Error, Warning], "@Service = 'web'"));
    }

    [Fact]
    public void Arrange_puts_ungrouped_signals_first_then_each_group_by_name_named_by_its_lowest_id_signal()
    {
        var arranged = SignalFilter.Arrange([Warning, Api, Keep, Error, Web, Api]);

        Assert.Equal<string?>([null, "Level", "Service"], arranged.Select(g => g.Group));
        Assert.Equal([[7], [4, 9], [3, 5]], arranged.Select(g => g.Signals.Select(s => s.Id).ToArray()));
        Assert.Equal("Service", SignalFilter.GroupName([Api, Web]));
        Assert.Equal("service", SignalFilter.GroupName([Api]));
        Assert.Null(SignalFilter.GroupName([Keep]));
    }

    // term(0) or term(1) or ... with as many terms as fit in max characters.
    internal static string UpToTheLimit(Func<int, string> term, int max)
    {
        var filter = term(0);
        for (var i = 1; filter.Length + " or ".Length + term(i).Length <= max; i++)
        {
            filter += " or " + term(i);
        }

        return filter;
    }

    [Fact]
    public void Signals_at_the_length_limit_past_the_size_cap_are_refused_saying_what_to_do()
    {
        // Signals at the length limit (each about 1,200 terms), as many as fit under the cap, then one more.
        var atTheLimit = Enumerable.Range(1, SignalLimits.MaxSelected)
            .Select(n => Signal(n, $"Signal {n}", UpToTheLimit(i => $"s{n}_{i} = {i}", SignalLimits.MaxFilterLength), null))
            .ToList();
        var fit = 0;
        while (SignalFilter.Combine(atTheLimit.Take(fit + 1), null) is { TooLarge: false, Error: null })
        {
            fit++;
        }

        Assert.InRange(fit, 2, SignalLimits.MaxSelected - 1);
        var (filter, error, tooLarge) = SignalFilter.Combine(atTheLimit.Take(fit + 1), null);
        Assert.Null(filter);
        Assert.True(tooLarge);
        Assert.Contains("too large to run together", error);
        Assert.Contains("Select fewer signals", error);

        // The filter counts with them: the signals that fit alone are refused with a filter at the length limit too.
        var own = TqlParser.Parse(UpToTheLimit(i => $"f{i} = {i}", TqlParser.MaxLength));
        Assert.True(SignalFilter.Combine(atTheLimit.Take(fit), own).TooLarge);
        Assert.False(SignalFilter.Combine(atTheLimit.Take(1), own).TooLarge);

        // A filter is never refused on its own, nor a selection of everyday signals.
        Assert.Same(own, SignalFilter.Combine([], own).Filter);
        var everyday = Enumerable.Range(1, SignalLimits.MaxSelected).Select(n => Signal(n, $"Signal {n}", $"@Service = 'svc{n}' and StatusCode >= 500", "Service"));
        var (_, everydayError, everydayTooLarge) = SignalFilter.Combine(everyday, own);
        Assert.Null(everydayError);
        Assert.False(everydayTooLarge);
    }

    /// <summary>
    /// Each filter shape at the length limit (<see cref="StorageConformanceTests{TBackend}.ExtremeExpressions"/>), as the
    /// filter and as many signals (up to <see cref="Data.Signals.Signal.MaxSelected"/>) as the size cap lets run with it, comes to at
    /// most half the query text ClickHouse reads allow, leaving the rest of the statement and the syntax tree headroom.
    /// </summary>
    [Theory]
    [MemberData(nameof(StorageConformanceTests<EmbeddedBackend>.ExtremeExpressions), MemberType = typeof(StorageConformanceTests<EmbeddedBackend>))]
    [MemberData(nameof(CapShapes.Heavy), MemberType = typeof(CapShapes))]
    public void What_the_size_cap_lets_run_fits_in_a_ClickHouse_read(string shape)
    {
        var (combined, signals) = CapShapes.AtTheCap(shape);

        foreach (var dialect in new ISqlDialect[] { ClickHouseDialect.Instance, DuckDbDialect.Instance })
        {
            var sql = SqlTranslator.Translate(combined, dialect).Sql;
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{dialect.GetType().Name}: {signals} signals, {combined.Size():N0} terms, {sql.Length:N0} characters ({sql.Length / combined.Size()} per term)");
            Assert.True(
                sql.Length <= ClickHouseEventStore.MaxReadQuerySize / 2,
                $"{signals} signals and the filter, {combined.Size():N0} terms: {sql.Length:N0} characters of SQL");
        }
    }

    /// <summary>
    /// An aggregate query's select counts with the signals (<see cref="SignalFilter.Narrow"/>), and what the cap lets run
    /// fits as filters do: <c>first</c> of ifs at the length limit, with as many signals at the length limit as fit.
    /// </summary>
    [Fact]
    public void An_aggregate_query_counts_with_its_signals_and_what_fits_fits_in_a_ClickHouse_read()
    {
        var query = TqlParser.ParseAggregate(CapShapes.FirstOfIfs(), CapShapes.Fields);
        var atTheLimit = UpToTheLimit(i => $"s{i} = {i}", SignalLimits.MaxFilterLength);
        var signals = new List<Signal>();
        AggregateQuery narrowed = query;
        while (SignalFilter.Narrow([.. signals, Signal(signals.Count + 1, "Large", atTheLimit, null)], query, CapShapes.Fields) is { Query: { } next })
        {
            signals.Add(Signal(signals.Count + 1, "Large", atTheLimit, null));
            narrowed = next;
        }

        // One more is refused, the select counted with the signals (ANDed: one node between each two).
        Assert.InRange(signals.Count, 1, SignalLimits.MaxSelected - 1);
        var oneMore = signals.Append(Signal(signals.Count + 1, "Large", atTheLimit, null)).ToList();
        var (refused, error, tooLarge) = SignalFilter.Narrow(oneMore, query, CapShapes.Fields);
        Assert.Null(refused);
        Assert.True(tooLarge);
        var size = query.Size() + oneMore.Sum(s => TqlParser.Parse(s.Filter).Size()) + oneMore.Count - 1;
        Assert.Equal(
            $"The selected signals and the query are too large to run together: {size.ToString("N0", CultureInfo.InvariantCulture)} terms, at most 10,000. "
            + "Select fewer signals, or shorten their filters or your query.",
            error);

        var sql = SqlTranslator.TranslateAggregate(narrowed, ClickHouseDialect.Instance, "events", [], "100").Sql;
        Assert.True(sql.Length <= ClickHouseEventStore.MaxReadQuerySize / 2, $"{narrowed.Size():N0} terms: {sql.Length:N0} characters of SQL");
    }

    [Fact]
    public void Describe_names_each_group_by_its_lowest_id_signal_whatever_the_selection_order()
    {
        Assert.Equal("Keep · Level: Error or Warning · Service: web or api", SignalFilter.Describe([Api, Warning, Keep, Web, Error]));
        Assert.Equal("LEVEL: Warning", SignalFilter.Describe([Warning]));
        Assert.Null(SignalFilter.Describe([]));
    }
}
