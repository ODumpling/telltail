using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Data.Users;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>GET /api/events/{id}/context</c>: the events either side of one event by timestamp, nearest first, paged both ways,
/// optionally narrowed to its service, resource or trace. The ordering itself is <see cref="StorageConformanceTests{TBackend}"/>.
/// </summary>
public sealed class EventContextTests : IAsyncDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow.AddHours(-1);
    private const string TraceA = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string TraceB = "00f067aa0ba902b700f067aa0ba902b7";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = new();

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task Returns_the_nearest_events_either_side_and_pages_outwards()
    {
        var client = _server.CreateAuthenticatedClient();
        // e0..e20 a second apart, from mixed services: context ignores everything but time.
        await IngestAsync(client, Enumerable.Range(0, 21).Select(i => new { timestamp = T0.AddSeconds(i), message = $"e{i}", service = i % 2 == 0 ? "api" : "worker" }));
        var target = await IdAsync(client, "e10");

        var context = await ContextAsync(client, $"{target}/context?limit=3");

        Assert.Equal("e10", context.Event.Message);
        Assert.Equal(["e9", "e8", "e7"], context.Older!.Events.Select(e => e.Message));
        Assert.Equal(["e11", "e12", "e13"], context.Newer!.Events.Select(e => e.Message));

        var older = await PageAsync(client, target, "older", context.Older.Next!, limit: 4);
        Assert.Equal(["e6", "e5", "e4", "e3"], older.Events.Select(e => e.Message));
        var oldest = await PageAsync(client, target, "older", older.Next!, limit: 4);
        Assert.Equal(["e2", "e1", "e0"], oldest.Events.Select(e => e.Message));
        Assert.Null(oldest.Next);

        var newer = await PageAsync(client, target, "newer", context.Newer.Next!, limit: 7);
        Assert.Equal(["e14", "e15", "e16", "e17", "e18", "e19", "e20"], newer.Events.Select(e => e.Message));
        Assert.Empty((await PageAsync(client, target, "newer", newer.Next!, limit: 7)).Events);

        // One side alone, from the event.
        var oneSide = await ContextAsync(client, $"{target}/context?limit=2&direction=newer");
        Assert.Null(oneSide.Older);
        Assert.Equal(["e11", "e12"], oneSide.Newer!.Events.Select(e => e.Message));
    }

    [Fact]
    public async Task Both_sides_together_cover_every_event_once_when_timestamps_tie()
    {
        var client = _server.CreateAuthenticatedClient();
        await IngestAsync(client, Enumerable.Range(0, 30).Select(i => new { timestamp = T0.AddSeconds(i / 10), message = $"t{i}" }));
        var target = await IdAsync(client, "t15");

        var context = await ContextAsync(client, $"{target}/context?limit=4");
        var seen = new List<EventDto>([context.Event]);
        foreach (var (direction, first) in new[] { ("older", context.Older!), ("newer", context.Newer!) })
        {
            var page = first;
            seen.AddRange(page.Events);
            while (page.Next is { } next)
            {
                page = await PageAsync(client, target, direction, next, limit: 4);
                seen.AddRange(page.Events);
            }
        }

        Assert.Equal(Enumerable.Range(0, 30).Select(i => $"t{i}").Order(), seen.Select(e => e.Message).Order());
        // Nearest first on each side: older descends from the event, newer ascends from it.
        Assert.All(context.Older!.Events, e => Assert.True(e.Timestamp <= context.Event.Timestamp));
        Assert.All(context.Newer!.Events, e => Assert.True(e.Timestamp >= context.Event.Timestamp));
    }

    [Fact]
    public async Task Same_narrows_to_the_events_service_resource_or_trace()
    {
        var client = _server.CreateAuthenticatedClient();
        object Event(int i, string service, string host, string trace) => new
        {
            timestamp = T0.AddSeconds(i),
            message = $"n{i}",
            service,
            traceId = trace,
            resource = new Dictionary<string, string> { ["host.name"] = host, ["region"] = "eu" },
        };
        await IngestAsync(client,
        [
            Event(0, "api", "h1", TraceA),
            Event(1, "worker", "h1", TraceA),
            Event(2, "api", "h2", TraceB),
            Event(3, "api", "h1", TraceA), // target
            Event(4, "api", "h1", TraceB),
            Event(5, "worker", "h2", TraceA),
            new { timestamp = T0.AddSeconds(6), message = "n6", service = "api" }, // no resource or trace
        ]);
        var target = await IdAsync(client, "n3");

        async Task<string[]> Around(string same)
        {
            var c = await ContextAsync(client, $"{target}/context?same={same}");
            return [.. c.Older!.Events.Concat(c.Newer!.Events).Select(e => e.Message).Order()];
        }

        Assert.Equal(["n0", "n1", "n2", "n4", "n5", "n6"], await Around(""));
        Assert.Equal(["n0", "n2", "n4", "n6"], await Around("service"));
        Assert.Equal(["n0", "n1", "n4"], await Around("resource"));
        Assert.Equal(["n0", "n1", "n5"], await Around("trace"));
        Assert.Equal(["n0"], await Around("Service, trace,RESOURCE"));

        // Narrowing on something the event doesn't have is a 400, not a silent "no filter".
        var bare = await IdAsync(client, "n6");
        var missing = await client.GetAsync($"/api/events/{bare}/context?same=trace", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("This event has no trace id.", await ErrorAsync(missing, "same"));
    }

    [Fact]
    public async Task Query_max_range_bounds_each_side()
    {
        // Stores keep whole microseconds, so the window is cut to them (no bound rounds to let an event in).
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:MaxRange"] = "00:01:00.0000005" });
        var client = server.CreateAuthenticatedClient();
        await IngestAsync(client, new[] { -120, -30, 0, 30, 120 }.Select(s => new { timestamp = T0.AddSeconds(s), message = $"r{s}" }));
        var range = $"&from={Uri.EscapeDataString(T0.AddSeconds(-1).ToString("O"))}&to={Uri.EscapeDataString(T0.AddSeconds(1).ToString("O"))}";
        var target = await IdAsync(client, "r0", range);

        var context = await ContextAsync(client, $"{target}/context");

        Assert.Equal(TimeSpan.FromMinutes(1), context.To - context.Event.Timestamp);
        Assert.Equal(["r-30"], context.Older!.Events.Select(e => e.Message));
        Assert.Equal(["r30"], context.Newer!.Events.Select(e => e.Message));
    }

    [Fact]
    public async Task Each_side_reaches_a_day_at_most_and_the_limit_is_capped_by_max_rows()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:MaxRows"] = "2" });
        var client = server.CreateAuthenticatedClient();
        var hours = new[] { -25, -23, -2, -1, 0, 1, 2, 23, 25 };
        await IngestAsync(client, hours.Select(h => new { timestamp = T0.AddHours(h), message = $"d{h}" }));
        var target = await IdAsync(client, "d0");

        var context = await ContextAsync(client, $"{target}/context?limit=10");
        var at = context.Event.Timestamp;
        Assert.Equal((at.AddDays(-1), at.AddDays(1)), (context.From, context.To));
        Assert.Equal(["d-1", "d-2"], context.Older!.Events.Select(e => e.Message));
        Assert.Equal(["d1", "d2"], context.Newer!.Events.Select(e => e.Message));

        // A day either side, not further.
        Assert.Equal(["d-23"], (await PageAsync(client, target, "older", context.Older.Next!, limit: 10)).Events.Select(e => e.Message));
        Assert.Equal(["d23"], (await PageAsync(client, target, "newer", context.Newer.Next!, limit: 10)).Events.Select(e => e.Message));
    }

    [Fact]
    public async Task Events_tied_with_the_event_page_out_whatever_the_max_range()
    {
        // A window under a microsecond still reaches a microsecond, so ties with the event page out on both sides.
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:MaxRange"] = "00:00:00.0000005" });
        var client = server.CreateAuthenticatedClient();
        var at = new DateTimeOffset(T0.UtcTicks - (T0.UtcTicks % TimeSpan.TicksPerMicrosecond), TimeSpan.Zero);
        await IngestAsync(client, Enumerable.Range(0, 3).Select(i => new { timestamp = at, message = $"tie{i}" }));
        // The store directly: a search over the API can't cover the tie under so short a MaxRange.
        var stored = await server.Services.GetRequiredService<StoreReads>().Events.SearchAsync(new EventSearch(), Ct);
        var ids = stored.Select(e => e.Id).Order().ToList();
        Assert.Equal(3, ids.Count);

        async Task<List<Guid>> PageOut(Guid target, string direction)
        {
            var seen = new List<Guid>();
            var context = await ContextAsync(client, $"{target}/context?limit=1&direction={direction}");
            var page = (direction == "older" ? context.Older : context.Newer)!;
            seen.AddRange(page.Events.Select(e => e.Id));
            while (page.Next is { } next)
            {
                page = await PageAsync(client, target, direction, next, limit: 1);
                seen.AddRange(page.Events.Select(e => e.Id));
            }

            return seen;
        }

        Assert.Equal([ids[1], ids[0]], await PageOut(ids[2], "older"));
        Assert.Equal([ids[1], ids[2]], await PageOut(ids[0], "newer"));
    }

    [Fact]
    public async Task Bad_requests_are_400_and_unknown_events_404()
    {
        var client = _server.CreateAuthenticatedClient();
        await IngestAsync(client, [new { message = "only" }]);
        var id = await IdAsync(client, "only");
        var cursor = (await ContextAsync(client, $"{id}/context?limit=1")).Older!.Next;

        async Task Expect400(string query, string field, string message)
        {
            var response = await client.GetAsync($"/api/events/{query}", Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(message, await ErrorAsync(response, field));
        }

        Assert.Null(cursor);
        await Expect400("nope/context", "id", "An event id is a UUID.");
        await Expect400($"{id}/context?direction=sideways", "direction", "Use both, older or newer.");
        await Expect400($"{id}/context?after=abc", "after", "A cursor pages one side: set direction to older or newer.");
        await Expect400($"{id}/context?direction=older&after=abc", "after", "Invalid cursor; use the next value from a previous page.");
        await Expect400($"{id}/context?same=host", "same", "Use service, resource or trace, comma-separated.");
        await Expect400($"{id}/context?limit=0", "limit", "The limit must be at least 1.");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/events/{Guid.NewGuid()}/context", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_cursor_never_crosses_the_event()
    {
        var client = _server.CreateAuthenticatedClient();
        await IngestAsync(client, Enumerable.Range(0, 5).Select(i => new { timestamp = T0.AddSeconds(i), message = $"c{i}" }));
        var target = await IdAsync(client, "c2");
        var context = await ContextAsync(client, $"{target}/context?limit=1");

        // The newer side's cursor sent as older (and vice versa) would page back over the event.
        var crossed = await client.GetAsync($"/api/events/{target}/context?direction=older&after={context.Newer!.Next}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, crossed.StatusCode);
        Assert.Equal("The cursor isn't older than this event within its window; use that side's next value.", await ErrorAsync(crossed, "after"));
        var back = await client.GetAsync($"/api/events/{target}/context?direction=newer&after={context.Older!.Next}", Ct);
        Assert.Equal("The cursor isn't newer than this event within its window; use that side's next value.", await ErrorAsync(back, "after"));

        // Nor reach outside the day either side (a cursor far in the future would overflow some stores).
        var far = new EventCursor(DateTimeOffset.MaxValue.AddDays(-1), Guid.Empty).ToString();
        var outside = await client.GetAsync($"/api/events/{target}/context?direction=newer&after={far}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, outside.StatusCode);
        Assert.Equal("The cursor isn't newer than this event within its window; use that side's next value.", await ErrorAsync(outside, "after"));
    }

    [Fact]
    public async Task Same_resource_is_refused_for_an_event_with_too_many_resource_attributes()
    {
        var client = _server.CreateAuthenticatedClient();
        var resource = Enumerable.Range(0, 65).ToDictionary(i => $"k{i}", i => $"v{i}");
        await IngestAsync(client, [new { message = "wide", resource }]);

        var response = await client.GetAsync($"/api/events/{await IdAsync(client, "wide")}/context?same=resource", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("This event has more than 64 resource attributes, too many to match on.", await ErrorAsync(response, "same"));
    }

    [Fact]
    public async Task Needs_a_signed_in_user_or_a_read_key()
    {
        var admin = _server.CreateAuthenticatedClient();
        await IngestAsync(admin, [new { message = "secret" }]);
        var path = $"/api/events/{await IdAsync(admin, "secret")}/context";

        Assert.Equal(HttpStatusCode.Unauthorized, (await _server.CreateClient().GetAsync(path, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _server.CreateAuthenticatedClient(Role.Viewer).GetAsync(path, Ct)).StatusCode);
    }

    private static async Task IngestAsync<T>(HttpClient client, IEnumerable<T> events) =>
        (await client.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();

    private static async Task<Guid> IdAsync(HttpClient client, string message, string range = "")
    {
        var filter = Uri.EscapeDataString($"@Message = '{message}'");
        var page = await client.GetFromJsonAsync<EventPageDto>($"/api/events?filter={filter}" + range, Ct);
        return page!.Events.Single(e => e.Message == message).Id;
    }

    private static async Task<EventContextDto> ContextAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync($"/api/events/{path}", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<EventContextDto>(Ct))!;
    }

    private static async Task<EventPageDto> PageAsync(HttpClient client, Guid id, string direction, string after, int limit)
    {
        var context = await ContextAsync(client, $"{id}/context?direction={direction}&after={after}&limit={limit}");
        Assert.Null(direction == "older" ? context.Newer : context.Older);
        return (direction == "older" ? context.Older : context.Newer)!;
    }

    private static async Task<string?> ErrorAsync(HttpResponseMessage response, string field) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty(field)[0].GetString();

    private sealed record EventContextDto(EventDto Event, EventPageDto? Older, EventPageDto? Newer, DateTimeOffset From, DateTimeOffset To);
}
