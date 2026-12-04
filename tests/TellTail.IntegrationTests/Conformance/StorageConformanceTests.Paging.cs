using System.Net.Http.Json;
using TellTail.Core.Events;

namespace TellTail.IntegrationTests;

/// <summary>
/// Keyset paging, newest first <c>(timestamp DESC, id DESC)</c> and oldest first <c>(timestamp ASC, id ASC)</c>, ids
/// ordered by their bytes.
/// </summary>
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
        var oldestFirst = new EventSearch { Limit = EventSearch.MaxLimit, Order = EventOrder.OldestFirst };
        Assert.Equal(events.Select(e => e.Id).Order(), (await data.Query.SearchAsync(oldestFirst, Ct)).Select(e => e.Id));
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
    public async Task Oldest_first_pages_cover_every_batch_without_dupes_or_gaps()
    {
        // As above, read the other way: segments must be visited by their oldest event, not their newest.
        var random = new Random(26);
        var batches = Enumerable.Range(0, 6)
            .Select(_ => Enumerable.Range(0, 40).Select(_ => PagingEvent(P0.AddSeconds(random.Next(8)), Guid.NewGuid())).ToArray())
            .ToArray();
        var data = Backend.New();
        await Backend.SeedAsync(data, [.. batches.Select(b => (Batch)b)]);
        var all = batches.SelectMany(b => b).ToList();

        foreach (var limit in new[] { 1, 7, 40, 239, 240 })
        {
            Assert.Equal(OldestFirst(all), await PageThroughAsync(data, new EventSearch { Limit = limit, Order = EventOrder.OldestFirst }));
        }

        var from = P0.AddSeconds(2);
        var to = P0.AddSeconds(6);
        Assert.Equal(
            OldestFirst(all.Where(e => e.Timestamp >= from && e.Timestamp < to)),
            await PageThroughAsync(data, new EventSearch { Limit = 9, From = from, To = to, Order = EventOrder.OldestFirst }));

        var filter = Query.TqlParser.Parse("@Id < '80000000-0000-0000-0000-000000000000'");
        Assert.Equal(
            OldestFirst(all.Where(e => string.CompareOrdinal(e.Id.ToString(), "8") < 0)),
            await PageThroughAsync(data, new EventSearch { Limit = 9, Filter = filter, Order = EventOrder.OldestFirst }));

        // Both ways from one event: everything after it oldest first, everything before it newest first.
        var pivot = all[random.Next(all.Count)];
        var cursor = EventCursor.From(pivot);
        var ordered = OldestFirst(all);
        var at = ordered.IndexOf(pivot.Id);
        Assert.Equal(ordered[(at + 1)..], await PageThroughAsync(data, new EventSearch { Limit = 11, After = cursor, Order = EventOrder.OldestFirst }));
        Assert.Equal(
            Enumerable.Reverse(ordered[..at]).ToList(),
            await PageThroughAsync(data, new EventSearch { Limit = 11, After = cursor }));
    }

    [Fact]
    public async Task Oldest_first_reads_a_segment_spanning_the_others_and_stops_past_a_full_page()
    {
        // Embedded: one segment per batch but the last (hot). The first spans everything (earliest min, latest max), so
        // ordering segments by max_ts instead of min_ts would read it last; the third lies wholly past a full page.
        var wide = new[] { PagingEvent(P0, Guid.NewGuid()), PagingEvent(P0.AddSeconds(100), Guid.NewGuid()) };
        var middle = Enumerable.Range(0, 10).Select(i => PagingEvent(P0.AddSeconds(10 + i), Guid.NewGuid())).ToArray();
        var late = Enumerable.Range(0, 3).Select(i => PagingEvent(P0.AddSeconds(60 + i), Guid.NewGuid())).ToArray();
        var hot = Enumerable.Range(0, 4).Select(i => PagingEvent(P0.AddSeconds(1 + i), Guid.NewGuid())).ToArray();
        var data = Backend.New();
        await Backend.SeedAsync(data, wide, middle, late, hot);
        var all = OldestFirst([.. wide, .. middle, .. late, .. hot]);

        foreach (var limit in new[] { 1, 3, 5, 6, 15, 18, 19 })
        {
            var page = await data.Query.SearchAsync(new EventSearch { Limit = limit, Order = EventOrder.OldestFirst }, Ct);
            Assert.Equal(all.Take(limit), page.Select(e => e.Id));
        }

        Assert.Equal(all, await PageThroughAsync(data, new EventSearch { Limit = 4, Order = EventOrder.OldestFirst }));
    }

    [Fact]
    public async Task Oldest_first_paging_is_stable_while_older_events_are_ingested()
    {
        var data = Backend.New();
        var original = Enumerable.Range(0, 50).Select(i => PagingEvent(P0.AddSeconds(i / 5), Guid.NewGuid())).ToArray();
        await Backend.SeedAsync(data, original[..25], original[25..]);

        var seen = new List<Guid>();
        var search = new EventSearch { Limit = 8, Order = EventOrder.OldestFirst };
        for (var page = 0; ; page++)
        {
            var events = await data.Query.SearchAsync(search, Ct);
            seen.AddRange(events.Select(e => e.Id));
            if (events.Count < search.Limit)
            {
                break;
            }

            // Late events older than the cursor arrive between pages, and never show up on a later one.
            await data.Store.AppendAsync([PagingEvent(P0.AddMinutes(-1 - page), Guid.NewGuid())], Ct);
            if (page % 2 == 0)
            {
                await Backend.CheckpointAsync(data.Server);
            }

            search = search with { After = EventCursor.From(events[^1]) };
        }

        Assert.Equal(OldestFirst(original), seen);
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

    private static List<Guid> OldestFirst(IEnumerable<LogEvent> events) =>
        events.OrderBy(e => e.Timestamp).ThenBy(e => e.Id).Select(e => e.Id).ToList();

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
