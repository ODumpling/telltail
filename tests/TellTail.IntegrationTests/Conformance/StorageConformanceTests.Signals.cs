using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Events;
using TellTail.Data.Signals;
using TellTail.Query;
using TellTail.Query.Sql;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>Selected signals: OR within a group, AND across groups and with each ungrouped signal, then the filter.</summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    // Over AggregateData: api a, b, d, f; web c, e; none g. Error b, e; Warning d. Status 500: b, e.
    [Theory]
    [InlineData("api,web", "", "a,b,c,d,e,f")]
    [InlineData("api,web,error,warning", "", "b,d,e")]
    [InlineData("api,error,warning", "", "b,d")]
    [InlineData("error,warning,failed", "", "b,e")]
    [InlineData("api,web,error,warning,failed", "@Service = 'web'", "e")]
    [InlineData("failed,api", "", "b")]
    public async Task Grouped_signals_are_ored_within_a_group_and_anded_across_groups(string selected, string filter, string expected)
    {
        var data = await Backend.DatasetAsync("aggregate", AggregateData);

        // web asks for "service": the server stores api's spelling when that group exists, so they are one group either
        // way (SignalFilterTests covers stored spellings that differ by case).
        var definitions = new Dictionary<string, (string Filter, string? Group)>
        {
            ["api"] = ("@Service = 'api'", "Service"),
            ["web"] = ("@Service = 'web'", "service"),
            ["error"] = ("@Level = 'Error'", "Level"),
            ["warning"] = ("@Level = 'Warning'", "Level"),
            ["failed"] = ("Status = 500", null),
        };
        var signals = new List<Signal>();
        foreach (var name in selected.Split(','))
        {
            var (signalFilter, group) = definitions[name];
            var created = await data.Client.PostAsJsonAsync(
                "/api/signals", new { title = $"{name} {Guid.NewGuid()}", filter = signalFilter, group }, Ct);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var signal = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct))!;
            signals.Add(new Signal
            {
                Id = signal.GetProperty("id").GetInt32(),
                Title = signal.GetProperty("title").GetString()!,
                Filter = signalFilter,
                Group = signal.GetProperty("group").GetString(),
            });
        }

        var ids = string.Join(',', signals.Select(s => s.Id));
        var expectedMessages = expected.Split(',');

        // Search (paged by the store).
        var page = await data.Client.GetFromJsonAsync<JsonElement>(
            $"/api/events?limit=1000&signals={ids}&filter={Uri.EscapeDataString(filter)}", Ct);
        Assert.Equal(expectedMessages, page.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("message").GetString()!).Order(StringComparer.Ordinal));

        // Aggregates.
        var where = filter == "" ? "" : $" where {filter}";
        var count = await QueryAsync(new { query = $"select count(*){where}", signals = signals.Select(s => s.Id) });
        Assert.Equal($"[[{expectedMessages.Length}]]", count.GetProperty("rows").GetRawText());

        // The store and the live-tail predicate agree on the combined filter.
        var (combined, error, _) = SignalFilter.Combine(signals, filter == "" ? null : TqlParser.Parse(filter));
        Assert.Null(error);
        var stored = await data.Query.SearchAsync(new EventSearch { Filter = combined, Limit = EventSearch.MaxLimit }, Ct);
        var live = data.Committed.ToArray().Where(EventPredicate.Compile(combined!, await data.Query.CaseMappingAsync(Ct)));
        Assert.Equal(expectedMessages, stored.Select(e => e.Message).Order(StringComparer.Ordinal));
        Assert.Equal(expectedMessages, live.Select(e => e.Message).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Signals at the length limit, each reading hundreds of attributes, run together on the store with a filter, as many
    /// as the size cap allows, and match what live tail matches; one more is a 400 saying what to do
    /// (<c>signals_too_large</c>) on search, export and aggregate queries, not the store's error (#206). The search at the
    /// cap runs on the store itself, without the API's query timeout (its time on ClickHouse is reported, not asserted:
    /// CI machines vary); through the API, small signals show search combining them with the filter.
    /// </summary>
    [Fact]
    public async Task Signals_at_the_length_limit_run_together_up_to_the_size_cap()
    {
        var data = await Backend.DatasetAsync("aggregate", AggregateData);
        const string filter = "@Level = 'Error'";
        var own = TqlParser.Parse(filter);

        // Each matches the web events (c, e); the rest of it reads attributes no event has.
        var signals = new List<Signal>();
        while (signals.Count == 0 || !SignalFilter.Combine(signals, own).TooLarge)
        {
            var n = signals.Count + 1;
            var text = SignalFilterTests.UpToTheLimit(i => i == 0 ? "@Service = 'web'" : $"s{n}_{i} = {i}", Signal.MaxFilterLength);
            var created = await SignalTests.CreateAsync(data.Client, $"Large {n} {Guid.NewGuid()}", text);
            signals.Add(new Signal { Id = created.Id, Title = created.Title, Filter = text });
        }

        var fit = signals[..^1];
        Assert.True(fit.Count >= 2, $"{fit.Count} signals at the length limit fit");
        var (combined, error, _) = SignalFilter.Combine(fit, own);
        Assert.Null(error);

        var clickHouse = data.Traces is ClickHouseEventStore;
        var since = clickHouse ? await ClickHouseQueryLog.NowAsync(data, Ct) : 0;
        using (var generous = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            generous.CancelAfter(TimeSpan.FromMinutes(5));
            var stored = await data.Query.SearchAsync(new EventSearch { Filter = combined, Limit = EventSearch.MaxLimit }, generous.Token);
            Assert.Equal(["e"], stored.Select(e => e.Message));
        }

        if (clickHouse)
        {
            var sql = SqlTranslator.Translate(combined!, ClickHouseDialect.Instance).Sql.Length;
            await ClickHouseQueryLog.ReportAsync(
                data, since, $"{fit.Count} signals, {combined!.Size():N0} terms, WHERE {sql / 1024:N0} KiB", Ct);
        }

        var live = data.Committed.ToArray().Where(EventPredicate.Compile(combined!, await data.Query.CaseMappingAsync(Ct)));
        Assert.Equal(["e"], live.Select(e => e.Message));

        // Through the API, as the Events page asks: small signals (two at the length limit can take longer than the API's
        // query timeout on a busy machine) with the filter.
        var web = await SignalTests.CreateAsync(data.Client, $"Web {Guid.NewGuid()}", "@Service = 'web'");
        var notD = await SignalTests.CreateAsync(data.Client, $"Not d {Guid.NewGuid()}", "@Message <> 'd'");
        var page = await data.Client.GetFromJsonAsync<JsonElement>(
            $"/api/events?limit=1000&signals={web.Id},{notD.Id}&filter={Uri.EscapeDataString(filter)}", Ct);
        Assert.Equal(["e"], page.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("message").GetString()));

        // One more: refused before reaching the store, everywhere signals are taken. (Aggregate queries combine the same
        // way, so the one heavy search above is enough: each takes seconds on a store.)
        var ids = string.Join(',', signals.Select(s => s.Id));
        foreach (var (refused, title) in new[]
        {
            (await data.Client.GetAsync($"/api/events?signals={ids}&filter={Uri.EscapeDataString(filter)}", Ct), "Signals and filter too large"),
            (await data.Client.GetAsync($"/api/events/export?format=json&signals={ids}&filter={Uri.EscapeDataString(filter)}", Ct), "Signals and filter too large"),
            (await data.Client.PostAsJsonAsync("/api/query", new { query = $"select count(*) where {filter}", signals = signals.Select(s => s.Id) }, Ct), "Signals and query too large"),
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal(("signals_too_large", title), (problem.GetProperty("code").GetString(), problem.GetProperty("title").GetString()));
            Assert.Contains("Select fewer signals", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
            Assert.Equal(problem.GetProperty("detail").GetString(), problem.GetProperty("errors").GetProperty("signals")[0].GetString());
        }
    }

    /// <summary>
    /// The filters whose SQL is largest at the size cap (each as the filter with as many signals of itself as the cap lets
    /// run, <see cref="CapShapes.AtTheCap"/>) parse within ClickHouse's read settings: <c>EXPLAIN AST</c> runs its parser
    /// and syntax tree limits (<c>max_query_size</c>, <c>max_ast_elements</c>, <c>max_parser_backtracks</c>) without
    /// running the query (#206). Other stores parse no differently with more SQL, so this runs on ClickHouse only.
    /// </summary>
    [Theory]
    [MemberData(nameof(LargestAtTheCap))]
    public async Task The_largest_filters_at_the_size_cap_parse_on_ClickHouse(string shape)
    {
        if (Backend is not ClickHouseBackend)
        {
            Assert.Skip("ClickHouse only: other stores parse no differently with more SQL.");
        }

        var data = await Backend.DatasetAsync("aggregate", AggregateData);
        var store = (ClickHouseEventStore)data.Traces;

        var (combined, signals) = CapShapes.AtTheCap(shape);
        var tql = SqlTranslator.Translate(combined, ClickHouseDialect.Instance);
        var parameters = new ClickHouseParameterCollection();
        foreach (var parameter in tql.Parameters)
        {
            parameters.AddParameter(parameter.Name, parameter.Value);
        }

        var watch = Stopwatch.StartNew();
        var lines = await store.ReadAsync(
            $"SELECT count() FROM (EXPLAIN AST SELECT id FROM events WHERE {tql.Sql})",
            parameters,
            async reader => await reader.ReadAsync(Ct) ? Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture) : 0,
            Ct);
        ClickHouseQueryLog.Note(
            $"EXPLAIN AST at the size cap (#206): {(shape.Length > 40 ? shape[..40] + "…" : shape)}",
            $"{signals} {(signals == 1 ? "signal" : "signals")} and the filter, {combined.Size():N0} terms, WHERE {tql.Sql.Length / 1024:N0} KiB: {lines:N0} AST lines in {watch.ElapsedMilliseconds:N0} ms");
        Assert.True(lines > combined.Size(), $"{lines} AST lines for {combined.Size()} terms");
    }

    /// <summary>
    /// Signals at the length limit of long text (three-byte characters, and backslashes in <c>like</c> patterns, which
    /// the ClickHouse driver sends escaped twice), as many as <see cref="SignalFilter.MaxSignalValues"/> allows, run
    /// together through the API with a filter; one more is the 400 saying so (#206). On ClickHouse, all 50 run on the
    /// store without the cap are refused by ClickHouse itself: bound values go in the request URL, past the 1 MiB it takes.
    /// </summary>
    [Fact]
    public async Task Signals_of_long_text_run_together_up_to_the_values_cap()
    {
        var data = await Backend.DatasetAsync("aggregate", AggregateData);
        const string filter = "@Level = 'Error'";
        var own = TqlParser.Parse(filter);

        // Each matches every event but its own text: the filter's b and e.
        var signals = new List<Signal>();
        while (signals.Count < Signal.MaxSelected && (signals.Count == 0 || !SignalFilter.Combine(signals, own).TooLarge))
        {
            var n = signals.Count + 1;
            var text = LongText(n);
            var created = await SignalTests.CreateAsync(data.Client, $"Long text {n} {Guid.NewGuid()}", text);
            signals.Add(new Signal { Id = created.Id, Title = created.Title, Filter = text });
        }

        var fit = signals[..^1];
        Assert.InRange(fit.Count, 8, 20);
        var page = await data.Client.GetFromJsonAsync<JsonElement>(
            $"/api/events?limit=1000&signals={string.Join(',', fit.Select(s => s.Id))}&filter={Uri.EscapeDataString(filter)}", Ct);
        Assert.Equal(["b", "e"], page.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("message").GetString()!).Order(StringComparer.Ordinal));

        var refused = await data.Client.GetAsync(
            $"/api/events?signals={string.Join(',', signals.Select(s => s.Id))}&filter={Uri.EscapeDataString(filter)}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var detail = (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString();
        Assert.StartsWith("The selected signals are too large to run together: their values take ", detail, StringComparison.Ordinal);
        Assert.Contains("KB as sent to the store, at most 512 KB.", detail, StringComparison.Ordinal);

        if (Backend is ClickHouseBackend)
        {
            // As many as could be selected, each its own text (a value that recurs is sent once), run without the cap:
            // ClickHouse refuses the URL, a 400: empty up to 25.x, "HTTP request URI invalid or too long" from 26.x (#327).
            var all = Enumerable.Range(1, Signal.MaxSelected).Select(n => TqlParser.Parse(LongText(n)))
                .Aggregate(own, (left, right) => new AndPredicate(left, right, default));
            var error = await Assert.ThrowsAsync<ClickHouseServerException>(() => data.Query.SearchAsync(new EventSearch { Filter = all, Limit = 10 }, Ct));
            ClickHouseQueryLog.Note(
                "Long text past the cap on ClickHouse (#206)",
                $"{Signal.MaxSelected} signals, values {SignalFilter.ValuesLength(all):N0} characters as sent: {error.Message.Split('\n')[0]}");
            Assert.True(
                error.Message.Contains("HTTP 400", StringComparison.Ordinal) || error.Message.Contains("URI invalid or too long", StringComparison.Ordinal),
                error.Message);
        }

        // The nth signal's filter, as long as a signal's can be: text of 3 bytes a character, or of backslashes (2 each in a
        // pattern as sent).
        static string LongText(int n) => n % 2 == 1
            ? $"@Message <> '{n}{new string('界', Signal.MaxFilterLength - $"@Message <> '{n}'".Length)}'"
            : $"not (@Message like '{n}{new string('\\', Signal.MaxFilterLength - $"not (@Message like '{n}')".Length)}')";
    }

    /// <summary>
    /// The caps packed the worst way for a ClickHouse URL (<see cref="CapShapes.Packed"/>: a filter at the length limit
    /// of backslashes in a <c>like</c> with computed field references that expand to as much more, and signals of lists
    /// of times, ids and numbers and of long text up to both caps) run on the store, ClickHouse's real server included,
    /// and match what live tail matches: the error events at least (#206). It runs on every backend, though at the term
    /// cap: its terms are mostly values, cheap to run (unlike the heavy shapes, which only ClickHouse parses).
    /// </summary>
    [Fact]
    public async Task Signals_packed_to_both_caps_run_on_the_store()
    {
        var data = await Backend.DatasetAsync("aggregate", AggregateData);
        var (signals, own) = CapShapes.Packed();
        var (combined, error, _) = SignalFilter.Combine(signals, own);
        Assert.Null(error);

        var since = Backend is ClickHouseBackend ? await ClickHouseQueryLog.NowAsync(data, Ct) : 0;
        using var generous = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        generous.CancelAfter(TimeSpan.FromMinutes(5));
        var stored = await data.Query.SearchAsync(new EventSearch { Filter = combined, Limit = EventSearch.MaxLimit }, generous.Token);
        var live = data.Committed.ToArray().Where(EventPredicate.Compile(combined!, await data.Query.CaseMappingAsync(Ct)));
        Assert.Equal(live.Select(e => e.Id).Order(), stored.Select(e => e.Id).Order());
        Assert.Contains("b", stored.Select(e => e.Message));
        Assert.Contains("e", stored.Select(e => e.Message));

        if (Backend is ClickHouseBackend)
        {
            await ClickHouseQueryLog.ReportAsync(
                data, since,
                $"packed: {signals.Count} signals, {combined!.Size():N0} terms, values {SignalFilter.ValuesLength(combined!):N0} characters as sent", Ct);
        }
    }

    // a = b (the most SQL per term), remainder chains and #223's array matches (the slowest on ClickHouse at the length
    // limit), then CapShapes.Heavy.
    public static TheoryData<string> LargestAtTheCap()
    {
        var shapes = new TheoryData<string> { UpToTheLimit(_ => "a=b"), ModuloChains, UpToTheLimit(_ => "a[*][?].b[*][?]=1") };
        foreach (var shape in CapShapes.Heavy())
        {
            shapes.Add(shape.Data);
        }

        return shapes;
    }
}
