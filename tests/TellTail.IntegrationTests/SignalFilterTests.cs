using System.Globalization;
using System.Net;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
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

    /// <summary>
    /// Filters at the length limit whose bound text is longest once ClickHouse's driver sends it: three-byte characters,
    /// and backslashes in <c>like</c> patterns (escaped for the pattern, again for the driver, then percent-encoded: twelve
    /// characters each), alone and in lists or among many terms. ClickHouse takes bound values in the request URL.
    /// </summary>
    public static TheoryData<string> LongText() => new()
    {
        LongCharacters,
        $"@Message like '{new string('\\', SignalLimits.MaxFilterLength - "@Message like ''".Length)}'",
        "@Message in [" + string.Join(", ", Enumerable.Repeat($"'{new string('界', 11)}'", 256)) + "]",
        UpToTheLimit(i => $"a{i} like '\\\\\\\\'", SignalLimits.MaxFilterLength),
        UpToTheLimit(i => $"界{i} = '界界界'", SignalLimits.MaxFilterLength),
    };

    /// <summary>
    /// Selected signals of long text past <see cref="SignalFilter.MaxCombinedText"/> are refused saying so, though far
    /// under the term cap (#206): together they would be past the 1 MiB URL ClickHouse takes (<c>http_max_uri_size</c>).
    /// </summary>
    [Fact]
    public async Task Signals_of_long_text_past_the_text_cap_are_refused_saying_what_to_do()
    {
        var text = LongCharacters;
        var signals = Enumerable.Range(1, SignalLimits.MaxSelected).Select(n => Signal(n, $"Signal {n}", text, null)).ToList();
        var fit = 0;
        while (SignalFilter.Combine(signals.Take(fit + 1), null) is { TooLarge: false, Error: null })
        {
            fit++;
        }

        // Each is about 12 KB (three bytes a character): four fit.
        Assert.Equal(SignalFilter.MaxCombinedText / (3 * (SignalLimits.MaxFilterLength - 13)), fit);
        var (filter, error, tooLarge) = SignalFilter.Combine(signals.Take(fit + 1), null);
        Assert.Null(filter);
        Assert.True(tooLarge);
        var kilobytes = ((fit + 1) * 3 * (SignalLimits.MaxFilterLength - 13) + 1023) / 1024;
        Assert.Equal(
            $"The selected signals and the filter are too large to run together: {kilobytes} KB of quoted text and names, at most 48 KB. "
            + "Select fewer signals, or shorten their filters or your filter.",
            error);
        Assert.True(TqlParser.Parse(text).Size() * (fit + 1) < SignalFilter.MaxCombinedSize);

        // All of them, were they not refused, would be past ClickHouse's URL limit.
        var all = signals.Select(s => TqlParser.Parse(s.Filter)).Aggregate((Predicate)null!, (left, right) => left is null ? right : new AndPredicate(left, right, default));
        Assert.True(await ClickHouseUrlLengthAsync(all) > HttpMaxUriSize);

        // A usage breakdown by signal binds at most its text cap's characters, each at most 12 in the URL.
        Assert.True(EventUsageQuery.MaxFilterText * 12 < HttpMaxUriSize / 2);
    }

    /// <summary>
    /// Both caps reached at once, the worst way for a ClickHouse URL: signals of the shape with the most URL per term (nested
    /// extracts), then <c>like</c> patterns of backslashes (12 URL characters a byte) up to the text cap.
    /// </summary>
    [Fact]
    public async Task Both_caps_reached_at_once_fit_in_a_ClickHouse_request_url()
    {
        var extracts = CapShapes.Heavy().Select(s => s.Data).Single(s => s.StartsWith("extract(", StringComparison.Ordinal));
        var backslashes = $"@Message like '{new string('\\', SignalLimits.MaxFilterLength - "@Message like ''".Length)}'";
        var signals = new List<Signal>();
        foreach (var filter in Enumerable.Repeat(extracts, SignalLimits.MaxSelected).Concat(Enumerable.Repeat(backslashes, SignalLimits.MaxSelected)))
        {
            var next = Signal(signals.Count + 1, "Mixed", filter, null);
            if (signals.Count < SignalLimits.MaxSelected && SignalFilter.Combine([.. signals, next], null) is { TooLarge: false })
            {
                signals.Add(next);
            }
        }

        var combined = SignalFilter.Combine(signals, null).Filter!;
        Assert.InRange(combined.Size(), SignalFilter.MaxCombinedSize * 9 / 10, SignalFilter.MaxCombinedSize);
        Assert.InRange(combined.TextBytes(), SignalFilter.MaxCombinedText * 9 / 10, SignalFilter.MaxCombinedText);
        var url = await ClickHouseUrlLengthAsync(combined);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{signals.Count} signals, {combined.Size():N0} terms, {combined.TextBytes():N0} bytes of text: URL {url:N0} characters");
        Assert.True(url <= HttpMaxUriSize * 7 / 8, $"URL {url:N0} characters");
    }

    /// <summary>
    /// Each long-text shape (<see cref="LongText"/>) and each shape heaviest in terms, as the filter with as many signals
    /// of itself as the caps let run, binds its values in a request URL well under ClickHouse's 1 MiB
    /// (<c>http_max_uri_size</c>), as the store sends it (the driver's own request, caught before it leaves).
    /// </summary>
    [Theory]
    [MemberData(nameof(LongText))]
    [MemberData(nameof(StorageConformanceTests<EmbeddedBackend>.ExtremeExpressions), MemberType = typeof(StorageConformanceTests<EmbeddedBackend>))]
    [MemberData(nameof(CapShapes.Heavy), MemberType = typeof(CapShapes))]
    public async Task What_the_caps_let_run_fits_in_a_ClickHouse_request_url(string shape)
    {
        var (combined, signals) = CapShapes.AtTheCap(shape);
        var url = await ClickHouseUrlLengthAsync(combined);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{signals} signals, {combined.Size():N0} terms, {combined.TextBytes():N0} bytes of text: URL {url:N0} characters");
        Assert.True(url <= HttpMaxUriSize * 3 / 4, $"{signals} signals and the filter: URL {url:N0} characters");
    }

    // A signal at the length limit comparing with three-byte characters.
    private static readonly string LongCharacters = $"@Message = '{new string('界', SignalLimits.MaxFilterLength - "@Message = ''".Length)}'";

    /// <summary>ClickHouse's default <c>http_max_uri_size</c>: the longest request URL it takes.</summary>
    private const int HttpMaxUriSize = 1024 * 1024;

    // The URL of the store's read of filter, as the driver builds it (the request is answered here, never sent).
    private static async Task<int> ClickHouseUrlLengthAsync(Predicate filter)
    {
        var tql = SqlTranslator.Translate(filter, ClickHouseDialect.Instance);
        var parameters = new ClickHouseParameterCollection();
        foreach (var parameter in tql.Parameters)
        {
            parameters.AddParameter(parameter.Name, parameter.Value);
        }

        var sent = new Unsent();
        using var client = new ClickHouseClient(new ClickHouseClientSettings("Host=localhost") { HttpClient = new HttpClient(sent) });
        using var killer = new ClickHouseClient(new ClickHouseClientSettings("Host=localhost") { HttpClient = new HttpClient(new Unsent()) });
        await Assert.ThrowsAnyAsync<Exception>(() => ClickHouseEventStore.ReadAsync(
            client, killer, $"SELECT id FROM events WHERE {tql.Sql}", parameters, _ => Task.FromResult(0), TestContext.Current.CancellationToken));
        return sent.First!.OriginalString.Length;
    }

    private sealed class Unsent : HttpMessageHandler
    {
        public Uri? First { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            First ??= request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("Code: 1. DB::Exception: not sent.") });
        }
    }

    [Fact]
    public void Describe_names_each_group_by_its_lowest_id_signal_whatever_the_selection_order()
    {
        Assert.Equal("Keep · Level: Error or Warning · Service: web or api", SignalFilter.Describe([Api, Warning, Keep, Web, Error]));
        Assert.Equal("LEVEL: Warning", SignalFilter.Describe([Warning]));
        Assert.Null(SignalFilter.Describe([]));
    }
}
