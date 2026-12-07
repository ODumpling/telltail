using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Error-group alert rules (<c>kind: errorGroups</c>): each new group, and each regression, fires once, listing the groups
/// with links to their pages; ignored groups never fire and resolved ones only when they regress; a service narrows
/// what counts. Evaluated at chosen times (the scheduler is off): <see cref="Now"/> reads up to the moment it is called.
/// </summary>
public sealed class ErrorGroupAlertTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(
        new Dictionary<string, string>(AlertTests.Settings()) { ["Alerts:PublicUrl"] = "https://logs.example.com/" });

    private WebhookReceiver _receiver = null!;
    private HttpClient _client = null!;
    private int _hook;

    public async ValueTask InitializeAsync()
    {
        _receiver = await WebhookReceiver.StartAsync();
        _client = _server.CreateAuthenticatedClient();
        _hook = await AlertTests.CreateChannel(_client, "Hook", "webhook", _receiver.Url + "/hook");
    }

    public async ValueTask DisposeAsync()
    {
        await _receiver.DisposeAsync();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    private AlertRunner Runner => _server.Services.GetRequiredService<AlertRunner>();

    private ErrorGroupTracker Tracker => _server.Services.GetRequiredService<ErrorGroupTracker>();

    // An evaluation time that reads every row made so far (rules read up to ErrorGroupAlerts.Settle before it), and none
    // made later.
    private static DateTimeOffset Now() => DateTimeOffset.UtcNow + ErrorGroupAlerts.Settle;

    [Fact]
    public async Task New_and_regressed_groups_fire_once_each_and_ignored_ones_never()
    {
        var id = await CreateAsync(new { title = "New errors", kind = "errorGroups", interval = "1m", channelIds = new[] { _hook } });
        var placing = await FailAsync("InvalidOperationException", "orders");
        var timeout = await FailAsync("TimeoutException", "gateway");

        await Runner.EvaluateAsync(id, Now(), Ct);

        var fired = Assert.Single(_receiver.Deliveries).Json;
        Assert.Equal(("firing", "errorGroups", 2L), (fired.GetProperty("status").GetString(), fired.GetProperty("rule").GetProperty("kind").GetString(), fired.GetProperty("errorGroupsFound").GetInt64()));
        Assert.Equal(
            [(placing, "new", $"https://logs.example.com/errors/{placing}"), (timeout, "new", $"https://logs.example.com/errors/{timeout}")],
            Groups(fired).Order());
        Assert.Equal("https://logs.example.com/errors", fired.GetProperty("url").GetString());
        Assert.StartsWith("[FIRING] New errors: 2 new or regressed error groups: System.", fired.GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal("firing", (await StateAsync(id)).GetProperty("status").GetString());

        // Seen: more of the same groups fire nothing, and the rule is OK again.
        await FailAsync("InvalidOperationException", "orders");
        await Runner.EvaluateAsync(id, Now(), Ct);
        Assert.Single(_receiver.Deliveries);
        Assert.Equal("ok", (await StateAsync(id)).GetProperty("status").GetString());

        // Resolved, it fires again when it regresses; ignored, it doesn't; a new group ignored before the rule ran neither.
        await SetStatusAsync(placing, new { status = "resolved" });
        await SetStatusAsync(timeout, new { status = "ignored", ignoredUntil = DateTimeOffset.UtcNow.AddDays(1) });
        var hidden = await FailAsync("ArgumentException", "orders");
        await SetStatusAsync(hidden, new { status = "ignored" });
        await FailAsync("InvalidOperationException", "orders", DateTimeOffset.UtcNow.AddSeconds(1));
        await FailAsync("TimeoutException", "gateway", DateTimeOffset.UtcNow.AddSeconds(1));

        await Runner.EvaluateAsync(id, Now(), Ct);

        Assert.Equal(2, _receiver.Deliveries.Count);
        var regressed = _receiver.Deliveries.Last().Json;
        Assert.Equal([(placing, "regressed", $"https://logs.example.com/errors/{placing}")], Groups(regressed));
        Assert.Equal($"https://logs.example.com/errors/{placing}", regressed.GetProperty("url").GetString());

        var history = await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct);
        Assert.Equal(["fired", "fired"], history.EnumerateArray().Select(h => h.GetProperty("kind").GetString()));
    }

    [Fact]
    public async Task A_service_narrows_the_groups_that_count()
    {
        var id = await CreateAsync(new { title = "Billing errors", kind = "errorGroups", interval = "1m", service = "billing", channelIds = new[] { _hook } });
        await FailAsync("InvalidOperationException", "orders");
        var billing = await FailAsync("TimeoutException", "billing");

        await Runner.EvaluateAsync(id, Now(), Ct);

        var fired = Assert.Single(_receiver.Deliveries).Json;
        Assert.Equal([(billing, "new", $"https://logs.example.com/errors/{billing}")], Groups(fired));
        Assert.Equal(("billing", "new or regressed error groups in service billing"), (
            fired.GetProperty("rule").GetProperty("service").GetString(), fired.GetProperty("rule").GetProperty("condition").GetString()));
        Assert.Equal("https://logs.example.com/errors/" + billing, fired.GetProperty("url").GetString());

        // Only orders this time: nothing fires.
        await FailAsync("ArgumentException", "orders");
        await Runner.EvaluateAsync(id, Now(), Ct);
        Assert.Single(_receiver.Deliveries);
    }

    [Fact]
    public async Task Rules_are_validated_and_read_back_with_their_kind()
    {
        var bad = await _client.PostAsJsonAsync(
            "/api/alerts", new { title = "x", kind = "errorGroups", interval = "1m", service = new string('s', 201), signalIds = new[] { 1 } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(
            ["service", "signalIds"],
            (await bad.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").EnumerateObject().Select(e => e.Name).Order());
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync("/api/alerts", new { title = "x", kind = "groups", interval = "1m" }, Ct)).StatusCode);

        var id = await CreateAsync(new { title = "New errors", kind = "errorGroups", interval = "5m", service = " api ", environment = "prod" });
        var rule = await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct);
        Assert.Equal(("errorGroups", "api", "prod", ""), (
            rule.GetProperty("kind").GetString(), rule.GetProperty("service").GetString(), rule.GetProperty("environment").GetString(), rule.GetProperty("query").GetString()));

        // Back to a query rule: the filters go.
        var updated = await (await _client.PutAsJsonAsync(
            $"/api/alerts/{id}",
            new { title = "Errors", query = "@Level = 'Error'", @operator = ">", threshold = 3, window = "1m", interval = "10s", suppressFor = "5m", service = "api" },
            Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(("query", JsonValueKind.Null), (updated.GetProperty("kind").GetString(), updated.GetProperty("service").ValueKind));
    }

    private async Task<int> CreateAsync(object rule)
    {
        var response = await _client.PostAsJsonAsync("/api/alerts", rule, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    private async Task<JsonElement> StateAsync(int id) =>
        (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");

    private async Task SetStatusAsync(string fingerprint, object status) =>
        (await _client.PutAsJsonAsync($"/api/errors/{fingerprint}/status", status, Ct)).EnsureSuccessStatusCode();

    /// <summary>Ingests one <c>System.{type}</c> exception from <paramref name="service"/>, written once the tracker has it; returns its group.</summary>
    private async Task<string> FailAsync(string type, string service, DateTimeOffset? at = null)
    {
        var observed = Tracker.Observed;
        var exception = $"System.{type}: Request failed\n   at Shop.Handler.Run() in /src/Shop/Handler.cs:line 7";
        var events = new[] { new { message = "Failed", level = "Error", exception, timestamp = at ?? DateTimeOffset.UtcNow.AddSeconds(-5), service } };
        (await _client.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
        await Tracker.WhenObservedAsync(observed + 1, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var page = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/errors?status=all&service={service}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(1).ToString("O"))}&q={type}", Ct);
        return page.GetProperty("groups")[0].GetProperty("fingerprint").GetString()!;
    }

    private static List<(string, string, string)> Groups(JsonElement payload) =>
        [.. payload.GetProperty("errorGroups").EnumerateArray().Select(g => (
            g.GetProperty("fingerprint").GetString()!, g.GetProperty("status").GetString()!, g.GetProperty("url").GetString()!))];
}
