using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Data.Signals;
using TellTail.Query;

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
    /// as the size cap allows (about 2 MB of SQL on ClickHouse), and match what live tail matches; one more is a 400
    /// saying what to do (<c>signals_too_large</c>) on search, export and aggregate queries, not the store's error (#206).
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

        var since = Backend is ClickHouseBackend ? await ClickHouseQueryLog.NowAsync(data, Ct) : 0;
        var page = await data.Client.GetFromJsonAsync<JsonElement>(
            $"/api/events?limit=1000&signals={string.Join(',', fit.Select(s => s.Id))}&filter={Uri.EscapeDataString(filter)}", Ct);
        if (Backend is ClickHouseBackend)
        {
            await ClickHouseQueryLog.ReportAsync(data, since, $"{fit.Count} signals at the length limit and {filter}", Ct);
        }

        var (combined, error, _) = SignalFilter.Combine(fit, own);
        Assert.Null(error);
        var live = data.Committed.ToArray().Where(EventPredicate.Compile(combined!, await data.Query.CaseMappingAsync(Ct)));
        Assert.Equal(["e"], live.Select(e => e.Message));
        Assert.Equal(["e"], page.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("message").GetString()));

        // One more: refused before reaching the store, everywhere signals are taken. (Aggregate queries combine the same
        // way, so the one heavy query above is enough: each takes seconds on a store.)
        var ids = string.Join(',', signals.Select(s => s.Id));
        foreach (var refused in new[]
        {
            await data.Client.GetAsync($"/api/events?signals={ids}&filter={Uri.EscapeDataString(filter)}", Ct),
            await data.Client.GetAsync($"/api/events/export?format=json&signals={ids}", Ct),
            await data.Client.PostAsJsonAsync("/api/query", new { query = $"select count(*) where {filter}", signals = signals.Select(s => s.Id) }, Ct),
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal("signals_too_large", problem.GetProperty("code").GetString());
            Assert.Contains("Select fewer signals", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
            Assert.Equal(problem.GetProperty("detail").GetString(), problem.GetProperty("errors").GetProperty("signals")[0].GetString());
        }
    }
}
