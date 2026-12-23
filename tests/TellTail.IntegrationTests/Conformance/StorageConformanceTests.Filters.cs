using System.Globalization;
using TellTail.Core.Events;
using TellTail.Query;
using TellTail.Storage.ClickHouse;
using static TellTail.IntegrationTests.FilterCases;

namespace TellTail.IntegrationTests;

public abstract partial class StorageConformanceTests<TBackend>
{
    /// <summary>Edge cases (Unicode case folding, JSON types and paths, nulls, microseconds, id order) on fixed events.</summary>
    [Theory]
    [MemberData(nameof(Live), MemberType = typeof(FilterCases))]
    public async Task Filter_matches_the_live_tail_predicate(string filter, string[] expected)
    {
        var data = await Backend.DatasetAsync("live", LiveEvents);
        var parsed = TqlParser.Parse(filter);

        var stored = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct);

        Assert.Equal(expected, Labels(stored));
        Assert.Equal(expected, Labels(LiveEvents.Where(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct)))));
    }

    /// <summary>
    /// <c>ci_contains</c> on letters cased only since Unicode 16: live tail lower-cases them as this store does (the
    /// embedded store's table, the ClickHouse server's own <c>lowerUTF8</c>), so it matches the same events (#186).
    /// </summary>
    [Theory]
    [MemberData(nameof(CasedFilters), MemberType = typeof(FilterCases))]
    public async Task Ci_contains_lower_cases_as_the_store_does(string filter)
    {
        var data = await Backend.DatasetAsync("cased", CasedEvents);
        var parsed = TqlParser.Parse(filter);

        var stored = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct);

        Assert.Equal(CasedLabels(CasedEvents.Where(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct)))), CasedLabels(stored));
    }

    [Fact]
    public async Task Ci_contains_finds_Garay_only_where_the_store_lower_cases_it()
    {
        var data = await Backend.DatasetAsync("cased", CasedEvents);

        // Garay (Unicode 16): ClickHouse 25.8 lower-cases it, the embedded store (Unicode 15) doesn't.
        var stored = await data.Query.SearchAsync(
            new EventSearch { Filter = TqlParser.Parse("@Message ci_contains '\U00010D70'"), Limit = EventSearch.MaxLimit }, Ct);
        Assert.Equal(data.Query is ClickHouseEventStore ? ["c1", "c2"] : ["c2"], CasedLabels(stored));
    }

    /// <summary>Integers beyond 2^53: the stores and live tail compare them exactly (#192).</summary>
    [Theory]
    [MemberData(nameof(Integers), MemberType = typeof(FilterCases))]
    public async Task Integers_beyond_2_to_the_53_compare_exactly(string filter, string[] expected)
    {
        var data = await Backend.DatasetAsync("integers", IntegerEvents);
        var parsed = TqlParser.Parse(filter);

        var stored = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct);

        Assert.Equal(expected, IntegerLabels(stored));
        Assert.Equal(expected, IntegerLabels(IntegerEvents.Where(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct)))));
    }

    /// <summary>
    /// Numbers written in a filter, with exponents, subnormal, at the ends of the range and at a range's boundary: the
    /// stores and live tail read each as the double it spells (ClickHouse 25.8 read some a double away, #345).
    /// </summary>
    [Theory]
    [MemberData(nameof(Numbers), MemberType = typeof(FilterCases))]
    public async Task Numbers_in_a_filter_read_as_the_doubles_they_spell(string filter, string[] expected)
    {
        var data = await Backend.DatasetAsync("numbers", NumberEvents);
        var parsed = TqlParser.Parse(filter);

        var stored = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct);

        Assert.Equal(expected, NumberLabels(stored));
        Assert.Equal(expected, NumberLabels(NumberEvents.Where(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct)))));
    }

    /// <summary>
    /// Comparisons that read a value as more than one type (two properties, <c>length()</c>, mixed in lists, exact
    /// integers): the stores and live tail match the same events (#223).
    /// </summary>
    [Theory]
    [MemberData(nameof(Comparisons), MemberType = typeof(FilterCases))]
    public async Task Comparisons_of_every_type_match_the_live_tail_predicate(string filter, string[] expected)
    {
        var data = await Backend.DatasetAsync("comparisons", ComparisonEvents);
        var parsed = TqlParser.Parse(filter);

        var stored = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct);

        Assert.Equal(expected, ComparisonLabels(stored));
        Assert.Equal(expected, ComparisonLabels(ComparisonEvents.Where(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct)))));
    }

    /// <summary>Regular expressions: the stores (RE2) and live tail (the .NET translation) match the same events.</summary>
    [Theory]
    [MemberData(nameof(FilterCases.Regex), MemberType = typeof(FilterCases))]
    public async Task Regex_matches_the_live_tail_predicate(string filter, string[] expected)
    {
        var data = await Backend.DatasetAsync("regex", RegexEvents);
        var parsed = TqlParser.Parse(filter);

        var stored = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct);

        Assert.Equal(expected, RegexLabels(stored));
        Assert.Equal(expected, RegexLabels(RegexEvents.Where(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct)))));
    }

    /// <summary>
    /// Word search: the stores (sealed segments with their bloom sidecars too) and live tail split words, lower-case
    /// them and match terms alike; an aggregate counts the same events.
    /// </summary>
    [Theory]
    [MemberData(nameof(FilterCases.Search), MemberType = typeof(FilterCases))]
    public async Task Word_search_matches_the_live_tail_predicate(string filter, string[] expected)
    {
        var data = await Backend.DatasetAsync("search", SearchEvents);
        var parsed = TqlParser.Parse(filter);

        var stored = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct);
        var counted = await data.Query.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate($"select count(*) where {filter}") }, Ct);

        Assert.Equal(expected, SearchLabels(stored));
        Assert.Equal((double)expected.Length, Assert.Single(counted.Rows)[0]);
        Assert.Equal(expected, SearchLabels(SearchEvents.Where(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct)))));
    }

    /// <summary><c>now()</c> is the search's time when one is set: the store and live tail at that time match the same events.</summary>
    [Theory]
    [InlineData("2026-01-01T10:30:00Z", "@Timestamp > now() - 1h and @Timestamp <= now()", new[] { "f1" })]
    [InlineData("2026-01-01T15:00:00Z", "@Timestamp > now() - 1h and @Timestamp <= now()", new[] { "f2" })]
    [InlineData("2026-01-01T10:30:00Z", "@Timestamp < now() - 10h", new[] { "f5", "f6" })]
    public async Task Now_is_the_time_the_search_gives(string now, string filter, string[] expected)
    {
        var data = await Backend.DatasetAsync("functions", FunctionEvents);
        var parsed = TqlParser.Parse(filter);
        var time = DateTimeOffset.Parse(now, CultureInfo.InvariantCulture);

        var stored = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit, Now = time }, Ct);
        var aggregated = await data.Query.AggregateAsync(
            new EventAggregation { Query = TqlParser.ParseAggregate($"select count(*) where {filter}"), Now = time }, Ct);

        Assert.Equal(expected, FunctionLabels(stored));
        Assert.Equal((double)expected.Length, Assert.Single(aggregated.Rows)[0]);
        Assert.Equal(expected, FunctionLabels(FunctionEvents.Where(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct), new FixedTime(time)))));
    }

    /// <summary>A time range beyond the times an event can have (1970 to 2149-06-06) still reaches every event and span.</summary>
    [Fact]
    public async Task Ranges_beyond_the_times_events_can_have_reach_every_event()
    {
        var data = await Backend.DatasetAsync("functions", FunctionEvents);
        var (from, to) = (DateTimeOffset.Parse("1950-01-01T00:00:00Z"), DateTimeOffset.Parse("2200-01-01T00:00:00Z"));

        var events = await data.Query.SearchAsync(new EventSearch { From = from, To = to, Limit = EventSearch.MaxLimit }, Ct);
        var count = await data.Query.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select count(*)"), From = from, To = to }, Ct);

        Assert.Equal(["f1", "f2", "f3", "f4", "f5", "f6"], FunctionLabels(events));
        Assert.Equal(6.0, Assert.Single(count.Rows)[0]);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>String and date functions, <c>typeof</c> and <c>now()</c>: the store and live tail match the same events.</summary>
    [Theory]
    [MemberData(nameof(Functions), MemberType = typeof(FilterCases))]
    public async Task Functions_match_the_live_tail_predicate(string filter, string[] expected)
    {
        var data = await Backend.DatasetAsync("functions", FunctionEvents);
        var parsed = TqlParser.Parse(filter);

        var stored = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct);

        Assert.Equal(expected, FunctionLabels(stored));
        Assert.Equal(expected, FunctionLabels(FunctionEvents.Where(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct)))));
    }

    /// <summary>Array elements (<c>[?]</c>, <c>[*]</c>), indexes and <c>length()</c> of arrays: the store and live tail match the same events.</summary>
    [Theory]
    [MemberData(nameof(Arrays), MemberType = typeof(FilterCases))]
    public async Task Arrays_match_the_live_tail_predicate(string filter, string[] expected)
    {
        var data = await Backend.DatasetAsync("arrays", ArrayEvents);
        var parsed = TqlParser.Parse(filter);

        var stored = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct);

        Assert.Equal(expected, ArrayLabels(stored));
        Assert.Equal(expected, ArrayLabels(ArrayEvents.Where(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct)))));
    }

    /// <summary><c>lower()</c> and <c>upper()</c>: live tail changes case as this store does, whatever its Unicode data.</summary>
    [Theory]
    [MemberData(nameof(CaseFunctions), MemberType = typeof(FilterCases))]
    public async Task Case_functions_change_case_as_the_store_does(string filter)
    {
        var parsed = TqlParser.Parse(filter);
        foreach (var (name, events) in new[] { ("functions", FunctionEvents), ("cased", CasedEvents) })
        {
            var data = await Backend.DatasetAsync(name, events);
            var stored = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct);
            var live = events.Where(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct)));

            Assert.Equal(live.Select(e => e.Id).Order(), stored.Select(e => e.Id).Order());
        }
    }

    /// <summary>
    /// Expressions at the length and nesting limits run on the store, including filters whose attribute comparisons expand
    /// into large SQL expressions, and match what live tail matches. On ClickHouse, the test output (and a GitHub Actions
    /// job summary) reports the time each took on the server, most of it analysis (#223).
    /// </summary>
    [Theory]
    [MemberData(nameof(ExtremeExpressions))]
    public async Task Expressions_at_the_limits_run_on_the_store(string filter)
    {
        Assert.True(filter.Length <= TqlParser.MaxLength);
        var data = await Backend.DatasetAsync("live", LiveEvents);
        var parsed = TqlParser.Parse(filter);

        var since = Backend is ClickHouseBackend ? await ClickHouseQueryLog.NowAsync(data, Ct) : 0;
        var stored = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct);
        if (Backend is ClickHouseBackend)
        {
            await ClickHouseQueryLog.ReportAsync(data, since, filter, Ct);
        }

        Assert.Equal(Labels(LiveEvents.Where(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct)))), Labels(stored));
    }

    public static TheoryData<string> ExtremeExpressions()
    {
        // 1 / (1 / (... Elapsed)): every divisor is checked for zero; if if if ... > 0 then Elapsed else -1 > 0 ...
        var divisions = "Elapsed";
        var conditions = "Elapsed";
        var negations = "Elapsed";

        // if if ... a[*][?][*][?].b > 0 ...: array matches (each a few levels of SQL) inside ifs, as deep as the parser allows.
        var arrays = "if a" + string.Concat(Enumerable.Repeat("[*][?]", TqlParser.MaxElementSteps / 2)) + ".b > 0 then Elapsed else -1";
        for (var i = 0; i < TqlParser.MaxDepth - TqlParser.MaxElementSteps - 2; i++)
        {
            arrays = $"if {arrays} > 0 then Elapsed else -1";
        }

        for (var i = 0; i < TqlParser.MaxDepth - 1; i++)
        {
            divisions = $"1 / ({divisions})";
            conditions = $"if {conditions} > 0 then Elapsed else -1";
            negations = i < TqlParser.MaxDepth / 2 ? $"-({negations} * 2)" : negations;
        }

        return new()
        {
            string.Join(" + ", Enumerable.Repeat("Elapsed", TqlParser.MaxDepth + 1)) + " > 0",
            string.Join(" / ", Enumerable.Repeat("StatusCode", TqlParser.MaxDepth + 1)) + " < Elapsed",
            "Elapsed * " + divisions + " = Elapsed",
            "-" + divisions + " < 0",
            "if " + conditions + " > 0 then 1 else 0 = 1",
            negations + " < 0",
            string.Join(" or ", Enumerable.Repeat("Elapsed > StatusCode", 160)),
            string.Join(" and ", Enumerable.Repeat("(Elapsed + StatusCode) * 2 > Elapsed", 100)),

            // Many attribute comparisons: each one reads the attribute from the JSON in SQL (#197).
            UpToTheLimit(_ => "a=b"), // the most SQL per character: equality of two attributes reads each as every type
            UpToTheLimit(_ => "a[*][?].b[*][?]=1"), // #223's shapes, as measured there
            UpToTheLimit(_ => "length(a)=1"),
            UpToTheLimit(_ => "Elapsed=@Message"),
            ModuloChains,
            UpToTheLimit(i => $"a = {i}"),
            UpToTheLimit(i => $"a{i} in [0, 1, null]"),
            UpToTheLimit(i => $"a{i} = {i}"),
            UpToTheLimit(i => $"a{i}=null"),
            UpToTheLimit(i => $"a{i}.b{i}='x'"),
            UpToTheLimit(i => $"a{i} ci_contains 'x'"),
            UpToTheLimit(i => $"a{i} > a{i + 1}"),
            UpToTheLimit(i => $"Elapsed in [{i}, '{i}', true, null]"),

            // Functions: nested as deep as the parser allows, and as many as fit.
            string.Concat(Enumerable.Repeat("lower(", TqlParser.MaxDepth - 1)) + "a" + new string(')', TqlParser.MaxDepth - 1) + " = 'x'",
            string.Concat(Enumerable.Repeat("upper(", TqlParser.MaxDepth - 1)) + "@Message" + new string(')', TqlParser.MaxDepth - 1) + " = 'X'",
            UpToTheLimit(i => $"lower(a{i})=b{i}"),
            UpToTheLimit(i => $"index_of(a{i},b{i})=1"),
            UpToTheLimit(i => $"typeof(a{i})='x'"),
            UpToTheLimit(i => $"starts_with(a{i},b{i})"),

            // Arrays: elements nested as deep as a path allows, and as many as fit.
            "arr" + string.Concat(Enumerable.Repeat("[?]", TqlParser.MaxElementSteps)) + " = 1",
            "if " + arrays + " > 0 then 1 else 0 = 1",
            UpToTheLimit(i => $"a{i}[?]=b{i}"),
            UpToTheLimit(i => $"a[*][?].b{i}[*][?]={i}"),
            UpToTheLimit(i => $"a{i}[?] in [0,'1',null]"),
            UpToTheLimit(i => $"length(a{i})=1"),
        };
    }

    // The most syntax tree per character: each % reads both sides and checks the divisor (#197).
    private static readonly string ModuloChains = string.Join(" or ", Enumerable.Repeat(string.Join("%", Enumerable.Repeat("a", 63)) + "=b", 31));

    // term(0) or term(1) or ... with as many terms as fit in TqlParser.MaxLength.
    private static string UpToTheLimit(Func<int, string> term)
    {
        var filter = term(0);
        for (var i = 1; filter.Length + " or ".Length + term(i).Length <= TqlParser.MaxLength; i++)
        {
            filter += " or " + term(i);
        }

        return filter;
    }

    /// <summary>Patterns at the size limits still compile on the store.</summary>
    [Theory]
    [InlineData(@"\p{L}{100}")]
    [InlineData("(a{10}){100}")]
    [InlineData(".{1000}")]
    [InlineData("^.{1000}")]
    [InlineData("[^a]{1000}$")]
    public async Task Regex_at_the_limits_runs_on_the_store(string pattern)
    {
        var data = await Backend.DatasetAsync("regex", RegexEvents);

        Assert.Empty(await data.Query.SearchAsync(new EventSearch { Filter = TqlParser.Parse($"@Message matches '{pattern}'"), Limit = 10 }, Ct));
    }

    [Theory]
    [MemberData(nameof(Text), MemberType = typeof(FilterCases))]
    public async Task Searches_text(string filter, string[] expected) =>
        Assert.Equal(expected, await MessagesAsync(await TextAsync(), filter));

    [Theory]
    [MemberData(nameof(Attributes), MemberType = typeof(FilterCases))]
    public async Task Filters_attributes_and_built_ins(string filter, string expected) =>
        Assert.Equal(expected, string.Join('|', await MessagesAsync(await AttributesAsync(), filter)));

    [Fact]
    public async Task EventType_and_Id_match_the_returned_values()
    {
        var data = await TextAsync();
        var first = Assert.Single(await FilterAsync(data, $"'{Discount}'"));
        var last = Assert.Single(await FilterAsync(data, $"'{FilterCases.Timeout}'"));

        foreach (var e in new[] { first, last })
        {
            Assert.Equal([e.Id], (await FilterAsync(data, $"@EventType = {e.TemplateHash}")).Select(x => x.Id));
            Assert.Equal([e.Id], (await FilterAsync(data, $"@Id = '{e.Id}'")).Select(x => x.Id));
            Assert.Equal([e.Id], (await FilterAsync(data, $"@Id = '{e.Id.ToString().ToUpperInvariant()}'")).Select(x => x.Id));
        }

        Assert.Equal(6, (await FilterAsync(data, $"@Id != '{last.Id}'")).Count);
    }

    [Fact]
    public async Task Filter_combines_with_time_range_and_limit()
    {
        var data = await AttributesAsync();
        var query = "?filter=" + Uri.EscapeDataString("Elapsed != null") + "&from=2026-12-03T10:00:02Z&to=2026-12-03T10:00:04Z";

        Assert.Equal(["string elapsed", "fast order"], (await data.PageAsync(query)).Events.Select(e => e.Message));
        Assert.Equal(["string elapsed"], (await data.PageAsync(query + "&limit=1")).Events.Select(e => e.Message));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Blank_filter_means_no_filter(string filter) =>
        Assert.Equal(7, (await (await AttributesAsync()).PageAsync($"?filter={Uri.EscapeDataString(filter)}")).Events.Count);

    [Fact]
    public async Task Injection_attempts_leave_the_store_intact()
    {
        var data = await AttributesAsync();
        foreach (var filter in new[]
        {
            "Name = ''') OR 1=1; DROP TABLE events; --'", "@Message = '\\''; DELETE FROM events; --'", "'x''); DELETE FROM events; --'",
        })
        {
            Assert.Empty(await FilterAsync(data, filter));
        }

        Assert.Equal(7, (await data.AllAsync()).Count);
    }

    private Task<Dataset> TextAsync() => Backend.DatasetAsync("text", TextData);

    private Task<Dataset> AttributesAsync() => Backend.DatasetAsync("attributes", AttributeData);

    private static string[] SearchLabels(IEnumerable<LogEvent> events) =>
        [.. events.Select(e => Array.FindIndex(SearchEvents, x => x.Id == e.Id)).Order().Select(i => $"w{i + 1}")];

    private static string[] RegexLabels(IEnumerable<LogEvent> events) =>
        [.. events.Select(e => Array.FindIndex(RegexEvents, x => x.Id == e.Id)).Order().Select(i => $"r{i + 1}")];

    private static string[] FunctionLabels(IEnumerable<LogEvent> events) =>
        [.. events.Select(e => Array.FindIndex(FunctionEvents, x => x.Id == e.Id)).Order().Select(i => $"f{i + 1}")];

    private static string[] ArrayLabels(IEnumerable<LogEvent> events) =>
        [.. events.Select(e => Array.FindIndex(ArrayEvents, x => x.Id == e.Id)).Order().Select(i => $"a{i + 1}")];

    private static string[] IntegerLabels(IEnumerable<LogEvent> events) =>
        [.. events.Select(e => Array.FindIndex(IntegerEvents, x => x.Id == e.Id)).Order().Select(i => $"i{i + 1}")];

    private static string[] ComparisonLabels(IEnumerable<LogEvent> events) =>
        [.. events.Select(e => Array.FindIndex(ComparisonEvents, x => x.Id == e.Id)).Order().Select(i => $"p{i + 1}")];

    private static string[] NumberLabels(IEnumerable<LogEvent> events) =>
        [.. events.Select(e => Array.FindIndex(NumberEvents, x => x.Id == e.Id)).Order().Select(i => $"n{i + 1}")];

    private static string[] CasedLabels(IEnumerable<LogEvent> events) =>
        [.. events.Select(e => Array.FindIndex(CasedEvents, x => x.Id == e.Id)).Order().Select(i => $"c{i + 1}")];

    private static string[] Labels(IEnumerable<LogEvent> events) =>
        [.. events.Select(e => Array.FindIndex(LiveEvents, x => x.Id == e.Id)).Order().Select(i => $"e{i + 1}")];
}
