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
        while (fit < atTheLimit.Count && SignalFilter.Combine(atTheLimit.Take(fit + 1), null) is { TooLarge: false, Error: null })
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
        while (signals.Count < SignalLimits.MaxSelected
            && SignalFilter.Narrow([.. signals, Signal(signals.Count + 1, "Large", atTheLimit, null)], query, CapShapes.Fields) is { Query: { } next })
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
            + "Select fewer signals, or shorten their filters or the query.",
            error);

        var sql = SqlTranslator.TranslateAggregate(narrowed, ClickHouseDialect.Instance, "events", [], "100").Sql;
        Assert.True(sql.Length <= ClickHouseEventStore.MaxReadQuerySize / 2, $"{narrowed.Size():N0} terms: {sql.Length:N0} characters of SQL");
    }

    /// <summary>
    /// The filters at the length limit whose bound values take the most URL (<see cref="CapShapes.LongValues"/>), as a
    /// signal's filter.
    /// </summary>
    public static TheoryData<string> LongValues() => [.. CapShapes.LongValues(SignalLimits.MaxFilterLength)];

    /// <summary>
    /// Selected signals whose values, as sent to the store, are past <see cref="SignalFilter.MaxSignalValues"/> are
    /// refused saying so, though far under the term cap (#206): all 50 of them would be past the 1 MiB URL ClickHouse
    /// takes (<c>http_max_uri_size</c>).
    /// </summary>
    [Fact]
    public async Task Signals_whose_values_are_past_the_cap_are_refused_saying_what_to_do()
    {
        // Each its own text (a value two signals share is sent once, #210): a number, then three-byte characters.
        var signals = Enumerable.Range(1, SignalLimits.MaxSelected)
            .Select(n => Signal(n, $"Signal {n}", $"@Message = '{n:D2}{new string('界', SignalLimits.MaxFilterLength - "@Message = '00'".Length)}'", null))
            .ToList();
        var text = signals[0].Filter;
        var fit = 0;
        while (fit < signals.Count && SignalFilter.Combine(signals.Take(fit + 1), null) is { TooLarge: false, Error: null })
        {
            fit++;
        }

        // Each is about 36,700 characters as sent (nine a character): fourteen fit.
        Assert.Equal(14, fit);
        var (filter, error, tooLarge) = SignalFilter.Combine(signals.Take(fit + 1), null);
        Assert.Null(filter);
        Assert.True(tooLarge);
        var fits = SignalFilter.Combine(signals.Take(fit), null).Filter!;
        var sent = SignalFilter.ValuesLength(new AndPredicate(fits, TqlParser.Parse(signals[fit].Filter), default));
        Assert.Equal(
            $"The selected signals are too large to run together: their values take {(sent + 1023) / 1024} KB as sent to the store, at most 512 KB. "
            + "Select fewer signals, or shorten their filters.",
            error);
        Assert.True(TqlParser.Parse(text).Size() * (fit + 1) < SignalFilter.MaxCombinedSize);

        // All of them, were they not refused, would be past ClickHouse's URL limit.
        var all = signals.Select(s => TqlParser.Parse(s.Filter)).Aggregate((left, right) => new AndPredicate(left, right, default));
        Assert.True(await ClickHouseUrlLengthAsync(all) > HttpMaxUriSize);
    }

    /// <summary>
    /// Each shape heaviest in values or terms, as the filter with as many signals of itself as the caps let run, takes at
    /// most three quarters of ClickHouse's 1 MiB URL as the store sends it (the driver's own request, caught before it
    /// leaves), <see cref="ClickHouseDialect.UrlLength"/> counts at least what that request carries, and the walk's bound
    /// (<see cref="ClickHouseDialect.UrlLengthBound"/>) at least what that counts. The text cap of
    /// a usage breakdown by signal (<see cref="EventUsageQuery.MaxFilterText"/> characters) keeps it under
    /// <see cref="SignalFilter.MaxSignalValues"/> at each shape's rate.
    /// </summary>
    [Theory]
    [MemberData(nameof(LongValues))]
    [MemberData(nameof(StorageConformanceTests<EmbeddedBackend>.ExtremeExpressions), MemberType = typeof(StorageConformanceTests<EmbeddedBackend>))]
    [MemberData(nameof(CapShapes.Heavy), MemberType = typeof(CapShapes))]
    public async Task What_the_caps_let_run_fits_in_a_ClickHouse_request_url(string shape)
    {
        var (combined, signals) = CapShapes.AtTheCap(shape);
        var (url, sent, counted) = await ClickHouseRequestAsync(combined);
        var bound = ClickHouseDialect.UrlLengthBound(combined);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{signals} signals, {combined.Size():N0} terms: URL {url:N0} characters, {sent:N0} of them values ({counted:N0} counted, {bound:N0} bound)");
        Assert.True(url <= HttpMaxUriSize * 3 / 4, $"{signals} signals and the filter: URL {url:N0} characters");
        Assert.InRange(counted, sent, sent * 5 / 4 + 1000);
        Assert.True(bound >= counted, $"bound {bound:N0}, counted {counted:N0}");

        var rate = (double)SignalFilter.ValuesLength(TqlParser.Parse(shape, computed: CapShapes.Fields)) / shape.Length;
        Assert.True(rate * EventUsageQuery.MaxFilterText <= SignalFilter.MaxSignalValues, $"{rate:F1} characters sent a character of TQL");
    }

    /// <summary>
    /// The caps packed the worst way for a ClickHouse URL (<see cref="CapShapes.Packed"/>: a search's filter at the
    /// length limit of backslashes in a <c>like</c> and a computed field's definition of more, then signals of lists of
    /// times, ids and numbers and of long text up to both caps) take at most three quarters of the 1 MiB URL ClickHouse
    /// takes, and the walk's bound counts at least what is sent.
    /// </summary>
    [Fact]
    public async Task Both_caps_reached_at_once_fit_in_a_ClickHouse_request_url()
    {
        var (signals, own) = CapShapes.Packed();
        var combined = SignalFilter.Combine(signals, own).Filter!;
        Assert.True(combined.Size() >= SignalFilter.MaxCombinedSize * 9 / 10 && combined.Size() <= SignalFilter.MaxCombinedSize, $"{signals.Count} signals, {combined.Size():N0} terms");
        var theirs = SignalFilter.ValuesLength(SignalFilter.Combine(signals, null).Filter!);
        Assert.InRange(theirs, SignalFilter.MaxSignalValues * 9 / 10, SignalFilter.MaxSignalValues);

        var (url, sent, counted) = await ClickHouseRequestAsync(combined);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{signals.Count} signals, {combined.Size():N0} terms, signals' values {theirs:N0}: URL {url:N0} characters, {sent:N0} of them values ({counted:N0} counted)");
        Assert.True(url <= HttpMaxUriSize * 3 / 4, $"URL {url:N0} characters");
        Assert.True(counted >= sent, $"{counted:N0} counted, {sent:N0} sent");
        Assert.True(ClickHouseDialect.UrlLengthBound(combined) >= counted, $"bound {ClickHouseDialect.UrlLengthBound(combined):N0}, counted {counted:N0}");
        Assert.True(ClickHouseDialect.UrlLengthBound(own) >= SignalFilter.ValuesLength(own));
        // The field's pattern, bound once for its four references (#210), and the filter's own.
        Assert.InRange(SignalFilter.ValuesLength(own), 55_000, 65_000);
    }

    /// <summary>
    /// The walk's bound (<see cref="ClickHouseDialect.UrlLengthBound"/>) is at least <see cref="ClickHouseDialect.UrlLength"/>
    /// of what the translation binds, and that at least what the driver sends, for each kind of value at its longest as
    /// sent: text of each character class (quotes, newline, tab, underscore, backslash, CJK, emoji) as a value, a LIKE
    /// pattern, a regular expression and a contains; paths and resource keys of such characters; integers beyond a double,
    /// times, ids, booleans, levels, substrings; and an aggregate query's percentile and time bucket.
    /// </summary>
    [Theory]
    [InlineData("@Message = 'it''s a\n\t_\\ 界 😀 %&+=#?'")]
    [InlineData("@Message like '%_\\''%界😀'")]
    [InlineData("@Message matches '^a.\\d+界😀[''_]'")]
    [InlineData("'_\\''界😀'")]
    [InlineData("@Message in ['a''b', '_\\', '界', '😀', null]")]
    [InlineData("界.`it's`.`a\\\\b`.`<&>` = 'x'")]
    [InlineData("@Resource.`界_'\\\\` = 'x' and @Resource.k in ['a', 'b']")]
    [InlineData("a.b = 123456789012345678901234567890123456789 and c <= -9007199254740993")]
    [InlineData("a > 1.5e300 and b = true and c != false and d = null")]
    [InlineData("@Timestamp > '2026-12-03T10:11:12.1234567+05:00' and @Timestamp < now() - 1d")]
    [InlineData("@Level >= 'Warning' and @Id = '3fa85f64-5717-4562-b3fc-2c963f66afa6' and @Id in ['3fa85f64-5717-4562-b3fc-2c963f66afa6']")]
    [InlineData("substring(@Message, 3, 4) = 'ab' and length(a) > 2")]
    [InlineData("a = b and a.b[*][?].c = 1 and has(界)")]
    public async Task The_walks_bound_is_at_least_what_is_sent_for_each_kind_of_value(string filter)
    {
        var predicate = TqlParser.Parse(filter);
        var (_, sent, counted) = await ClickHouseRequestAsync(predicate);
        var bound = ClickHouseDialect.UrlLengthBound(predicate);
        TestContext.Current.TestOutputHelper?.WriteLine($"sent {sent:N0}, counted {counted:N0}, bound {bound:N0}");
        Assert.True(counted >= sent, $"{counted:N0} counted, {sent:N0} sent");
        Assert.True(bound >= counted, $"bound {bound:N0}, counted {counted:N0}");
    }

    /// <summary>An aggregate query's own bound values, its percentile and time bucket among them, are within the bound.</summary>
    [Fact]
    public void The_walks_bound_counts_an_aggregate_querys_values()
    {
        var query = TqlParser.ParseAggregate(
            "select percentile(Bytes, 99.9), count(*) where @Message like '_界\\' group by time(5m), 界.k having count(*) > 2 order by count(*) desc");
        var counted = ClickHouseDialect.UrlLength(SqlTranslator.TranslateAggregate(query, ClickHouseDialect.Instance, "events", [], "1").Parameters);
        Assert.True(ClickHouseDialect.UrlLengthBound(query) >= counted, $"bound {ClickHouseDialect.UrlLengthBound(query):N0}, counted {counted:N0}");
    }

    /// <summary>
    /// <see cref="ClickHouseDialect.UrlLength"/> counts an array as the driver writes it (each string quoted and escaped,
    /// the brackets and commas percent-encoded), and refuses a type the translator never binds rather than guess.
    /// </summary>
    [Fact]
    public async Task UrlLength_counts_arrays_as_sent_and_refuses_unknown_types()
    {
        string[] values = ["a'b", "_\\", "界", "😀 x"];
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("p0", values);
        var url = await ClickHouseUrlAsync("SELECT {p0:Array(String)}", parameters);
        var bare = await ClickHouseUrlAsync("SELECT 1", null);
        Assert.Equal(url.Length - bare.Length, ClickHouseDialect.UrlLength([new SqlParameter("p0", values)]));

        var numbers = new ClickHouseParameterCollection();
        numbers.AddParameter("p0", new[] { 1.5, -2.0 });
        var numbered = await ClickHouseUrlAsync("SELECT {p0:Array(Float64)}", numbers);
        Assert.Equal(numbered.Length - bare.Length, ClickHouseDialect.UrlLength([new SqlParameter("p0", new[] { 1.5, -2.0 })]));

        Assert.Throws<ArgumentException>(() => ClickHouseDialect.UrlLength([new SqlParameter("p0", new Uri("http://x"))]));
    }

    /// <summary>
    /// A typical selection (the signals and a short filter, well under both caps) is measured by the walk alone: the
    /// bound is what <see cref="SignalFilter.ValuesLength"/> returns within a cap, the translation never run.
    /// </summary>
    [Fact]
    public void A_typical_selection_is_measured_without_translating()
    {
        var combined = SignalFilter.Combine([Api, Web, Error, Warning, Keep], TqlParser.Parse("@Message like '%timeout%'")).Filter!;
        Assert.Equal(ClickHouseDialect.UrlLengthBound(combined), SignalFilter.ValuesLength(combined, SignalFilter.MaxSignalValues));
        Assert.True(ClickHouseDialect.UrlLengthBound(combined) < SignalFilter.MaxSignalValues / 100);
    }

    /// <summary>
    /// An aggregate query whose own values are large (variables and ad-hoc filters bound into it, #206 council r3) runs
    /// with a small signal as it runs alone, and is refused only when the signals take it past
    /// <see cref="SignalFilter.MaxValues"/>, the message naming the signals' share.
    /// </summary>
    [Fact]
    public void A_query_large_on_its_own_is_refused_with_signals_only_when_they_push_it_over()
    {
        // A variable of 32 values of 1,000 backslashes and 20 ad-hoc filters of 1,000 more, in like patterns: about 630,000
        // characters. Each its own (after its number): a value that recurs is sent once (#210).
        static string Pattern(int n) => n + new string('\\', QueryVariables.MaxValueLength - n.ToString(CultureInfo.InvariantCulture).Length);
        var variables = QueryVariables.Of(new Dictionary<string, IReadOnlyList<string>?> { ["v"] = [.. Enumerable.Range(0, 32).Select(Pattern)] });
        var query = TqlParser.ParseAggregate("select count(*) where k like {{v}}", variables: variables);
        foreach (var i in Enumerable.Range(0, Server.QueryEndpoints.MaxFilters))
        {
            var condition = TqlParser.ParseFilterCondition($"f{i}", "like", Pattern(100 + i));
            query = query with { Where = new AndPredicate(query.Where!, condition, default) };
        }

        var own = SignalFilter.ValuesLength(query);
        Assert.InRange(own, SignalFilter.MaxValues / 2, SignalFilter.MaxValues);

        var small = Signal(1, "Errors", "@Level = 'Error'", null);
        Assert.NotNull(SignalFilter.Narrow([small], query).Query);

        // Signals within their own cap that take it past the whole's: refused, naming their share.
        var large = Enumerable.Range(2, 10).Select(n => Signal(n, $"Long {n}", CapShapes.Backslashes(SignalLimits.MaxFilterLength, n), null)).ToList();
        var theirs = SignalFilter.ValuesLength(SignalFilter.Combine(large, null).Filter!);
        Assert.True(theirs <= SignalFilter.MaxSignalValues && own + theirs > SignalFilter.MaxValues, $"{own:N0} and {theirs:N0}");
        var (refused, error, tooLarge) = SignalFilter.Narrow(large, query);
        Assert.Null(refused);
        Assert.True(tooLarge);
        Assert.Matches(
            @"^The selected signals and the query are too large to run together: their values take [\d,]+ KB as sent to the store "
            + $@"\({(theirs + 1023) / 1024:N0} KB of it the signals'\), at most 960 KB\. Select fewer signals, or shorten their filters or the query\.$",
            error);
    }

    /// <summary>ClickHouse's default <c>http_max_uri_size</c>: the longest request URL it takes.</summary>
    private const int HttpMaxUriSize = 1024 * 1024;

    // The store's read of filter as the driver sends it (answered here, never sent): the URL's length, how much of it the
    // parameters are (beside the same read without them), and what ClickHouseDialect.UrlLength counts for them.
    private static async Task<(int Url, int Sent, long Counted)> ClickHouseRequestAsync(Predicate filter)
    {
        var tql = SqlTranslator.Translate(filter, ClickHouseDialect.Instance);
        var parameters = new ClickHouseParameterCollection();
        foreach (var parameter in tql.Parameters)
        {
            parameters.AddParameter(parameter.Name, parameter.Value is DateTimeOffset t ? t.UtcDateTime : parameter.Value);
        }

        var url = await ClickHouseUrlAsync($"SELECT id FROM events WHERE {tql.Sql}", parameters);
        var bare = await ClickHouseUrlAsync("SELECT 1", null);
        return (url.Length, url.Length - bare.Length, ClickHouseDialect.UrlLength(tql.Parameters));
    }

    private static async Task<int> ClickHouseUrlLengthAsync(Predicate filter) => (await ClickHouseRequestAsync(filter)).Url;

    private static async Task<string> ClickHouseUrlAsync(string sql, ClickHouseParameterCollection? parameters)
    {
        var sent = new Unsent();
        using var client = new ClickHouseClient(new ClickHouseClientSettings("Host=localhost") { HttpClient = new HttpClient(sent) });
        using var killer = new ClickHouseClient(new ClickHouseClientSettings("Host=localhost") { HttpClient = new HttpClient(new Unsent()) });
        await Assert.ThrowsAnyAsync<Exception>(() => ClickHouseEventStore.ReadAsync(
            client, killer, sql, parameters, _ => Task.FromResult(0), TestContext.Current.CancellationToken, queryId: "00000000-0000-0000-0000-000000000000"));
        return sent.First!.OriginalString;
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
