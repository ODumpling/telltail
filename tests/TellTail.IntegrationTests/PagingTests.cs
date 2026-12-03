using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>Keyset paging over sealed segments and hot, and the newest-first segment early stop.</summary>
public sealed class PagingTests : IDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-03T10:00:00Z");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-paging-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Equal_timestamps_order_by_id_like_duckdb()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var events = Enumerable.Range(0, 300).Select(_ => Event(T0, Guid.NewGuid())).ToList();
        await store.AppendAsync(events, Ct);

        // Hot alone is one SQL ORDER BY; the merge across sources relies on Guid.CompareTo agreeing with it.
        var sql = await store.SearchAsync(new EventSearch { Limit = EventSearch.MaxLimit }, Ct);
        Assert.Equal(events.Select(e => e.Id).OrderDescending(), sql.Select(e => e.Id));
    }

    [Fact]
    public async Task Pages_cover_segments_and_hot_without_dupes_or_gaps()
    {
        using var store = DuckDbEventStore.Open(_dataPath);

        // Few distinct timestamps, random ids, overlapping segments (late events) and hot.
        var random = new Random(25);
        var all = new List<LogEvent>();
        for (var batch = 0; batch < 6; batch++)
        {
            var events = Enumerable.Range(0, 40)
                .Select(_ => Event(T0.AddSeconds(random.Next(8)), Guid.NewGuid()))
                .ToList();
            await store.AppendAsync(events, Ct);
            all.AddRange(events);
            if (batch < 5)
            {
                await store.SealAsync(Ct);
            }
        }

        Assert.Equal(5, (await store.ListSegmentsAsync(Ct)).Count);
        var expected = NewestFirst(all);

        foreach (var limit in new[] { 1, 7, 40, 239, 240 })
        {
            Assert.Equal(expected, await PageThrough(store, new EventSearch { Limit = limit }));
        }

        var from = T0.AddSeconds(2);
        var to = T0.AddSeconds(6);
        Assert.Equal(
            NewestFirst(all.Where(e => e.Timestamp >= from && e.Timestamp < to)),
            await PageThrough(store, new EventSearch { Limit = 9, From = from, To = to }));
    }

    [Fact]
    public async Task Paging_is_stable_while_events_are_ingested_and_sealed()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var original = Enumerable.Range(0, 50).Select(i => Event(T0.AddSeconds(i / 5), Guid.NewGuid())).ToList();
        await store.AppendAsync(original[..25], Ct);
        await store.SealAsync(Ct);
        await store.AppendAsync(original[25..], Ct);

        var seen = new List<Guid>();
        var search = new EventSearch { Limit = 8 };
        for (var page = 0; ; page++)
        {
            var events = await store.SearchAsync(search, Ct);
            seen.AddRange(events.Select(e => e.Id));
            if (events.Count < search.Limit)
            {
                break;
            }

            // Newer events arrive and hot gets sealed between pages.
            await store.AppendAsync([Event(T0.AddMinutes(1 + page), Guid.NewGuid())], Ct);
            if (page % 2 == 0)
            {
                await store.SealAsync(Ct);
            }

            search = search with { After = EventCursor.From(events[^1]) };
        }

        Assert.Equal(NewestFirst(original), seen);
    }

    [Fact]
    public async Task Newest_first_page_stops_reading_segments_once_full()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var segments = new List<SegmentInfo>();
        for (var s = 0; s < 10; s++)
        {
            await store.AppendAsync(Enumerable.Range(0, 5).Select(i => Event(T0.AddMinutes(s).AddSeconds(i), Guid.CreateVersion7())).ToList(), Ct);
            segments.Add((await store.SealAsync(Ct))!);
        }

        var hot = new[] { Event(T0.AddHours(1), Guid.CreateVersion7()), Event(T0.AddHours(1).AddSeconds(1), Guid.CreateVersion7()) };
        await store.AppendAsync(hot, Ct);

        // Reading a segment whose file is gone fails, so a successful query proves it was skipped.
        foreach (var segment in segments[..9])
        {
            File.Delete(Path.Combine(_dataPath, segment.Path));
        }

        var page = await store.SearchAsync(new EventSearch { Limit = 5 }, Ct);
        Assert.Equal(T0.AddHours(1).AddSeconds(1), page[0].Timestamp);
        Assert.Equal(T0.AddMinutes(9).AddSeconds(2), page[^1].Timestamp);

        // Sanity: a search the newest segment can't fill does reach the deleted files.
        await Assert.ThrowsAnyAsync<Exception>(() => store.SearchAsync(new EventSearch { Limit = 8 }, Ct));
    }

    [Fact]
    public async Task A_batch_stops_at_the_first_segment_older_than_a_full_page()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        async Task<SegmentInfo> Seal(params double[] seconds)
        {
            await store.AppendAsync(seconds.Select(s => Event(T0.AddSeconds(s), Guid.CreateVersion7())).ToList(), Ct);
            return (await store.SealAsync(Ct))!;
        }

        var old = await Seal(1, 2);
        await Seal(103.5);
        await Seal(100, 101, 102, 103, 104);

        // Page fills from the newest segment; the next batch is [overlapping, old] and must stop before old.
        File.Delete(Path.Combine(_dataPath, old.Path));
        var page = await store.SearchAsync(new EventSearch { Limit = 5 }, Ct);

        Assert.Equal([104, 103.5, 103, 102, 101], page.Select(e => (e.Timestamp - T0).TotalSeconds));
    }

    [Fact]
    public async Task Api_pages_with_an_opaque_next_cursor()
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var client = server.CreateAuthenticatedClient();
        var events = Enumerable.Range(0, 25).Select(i => new { timestamp = T0.AddSeconds(i / 3), message = $"m{i}" }).ToArray();
        (await client.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();

        var seen = new List<string>();
        var pages = 0;
        string? next = null;
        do
        {
            var query = next is null ? "" : $"&after={next}";
            var page = (await client.GetFromJsonAsync<EventPageDto>($"/api/events?limit=10&filter=@Level%20%3D%20%27Information%27{query}", Ct))!;
            seen.AddRange(page.Events.Select(e => e.Message));
            next = page.Next;
            pages++;
        }
        while (next is not null);

        Assert.Equal(3, pages);
        Assert.Equal(25, seen.Distinct().Count());
        Assert.Equal(25, seen.Count);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("")]
    [InlineData("version")]
    [InlineData("ticks")]
    [InlineData("padding")]
    [InlineData("long")]
    public async Task Api_rejects_a_malformed_cursor(string kind)
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var valid = new EventCursor(T0, Guid.CreateVersion7()).ToString();
        var bytes = Convert.FromBase64String(valid.Replace('-', '+').Replace('_', '/') + "==");
        var after = kind switch
        {
            "version" => Token(bytes, b => b[0] = 2),
            "ticks" => Token(bytes, b => b.AsSpan(1, 8).Fill(0xFF)),
            "padding" => valid[..^1] + (char)(valid[^1] + 1), // stray low bits in the last character
            "long" => valid + "AA",
            _ => kind,
        };

        var response = await server.CreateAuthenticatedClient().GetAsync($"/api/events?after={Uri.EscapeDataString(after)}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(problem.GetProperty("errors").TryGetProperty("after", out _));
    }

    private static string Token(byte[] bytes, Action<byte[]> tamper)
    {
        var copy = bytes.ToArray();
        tamper(copy);
        return Convert.ToBase64String(copy).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    [Fact]
    public void Cursor_round_trips_as_a_url_safe_token()
    {
        var cursor = new EventCursor(T0.AddTicks(1234567), Guid.CreateVersion7());

        var token = cursor.ToString();

        Assert.Matches("^[A-Za-z0-9_-]{34}$", token);
        Assert.True(EventCursor.TryParse(token, out var parsed));
        Assert.Equal(cursor, parsed);
    }

    private static async Task<List<Guid>> PageThrough(DuckDbEventStore store, EventSearch search)
    {
        var ids = new List<Guid>();
        while (true)
        {
            var page = await store.SearchAsync(search, Ct);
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

    private static LogEvent Event(DateTimeOffset timestamp, Guid id) => new()
    {
        Id = id,
        Timestamp = timestamp,
        IngestedAt = T0,
        Level = LogLevels.Information,
        MessageTemplate = "m",
        Message = "m",
        TemplateHash = 1,
    };
}
