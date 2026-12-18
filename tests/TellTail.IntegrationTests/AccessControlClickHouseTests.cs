using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Core.Events;
using TellTail.Data.Users;

namespace TellTail.IntegrationTests;

/// <summary>
/// Access policies (#181) over HTTP with the events in ClickHouse: the read paths that use the store in their own way
/// (exports, live tail, pins, alert rules, autocomplete). <see cref="AccessControlTests"/> has all of them on the embedded
/// store, and <see cref="StorageConformanceTests{TBackend}"/> (Access) what both stores return through a scope.
/// </summary>
public sealed class AccessControlClickHouseTests(ClickHouseBackend fixture) : IClassFixture<ClickHouseBackend>
{
    private const string Range = "from=2026-12-03T09:00:00Z&to=2026-12-03T11:00:00Z";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_kind_of_read_goes_through_the_policy()
    {
        var server = fixture.Server(out _, AlertTests.Settings());
        var admin = server.CreateAuthenticatedClient();
        var policy = new { name = "Tenant A", filter = "Tenant = 'a'", hiddenAttributes = new[] { "Email" }, roles = new[] { Role.Viewer, Role.Editor } };
        (await admin.PostAsJsonAsync("/api/access-policies", policy, Ct)).EnsureSuccessStatusCode();
        await using var hub = LiveTailTests.Hub(server, await server.SignInCookieAsync(Role.Viewer, "tailer"));
        await hub.StartAsync(Ct);
        var tail = await LiveTailTests.TailAsync(hub, Ct);

        const string Events =
            """
            [
              { "timestamp": "2026-12-03T10:00:00Z", "level": "Information", "message": "order placed", "service": "api", "Tenant": "a", "Email": "a1@example.com" },
              { "timestamp": "2026-12-03T10:00:01Z", "level": "Error", "message": "secret order failed", "service": "api", "Tenant": "b", "Email": "b1@example.com" }
            ]
            """;
        (await admin.PostAsync("/api/ingest/json", new StringContent(Events, Encoding.UTF8, "application/json"), Ct)).EnsureSuccessStatusCode();
        var editor = server.CreateAuthenticatedClient(Role.Editor);

        // Live tail.
        var seen = new List<LogEvent>();
        while (seen.Count == 0)
        {
            seen.AddRange((await tail.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct)).Events);
        }

        Assert.Equal("order placed", Assert.Single(seen).Message);
        Assert.False(seen[0].Attributes.ContainsKey("Email"));

        // Search (by time and by relevance), exports, autocomplete, patterns, rate changes and queries.
        var rateChange = await editor.GetFromJsonAsync<JsonElement>("/api/events/rate-change?from=2026-12-03T10:00:00Z&to=2026-12-03T10:00:30Z", Ct);
        Assert.Equal((1, 0), (rateChange.GetProperty("events").GetInt64(), rateChange.GetProperty("baselineEvents").GetInt64()));
        Assert.DoesNotContain("\"b\"", rateChange.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("Email", rateChange.GetRawText(), StringComparison.Ordinal);
        foreach (var read in new[] { $"/api/events?{Range}", $"/api/events?{Range}&order=relevance&filter={Uri.EscapeDataString("'order'")}", $"/api/events/export?format=csv&{Range}", $"/api/events/export?format=json&{Range}", "/api/properties", $"/api/events/patterns?{Range}" })
        {
            var body = await editor.GetStringAsync(read, Ct);
            Assert.Contains(read == "/api/properties" ? "Tenant" : "order", body, StringComparison.Ordinal);
            Assert.DoesNotContain("secret", body, StringComparison.Ordinal);
            Assert.DoesNotContain("Email", body, StringComparison.Ordinal);
            Assert.DoesNotContain("@example.com", body, StringComparison.Ordinal);
            Assert.DoesNotContain("\"b\"", body, StringComparison.Ordinal);
        }

        var query = await editor.PostAsJsonAsync("/api/query", new { query = "select count(*) group by Tenant", from = "2026-12-03T09:00:00Z", to = "2026-12-03T11:00:00Z" }, Ct);
        Assert.Equal("""[["a",1]]""", (await query.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText());

        // Pins.
        var ids = (await admin.GetFromJsonAsync<JsonElement>($"/api/events?{Range}", Ct)).GetProperty("events").EnumerateArray()
            .ToDictionary(e => e.GetProperty("message").GetString()!, e => e.GetProperty("id").GetString());
        foreach (var id in ids.Values)
        {
            (await admin.PostAsJsonAsync("/api/pins", new { eventId = id }, Ct)).EnsureSuccessStatusCode();
        }

        var pins = await editor.GetStringAsync("/api/pins", Ct);
        Assert.Contains("order placed", pins, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", pins, StringComparison.Ordinal);
        Assert.DoesNotContain("@example.com", pins, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.PostAsJsonAsync("/api/pins", new { eventId = ids["secret order failed"] }, Ct)).StatusCode);

        // An alert rule reads as who saved it.
        foreach (var (client, expected) in new[] { (editor, 1d), (admin, 2d) })
        {
            var created = await client.PostAsJsonAsync("/api/alerts", new { title = $"Counts {expected}", query = "@Service = 'api'", @operator = ">", threshold = 0, window = "1m", interval = "10s", suppressFor = "5m", channelIds = Array.Empty<int>() }, Ct);
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
            await server.Services.GetRequiredService<AlertRunner>().EvaluateAsync(id, new DateTimeOffset(2026, 12, 3, 10, 0, 30, TimeSpan.Zero), Ct);
            Assert.Equal(expected, (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state").GetProperty("lastValue").GetDouble());
        }
    }
}
