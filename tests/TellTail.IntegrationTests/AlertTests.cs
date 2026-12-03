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
        bool webhook = true, string? secret = null, bool muted = false, string hookPath = "/hook") => new
        {
            title = "Errors",
            query,
            @operator = op,
            threshold,
            window,
            interval = "10s",
            suppressFor,
            muted,
            webhookUrl = webhook ? _receiver.Url + hookPath : null,
            webhookSecret = secret,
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
            new { title = " ", query = "select count(*) group by time(5m)", @operator = "==", threshold = (double?)null, window = "5", interval = "1s", suppressFor = "-1m", webhookUrl = "ftp://x" },
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var problem = await bad.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(
            ["interval", "operator", "query", "suppressFor", "threshold", "title", "webhookUrl", "window"],
            problem.GetProperty("errors").EnumerateObject().Select(e => e.Name).Order());
        Assert.Equal("Alert queries return one number; remove group by.", problem.GetProperty("errors").GetProperty("query")[0].GetString());
        Assert.Equal(25, problem.GetProperty("position").GetInt32());

        await AssertQueryError("select count(*), avg(Elapsed)", "select one aggregate");
        await AssertQueryError("@Level = ", "");

        var id = await Create(Rule(query: "select avg(Elapsed) where @Service = 'api'", op: "<=", threshold: 2.5, window: "2h"));
        await Create(Rule(query: ""));
        var rule = await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct);
        Assert.Equal(("<=", 2.5, "2h", "10s", "5m"), (
            rule.GetProperty("operator").GetString(), rule.GetProperty("threshold").GetDouble(), rule.GetProperty("window").GetString(),
            rule.GetProperty("interval").GetString(), rule.GetProperty("suppressFor").GetString()));
        Assert.Equal("ok", rule.GetProperty("state").GetProperty("status").GetString());

        var updated = await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(window: "90s", webhook: false), Ct);
        Assert.Equal("90s", (await updated.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("window").GetString());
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
        var id = await Create(Rule(suppressFor: "30s", secret: "s3cret"));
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
    public async Task A_new_webhook_url_gets_the_current_firing()
    {
        var id = await Create(Rule());
        await Errors(4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(hookPath: "/other"), Ct)).EnsureSuccessStatusCode();

        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(["/hook", "/other"], _receiver.Deliveries.Select(d => d.Path));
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
        Assert.Equal("HTTP 503: nope 503 (after 3 attempts)", state.GetProperty("notificationError").GetString()![("Webhook: ".Length)..]);

        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(4, _receiver.Deliveries.Count);
        Assert.Equal(JsonValueKind.Null, (await State(id)).GetProperty("notificationError").ValueKind);
        Assert.Equal([("fired", "sent", 4.0), ("fired", "failed", 4.0)], await History(id));
    }

    [Fact]
    public async Task Test_send_retries_server_errors_but_not_client_errors_or_redirects()
    {
        var id = await Create(Rule(secret: "k"));

        _receiver.Respond(HttpStatusCode.ServiceUnavailable);
        var sent = await (await _client.PostAsync($"/api/alerts/{id}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(("test", "sent"), (sent.GetProperty("kind").GetString(), sent.GetProperty("delivery").GetString()));
        Assert.Equal(["test", "test"], Statuses());

        _receiver.Respond(HttpStatusCode.BadRequest);
        var rejected = await (await _client.PostAsync($"/api/alerts/{id}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("failed", rejected.GetProperty("delivery").GetString());
        Assert.Equal("Webhook: HTTP 400: nope 400", rejected.GetProperty("detail").GetString());

        _receiver.Respond(HttpStatusCode.Found);
        var redirected = await (await _client.PostAsync($"/api/alerts/{id}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Contains("redirects are not followed", redirected.GetProperty("detail").GetString());
        Assert.Equal(4, _receiver.Deliveries.Count);
        Assert.DoesNotContain(_receiver.Deliveries, d => d.Path == "/redirected");

        var noWebhook = await Create(Rule(webhook: false));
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
    public async Task Viewers_read_rules_without_webhook_details()
    {
        var id = await Create(Rule(secret: "s3cret"));
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var rule = await viewer.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct);
        Assert.True(rule.GetProperty("hasWebhook").GetBoolean());
        Assert.Equal(JsonValueKind.Null, rule.GetProperty("webhookUrl").ValueKind);
        Assert.Equal(JsonValueKind.Null, rule.GetProperty("webhookSecret").ValueKind);

        _receiver.Respond(HttpStatusCode.BadRequest);
        await _client.PostAsync($"/api/alerts/{id}/test", null, Ct);
        var entry = (await viewer.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct))[0];
        Assert.Equal(("failed", "Delivery failed."), (entry.GetProperty("delivery").GetString(), entry.GetProperty("detail").GetString()));

        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        Assert.StartsWith("Webhook: HTTP 400", (await editor.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct))[0].GetProperty("detail").GetString());
        Assert.Equal("s3cret", (await editor.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("webhookSecret").GetString());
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
                var created = await client.PostAsJsonAsync("/api/alerts", Rule(), Ct);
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
        var created = await client.PostAsJsonAsync("/api/alerts", Rule(threshold: 0), Ct);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (_receiver.Deliveries.IsEmpty && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, Ct);
        }

        Assert.Equal(["firing"], Statuses());
        Assert.Equal("firing", (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state").GetProperty("status").GetString());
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
    public void Filters_count_matching_events_and_selects_need_one_number()
    {
        Assert.Equal("select count(*) where (@Level = 'Error')", AlertQuery.Parse("@Level = 'Error'").ToString());
        Assert.Equal("select count(*)", AlertQuery.Parse("").ToString());
        Assert.Equal("select max(Elapsed)", AlertQuery.Parse("select max(Elapsed)").ToString());
        Assert.Throws<Query.TqlException>(() => AlertQuery.Parse("select count(*) group by @Service"));
    }
}
