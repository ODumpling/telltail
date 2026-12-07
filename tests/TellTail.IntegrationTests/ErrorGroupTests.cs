using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Errors;
using TellTail.Data.Users;
using TellTail.Server;
using static TellTail.Server.ErrorEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// Error groups (<c>/api/errors</c>): exceptions and span errors grouped at ingest, listed with counts, trends, services
/// and samples; Editors resolve, ignore and reopen (audited); an occurrence after a resolve regresses the group.
/// Storage behaviour (both stores, sealed and migrated data) is in the conformance suite.
/// </summary>
public sealed class ErrorGroupTests : IAsyncDisposable
{
    private const string Failure =
        """
        System.InvalidOperationException: Order {0} has no lines
           at Orders.OrderService.<PlaceAsync>d__4.MoveNext() in /src/Orders/OrderService.cs:line {1}
           at Orders.Program.Main(String[] args) in /src/Orders/Program.cs:line 12
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = new();

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Exceptions_group_by_fingerprint_with_counts_trend_services_and_samples()
    {
        var admin = _server.CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(admin,
            Event("Placing failed", Failure.Replace("{0}", "1").Replace("{1}", "40"), now.AddMinutes(-50), "orders"),
            Event("Placing failed", Failure.Replace("{0}", "2").Replace("{1}", "41"), now.AddMinutes(-30), "billing"),
            Event("Placing failed", Failure.Replace("{0}", "3").Replace("{1}", "42"), now.AddMinutes(-10), "orders"),
            Event("Timed out", "System.TimeoutException: Request 7 timed out after 30s", now.AddMinutes(-20), "gateway"),
            Event("All good", null, now.AddMinutes(-5), "orders"));

        var page = await ListAsync(admin, $"?from={Iso(now.AddHours(-1))}&to={Iso(now)}");

        Assert.Equal(2, page.Total);
        Assert.Equal(new Dictionary<string, int> { ["unresolved"] = 2, ["resolved"] = 0, ["ignored"] = 0 }, page.Counts);
        Assert.Equal(150, page.BucketSeconds);
        var (placing, timeout) = (page.Groups[0], page.Groups[1]);
        Assert.Equal(("System.InvalidOperationException: Order <n> has no lines", "System.InvalidOperationException", "Orders.OrderService.PlaceAsync"), (placing.Title, placing.Type, placing.Culprit));
        Assert.Equal(("event", "unresolved", false), (placing.Source, placing.Status, placing.Regressed));
        Assert.Equal((3L, 3L, 0L), (placing.Count, placing.Events, placing.Spans));
        Assert.Equal(["billing", "orders"], placing.Services);
        Assert.Equal(ListBuckets, placing.Trend.Count);
        Assert.Equal(3, placing.Trend.Sum());
        Assert.Equal(1, placing.Trend[4]);
        Assert.Equal(now.AddMinutes(-10), placing.LastSeen!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(now.AddMinutes(-50), placing.FirstSeen, TimeSpan.FromMilliseconds(1));
        Assert.Equal("System.TimeoutException: Request <n> timed out after <n>s", timeout.Title);

        // The group is a TQL field: its events are one filter away, and the sample is the latest.
        var events = (await admin.GetFromJsonAsync<EventPageDto>($"/api/events?filter={Uri.EscapeDataString($"@ErrorGroup = '{placing.Fingerprint}'")}", Ct))!.Events;
        Assert.Equal(3, events.Count);
        Assert.Equal(events[0].Id, placing.SampleEventId);
        Assert.All(events, e => Assert.Equal(placing.Fingerprint, e.ErrorGroup));

        var detail = (await admin.GetFromJsonAsync<ErrorGroupDetailDto>($"/api/errors/{placing.Fingerprint}?from={Iso(now.AddHours(-1))}&to={Iso(now)}", Ct))!;
        Assert.Equal(DetailBuckets, detail.Group.Trend.Count);
        Assert.Contains("Order 3 has no lines", detail.SampleEvent!.Exception, StringComparison.Ordinal);
        Assert.Null(detail.SampleSpan);

        // Sorted and searched.
        Assert.Equal([timeout.Fingerprint], (await ListAsync(admin, $"?from={Iso(now.AddHours(-1))}&to={Iso(now)}&q=timeout")).Groups.Select(g => g.Fingerprint));
        Assert.Equal([placing.Fingerprint], (await ListAsync(admin, $"?from={Iso(now.AddHours(-1))}&to={Iso(now)}&service=billing")).Groups.Select(g => g.Fingerprint));
        Assert.Equal(placing.Fingerprint, (await ListAsync(admin, $"?from={Iso(now.AddHours(-1))}&to={Iso(now)}&sort=count")).Groups[0].Fingerprint);
        Assert.Equal(timeout.Fingerprint, (await ListAsync(admin, $"?from={Iso(now.AddMinutes(-25))}&to={Iso(now)}&sort=firstSeen")).Groups[0].Fingerprint);
        Assert.Single((await ListAsync(admin, $"?from={Iso(now.AddHours(-1))}&to={Iso(now)}&limit=1")).Groups);
    }

    [Fact]
    public async Task Span_errors_group_by_service_name_and_type_and_link_to_their_trace()
    {
        var admin = _server.CreateAuthenticatedClient();
        var start = DateTimeOffset.UtcNow.AddMinutes(-5);
        var nanos = (start - DateTimeOffset.UnixEpoch).Ticks * 100;
        var json = $$$"""
            {"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"checkout"}}]},
              "scopeSpans":[{"spans":[
                {"traceId":"4bf92f3577b34da6a3ce929d0e0e4736","spanId":"00f067aa0ba902b7","name":"POST /pay","kind":2,
                 "startTimeUnixNano":"{{{nanos}}}","endTimeUnixNano":"{{{nanos + 1_000_000}}}","status":{"code":2,"message":"failed"},
                 "events":[{"name":"exception","timeUnixNano":"{{{nanos}}}","attributes":[
                   {"key":"exception.type","value":{"stringValue":"PaymentDeclined"}},
                   {"key":"exception.message","value":{"stringValue":"card 4242 declined"}}]}]},
                {"traceId":"4bf92f3577b34da6a3ce929d0e0e4736","spanId":"00f067aa0ba902b8","name":"fine","kind":1,
                 "startTimeUnixNano":"{{{nanos}}}","endTimeUnixNano":"{{{nanos + 1_000_000}}}"}]}]}]}
            """;
        var observed = Tracker.Observed;
        (await _server.CreateClient().PostAsync("/v1/traces", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).EnsureSuccessStatusCode();
        await ObservedAsync(observed + 1);

        var group = Assert.Single((await ListAsync(admin, "")).Groups);

        Assert.Equal(("PaymentDeclined: card <n> declined", "POST /pay", "span"), (group.Title, group.Culprit, group.Source));
        Assert.Equal((1L, 0L, 1L), (group.Count, group.Events, group.Spans));
        Assert.Equal(("4bf92f3577b34da6a3ce929d0e0e4736", "00f067aa0ba902b7"), (group.SampleTraceId, group.SampleSpanId));
        Assert.Null(group.SampleEventId);
        var detail = (await admin.GetFromJsonAsync<ErrorGroupDetailDto>($"/api/errors/{group.Fingerprint}", Ct))!;
        Assert.Equal("POST /pay", detail.SampleSpan!.Name);
        Assert.Equal(group.Fingerprint, detail.SampleSpan.ErrorGroup);
        var spans = await admin.GetFromJsonAsync<TraceDto>($"/api/traces/4bf92f3577b34da6a3ce929d0e0e4736?filter=", Ct);
        Assert.Contains(spans!.Spans, s => s.Name == "fine");
    }

    [Fact]
    public async Task An_occurrence_after_a_resolve_regresses_the_group_and_an_older_one_does_not()
    {
        var admin = _server.CreateAuthenticatedClient();
        var editor = _server.CreateAuthenticatedClient(Role.Editor, "alice");
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(admin, Event("Placing failed", Failure, now.AddMinutes(-10), "orders"));
        var fingerprint = Assert.Single((await ListAsync(admin, "")).Groups).Fingerprint;

        var resolved = await editor.PutAsJsonAsync($"/api/errors/{fingerprint}/status", new { status = "resolved" }, Ct);

        Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
        var status = (await resolved.Content.ReadFromJsonAsync<ErrorGroupStatusDto>(Ct))!;
        Assert.Equal(("resolved", false, "alice"), (status.Status, status.Regressed, status.StatusChangedBy));
        Assert.Empty((await ListAsync(admin, "")).Groups);
        Assert.Equal(fingerprint, Assert.Single((await ListAsync(admin, "?status=resolved")).Groups).Fingerprint);

        // Late-arriving events from before the resolve don't regress it.
        await IngestAsync(admin, Event("Placing failed", Failure, now.AddMinutes(-5), "orders"));
        Assert.Equal("resolved", Assert.Single((await ListAsync(admin, "?status=all")).Groups).Status);

        await IngestAsync(admin, Event("Placing failed", Failure, DateTimeOffset.UtcNow.AddSeconds(1), "billing"));
        var regressed = Assert.Single((await ListAsync(admin, $"?to={Iso(DateTimeOffset.UtcNow.AddMinutes(1))}")).Groups);

        Assert.Equal(("unresolved", true, null), (regressed.Status, regressed.Regressed, regressed.StatusChangedBy));
        Assert.NotNull(regressed.RegressedAt);
        Assert.Equal(3, regressed.Count);

        var audit = (await admin.GetFromJsonAsync<AuditEndpoints.AuditPage>("/api/audit?action=error_group", Ct))!.Entries;
        var entry = Assert.Single(audit);
        Assert.Equal((AuditActions.ErrorGroupStatus, "alice", AuditTargets.ErrorGroup, fingerprint, "resolved"), (entry.Action, entry.Actor.Name, entry.Target!.Type, entry.Target.Id, entry.Details));
        Assert.Equal($"System.InvalidOperationException ({fingerprint})", entry.Target.Name);
    }

    [Fact]
    public async Task Ignoring_lasts_until_its_end_and_reopening_clears_it()
    {
        var admin = _server.CreateAuthenticatedClient();
        await IngestAsync(admin, Event("Placing failed", Failure, DateTimeOffset.UtcNow.AddMinutes(-1), "orders"));
        var fingerprint = Assert.Single((await ListAsync(admin, "")).Groups).Fingerprint;

        var past = await admin.PutAsJsonAsync($"/api/errors/{fingerprint}/status", new { status = "ignored", ignoredUntil = DateTimeOffset.UtcNow.AddMinutes(-1) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, past.StatusCode);
        var notIgnored = await admin.PutAsJsonAsync($"/api/errors/{fingerprint}/status", new { status = "resolved", ignoredUntil = DateTimeOffset.UtcNow.AddDays(1) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, notIgnored.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/errors/{fingerprint}/status", new { status = "all" }, Ct)).StatusCode);

        var until = DateTimeOffset.UtcNow.AddDays(1);
        (await admin.PutAsJsonAsync($"/api/errors/{fingerprint}/status", new { status = "ignored", ignoredUntil = until }, Ct)).EnsureSuccessStatusCode();
        var ignored = Assert.Single((await ListAsync(admin, "?status=ignored")).Groups);
        Assert.Equal(until, ignored.IgnoredUntil!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Empty((await ListAsync(admin, "")).Groups);

        // Once the end has passed it counts as unresolved again.
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            await db.ErrorGroups.Where(g => g.Fingerprint == fingerprint).ExecuteUpdateAsync(s => s.SetProperty(g => g.IgnoredUntil, DateTimeOffset.UtcNow.AddSeconds(-1)), Ct);
        }

        Assert.Equal("unresolved", Assert.Single((await ListAsync(admin, "")).Groups).Status);

        (await admin.PutAsJsonAsync($"/api/errors/{fingerprint}/status", new { status = "unresolved" }, Ct)).EnsureSuccessStatusCode();
        var reopened = Assert.Single((await ListAsync(admin, "")).Groups);
        Assert.Equal(("unresolved", null as DateTimeOffset?), (reopened.Status, reopened.IgnoredUntil));
    }

    [Fact]
    public async Task Viewers_read_groups_but_only_editors_change_them()
    {
        var admin = _server.CreateAuthenticatedClient();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        await IngestAsync(admin, Event("Placing failed", Failure, DateTimeOffset.UtcNow.AddMinutes(-1), "orders"));
        var fingerprint = Assert.Single((await ListAsync(viewer, "")).Groups).Fingerprint;

        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/errors/{fingerprint}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync($"/api/errors/{fingerprint}/status", new { status = "resolved" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _server.CreateClient().GetAsync("/api/errors", Ct)).StatusCode);
    }

    [Theory]
    [InlineData("/api/errors/0123456789abcdef", HttpStatusCode.NotFound)]
    [InlineData("/api/errors/not-a-fingerprint", HttpStatusCode.NotFound)]
    [InlineData("/api/errors?status=open", HttpStatusCode.BadRequest)]
    [InlineData("/api/errors?sort=title", HttpStatusCode.BadRequest)]
    [InlineData("/api/errors?limit=0", HttpStatusCode.BadRequest)]
    [InlineData("/api/errors?from=2026-12-02T00:00:00Z&to=2026-12-01T00:00:00Z", HttpStatusCode.BadRequest)]
    public async Task Bad_requests_are_refused(string url, HttpStatusCode expected)
    {
        Assert.Equal(expected, (await _server.CreateAuthenticatedClient().GetAsync(url, Ct)).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await _server.CreateAuthenticatedClient().PutAsJsonAsync("/api/errors/0123456789abcdef/status", new { status = "resolved" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_status_can_be_set_before_the_groups_row_is_written()
    {
        var admin = _server.CreateAuthenticatedClient();
        var at = DateTimeOffset.UtcNow.AddMinutes(-3);
        await IngestAsync(admin, Event("Placing failed", Failure, at, "orders"));
        var fingerprint = Assert.Single((await ListAsync(admin, "")).Groups).Fingerprint;

        // As if the tracker hadn't written it yet (or gave up on it): the row is made from the stored occurrences.
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().ErrorGroups.ExecuteDeleteAsync(Ct);
        }

        var resolved = await admin.PutAsJsonAsync($"/api/errors/{fingerprint}/status", new { status = "resolved" }, Ct);

        Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().ErrorGroups.SingleAsync(Ct);
            Assert.Equal((fingerprint, "System.InvalidOperationException: Order {<n>} has no lines", ErrorGroupStatus.Resolved), (row.Fingerprint, row.Title, row.Status));
            Assert.Equal(at, row.FirstSeenAt, TimeSpan.FromMilliseconds(1));
        }

        Assert.Equal("resolved", Assert.Single((await ListAsync(admin, "?status=all")).Groups).Status);
    }

    [Fact]
    public async Task Read_keys_list_groups_without_who_changed_their_status()
    {
        var admin = _server.CreateAuthenticatedClient();
        await IngestAsync(admin, Event("Placing failed", Failure, DateTimeOffset.UtcNow.AddMinutes(-1), "orders"));
        var fingerprint = Assert.Single((await ListAsync(admin, "")).Groups).Fingerprint;
        (await admin.PutAsJsonAsync($"/api/errors/{fingerprint}/status", new { status = "resolved" }, Ct)).EnsureSuccessStatusCode();
        var created = await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "reader", permissions = new[] { "read" } }, Ct))
            .Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
        var key = _server.CreateClient();
        key.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", created.GetProperty("token").GetString());

        var listed = Assert.Single((await ListAsync(key, "?status=resolved")).Groups);
        var detail = (await key.GetFromJsonAsync<ErrorGroupDetailDto>($"/api/errors/{fingerprint}", Ct))!;

        Assert.Equal(("resolved", null, null), (listed.Status, listed.StatusChangedBy, detail.Group.StatusChangedBy));
        Assert.Equal("admin", Assert.Single((await ListAsync(admin, "?status=resolved")).Groups).StatusChangedBy);
        Assert.False((await key.PutAsJsonAsync($"/api/errors/{fingerprint}/status", new { status = "unresolved" }, Ct)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task A_group_is_recorded_once_with_its_first_occurrence()
    {
        var admin = _server.CreateAuthenticatedClient();
        var first = DateTimeOffset.UtcNow.AddMinutes(-30);
        await IngestAsync(admin, Event("Placing failed", Failure.Replace("{0}", "9"), first, "orders"));
        await IngestAsync(admin, Event("Placing failed", Failure.Replace("{0}", "10"), first.AddMinutes(5), "orders"));

        await using var scope = _server.Services.CreateAsyncScope();
        var group = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().ErrorGroups.SingleAsync(Ct);
        Assert.Equal(("System.InvalidOperationException: Order <n> has no lines", ErrorGroupSource.Event, ErrorGroupStatus.Unresolved), (group.Title, group.Source, group.Status));
        Assert.Equal(first, group.FirstSeenAt, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public void A_read_begun_before_a_status_change_on_this_node_does_not_undo_it()
    {
        const string Fingerprint = "00000000000000aa";
        var resolvedAt = DateTimeOffset.UtcNow;
        var readAt = Tracker.Version;

        // Resolved here while a read (that found it unresolved) was under way: the read's answer is older.
        Tracker.StatusChanged(new ErrorGroup { Fingerprint = Fingerprint, Title = "x", Status = ErrorGroupStatus.Resolved, ResolvedAt = resolvedAt });
        Tracker.Remember(Fingerprint, ErrorGroupStatus.Unresolved, null, readAt);
        Assert.Equal(resolvedAt, Tracker.KnownResolvedAt(Fingerprint));

        // A read begun after it is newer.
        Tracker.Remember(Fingerprint, ErrorGroupStatus.Unresolved, null, Tracker.Version);
        Assert.Null(Tracker.KnownResolvedAt(Fingerprint));

        // A refresh only updates groups the node remembers.
        Tracker.Remember("00000000000000bb", ErrorGroupStatus.Resolved, resolvedAt, Tracker.Version, onlyKnown: true);
        Assert.Null(Tracker.KnownResolvedAt("00000000000000bb"));
        Tracker.Remember(Fingerprint, ErrorGroupStatus.Resolved, resolvedAt, Tracker.Version, onlyKnown: true);
        Assert.Equal(resolvedAt, Tracker.KnownResolvedAt(Fingerprint));
    }

    private ErrorGroupTracker Tracker => _server.Services.GetRequiredService<ErrorGroupTracker>();

    // Ingest acknowledges a batch before the tracker sees it: waits until it has seen (and written) each event with an exception.
    private async Task IngestAsync(HttpClient client, params object[] events)
    {
        var observed = Tracker.Observed;
        (await client.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
        await ObservedAsync(observed + events.Count(e => e.GetType().GetProperty("exception")?.GetValue(e) is not null));
    }

    private Task ObservedAsync(long count) => Tracker.WhenObservedAsync(count, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

    private static async Task<ErrorGroupPage> ListAsync(HttpClient client, string query) =>
        (await client.GetFromJsonAsync<ErrorGroupPage>("/api/errors" + query, Ct))!;

    private static object Event(string message, string? exception, DateTimeOffset timestamp, string service) =>
        new { message, level = "Error", exception, timestamp, service };

    private static string Iso(DateTimeOffset time) => Uri.EscapeDataString(time.UtcDateTime.ToString("O"));
}

internal sealed record ErrorGroupDetailDto(ErrorGroupDto Group, long BucketSeconds, EventDto? SampleEvent, SpanDto? SampleSpan);
