using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data.Audit;
using TellTail.Data.Users;
using TellTail.Server;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Pinned events (<c>/api/pins</c>): a pin copies the event into the metadata store, so the event and its URL outlive
/// retention; Editors pin and unpin (audited), Viewers list and read.
/// </summary>
public sealed class PinTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = new();

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task A_pinned_event_outlives_retention_at_the_same_url_until_unpinned()
    {
        var admin = _server.CreateAuthenticatedClient();
        var editor = _server.CreateAuthenticatedClient(Role.Editor, "alice");
        var old = DateTimeOffset.UtcNow.AddDays(-10);
        var batch = new object[]
        {
            new
            {
                message = "Payment failed",
                level = "Error",
                timestamp = old,
                exception = "System.TimeoutException: gateway\n   at Pay()",
                attributes = new { order = new { id = 42, items = new[] { "a", "b" } }, user = "bob" },
            },
            new { message = "Not pinned", timestamp = old.AddSeconds(1) },
        };
        (await admin.PostAsJsonAsync("/api/ingest/json", batch, Ct)).EnsureSuccessStatusCode();
        var events = (await admin.GetFromJsonAsync<EventPageDto>("/api/events", Ct))!.Events;
        var pinnedId = events.Single(e => e.Message == "Payment failed").Id;
        var otherId = events.Single(e => e.Message == "Not pinned").Id;
        var original = JsonNode.Parse(await admin.GetStringAsync($"/api/events/{pinnedId}", Ct));

        var pinned = await editor.PostAsJsonAsync("/api/pins", new { eventId = pinnedId.ToString(), note = "  INC-12 evidence  " }, Ct);

        Assert.Equal(HttpStatusCode.Created, pinned.StatusCode);
        Assert.Equal($"/api/pins/{pinnedId}", pinned.Headers.Location?.OriginalString);
        var pin = Assert.Single((await editor.GetFromJsonAsync<List<PinDto>>("/api/pins", Ct))!);
        Assert.Equal((pinnedId, "Payment failed", "Error", "INC-12 evidence", "alice"), (pin.EventId, pin.Message, pin.Level, pin.Note, pin.PinnedBy));
        Assert.True(pin.PinnedAt > DateTimeOffset.UtcNow.AddMinutes(-1));

        // Retention deletes both originals; the pinned one is still served, unchanged, by the same URL.
        await _server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        (await admin.PutAsJsonAsync("/api/retention", new { eventsDays = 1 }, Ct)).EnsureSuccessStatusCode();
        (await admin.PostAsync("/api/retention/run", null, Ct)).EnsureSuccessStatusCode();
        Assert.Empty((await admin.GetFromJsonAsync<EventPageDto>("/api/events", Ct))!.Events);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/events/{otherId}", Ct)).StatusCode);

        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        Assert.True(JsonNode.DeepEquals(original, JsonNode.Parse(await viewer.GetStringAsync($"/api/events/{pinnedId}", Ct))));
        var detail = (await viewer.GetFromJsonAsync<JsonObject>($"/api/pins/{pinnedId}", Ct))!;
        Assert.True(JsonNode.DeepEquals(original, detail["event"]));
        Assert.Equal("alice", detail["pin"]!["pinnedBy"]!.GetValue<string>());

        // Unpinning deletes the copy: the event is gone for good.
        Assert.Equal(HttpStatusCode.NoContent, (await editor.DeleteAsync($"/api/pins/{pinnedId}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/events/{pinnedId}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/pins/{pinnedId}", Ct)).StatusCode);
        Assert.Empty((await admin.GetFromJsonAsync<List<PinDto>>("/api/pins", Ct))!);

        var audit = (await admin.GetFromJsonAsync<AuditEndpoints.AuditPage>("/api/audit?action=event", Ct))!.Entries;
        Assert.Contains(audit, e => e is { Action: AuditActions.EventPin, Actor.Name: "alice", Target: { Type: AuditTargets.Event, Name: { } name }, Details: null }
            && name.StartsWith("Error event at ", StringComparison.Ordinal) && !name.Contains("Payment", StringComparison.Ordinal)
            && e.Target.Id == pinnedId.ToString());
        Assert.Contains(audit, e => e is { Action: AuditActions.EventUnpin, Actor.Name: "alice" } && e.Target!.Id == pinnedId.ToString());
    }

    [Fact]
    public async Task Editors_pin_and_unpin_while_Viewers_only_read()
    {
        var admin = _server.CreateAuthenticatedClient();
        var id = await IngestAsync(admin, "evidence");
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var anonymous = _server.CreateClient();
        anonymous.DefaultRequestHeaders.Add("X-TellTail-Csrf", "1");

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/pins", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/pins", new { eventId = id.ToString() }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/pins", new { eventId = id.ToString() }, Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await editor.PostAsJsonAsync("/api/pins", new { eventId = id.ToString() }, Ct)).StatusCode);
        var pin = Assert.Single((await viewer.GetFromJsonAsync<List<PinDto>>("/api/pins", Ct))!);
        Assert.Null(pin.Note);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/pins/{id}", Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync($"/api/pins/{id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await editor.DeleteAsync($"/api/pins/{id}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Pin_requests_are_validated()
    {
        var admin = _server.CreateAuthenticatedClient();
        var id = await IngestAsync(admin, "evidence");

        var malformed = await admin.PostAsJsonAsync("/api/pins", new { eventId = "nope", note = new string('x', 2001) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        var errors = (await malformed.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        Assert.True(errors.TryGetProperty("eventId", out _));
        Assert.True(errors.TryGetProperty("note", out _));

        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("/api/pins", new { eventId = Guid.NewGuid().ToString() }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/pins", new { eventId = id.ToString(), note = new string('x', 2000) }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/pins", new { eventId = id.ToString() }, Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/pins/{Guid.NewGuid()}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/pins/{Guid.NewGuid()}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/pins/not-a-uuid", Ct)).StatusCode);
    }

    private static async Task<Guid> IngestAsync(HttpClient client, string message)
    {
        (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { message } }, Ct)).EnsureSuccessStatusCode();
        return (await client.GetFromJsonAsync<EventPageDto>("/api/events", Ct))!.Events.Single(e => e.Message == message).Id;
    }

    private sealed record PinDto(Guid EventId, DateTimeOffset Timestamp, string Level, string Message, string? Service, string? Note, DateTimeOffset PinnedAt, string? PinnedBy);
}
