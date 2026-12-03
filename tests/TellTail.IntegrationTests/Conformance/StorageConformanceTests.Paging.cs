using System.Net.Http.Json;
using TellTail.Core.Events;

namespace TellTail.IntegrationTests;

/// <summary>Newest-first keyset paging: <c>(timestamp DESC, id DESC)</c>, ids ordered by their bytes.</summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private static readonly DateTimeOffset P0 = DateTimeOffset.Parse("2026-12-03T10:00:00Z");

    [Fact]
    public async Task Equal_timestamps_order_by_id()
    {
        var data = Backend.New();
        var events = Enumerable.Range(0, 300).Select(_ => PagingEvent(P0, Guid.NewGuid())).ToArray();
        await Backend.SeedAsync(data, events);

        Assert.Equal(events.Select(e => e.Id).OrderDescending(), (await data.AllAsync()).Select(e => e.Id));
    }

    [Fact]
    public async Task Pages_cover_every_batch_without_dupes_or_gaps()
    {
        // Few distinct timestamps, random ids, batches overlapping in time (late events).
        var random = new Random(25);
        var batches = Enumerable.Range(0, 6)
            .Select(_ => Enumerable.Range(0, 40).Select(_ => PagingEvent(P0.AddSeconds(random.Next(8)), Guid.NewGuid())).ToArray())
            .ToArray();
        var data = Backend.New();
        await Backend.SeedAsync(data, [.. batches.Select(b => (Batch)b)]);
        var all = batches.SelectMany(b => b).ToList();

        foreach (var limit in new[] { 1, 7, 40, 239, 240 })
        {
            Assert.Equal(NewestFirst(all), await PageThroughAsync(data, new EventSearch { Limit = limit }));
        }

        var from = P0.AddSeconds(2);
        var to = P0.AddSeconds(6);
        Assert.Equal(
            NewestFirst(all.Where(e => e.Timestamp >= from && e.Timestamp < to)),
            await PageThroughAsync(data, new EventSearch { Limit = 9, From = from, To = to }));

        var filter = Query.TqlParser.Parse("@Id < '80000000-0000-0000-0000-000000000000'");
        Assert.Equal(
            NewestFirst(all.Where(e => string.CompareOrdinal(e.Id.ToString(), "8") < 0)),
            await PageThroughAsync(data, new EventSearch { Limit = 9, Filter = filter }));
    }

    [Fact]
    public async Task Paging_is_stable_while_events_are_ingested()
    {
        var data = Backend.New();
        var original = Enumerable.Range(0, 50).Select(i => PagingEvent(P0.AddSeconds(i / 5), Guid.NewGuid())).ToArray();
        await Backend.SeedAsync(data, original[..25], original[25..]);

        var seen = new List<Guid>();
        var search = new EventSearch { Limit = 8 };
        for (var page = 0; ; page++)
        {
            var events = await data.Query.SearchAsync(search, Ct);
            seen.AddRange(events.Select(e => e.Id));
            if (events.Count < search.Limit)
            {
                break;
            }

            // Newer events arrive (and, embedded, get sealed) between pages.
            await data.Store.AppendAsync([PagingEvent(P0.AddMinutes(1 + page), Guid.NewGuid())], Ct);
            if (page % 2 == 0)
            {
                await Backend.CheckpointAsync(data.Server);
            }

            search = search with { After = EventCursor.From(events[^1]) };
        }

        Assert.Equal(NewestFirst(original), seen);
    }

    [Fact]
    public async Task Api_pages_with_an_opaque_next_cursor()
    {
        var data = Backend.New();
        var events = Enumerable.Range(0, 25).Select(i => new { timestamp = P0.AddSeconds(i / 3), message = $"m{i}" }).ToArray();
        (await data.Client.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();

        var seen = new List<string>();
        var pages = 0;
        string? next = null;
        do
        {
            var page = await data.PageAsync("?limit=10&filter=@Level%20%3D%20%27Information%27" + (next is null ? "" : $"&after={next}"));
            seen.AddRange(page.Events.Select(e => e.Message));
            next = page.Next;
            pages++;
        }
        while (next is not null);

        Assert.Equal(3, pages);
        Assert.Equal(Enumerable.Range(0, 25).Select(i => $"m{i}").Order(), seen.Order());
    }

    private static async Task<List<Guid>> PageThroughAsync(Dataset data, EventSearch search)
    {
        var ids = new List<Guid>();
        while (true)
        {
            var page = await data.Query.SearchAsync(search, Ct);
            ids.AddRange(page.Select(e => e.Id));
            if (page.Count < search.Limit)
            {
                return ids;
            }

            search = search with { After = EventCursor.From(page[^1]) };
        }
    }

    private static List<Guid> NewestFirst(IEnumerable<LogEvent> events) =>
        events.OrderByDescending(e => e.Timestamp).ThenByDescending(e => e.Id).Select(e => e.Id).ToList();

    private static LogEvent PagingEvent(DateTimeOffset timestamp, Guid id) => new()
    {
        Id = id,
        Timestamp = timestamp,
        IngestedAt = P0,
        Level = LogLevels.Information,
        MessageTemplate = "m",
        Message = "m",
        TemplateHash = 1,
    };
}
