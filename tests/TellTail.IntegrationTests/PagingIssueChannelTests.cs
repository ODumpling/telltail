using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Alerts.Issues;
using TellTail.Alerts.Paging;
using TellTail.Alerts.Webhooks;
using TellTail.Core.Net;
using TellTail.Data.Alerts;

namespace TellTail.IntegrationTests;

/// <summary>
/// The paging (PagerDuty, Opsgenie) and issue (GitHub, Jira) channels against a real local HTTP receiver standing in for
/// each service: validation, the write-only token, trigger and resolve with a stable dedup key per rule and group, one
/// issue per firing, templates, retries, rejections and the test button.
/// </summary>
public sealed class PagingIssueChannelTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private const string PerService = "select count(*) where @Level = 'Error' group by @Service";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(new Dictionary<string, string>(AlertTests.Settings())
    {
        ["Alerts:PublicUrl"] = "https://logs.example.com/",
    });

    private WebhookReceiver _receiver = null!;
    private HttpClient _client = null!;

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

    private async Task<int> Channel(object channel)
    {
        var response = await _client.PostAsJsonAsync("/api/alerts/channels", channel, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    private object PagerDuty(string token = "pd-routing-key", string? severity = null) =>
        new { name = "Pager", kind = "pagerduty", url = _receiver.Url + "/v2/enqueue", token, severity };

    private object Opsgenie() => new { name = "Genie", kind = "opsgenie", url = _receiver.Url, token = "genie-key", severity = "p2" };

    private object GitHub(string? titleTemplate = null) =>
        new { name = "Issues", kind = "github", url = _receiver.Url + "/api/v3/", token = "ghp_token", project = "acme/app", labels = "alert, telltail", titleTemplate };

    private async Task<int> Rule(string query, string suppressFor, params int[] channelIds)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/alerts",
            new { title = "Errors", query, @operator = ">", threshold = 3, window = "5m", interval = "10s", suppressFor, channelIds },
            Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    private async Task Errors(string? service, int count, DateTimeOffset? at = null)
    {
        var start = (at ?? T0).AddSeconds(-10);
        var events = Enumerable.Range(0, count).Select(i => service is null
            ? (object)new { timestamp = start.AddMilliseconds(i), level = "Error", message = "boom" }
            : new { timestamp = start.AddMilliseconds(i), level = "Error", message = "boom", service });
        (await _server.CreateClient().PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
    }

    private async Task<JsonElement> Test(int channel) =>
        await (await _client.PostAsync($"/api/alerts/channels/{channel}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);

    private async Task<List<(string Kind, string Delivery)>> History(int id) =>
        [.. (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct)).EnumerateArray()
            .Select(h => (h.GetProperty("kind").GetString()!, h.GetProperty("delivery").GetString()!))];

    [Fact]
    public async Task Channels_are_validated_and_their_token_is_write_only()
    {
        async Task<string[]> Errors(object channel)
        {
            var response = await _client.PostAsJsonAsync("/api/alerts/channels", channel, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").EnumerateObject().Select(e => e.Name).Order()];
        }

        Assert.Equal(["severity", "token"], await Errors(new { name = "Pager", kind = "pagerduty", severity = "loud" }));
        Assert.Equal(["project", "token", "url"], await Errors(new { name = "Jira", kind = "jira", project = "not a key" }));
        Assert.Equal(["labels", "project"], await Errors(new { name = "Jira", kind = "jira", url = "https://example.atlassian.net", token = "t", labels = "on call" }));
        Assert.Equal(["project"], await Errors(new { name = "Issues", kind = "github", token = "t", project = "no-slash" }));
        Assert.Equal(["url"], await Errors(new { name = "Genie", kind = "opsgenie", token = "t", url = "ftp://example.com" }));

        var unknown = await _client.PostAsJsonAsync(
            "/api/alerts/channels", new { name = "Pager", kind = "pagerduty", token = "t", titleTemplate = "{{rule.name}} {{ nope }} {{rule.nope}}" }, Ct);
        var message = (await unknown.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("titleTemplate")[0].GetString()!;
        Assert.StartsWith("Unknown placeholders {{nope}}, {{rule.nope}}; use {{title}}, {{summary}}", message);

        // A plain http API URL only to a local or private address (the token goes with it); no "." or ".." repository.
        Assert.Equal(["url"], await Errors(new { name = "Pager", kind = "pagerduty", token = "t", url = "http://events.example.com/v2/enqueue" }));
        Assert.Equal(["url"], await Errors(new { name = "Pager", kind = "pagerduty", token = "t", url = "http://100.64.0.1/v2/enqueue" }));
        Assert.Equal(["url"], await Errors(new { name = "Pager", kind = "pagerduty", token = "t", url = "http://[2002:a00:1::1]/v2/enqueue" }));
        Assert.Equal(["project"], await Errors(new { name = "Issues", kind = "github", token = "t", project = "acme/.." }));
        Assert.Equal(["project"], await Errors(new { name = "Issues", kind = "github", token = "t", project = "acme/." }));

        // At most 1000 characters of labels in all (20 labels of 50 would be 1038 with the separators).
        var labels = string.Join(",", Enumerable.Range(0, 20).Select(i => $"{i:D2}".PadRight(50, 'x')));
        Assert.Equal(["labels"], await Errors(new { name = "Issues", kind = "github", token = "t", project = "acme/app", labels }));

        // Defaults filled in; the token is never returned, only whether one is saved.
        var id = await Channel(new { name = "Pager", kind = "pagerduty", token = "pd-secret-routing-key" });
        var listed = await _client.GetStringAsync("/api/alerts/channels", Ct);
        Assert.DoesNotContain("pd-secret-routing-key", listed);
        var channel = JsonDocument.Parse(listed).RootElement[0];
        Assert.True(channel.GetProperty("hasToken").GetBoolean());
        Assert.Equal("error", channel.GetProperty("severity").GetString());
        Assert.Equal(JsonValueKind.Null, channel.GetProperty("url").ValueKind);
        Assert.False(channel.TryGetProperty("token", out _));

        var viewer = (await _server.CreateAuthenticatedClient(TellTail.Data.Users.Role.Viewer).GetFromJsonAsync<JsonElement>("/api/alerts/channels", Ct))[0];
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (viewer.GetProperty("hasToken").ValueKind, viewer.GetProperty("severity").ValueKind));

        // Left out, the token is kept only while it goes to the same address (none and the default URL are the same):
        // sending it elsewhere takes it again, so an Editor can't redirect a saved token to their own server.
        var same = await _client.PutAsJsonAsync($"/api/alerts/channels/{id}", new { name = "Pager", kind = "pagerduty", url = "https://events.pagerduty.com/v2/enqueue/" }, Ct);
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        var moved = await _client.PutAsJsonAsync($"/api/alerts/channels/{id}", PagerDuty(token: null!), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, moved.StatusCode);
        Assert.Equal(
            "Enter the token again: it is sent to the new address.",
            (await moved.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("token")[0].GetString());
        (await _client.PutAsJsonAsync($"/api/alerts/channels/{id}", PagerDuty(token: "pd-secret-routing-key"), Ct)).EnsureSuccessStatusCode();

        // Then kept on an update to the same address; another kind needs its own.
        var updated = await _client.PutAsJsonAsync($"/api/alerts/channels/{id}", PagerDuty(token: null!, severity: "critical"), Ct);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("critical", (await updated.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("severity").GetString());
        Assert.True((await Test(id)).GetProperty("delivered").GetBoolean());
        Assert.All(_receiver.Deliveries, d => Assert.Equal("pd-secret-routing-key", d.Json.GetProperty("routing_key").GetString()));
        var switched = await _client.PutAsJsonAsync($"/api/alerts/channels/{id}", new { name = "Pager", kind = "opsgenie" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, switched.StatusCode);
        Assert.True((await switched.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("token", out _));
    }

    [Fact]
    public async Task PagerDuty_triggers_reminds_and_resolves_with_one_dedup_key()
    {
        var pager = await Channel(PagerDuty());
        var id = await Rule("select count(*) where @Level = 'Error'", "1m", pager);
        await Errors(null, 4);

        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(10), Ct);

        var deliveries = _receiver.Deliveries.ToArray();
        Assert.Equal(["trigger", "trigger", "resolve"], deliveries.Select(d => d.Json.GetProperty("event_action").GetString()));
        Assert.All(deliveries, d => Assert.Equal(("/v2/enqueue", $"telltail-rule-{id}", "pd-routing-key"),
            (d.Path, d.Json.GetProperty("dedup_key").GetString(), d.Json.GetProperty("routing_key").GetString())));

        var trigger = deliveries[0].Json;
        var payload = trigger.GetProperty("payload");
        Assert.Equal("[FIRING] Errors: count(*) = 4 (count(*) > 3 in 5m)", payload.GetProperty("summary").GetString());
        Assert.Equal(("error", "TellTail", "Errors"), (payload.GetProperty("severity").GetString(), payload.GetProperty("source").GetString(), payload.GetProperty("class").GetString()));
        Assert.Equal("2026-12-03T12:00:00.000Z", payload.GetProperty("timestamp").GetString());
        var details = payload.GetProperty("custom_details");
        Assert.Equal(("4", id), (details.GetProperty("value").GetString(), details.GetProperty("ruleId").GetInt32()));
        Assert.StartsWith("Firing: Errors\nValue: 4\nCondition: count(*) > 3 in 5m\nFiring since: 2026-12-03 12:00:00 UTC\nQuery: select count(*)", details.GetProperty("body").GetString());
        Assert.StartsWith("https://logs.example.com/events?", trigger.GetProperty("links")[0].GetProperty("href").GetString());
        Assert.Contains("still firing", deliveries[1].Json.GetProperty("payload").GetProperty("summary").GetString());

        // A resolve carries only the key.
        Assert.Equal(["dedup_key", "event_action", "routing_key"], deliveries[2].Json.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal([("resolved", "sent"), ("reminder", "sent"), ("fired", "sent")], await History(id));
    }

    [Fact]
    public async Task Opsgenie_keeps_one_alert_per_group_and_closes_it_by_alias()
    {
        var genie = await Channel(Opsgenie());
        var id = await Rule(PerService, "0s", genie);
        await Errors("api", 4);
        await Errors("web", 5);

        await Runner.EvaluateAsync(id, T0, Ct);
        var groups = (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/groups", Ct)).EnumerateArray()
            .ToDictionary(g => g.GetProperty("name").GetString()!, g => g.GetProperty("id").GetString()!);
        var created = _receiver.Deliveries.ToArray();
        Assert.Equal(2, created.Length);
        Assert.All(created, d => Assert.Equal(("/v2/alerts", "", "GenieKey genie-key"), (d.Path, d.Query, d.Headers["Authorization"])));
        var byGroup = created.ToDictionary(d => d.Json.GetProperty("details").GetProperty("group").GetString()!, d => d.Json);
        foreach (var (name, groupId) in groups)
        {
            var alert = byGroup[name];
            Assert.Equal($"telltail-rule-{id}-group-{groupId}", alert.GetProperty("alias").GetString());
            Assert.Equal(("P2", $"Errors — {name}", groupId), (alert.GetProperty("priority").GetString(), alert.GetProperty("entity").GetString(), alert.GetProperty("details").GetProperty("groupId").GetString()));
            Assert.Contains($"Group: {name}\n", alert.GetProperty("description").GetString());
        }

        Assert.Equal("[FIRING] Errors — @Service = web: count(*) = 5 (count(*) > 3 in 5m)", byGroup["@Service = web"].GetProperty("message").GetString());

        // Resolving closes each group's alert by its alias.
        await Runner.EvaluateAsync(id, T0.AddMinutes(10), Ct);
        var closed = _receiver.Deliveries.Skip(2).ToArray();
        Assert.Equal(
            groups.Values.Select(g => $"/v2/alerts/telltail-rule-{id}-group-{g}/close").Order(),
            closed.Select(d => d.Path).Order());
        Assert.All(closed, d => Assert.Equal("?identifierType=alias", d.Query));
        Assert.All(closed, d => Assert.Equal("TellTail", d.Json.GetProperty("source").GetString()));
    }

    [Fact]
    public async Task GitHub_opens_one_issue_per_firing_not_per_reminder_or_resolve()
    {
        var issues = await Channel(GitHub());
        var id = await Rule("select count(*) where @Level = 'Error'", "1m", issues);
        await Errors(null, 4);

        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(4), Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(10), Ct);

        var issue = Assert.Single(_receiver.Deliveries);
        Assert.Equal("/api/v3/repos/acme/app/issues", issue.Path);
        Assert.Equal(("Bearer ghp_token", "application/vnd.github+json", "2022-11-28"), (issue.Headers["Authorization"], issue.Headers["Accept"], issue.Headers["X-GitHub-Api-Version"]));
        Assert.Equal("[Firing] Errors", issue.Json.GetProperty("title").GetString());
        Assert.Equal(["alert", "telltail"], issue.Json.GetProperty("labels").EnumerateArray().Select(l => l.GetString()));

        // The query is a code span: shown (and copied) as written, and @Level in it mentions nobody.
        var body = issue.Json.GetProperty("body").GetString()!;
        Assert.Contains("Query: `select count(*) where @Level = 'Error'`", body);
        Assert.Contains("Condition: count\\(\\*\\) \\> 3 in 5m", body);
        Assert.DoesNotContain("Group:", body);

        // Reminders and the resolve send nothing to an issue channel, and their history says so.
        var history = await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct);
        Assert.Equal(
            [("resolved", "none", AlertEvaluator.NothingSentDetail), ("reminder", "none", AlertEvaluator.NothingSentDetail), ("reminder", "none", AlertEvaluator.NothingSentDetail), ("fired", "sent", null)],
            history.EnumerateArray().Select(h => (h.GetProperty("kind").GetString(), h.GetProperty("delivery").GetString(), h.GetProperty("detail").GetString())));

        // Firing again is a new issue.
        await Errors(null, 4, T0.AddMinutes(20));
        await Runner.EvaluateAsync(id, T0.AddMinutes(20), Ct);
        Assert.Equal(2, _receiver.Deliveries.Count);
    }

    [Fact]
    public async Task A_rejected_issue_still_lets_the_other_groups_through()
    {
        var issues = await Channel(GitHub("{{rule.name}} on {{group.name}}"));
        var id = await Rule(PerService, "0s", issues);
        await Errors("api", 4);
        await Errors("web", 5);
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(
            d.Json.GetProperty("title").GetString()!.Contains("api", StringComparison.Ordinal) ? HttpStatusCode.RequestEntityTooLarge : null);

        await Runner.EvaluateAsync(id, T0, Ct);

        // Not retried (a refusal of the payload) and not held against the channel.
        Assert.Equal(
            ["Errors on @Service = api", "Errors on @Service = web"],
            _receiver.Deliveries.Select(d => d.Json.GetProperty("title").GetString()).Order());
        var rule = await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct);
        Assert.Contains("HTTP 413", rule.GetProperty("state").GetProperty("notificationError").GetString());
    }

    [Fact]
    public async Task A_400_or_422_from_a_paging_or_issue_service_is_the_channels_failure()
    {
        // Mostly a wrong key, project, issue type or label: every group would get it, so the rest of the evaluation
        // doesn't try the channel again (for webhooks it is a refusal of that one payload).
        var issues = await Channel(GitHub("{{rule.name}} on {{group.name}}"));
        var pager = await Channel(PagerDuty());
        var id = await Rule(PerService, "0s", issues, pager);
        await Errors("api", 4);
        await Errors("web", 5);
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(d.Path.EndsWith("/issues", StringComparison.Ordinal) ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.BadRequest);

        await Runner.EvaluateAsync(id, T0, Ct);

        Assert.Equal(1, _receiver.Deliveries.Count(d => d.Path.EndsWith("/issues", StringComparison.Ordinal)));
        Assert.Equal(1, _receiver.Deliveries.Count(d => d.Path == "/v2/enqueue"));
        var details = (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct)).EnumerateArray()
            .Select(h => h.GetProperty("detail").GetString()!).ToArray();
        Assert.Contains(details, d => d.Contains(AlertEvaluator.SkippedError, StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_issue_is_not_opened_again_after_an_answer_that_may_mean_it_was()
    {
        // A 5xx (or a timeout) may come after the issue was made: not retried, so a test opens at most one.
        var issues = await Channel(GitHub());
        _receiver.Respond(HttpStatusCode.BadGateway);
        var result = await Test(issues);
        Assert.Equal("Issues: HTTP 502: nope 502", result.GetProperty("error").GetString());
        Assert.Single(_receiver.Deliveries);

        // A 429 or 408 says it wasn't: retried.
        _receiver.Respond(HttpStatusCode.TooManyRequests, HttpStatusCode.Created);
        Assert.True((await Test(issues)).GetProperty("delivered").GetBoolean());
        Assert.Equal(3, _receiver.Deliveries.Count);
    }

    [Fact]
    public async Task A_reminder_an_issue_channel_takes_nothing_of_is_recorded_as_the_others_went()
    {
        // The webhook fails the reminder and GitHub has nothing to send: Failed, as for a rule with only the webhook.
        var hook = await Channel(new { name = "Hook", kind = "webhook", url = _receiver.Url + "/hook" });
        var issues = await Channel(GitHub());
        var id = await Rule("select count(*) where @Level = 'Error'", "1m", hook, issues);
        await Errors(null, 4);
        await Runner.EvaluateAsync(id, T0, Ct);

        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(d.Path == "/hook" ? HttpStatusCode.InternalServerError : null);
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);

        var history = await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct);
        Assert.Equal(
            [("reminder", "failed"), ("fired", "sent")],
            history.EnumerateArray().Select(h => (h.GetProperty("kind").GetString(), h.GetProperty("delivery").GetString())));
        Assert.StartsWith("Hook: HTTP 500", history[0].GetProperty("detail").GetString());

        // Nothing went out: the rule still shows the firing as when it was last notified.
        var state = (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");
        Assert.Equal(T0, state.GetProperty("lastNotifiedAt").GetDateTimeOffset());

        // Once the webhook takes it again, a reminder is sent (and shown).
        _receiver.OnDelivery = null;
        await Runner.EvaluateAsync(id, T0.AddMinutes(4), Ct);
        Assert.Equal(("reminder", "sent"), (await History(id))[0]);
        state = (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");
        Assert.Equal(T0.AddMinutes(4), state.GetProperty("lastNotifiedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task A_reminder_to_issue_channels_alone_leaves_when_the_rule_was_last_notified()
    {
        var issues = await Channel(GitHub());
        var id = await Rule("select count(*) where @Level = 'Error'", "1m", issues);
        await Errors(null, 4);
        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);

        var state = (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");
        Assert.Equal(T0, state.GetProperty("lastNotifiedAt").GetDateTimeOffset());

        // Reminders are still scheduled from the channel's own last one: one per SuppressFor, not one per evaluation.
        await Runner.EvaluateAsync(id, T0.AddMinutes(2.5), Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(4), Ct);
        Assert.Equal(["reminder", "reminder", "fired"], (await History(id)).Select(h => h.Kind));
    }

    [Fact]
    public async Task An_issue_channel_retries_a_connection_that_never_opened()
    {
        // TLS that never completes, so the body never goes out: every attempt is retried, whichever timeout (connecting's,
        // a little shorter, or the attempt's) a busy machine gets to first.
        await using var server = TellTailFactory.With(new Dictionary<string, string>(AlertTests.Settings()) { ["Alerts:Webhook:Timeout"] = "00:00:01" });
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var open = new List<System.Net.Sockets.TcpClient>();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var connection = await listener.AcceptTcpClientAsync(Ct);
                lock (open)
                {
                    open.Add(connection);
                }
            }
        }, Ct);

        try
        {
            var client = server.CreateAuthenticatedClient();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var created = await client.PostAsJsonAsync(
                "/api/alerts/channels", new { name = "Issues", kind = "github", url = $"https://127.0.0.1:{port}/api/v3", token = "t", project = "acme/app" }, Ct);
            var channel = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
            var result = await (await client.PostAsync($"/api/alerts/channels/{channel}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);

            // The attempts the channel made, as it reports them (connections aren't attempts: the handler lets a
            // connection attempt run on after the request waiting for it gives up, and the next request may wait for it).
            Assert.False(result.GetProperty("delivered").GetBoolean());
            Assert.Equal("Issues: No response within 1s. (after 3 attempts)", result.GetProperty("error").GetString());
        }
        finally
        {
            lock (open)
            {
                open.ForEach(c => c.Dispose());
            }
        }
    }

    [Fact]
    public async Task An_issue_channel_does_not_retry_a_timeout_once_the_request_went_out()
    {
        // GitHub took the request and may open the issue, but answers too late: not retried, so a test opens at most one.
        await using var server = TellTailFactory.With(new Dictionary<string, string>(AlertTests.Settings()) { ["Alerts:Webhook:Timeout"] = "00:00:02" });
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<HttpStatusCode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _receiver.OnDelivery = _ =>
        {
            arrived.TrySetResult();
            return answer.Task;
        };
        try
        {
            var client = server.CreateAuthenticatedClient();
            var channel = (await (await client.PostAsJsonAsync("/api/alerts/channels", GitHub(), Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct))
                .GetProperty("id").GetInt32();
            var result = await (await client.PostAsync($"/api/alerts/channels/{channel}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);

            Assert.False(result.GetProperty("delivered").GetBoolean());
            Assert.Equal("Issues: No response within 2s.", result.GetProperty("error").GetString());
            await arrived.Task.WaitAsync(Ct);
            Assert.Single(_receiver.Deliveries);
        }
        finally
        {
            answer.TrySetResult(null);
        }
    }

    [Fact]
    public async Task A_new_Opsgenie_key_is_a_new_receiver()
    {
        var genie = await Channel(Opsgenie());
        var id = await Rule("select count(*) where @Level = 'Error'", "1h", genie);
        await Errors(null, 4);
        await Runner.EvaluateAsync(id, T0, Ct);
        Assert.Single(_receiver.Deliveries);

        // Another key may be another team's integration: it hasn't heard of the firing, so it gets it now.
        (await _client.PutAsJsonAsync($"/api/alerts/channels/{genie}", new { name = "Genie", kind = "opsgenie", url = _receiver.Url, token = "other-key", severity = "p2" }, Ct))
            .EnsureSuccessStatusCode();
        await Errors(null, 4, T0.AddMinutes(1));
        await Runner.EvaluateAsync(id, T0.AddMinutes(1), Ct);
        Assert.Equal(["GenieKey genie-key", "GenieKey other-key"], _receiver.Deliveries.Select(d => d.Headers["Authorization"]));
    }

    [Fact]
    public async Task Jira_signs_in_and_fills_in_the_templates()
    {
        var jira = await Channel(new
        {
            name = "Jira",
            kind = "jira",
            url = _receiver.Url + "/",
            project = "ops",
            username = "bot@example.com",
            token = "jira-api-token",
            labels = "alerts",
            titleTemplate = "{{status}} — {{rule.name}}",
            bodyTemplate = "Rule {{rule.name}} [{{status}}]\nGroup: {{group.name}}\n{{ link }}",
        });

        var result = await Test(jira);
        Assert.True(result.GetProperty("delivered").GetBoolean(), result.ToString());
        var issue = Assert.Single(_receiver.Deliveries);
        Assert.Equal("/rest/api/2/issue", issue.Path);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("bot@example.com:jira-api-token")), issue.Headers["Authorization"]);
        var fields = issue.Json.GetProperty("fields");
        Assert.Equal(("OPS", "Task"), (fields.GetProperty("project").GetProperty("key").GetString(), fields.GetProperty("issuetype").GetProperty("name").GetString()));
        Assert.Equal("Test — Test from TellTail", fields.GetProperty("summary").GetString());

        // Literal text stays as typed; values are escaped; the empty group's line is left out.
        Assert.StartsWith("Rule Test from TellTail [Test]\nhttps://logs.example.com/events?", fields.GetProperty("description").GetString());
        Assert.Equal(["alerts"], fields.GetProperty("labels").EnumerateArray().Select(l => l.GetString()));

        // Without a username, the token is a bearer personal access token; null keeps it.
        (await _client.PutAsJsonAsync($"/api/alerts/channels/{jira}", new { name = "Jira", kind = "jira", url = _receiver.Url, project = "OPS" }, Ct)).EnsureSuccessStatusCode();
        await Test(jira);
        Assert.Equal("Bearer jira-api-token", _receiver.Deliveries.Last().Headers["Authorization"]);
    }

    [Fact]
    public async Task Tests_retry_server_errors_and_paging_tests_resolve_what_they_open()
    {
        var pager = await Channel(PagerDuty());
        _receiver.Respond(HttpStatusCode.BadGateway, HttpStatusCode.Accepted, HttpStatusCode.Accepted);
        var result = await Test(pager);
        Assert.True(result.GetProperty("delivered").GetBoolean());
        var deliveries = _receiver.Deliveries.ToArray();
        Assert.Equal(["trigger", "trigger", "resolve"], deliveries.Select(d => d.Json.GetProperty("event_action").GetString()));
        Assert.Single(deliveries.Select(d => d.Json.GetProperty("dedup_key").GetString()).Distinct());
        Assert.StartsWith("telltail-test-", deliveries[0].Json.GetProperty("dedup_key").GetString());
        Assert.Equal("[TEST] Test from TellTail: test notification from TellTail", deliveries[0].Json.GetProperty("payload").GetProperty("summary").GetString());

        var genie = await Channel(Opsgenie());
        await Test(genie);
        var opened = _receiver.Deliveries.Skip(3).ToArray();
        Assert.Equal(["/v2/alerts", $"/v2/alerts/{opened[0].Json.GetProperty("alias").GetString()}/close"], opened.Select(d => d.Path));

        // A refusal isn't retried, and says why.
        var issues = await Channel(GitHub());
        _receiver.Respond(HttpStatusCode.UnprocessableEntity);
        var rejected = await Test(issues);
        Assert.Equal("Issues: HTTP 422: nope 422", rejected.GetProperty("error").GetString());
        Assert.Equal(6, _receiver.Deliveries.Count);
    }

    [Fact]
    public void Templates_fill_in_values_without_reading_them_as_placeholders()
    {
        var rule = new AlertRule { Id = 7, Title = "Errors {{rule.id}}", Query = "", Operator = AlertOperator.GreaterThan, Threshold = 3, Window = TimeSpan.FromMinutes(1) };
        var group = AlertGroupKey.From([("@Service", JsonSerializer.SerializeToElement("[~admin] {{value}}"))]);
        var message = AlertMessage.From(new AlertNotification(AlertNotificationKind.Firing, rule, 4, T0, T0, Group: group), null);

        Assert.Equal(
            "Errors {{rule.id}} — @Service = [~admin] {{value}} / 7 / 4\nthreshold 3",
            AlertTemplate.Render("{{ title }} / {{rule.id}} / {{value}}\nLink: {{link}}\nthreshold {{threshold}}\n\n", message));
        Assert.Equal("@Service = \\[\\~admin\\] \\{\\{value\\}\\}", AlertTemplate.Render("{{group.name}}", message, JiraNotifier.Escape));
        Assert.Equal("a\\​\\[", JiraNotifier.Escape("value", "a\\["));
        Assert.Equal("https://x/?a=[1]", JiraNotifier.Escape("link", "https://x/?a=[1]"));
        Assert.Equal("\\!x.png\\! \\|a\\|b\\| \\*bold\\* \\_em\\_ \\-del\\- \\+ins\\+ \\^sup\\^ \\~sub\\~ \\?\\?cite\\?\\? \\# x",
            JiraNotifier.Escape("value", "!x.png! |a|b| *bold* _em_ -del- +ins+ ^sup^ ~sub~ ??cite?? # x"));
    }

    [Fact]
    public void GitHub_values_show_as_typed()
    {
        // Links, images, HTML, entities, emphasis and mentions stay text.
        Assert.Equal(
            "\\[text\\]\\(https://evil\\) \\!\\[\\]\\(x\\) \\<b\\> \\&amp; \\*a\\* \\_b\\_ \\~c\\~ \\`d\\` \\# \\| \\$e\\$ \\\\ @​team",
            GitHubIssueNotifier.Escape("value", "[text](https://evil) ![](x) <b> &amp; *a* _b_ ~c~ `d` # | $e$ \\ @team"));
        Assert.Equal("\\- a\n1\\. b\n\\=\\=\\=", GitHubIssueNotifier.Escape("group.name", "- a\n1. b\n==="));
        Assert.Equal("https://x/?a=[1]", GitHubIssueNotifier.Escape("link", "https://x/?a=[1]"));

        // The query: a code span longer than any run of backticks in it, on one line, exactly as written.
        Assert.Equal("`select count(*) where @Level = 'x'`", GitHubIssueNotifier.Escape("rule.query", "select count(*) where @Level = 'x'"));
        Assert.Equal("``a ` b``", GitHubIssueNotifier.Escape("rule.query", "a ` b"));
        Assert.Equal("``` ``a`` ```", GitHubIssueNotifier.Escape("rule.query", "``a``"));
        Assert.Equal("`a b`", GitHubIssueNotifier.Escape("rule.query", "a\nb"));
    }

    [Fact]
    public void Plain_http_goes_only_to_the_servers_own_network()
    {
        foreach (var local in new[] { "127.0.0.1", "::1", "10.1.2.3", "172.16.0.1", "172.31.255.255", "192.168.1.1", "fd00::1", "fc00::1", "::ffff:10.0.0.1" })
        {
            Assert.True(OutboundAddressPolicy.IsLocalNetwork(IPAddress.Parse(local)), local);
        }

        // Not shared address space (carrier NAT), nor an IPv4 address inside a 6to4, NAT64 or IPv4-compatible address.
        foreach (var remote in new[] { "100.64.0.1", "172.32.0.1", "8.8.8.8", "2002:a00:1::1", "64:ff9b::a00:1", "::a00:1", "2001:db8::1" })
        {
            Assert.False(OutboundAddressPolicy.IsLocalNetwork(IPAddress.Parse(remote)), remote);
        }
    }

    [Fact]
    public void A_body_too_long_is_cut_in_its_values_not_inside_an_escape()
    {
        var rule = new AlertRule
        {
            Id = 7,
            Title = string.Concat(Enumerable.Repeat("[x]\\", 50)),
            Query = string.Concat(Enumerable.Repeat("a`b ", 50)),
            Operator = AlertOperator.GreaterThan,
            Threshold = 3,
            Window = TimeSpan.FromMinutes(1),
        };
        var message = AlertMessage.From(new AlertNotification(AlertNotificationKind.Firing, rule, 4, T0, T0), null);

        // GitHub: the query stays a closed code span, the title's escapes whole (a cut value, then escaped).
        var github = AlertTemplate.Render("{{rule.query}}\n{{rule.name}}", message, GitHubIssueNotifier.Escape, 100);
        Assert.True(github.Length <= 100, github);
        var lines = github.Split('\n');
        Assert.Matches("^``[^`]+(`[^`]+)*…``$", lines[0]);
        Assert.Matches(@"^(\\\[x\\\]\\\\)+(\\\[|\\\[x|\\\[x\\\]|\\\[x\\\]\\\\)?…$", lines[1]);

        // Jira: no backslash left at the end to escape what follows.
        var jira = AlertTemplate.Render("{{rule.name}}", message, JiraNotifier.Escape, 31);
        Assert.True(jira.Length <= 31, jira);
        Assert.Matches(@"^(\\\[x\\\]\\​)+(\\\[|\\\[x|\\\[x\\\]|\\\[x\\\]\\​)?…$", jira);

        // Short enough: as it is.
        Assert.Equal("`a`", AlertTemplate.Render("{{rule.query}}", AlertMessage.From(new AlertNotification(AlertNotificationKind.Firing, new AlertRule { Query = "a", Title = "t" }, 4, T0, T0), null), GitHubIssueNotifier.Escape, 100));
    }

    [Fact]
    public void Connecting_may_take_a_little_less_than_the_attempt()
    {
        Assert.Equal(TimeSpan.FromSeconds(9), AlertHttpSender.ConnectTimeout(TimeSpan.FromSeconds(10)));
        Assert.Equal(TimeSpan.FromMilliseconds(450), AlertHttpSender.ConnectTimeout(TimeSpan.FromMilliseconds(500)));
        Assert.Equal(Timeout.InfiniteTimeSpan, AlertHttpSender.ConnectTimeout(Timeout.InfiniteTimeSpan));
    }

    [Fact]
    public void Opsgenie_details_fit_its_limit_together()
    {
        var details = OpsgenieNotifier.Details([("status", "Firing"), ("rule", new string('r', 6000)), ("group", new string('g', 5000)), ("ruleId", "7")]);
        var total = details.Sum(d => d.Key.Length + d.Value!.GetValue<string>().Length);
        Assert.Equal(OpsgenieNotifier.MaxDetailsLength, total);
        Assert.Equal(("Firing", "7"), (details["status"]!.GetValue<string>(), details["ruleId"]!.GetValue<string>()));
        Assert.EndsWith("…", details["rule"]!.GetValue<string>());

        var small = OpsgenieNotifier.Details([("status", "Firing")]);
        Assert.Equal("Firing", small["status"]!.GetValue<string>());
        Assert.Null(AlertTemplate.Validate("{{ status }}: {{rule.name}} {single} }} {{"));
        Assert.Equal("ab…", AlertTemplate.Truncate("abcdef", 3));
    }
}
