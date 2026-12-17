using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Data;
using TellTail.Data.Signals;
using TellTail.Data.Users;

namespace TellTail.IntegrationTests;

/// <summary>
/// Alert rules end to end: validation, evaluation at chosen times (the scheduler is off, so the test is the clock),
/// fire/remind/resolve/suppress/mute, webhook delivery to a real local receiver, and persistence.
/// </summary>
public sealed class AlertTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(Settings());
    private WebhookReceiver _receiver = null!;
    private HttpClient _client = null!;
    private int _hook;

    public static Dictionary<string, string> Settings(bool allowLoopback = true) => new()
    {
        ["Alerts:Enabled"] = "false",
        ["Alerts:Webhook:AllowLoopback"] = allowLoopback ? "true" : "false",
        ["Alerts:Webhook:RetryDelay"] = "00:00:00.010",
        ["Alerts:Webhook:Timeout"] = "00:00:05",
    };

    public async ValueTask InitializeAsync()
    {
        _receiver = await WebhookReceiver.StartAsync();
        _client = _server.CreateAuthenticatedClient();
        _hook = await CreateChannel(_client, "Hook", "webhook", _receiver.Url + "/hook");
    }

    /// <summary>Creates a channel through the API; returns its id.</summary>
    public static async Task<int> CreateChannel(
        HttpClient client, string name, string kind, string? url = null, string? secret = null, string? recipients = null)
    {
        var response = await client.PostAsJsonAsync("/api/alerts/channels", new { name, kind, url, secret, recipients }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    public async ValueTask DisposeAsync()
    {
        await _receiver.DisposeAsync();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    private AlertRunner Runner => _server.Services.GetRequiredService<AlertRunner>();

    private object Rule(
        string query = "@Level = 'Error'", string op = ">", double threshold = 3, string window = "1m", string suppressFor = "5m",
        int[]? channels = null, bool muted = false, int[]? signals = null) => new
        {
            title = "Errors",
            query,
            @operator = op,
            threshold,
            window,
            interval = "10s",
            suppressFor,
            muted,
            channelIds = channels ?? [_hook],
            signalIds = signals ?? [],
        };

    private async Task<int> Create(object rule)
    {
        var response = await _client.PostAsJsonAsync("/api/alerts", rule, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    private async Task Errors(int count, DateTimeOffset at)
    {
        var events = Enumerable.Range(0, count).Select(i => new { timestamp = at.AddMilliseconds(i), level = "Error", message = $"boom {i}" })
            .Append(new { timestamp = at, level = "Information", message = "fine" });
        (await _client.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
    }

    private async Task<JsonElement> State(int id) =>
        (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");

    private async Task<List<(string Kind, string Delivery, double? Value)>> History(int id) =>
        [.. (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct)).EnumerateArray().Select(h => (
            h.GetProperty("kind").GetString()!,
            h.GetProperty("delivery").GetString()!,
            h.GetProperty("value").ValueKind == JsonValueKind.Null ? (double?)null : h.GetProperty("value").GetDouble()))];

    private string[] Statuses() => [.. _receiver.Deliveries.Select(d => d.Json.GetProperty("status").GetString()!)];

    [Fact]
    public async Task Rules_are_validated_and_saved()
    {
        var bad = await _client.PostAsJsonAsync(
            "/api/alerts",
            new { title = " ", query = "select count(*) group by time(5m)", @operator = "==", threshold = (double?)null, window = "5", interval = "1s", suppressFor = "-1m", channelIds = new[] { 999 } },
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var problem = await bad.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(
            ["channelIds", "interval", "operator", "query", "suppressFor", "threshold", "title", "window"],
            problem.GetProperty("errors").EnumerateObject().Select(e => e.Name).Order());
        Assert.Equal("Alert queries can't group by time(); the rule's window is the time range.", problem.GetProperty("errors").GetProperty("query")[0].GetString());
        Assert.Equal(25, problem.GetProperty("position").GetInt32());

        await AssertQueryError("select count(*), avg(Elapsed)", "select one aggregate");
        await AssertQueryError("@Level = ", "");
        await AssertQueryError("@Level = 'Error' | stats count(*)", "piped queries can't be alerted on");

        var id = await Create(Rule(query: "select avg(Elapsed) where @Service = 'api'", op: "<=", threshold: 2.5, window: "2h"));
        await Create(Rule(query: ""));
        var rule = await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct);
        Assert.Equal(("<=", 2.5, "2h", "10s", "5m"), (
            rule.GetProperty("operator").GetString(), rule.GetProperty("threshold").GetDouble(), rule.GetProperty("window").GetString(),
            rule.GetProperty("interval").GetString(), rule.GetProperty("suppressFor").GetString()));
        Assert.Equal("ok", rule.GetProperty("state").GetProperty("status").GetString());

        Assert.Equal([_hook], rule.GetProperty("channelIds").EnumerateArray().Select(c => c.GetInt32()));
        var updated = await (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(window: "90s", channels: []), Ct))
            .Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(("90s", 0), (updated.GetProperty("window").GetString(), updated.GetProperty("channelIds").GetArrayLength()));
        Assert.Equal(2, (await _client.GetFromJsonAsync<JsonElement>("/api/alerts", Ct)).GetArrayLength());

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/alerts/{id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/alerts/{id}", Ct)).StatusCode);
    }

    private async Task AssertQueryError(string query, string contains)
    {
        var response = await _client.PostAsJsonAsync("/api/alerts", Rule(query: query), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Contains(contains, problem.GetProperty("errors").GetProperty("query")[0].GetString());
        Assert.True(problem.TryGetProperty("position", out _));
    }

    [Fact]
    public async Task Fires_reminds_after_the_suppression_window_and_resolves()
    {
        var signed = await CreateChannel(_client, "Signed", "webhook", _receiver.Url + "/hook", secret: "s3cret");
        var id = await Create(Rule(suppressFor: "30s", channels: [signed]));
        await Errors(4, T0.AddSeconds(-10));

        await Runner.EvaluateAsync(id, T0, Ct);
        var state = await State(id);
        Assert.Equal(("firing", 4.0), (state.GetProperty("status").GetString(), state.GetProperty("lastValue").GetDouble()));
        var fired = Assert.Single(_receiver.Deliveries);
        Assert.Equal("/hook", fired.Path);
        Assert.Equal(("firing", false, 4.0, "count(*) > 3 in 1m"), (
            fired.Json.GetProperty("status").GetString(), fired.Json.GetProperty("reminder").GetBoolean(),
            fired.Json.GetProperty("value").GetDouble(), fired.Json.GetProperty("rule").GetProperty("condition").GetString()));
        Assert.StartsWith("[FIRING] Errors", fired.Json.GetProperty("text").GetString());
        var timestamp = fired.Headers["X-TellTail-Timestamp"];
        var expected = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData("s3cret"u8, Encoding.UTF8.GetBytes($"{timestamp}.{fired.Body}")));
        Assert.Equal(expected, fired.Headers["X-TellTail-Signature"]);

        // Still firing within the window: deduplicated.
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Single(_receiver.Deliveries);

        // Suppression window passed, still firing: one reminder.
        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);
        await Runner.EvaluateAsync(id, T0.AddSeconds(40), Ct);
        Assert.Equal(["firing", "firing"], Statuses());
        Assert.True(_receiver.Deliveries.Last().Json.GetProperty("reminder").GetBoolean());

        // The errors fall out of the window.
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        Assert.Equal(["firing", "firing", "resolved"], Statuses());
        Assert.Equal("ok", (await State(id)).GetProperty("status").GetString());
        Assert.Equal([("resolved", "sent", 0.0), ("reminder", "sent", 4.0), ("fired", "sent", 4.0)], await History(id));
    }

    [Fact]
    public async Task Signals_narrow_the_rule_and_appear_in_its_notifications()
    {
        var api = await SignalTests.CreateAsync(_client, "Api", "@Service = 'api'", "Service");
        var web = await SignalTests.CreateAsync(_client, "Web", "@Service = 'web'", "Service");
        var slow = await SignalTests.CreateAsync(_client, "Slow", "elapsed > 100");
        var id = await Create(Rule(query: "@Level = 'Error'", threshold: 1, signals: [web.Id, slow.Id, api.Id]));
        Assert.Equal(
            [api.Id, web.Id, slow.Id],
            (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("signalIds").EnumerateArray().Select(s => s.GetInt32()));
        var events = new object[]
        {
            new { timestamp = T0.AddSeconds(-10), level = "Error", service = "api", Elapsed = 500, message = "slow api" },
            new { timestamp = T0.AddSeconds(-10), level = "Error", service = "web", Elapsed = 50, message = "fast web" },
            new { timestamp = T0.AddSeconds(-10), level = "Error", service = "db", Elapsed = 500, message = "slow db" },
            new { timestamp = T0.AddSeconds(-10), level = "Information", service = "web", Elapsed = 500, message = "slow info" },
        };
        (await _client.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();

        // (api or web) and slow and Error: only "slow api".
        await Runner.EvaluateAsync(id, T0, Ct);
        var state = await State(id);
        Assert.Equal(("ok", 1.0), (state.GetProperty("status").GetString(), state.GetProperty("lastValue").GetDouble()));

        // Editing a signal changes the rule (documented): web's slow event now counts too.
        await _client.PutAsJsonAsync($"/api/signals/{slow.Id}", new { title = "Slow", filter = "elapsed >= 50" }, Ct);
        await Runner.EvaluateAsync(id, T0.AddSeconds(1), Ct);
        Assert.Equal("firing", (await State(id)).GetProperty("status").GetString());

        var fired = Assert.Single(_receiver.Deliveries).Json;
        Assert.Equal(
            ["Api", "Web", "Slow"],
            fired.GetProperty("rule").GetProperty("signals").EnumerateArray().Select(s => s.GetProperty("title").GetString()));
        Assert.Equal("Service", fired.GetProperty("rule").GetProperty("signals")[0].GetProperty("group").GetString());

        // Without its signals the rule counts every error.
        await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(query: "@Level = 'Error'", threshold: 1), Ct);
        await Runner.EvaluateAsync(id, T0.AddSeconds(2), Ct);
        Assert.Equal(3.0, (await State(id)).GetProperty("lastValue").GetDouble());
    }

    [Fact]
    public async Task Rule_signals_are_validated()
    {
        var signal = await SignalTests.CreateAsync(_client, "Api", "@Service = 'api'");

        var unknown = await _client.PostAsJsonAsync("/api/alerts", Rule(signals: [signal.Id, 999_999]), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("no longer exists", (await unknown.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("signalIds")[0].GetString());

        var tooMany = await _client.PostAsJsonAsync("/api/alerts", Rule(signals: [.. Enumerable.Range(1, 51)]), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        Assert.Contains("at most 50", (await tooMany.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("signalIds")[0].GetString());

        var id = await Create(Rule(signals: [signal.Id, signal.Id]));
        Assert.Equal([signal.Id], (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("signalIds").EnumerateArray().Select(s => s.GetInt32()));

        // Signals too large to run with the query (#206) are refused saying what to do, rather than failing every evaluation.
        var large = new List<int>();
        for (var n = 1; n <= 10; n++)
        {
            large.Add((await SignalTests.CreateAsync(_client, $"Large {n}", SignalFilterTests.UpToTheLimit(i => $"s{n}_{i} = {i}", Signal.MaxFilterLength))).Id);
        }

        var tooLarge = await _client.PostAsJsonAsync("/api/alerts", Rule(signals: [.. large]), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, tooLarge.StatusCode);
        Assert.Contains("Select fewer signals", (await tooLarge.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("signalIds")[0].GetString());
        Assert.Equal(HttpStatusCode.Created, (await _client.PostAsJsonAsync("/api/alerts", Rule(signals: [.. large[..2]]), Ct)).StatusCode);
    }

    /// <summary>
    /// A rule whose signals are edited past the size cap after it was saved (#206): each evaluation fails saying what to
    /// do (on the rule and once in its history), and the rule can't be saved again until they are trimmed.
    /// </summary>
    [Fact]
    public async Task A_rule_whose_signals_grew_past_the_size_cap_fails_saying_so_until_they_are_trimmed()
    {
        var signals = new List<Server.SignalEndpoints.SignalDto>();
        for (var n = 1; n <= 3; n++)
        {
            signals.Add(await SignalTests.CreateAsync(_client, $"Small {n}", "@Service = 'api'"));
        }

        var id = await Create(Rule(signals: [.. signals.Select(s => s.Id)]));
        await Errors(4, T0.AddSeconds(-10));

        // Each edit is allowed (a signal is checked on its own); together they are now past the cap.
        var dense = SignalFilterTests.UpToTheLimit(_ => "a[*][?].b[*][?]=1", Signal.MaxFilterLength);
        foreach (var signal in signals)
        {
            var edited = await _client.PutAsJsonAsync($"/api/signals/{signal.Id}", new { title = signal.Title, filter = dense }, Ct);
            Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        }

        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        var state = await State(id);
        Assert.Equal("ok", state.GetProperty("status").GetString());
        var lastError = state.GetProperty("lastError").GetString();
        Assert.StartsWith("The selected signals and the query are too large to run together: ", lastError, StringComparison.Ordinal);
        Assert.EndsWith("Select fewer signals, or shorten their filters or the query.", lastError, StringComparison.Ordinal);
        var history = await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct);
        var entry = Assert.Single(history.EnumerateArray());
        Assert.Equal(("error", lastError), (entry.GetProperty("kind").GetString(), entry.GetProperty("detail").GetString()));

        // Saving it again, for any change, is refused until the signals are trimmed; then it evaluates again.
        var resaved = await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(threshold: 2, signals: [.. signals.Select(s => s.Id)]), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, resaved.StatusCode);
        Assert.Equal(lastError, (await resaved.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("signalIds")[0].GetString());
        Assert.Equal(HttpStatusCode.OK, (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(threshold: 2, signals: [signals[0].Id]), Ct)).StatusCode);
        await Runner.EvaluateAsync(id, T0.AddSeconds(20), Ct);
        Assert.Equal(JsonValueKind.Null, (await State(id)).GetProperty("lastError").ValueKind);
    }

    [Fact]
    public async Task Now_in_the_query_is_the_evaluation_time()
    {
        // T0 is in the past: now() reading the wall clock would count nothing.
        var id = await Create(Rule(query: "@Level = 'Error' and @Timestamp > now() - 30s", window: "1h"));
        await Errors(4, T0.AddSeconds(-10));
        await Errors(4, T0.AddMinutes(-10));

        await Runner.EvaluateAsync(id, T0, Ct);
        var state = await State(id);
        Assert.Equal(("firing", 4.0), (state.GetProperty("status").GetString(), state.GetProperty("lastValue").GetDouble()));
    }

    [Fact]
    public async Task Firing_again_within_the_suppression_window_is_not_notified()
    {
        var id = await Create(Rule(suppressFor: "10m"));
        await Errors(4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(1), Ct);
        Assert.Equal(["firing", "resolved"], Statuses());

        await Errors(5, T0.AddMinutes(2).AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(2).AddSeconds(30), Ct);
        Assert.Equal("firing", (await State(id)).GetProperty("status").GetString());
        await Runner.EvaluateAsync(id, T0.AddMinutes(4), Ct);

        // The second firing was suppressed, so its resolve isn't sent either.
        Assert.Equal(["firing", "resolved"], Statuses());
        Assert.Equal(
            [("resolved", "none", 0.0), ("fired", "suppressed", 5.0), ("resolved", "sent", 0.0), ("fired", "sent", 4.0)],
            await History(id));
    }

    [Fact]
    public async Task Muted_rules_are_evaluated_but_send_nothing_until_unmuted()
    {
        var id = await Create(Rule(muted: true));
        await Errors(4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        Assert.Equal("firing", (await State(id)).GetProperty("status").GetString());
        Assert.Empty(_receiver.Deliveries);

        var unmuted = await _client.PutAsJsonAsync($"/api/alerts/{id}/muted", new { muted = false }, Ct);
        Assert.False((await unmuted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("muted").GetBoolean());
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(["firing"], Statuses());
        Assert.Equal([("fired", "sent", 4.0), ("fired", "muted", 4.0)], await History(id));
    }

    [Fact]
    public async Task A_new_channel_gets_the_current_firing_and_only_it()
    {
        var id = await Create(Rule());
        await Errors(4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        var other = await CreateChannel(_client, "Other", "webhook", _receiver.Url + "/other");
        (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(channels: [_hook, other]), Ct)).EnsureSuccessStatusCode();

        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(["/hook", "/other"], _receiver.Deliveries.Select(d => d.Path));

        // So does a channel pointed somewhere new (and again only it).
        (await _client.PutAsJsonAsync($"/api/alerts/channels/{other}", new { name = "Other", kind = "webhook", url = _receiver.Url + "/moved" }, Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddSeconds(20), Ct);
        Assert.Equal(["/hook", "/other", "/moved"], _receiver.Deliveries.Select(d => d.Path));

        // Both got the firing, so both get the resolve.
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        Assert.Equal(["/hook", "/moved"], _receiver.Deliveries.Skip(3).Select(d => d.Path).Order());
    }

    [Fact]
    public async Task A_failed_channel_gets_the_firing_on_the_next_evaluation_without_resending_to_the_others()
    {
        var down = await CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        var id = await Create(Rule(suppressFor: "0s", channels: [_hook, down]));
        await Errors(4, T0.AddSeconds(-10));
        var failing = true;
        _receiver.OnDelivery = d => Task.FromResult(d.Path == "/down" && failing ? HttpStatusCode.BadRequest : (HttpStatusCode?)null);

        await Runner.EvaluateAsync(id, T0, Ct);
        Assert.Equal(["/down", "/hook"], _receiver.Deliveries.Select(d => d.Path).Order());
        Assert.Equal("Down: HTTP 400: nope 400", (await State(id)).GetProperty("notificationError").GetString());

        // Viewers are told the same in the rule's state as in its history.
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var viewed = await viewer.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct);
        var entry = (await viewer.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct))[0];
        Assert.Equal(("sent", "Delivery failed for some channels."), (entry.GetProperty("delivery").GetString(), entry.GetProperty("detail").GetString()));
        Assert.Equal("Delivery failed for some channels.", viewed.GetProperty("state").GetProperty("notificationError").GetString());

        failing = false;
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal("/down", _receiver.Deliveries.Last().Path);
        Assert.Equal(3, _receiver.Deliveries.Count);
        Assert.False(_receiver.Deliveries.Last().Json.GetProperty("reminder").GetBoolean());
        Assert.Equal(JsonValueKind.Null, (await State(id)).GetProperty("notificationError").ValueKind);

        // No suppression window: no reminders; then both get the resolve.
        await Runner.EvaluateAsync(id, T0.AddSeconds(20), Ct);
        Assert.Equal(3, _receiver.Deliveries.Count);
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        Assert.Equal(["/down", "/hook"], _receiver.Deliveries.Skip(3).Select(d => d.Path).Order());
        Assert.Equal([("resolved", "sent", 0.0), ("fired", "sent", 4.0), ("fired", "sent", 4.0)], await History(id));
    }

    [Fact]
    public async Task All_channels_failing_reads_the_same_for_viewers_in_state_and_history()
    {
        var id = await Create(Rule());
        await Errors(4, T0.AddSeconds(-10));
        _receiver.Respond(HttpStatusCode.BadRequest);
        await Runner.EvaluateAsync(id, T0, Ct);

        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var state = (await viewer.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");
        var entry = (await viewer.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct))[0];
        Assert.Equal(("failed", "Delivery failed."), (entry.GetProperty("delivery").GetString(), entry.GetProperty("detail").GetString()));
        Assert.Equal("Delivery failed.", state.GetProperty("notificationError").GetString());
    }

    [Fact]
    public async Task A_retry_stops_once_the_rule_is_muted()
    {
        var id = await Create(Rule());
        await Errors(4, T0.AddSeconds(-10));
        _receiver.OnDelivery = async d =>
        {
            if (_receiver.Deliveries.Count == 1)
            {
                (await _client.PutAsJsonAsync($"/api/alerts/{id}/muted", new { muted = true }, Ct)).EnsureSuccessStatusCode();
                return HttpStatusCode.ServiceUnavailable;
            }

            return null;
        };

        await Runner.EvaluateAsync(id, T0, Ct);
        Assert.Single(_receiver.Deliveries);
        var detail = (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct))[0].GetProperty("detail").GetString();
        Assert.Equal("Hook: HTTP 503: nope 503 (not retried: the rule was muted)", detail);

        // Not delivered, so unmuting sends it.
        (await _client.PutAsJsonAsync($"/api/alerts/{id}/muted", new { muted = false }, Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(["firing", "firing"], Statuses());
        Assert.Equal([("fired", "sent", 4.0), ("fired", "failed", 4.0)], await History(id));
    }

    [Fact]
    public async Task A_retry_stops_once_the_rule_is_deleted()
    {
        var id = await Create(Rule());
        await Errors(4, T0.AddSeconds(-10));
        _receiver.OnDelivery = async d =>
        {
            (await _client.DeleteAsync($"/api/alerts/{id}", Ct)).EnsureSuccessStatusCode();
            return HttpStatusCode.ServiceUnavailable;
        };

        Assert.True(await Runner.EvaluateAsync(id, T0, Ct));
        Assert.Single(_receiver.Deliveries);
    }

    [Fact]
    public async Task A_channel_pointed_elsewhere_during_a_retry_gets_the_firing_at_its_new_address()
    {
        var moving = await CreateChannel(_client, "Moving", "webhook", _receiver.Url + "/old");
        var id = await Create(Rule(channels: [moving]));
        await Errors(4, T0.AddSeconds(-10));
        _receiver.OnDelivery = async d =>
        {
            if (d.Path != "/old")
            {
                return null;
            }

            var moved = await _client.PutAsJsonAsync(
                $"/api/alerts/channels/{moving}", new { name = "Moving", kind = "webhook", url = _receiver.Url + "/new" }, Ct);
            moved.EnsureSuccessStatusCode();
            return HttpStatusCode.ServiceUnavailable;
        };

        await Runner.EvaluateAsync(id, T0, Ct);
        Assert.Equal(["/old"], _receiver.Deliveries.Select(d => d.Path));

        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(["/old", "/new"], _receiver.Deliveries.Select(d => d.Path));
        Assert.Equal("firing", _receiver.Deliveries.Last().Json.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_delivery_that_succeeds_after_its_channel_moved_does_not_count_for_the_new_address()
    {
        var moving = await CreateChannel(_client, "Moving", "webhook", _receiver.Url + "/old");
        var id = await Create(Rule(channels: [moving]));
        await Errors(4, T0.AddSeconds(-10));

        // The channel moves while the old address is still answering the delivery (which then succeeds).
        _receiver.OnDelivery = async d =>
        {
            if (d.Path == "/old")
            {
                var moved = await _client.PutAsJsonAsync(
                    $"/api/alerts/channels/{moving}", new { name = "Moving", kind = "webhook", url = _receiver.Url + "/new" }, Ct);
                moved.EnsureSuccessStatusCode();
            }

            return null;
        };

        await Runner.EvaluateAsync(id, T0, Ct);
        Assert.Equal([("fired", "sent", 4.0)], await History(id));
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(["/old", "/new"], _receiver.Deliveries.Select(d => d.Path));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.OK)]
    public async Task A_channel_taken_off_moved_and_put_back_during_a_delivery_gets_the_firing_at_its_new_address(HttpStatusCode oldAnswer)
    {
        var moving = await CreateChannel(_client, "Moving", "webhook", _receiver.Url + "/old");
        var id = await Create(Rule(channels: [moving]));
        await Errors(4, T0.AddSeconds(-10));
        _receiver.OnDelivery = async d =>
        {
            if (d.Path != "/old" || _receiver.Deliveries.Count > 1)
            {
                return null;
            }

            (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(channels: []), Ct)).EnsureSuccessStatusCode();
            (await _client.PutAsJsonAsync(
                $"/api/alerts/channels/{moving}", new { name = "Moving", kind = "webhook", url = _receiver.Url + "/new" }, Ct)).EnsureSuccessStatusCode();
            (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(channels: [moving]), Ct)).EnsureSuccessStatusCode();
            return oldAnswer;
        };

        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(["/old", "/new"], _receiver.Deliveries.Select(d => d.Path));
    }

    [Fact]
    public async Task A_failed_notification_is_recorded_and_retried_on_the_next_evaluation()
    {
        var id = await Create(Rule());
        await Errors(4, T0.AddSeconds(-10));
        _receiver.Respond(HttpStatusCode.InternalServerError, HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable);

        await Runner.EvaluateAsync(id, T0, Ct);
        Assert.Equal(3, _receiver.Deliveries.Count);
        var state = await State(id);
        Assert.Equal("HTTP 503: nope 503 (after 3 attempts)", state.GetProperty("notificationError").GetString()![("Hook: ".Length)..]);

        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(4, _receiver.Deliveries.Count);
        Assert.Equal(JsonValueKind.Null, (await State(id)).GetProperty("notificationError").ValueKind);
        Assert.Equal([("fired", "sent", 4.0), ("fired", "failed", 4.0)], await History(id));
    }

    [Fact]
    public async Task Test_send_retries_server_errors_but_not_client_errors_or_redirects()
    {
        var id = await Create(Rule());

        _receiver.Respond(HttpStatusCode.ServiceUnavailable);
        var sent = await (await _client.PostAsync($"/api/alerts/{id}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(("test", "sent"), (sent.GetProperty("kind").GetString(), sent.GetProperty("delivery").GetString()));
        Assert.Equal(["test", "test"], Statuses());

        _receiver.Respond(HttpStatusCode.BadRequest);
        var rejected = await (await _client.PostAsync($"/api/alerts/{id}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("failed", rejected.GetProperty("delivery").GetString());
        Assert.Equal("Hook: HTTP 400: nope 400", rejected.GetProperty("detail").GetString());

        _receiver.Respond(HttpStatusCode.Found);
        var redirected = await (await _client.PostAsync($"/api/alerts/{id}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Contains("redirects are not followed", redirected.GetProperty("detail").GetString());
        Assert.Equal(4, _receiver.Deliveries.Count);
        Assert.DoesNotContain(_receiver.Deliveries, d => d.Path == "/redirected");

        var noWebhook = await Create(Rule(channels: []));
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsync($"/api/alerts/{noWebhook}/test", null, Ct)).StatusCode);
        Assert.Equal(3, (await History(id)).Count);
    }

    [Fact]
    public async Task Evaluation_errors_are_recorded_once_and_keep_the_status()
    {
        var id = await Create(Rule());
        using (var scope = _server.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AlertRules.Where(r => r.Id == id)
                .ExecuteUpdateAsync(set => set.SetProperty(r => r.Query, "select count("), Ct);
        }

        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        var state = await State(id);
        Assert.Equal("ok", state.GetProperty("status").GetString());
        Assert.StartsWith("Invalid query:", state.GetProperty("lastError").GetString());
        Assert.Equal([("error", "none", null)], await History(id));
    }

    [Fact]
    public async Task A_query_past_the_alert_timeout_is_stopped_and_recorded_as_an_error()
    {
        await using var server = TellTailFactory.With(
            new Dictionary<string, string>(Settings()) { ["Query:AlertTimeout"] = "00:00:00.2", ["Query:Timeout"] = "00:10:00" },
            StalledQueries.Register);
        var client = server.CreateAuthenticatedClient();
        var created = await client.PostAsJsonAsync("/api/alerts", Rule(threshold: 0, channels: []), Ct);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        Assert.True(await server.Services.GetRequiredService<AlertRunner>().EvaluateAsync(id, T0, Ct));

        Assert.Equal(1, server.Services.GetRequiredService<StalledQueries>().Cancelled);
        var state = (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");
        Assert.Equal("ok", state.GetProperty("status").GetString());
        Assert.Equal("The query ran longer than 200 ms and was stopped.", state.GetProperty("lastError").GetString());
    }

    [Fact]
    public async Task Viewers_read_rules_and_channels_without_their_secrets()
    {
        var signed = await CreateChannel(_client, "Signed", "webhook", _receiver.Url + "/hook?token=url-secret", secret: "s3cret");
        var slack = await CreateChannel(_client, "Slack", "slack", _receiver.Url + "/services/T0/B0/slack-token");
        var id = await Create(Rule(channels: [signed]));
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var rule = await viewer.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct);
        Assert.Equal([signed], rule.GetProperty("channelIds").EnumerateArray().Select(c => c.GetInt32()));

        var listed = await viewer.GetStringAsync("/api/alerts/channels", Ct);
        Assert.Contains("\"Signed\"", listed);
        foreach (var secret in new[] { "url-secret", "s3cret", "slack-token", _receiver.Url })
        {
            Assert.DoesNotContain(secret, listed);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/alerts/channels", new { name = "x", kind = "slack", url = "https://hooks.example.com/x" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync($"/api/alerts/channels/{slack}/test", null, Ct)).StatusCode);

        _receiver.Respond(HttpStatusCode.BadRequest);
        await _client.PostAsync($"/api/alerts/{id}/test", null, Ct);
        var entry = (await viewer.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct))[0];
        Assert.Equal(("failed", "Delivery failed."), (entry.GetProperty("delivery").GetString(), entry.GetProperty("detail").GetString()));

        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        Assert.StartsWith("Signed: HTTP 400", (await editor.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct))[0].GetProperty("detail").GetString());
        var editorChannels = await editor.GetFromJsonAsync<JsonElement>("/api/alerts/channels", Ct);
        Assert.Contains(editorChannels.EnumerateArray(), c => c.GetProperty("secret").GetString() == "s3cret");

        // Some channels failed: Viewers learn that, not the error (which can echo a URL).
        var down = await CreateChannel(_client, "Down", "webhook", "http://127.0.0.1:1/hook?token=down-secret");
        var partial = await Create(Rule(channels: [signed, down]));
        await _client.PostAsync($"/api/alerts/{partial}/test", null, Ct);
        var partialEntry = (await viewer.GetFromJsonAsync<JsonElement>($"/api/alerts/{partial}/history", Ct))[0];
        Assert.Equal(("sent", "Delivery failed for some channels."), (partialEntry.GetProperty("delivery").GetString(), partialEntry.GetProperty("detail").GetString()));
        Assert.StartsWith("Down: ", (await editor.GetFromJsonAsync<JsonElement>($"/api/alerts/{partial}/history", Ct))[0].GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Rule_state_survives_a_restart()
    {
        var dataPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;
        try
        {
            int id;
            await using (var server = TellTailFactory.WithDataPath(dataPath, Settings()))
            {
                var client = server.CreateAuthenticatedClient();
                var hook = await CreateChannel(client, "Hook", "webhook", _receiver.Url + "/hook");
                var created = await client.PostAsJsonAsync("/api/alerts", Rule(channels: [hook]), Ct);
                id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
                var events = Enumerable.Range(0, 4).Select(i => new { timestamp = T0.AddSeconds(-10 - i), level = "Error", message = "boom" });
                (await client.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
                await server.Services.GetRequiredService<AlertRunner>().EvaluateAsync(id, T0, Ct);
            }

            SqliteConnection.ClearAllPools();
            await using var restarted = TellTailFactory.WithDataPath(dataPath, Settings());
            var state = (await restarted.CreateAuthenticatedClient().GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");
            Assert.Equal(("firing", T0), (state.GetProperty("status").GetString(), state.GetProperty("firingSince").GetDateTimeOffset()));

            // Notified before the restart: the next evaluation doesn't notify again.
            await restarted.Services.GetRequiredService<AlertRunner>().EvaluateAsync(id, T0.AddSeconds(10), Ct);
            Assert.Single(_receiver.Deliveries);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task Scheduler_evaluates_due_rules_in_the_background()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string>(Settings()) { ["Alerts:Enabled"] = "true", ["Alerts:TickInterval"] = "00:00:00.100" });
        var client = server.CreateAuthenticatedClient();
        await client.PostAsJsonAsync("/api/ingest/json", new[] { new { level = "Error", message = "x" } }, Ct);
        var hook = await CreateChannel(client, "Hook", "webhook", _receiver.Url + "/hook");
        var created = await client.PostAsJsonAsync("/api/alerts", Rule(threshold: 0, channels: [hook]), Ct);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        // The webhook is delivered before the rule's state is saved, so wait for both.
        string? status = null;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            status = (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state").GetProperty("status").GetString();
            if (!_receiver.Deliveries.IsEmpty && status == "firing")
            {
                break;
            }

            await Task.Delay(50, Ct);
        }

        Assert.Equal(["firing"], Statuses());
        Assert.Equal("firing", status);
    }

    [Theory]
    [InlineData(">", 4, 3, true)]
    [InlineData(">", 3, 3, false)]
    [InlineData(">=", 3, 3, true)]
    [InlineData("<", 2, 3, true)]
    [InlineData("<", 3, 3, false)]
    [InlineData("<=", 3, 3, true)]
    [InlineData("<=", 3.5, 3, false)]
    public void Conditions_compare_the_value_with_the_threshold(string op, double value, double threshold, bool met) =>
        Assert.Equal(met, AlertCondition.IsMet(AlertCondition.Parse(op)!.Value, value, threshold));

    [Theory]
    [InlineData("30s", 30)]
    [InlineData("5m", 300)]
    [InlineData(" 2H ", 7200)]
    [InlineData("1d", 86400)]
    public void Durations_parse(string text, int seconds)
    {
        Assert.True(AlertDuration.TryParse(text, out var duration));
        Assert.Equal(TimeSpan.FromSeconds(seconds), duration);
        Assert.False(AlertDuration.TryParse("5", out _));
        Assert.False(AlertDuration.TryParse("-5m", out _));
        Assert.Equal("90s", AlertDuration.Format(TimeSpan.FromSeconds(90)));
    }

    [Fact]
    public void Filters_count_matching_events_and_selects_need_one_number_per_group()
    {
        Assert.Equal("select count(*) where (@Level = 'Error')", AlertQuery.Parse("@Level = 'Error'").ToString());
        Assert.Equal("select count(*)", AlertQuery.Parse("").ToString());
        Assert.Equal("select max(Elapsed)", AlertQuery.Parse("select max(Elapsed)").ToString());
        Assert.Equal("select count(*) group by @Service", AlertQuery.Parse("select count(*) group by @Service").ToString());
        Assert.True(AlertQuery.IsGrouped("select count(*) group by @Service"));
        Assert.False(AlertQuery.IsGrouped("@Level = 'Error'"));
        Assert.Throws<Query.TqlException>(() => AlertQuery.Parse("select count(*) group by time(1m)"));
        Assert.Contains("first() isn't supported", Assert.Throws<Query.TqlException>(() => AlertQuery.Parse("select first(Elapsed)")).Message, StringComparison.Ordinal);
        Assert.Contains("last() isn't supported", Assert.Throws<Query.TqlException>(() => AlertQuery.Parse("select last(Elapsed * 1)")).Message, StringComparison.Ordinal);
        Assert.Contains("remove having", Assert.Throws<Query.TqlException>(() => AlertQuery.Parse("select count(*) having count(*) > 1")).Message, StringComparison.Ordinal);
        var limit = Assert.Throws<Query.TqlException>(() => AlertQuery.Parse("select count(*) limit 1"));
        Assert.Contains("remove order by and limit", limit.Message, StringComparison.Ordinal);
        Assert.Equal(new Query.TextSpan(16, 7), limit.Span);
        Assert.Contains("remove order by and limit", Assert.Throws<Query.TqlException>(() => AlertQuery.Parse("select count(*) order by count(*)")).Message, StringComparison.Ordinal);
    }
}
