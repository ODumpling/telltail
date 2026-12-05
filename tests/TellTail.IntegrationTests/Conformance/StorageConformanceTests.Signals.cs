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
        var (combined, error) = SignalFilter.Combine(signals, filter == "" ? null : TqlParser.Parse(filter));
        Assert.Null(error);
        var stored = await data.Query.SearchAsync(new EventSearch { Filter = combined, Limit = EventSearch.MaxLimit }, Ct);
        var live = data.Committed.ToArray().Where(EventPredicate.Compile(combined!, await data.Query.CaseMappingAsync(Ct)));
        Assert.Equal(expectedMessages, stored.Select(e => e.Message).Order(StringComparer.Ordinal));
        Assert.Equal(expectedMessages, live.Select(e => e.Message).Order(StringComparer.Ordinal));
    }
}
