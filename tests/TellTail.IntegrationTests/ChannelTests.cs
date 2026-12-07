using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Alerts.Chat;
using TellTail.Alerts.Email;
using TellTail.Alerts.Webhooks;
using TellTail.Data;
using TellTail.Data.Alerts;

namespace TellTail.IntegrationTests;

/// <summary>
/// Notification channels: set up once and shared by rules; webhook, Slack, Teams (real local HTTP receiver) and email
/// (real local SMTP receiver) deliveries, retries, golden message formats, and migration of per-rule webhooks.
/// </summary>
public sealed class ChannelTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    // Expected 180, a spread of 20: usually 120 to 240 at N = 3.
    private static readonly TellTail.Alerts.Anomaly.AnomalyBand Band = new(180, 20, 120, 240, 'w');

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly SmtpReceiver _smtp = new();
    private TellTailFactory _server = null!;
    private WebhookReceiver _receiver = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _receiver = await WebhookReceiver.StartAsync();
        var settings = AlertTests.Settings();
        foreach (var (key, value) in _smtp.Settings())
        {
            settings[key] = value;
        }

        settings["Alerts:PublicUrl"] = "https://logs.example.com/";
        _server = TellTailFactory.With(settings);
        _client = _server.CreateAuthenticatedClient();
    }

    public async ValueTask DisposeAsync()
    {
        await _receiver.DisposeAsync();
        await _smtp.DisposeAsync();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    private Task<int> Channel(string name, string kind, string? url = null, string? secret = null, string? recipients = null) =>
        AlertTests.CreateChannel(_client, name, kind, url, secret, recipients);

    private static object Rule(params int[] channelIds) => new
    {
        title = "Errors",
        query = "select count(*) where @Level = 'Error'",
        @operator = ">",
        threshold = 3,
        window = "1m",
        interval = "10s",
        suppressFor = "0s",
        channelIds,
    };

    private async Task<int> CreateRule(params int[] channelIds)
    {
        var response = await _client.PostAsJsonAsync("/api/alerts", Rule(channelIds), Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    private async Task Errors(int count)
    {
        var events = Enumerable.Range(0, count).Select(i => new { timestamp = T0.AddSeconds(-10).AddMilliseconds(i), level = "Error", message = "boom" });
        (await _client.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Channels_are_validated_and_shared_by_rules()
    {
        var bad = await _client.PostAsJsonAsync("/api/alerts/channels", new { name = " ", kind = "pager" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(["kind", "name"], (await bad.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").EnumerateObject().Select(e => e.Name).Order());

        var badEmail = await _client.PostAsJsonAsync("/api/alerts/channels", new { name = "Ops", kind = "email", recipients = "ops@example.com, not an address" }, Ct);
        Assert.Contains("not an address", (await badEmail.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("recipients")[0].GetString());
        var noUrl = await _client.PostAsJsonAsync("/api/alerts/channels", new { name = "Chat", kind = "teams" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noUrl.StatusCode);

        var slack = await Channel("Chat", "slack", _receiver.Url + "/slack");
        var email = await Channel("Ops", "email", recipients: "ops@example.com;\nOn Call <oncall@example.com>, \"Doe, Jane\" <jane@example.com>");
        var first = await CreateRule(slack, email);
        var second = await CreateRule(slack);

        var channels = await _client.GetFromJsonAsync<JsonElement>("/api/alerts/channels", Ct);
        Assert.Equal(
            [("Chat", "slack", new[] { first, second }), ("Ops", "email", new[] { first })],
            channels.EnumerateArray().Select(c => (
                c.GetProperty("name").GetString(), c.GetProperty("kind").GetString(),
                c.GetProperty("ruleIds").EnumerateArray().Select(r => r.GetInt32()).ToArray())).ToList(),
            (a, b) => a.Item1 == b.Item1 && a.Item2 == b.Item2 && a.Item3.SequenceEqual(b.Item3));
        Assert.Equal("ops@example.com, \"On Call\" <oncall@example.com>, \"Doe, Jane\" <jane@example.com>", channels[1].GetProperty("recipients").GetString());

        // One edit reaches every rule that uses the channel.
        (await _client.PutAsJsonAsync($"/api/alerts/channels/{slack}", new { name = "Chat", kind = "slack", url = _receiver.Url + "/moved" }, Ct)).EnsureSuccessStatusCode();
        await _client.PostAsync($"/api/alerts/{second}/test", null, Ct);
        Assert.Equal("/moved", Assert.Single(_receiver.Deliveries).Path);

        // In use: can't be deleted until no rule notifies it.
        var inUse = await _client.DeleteAsync($"/api/alerts/channels/{slack}", Ct);
        Assert.Equal(HttpStatusCode.Conflict, inUse.StatusCode);
        Assert.Contains("Errors", (await inUse.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/alerts/{first}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/alerts/{second}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/alerts/channels/{slack}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync($"/api/alerts/channels/{slack}", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_firing_rule_notifies_email_slack_teams_and_webhook_channels()
    {
        var id = await CreateRule(
            await Channel("Mail", "email", recipients: "ops@example.com, dev@example.com"),
            await Channel("Slack", "slack", _receiver.Url + "/slack"),
            await Channel("Teams", "teams", _receiver.Url + "/teams"),
            await Channel("Hook", "webhook", _receiver.Url + "/hook", secret: "k"));
        await Errors(4);

        await _server.Services.GetRequiredService<AlertRunner>().EvaluateAsync(id, T0, Ct);

        const string Link = "https://logs.example.com/events?filter=%40Level%20%3D%20%27Error%27&from=2026-12-03T11%3A59%3A00Z&to=2026-12-03T12%3A00%3A00Z";
        var byPath = _receiver.Deliveries.ToDictionary(d => d.Path);
        Assert.Equal(["/hook", "/slack", "/teams"], byPath.Keys.Order());

        var slack = byPath["/slack"].Json;
        Assert.Equal("[FIRING] Errors: count(*) = 4 (count(*) &gt; 3 in 1m)", slack.GetProperty("text").GetString());
        Assert.Equal(Link, slack.GetProperty("blocks")[3].GetProperty("elements")[0].GetProperty("url").GetString());

        var card = byPath["/teams"].Json.GetProperty("attachments")[0];
        Assert.Equal("application/vnd.microsoft.card.adaptive", card.GetProperty("contentType").GetString());
        Assert.Equal("Firing: Errors", card.GetProperty("content").GetProperty("body")[0].GetProperty("text").GetString());
        Assert.Equal(Link, card.GetProperty("content").GetProperty("actions")[0].GetProperty("url").GetString());

        var hook = byPath["/hook"];
        Assert.Equal(Link, hook.Json.GetProperty("url").GetString());
        Assert.StartsWith("sha256=", hook.Headers[WebhookNotifier.SignatureHeader]);

        var mail = Assert.Single(_smtp.Messages);
        Assert.Equal("alerts@telltail.test", mail.From);
        Assert.Equal(["ops@example.com", "dev@example.com"], mail.To);
        var mime = mail.Parse();
        Assert.Equal("[FIRING] Errors: count(*) = 4 (count(*) > 3 in 1m)", mime.Subject);
        Assert.Contains("Open events: " + Link, mime.TextBody);
        Assert.Contains($"href=\"{Link.Replace("&", "&amp;")}\"", mime.HtmlBody);

        var history = (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct))[0];
        Assert.Equal(("fired", "sent"), (history.GetProperty("kind").GetString(), history.GetProperty("delivery").GetString()));
    }

    [Fact]
    public async Task Email_retries_temporary_failures_but_not_rejections()
    {
        var email = await Channel("Mail", "email", recipients: "ops@example.com");

        _smtp.RespondToData("451 4.3.0 try again later");
        var retried = await (await _client.PostAsync($"/api/alerts/channels/{email}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(retried.GetProperty("delivered").GetBoolean());
        Assert.Equal("[TEST] Test from TellTail: test notification from TellTail", Assert.Single(_smtp.Messages).Parse().Subject);

        _smtp.RespondToData("550 5.1.1 mailbox unavailable", "250 OK");
        var rejected = await (await _client.PostAsync($"/api/alerts/channels/{email}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.False(rejected.GetProperty("delivered").GetBoolean());
        Assert.Equal("Mail: SMTP 550: 5.1.1 mailbox unavailable", rejected.GetProperty("error").GetString());
        Assert.Single(_smtp.Messages);
    }

    [Fact]
    public async Task Slack_and_teams_deliveries_retry_server_errors()
    {
        var teams = await Channel("Teams", "teams", _receiver.Url + "/teams");
        _receiver.Respond(HttpStatusCode.BadGateway, HttpStatusCode.Accepted);
        var result = await (await _client.PostAsync($"/api/alerts/channels/{teams}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(result.GetProperty("delivered").GetBoolean());
        Assert.Equal(2, _receiver.Deliveries.Count);

        var slack = await Channel("Slack", "slack", _receiver.Url + "/slack");
        _receiver.Respond(HttpStatusCode.NotFound);
        var gone = await (await _client.PostAsync($"/api/alerts/channels/{slack}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("Slack: HTTP 404: nope 404", gone.GetProperty("error").GetString());
        Assert.Equal(3, _receiver.Deliveries.Count);
    }

    [Fact]
    public async Task Email_channels_need_smtp_settings()
    {
        await using var server = TellTailFactory.With(AlertTests.Settings());
        var response = await server.CreateAuthenticatedClient().PostAsJsonAsync(
            "/api/alerts/channels", new { name = "Mail", kind = "email", recipients = "ops@example.com" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Alerts:Email:Host", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("kind")[0].GetString());
    }

    public static TheoryData<string> MessageCases => ["firing", "reminder", "resolved", "test", "group-firing", "group-resolved", "error-groups-firing", "anomaly-firing", "anomaly-group-firing", "anomaly-resolved-without-baseline"];

    /// <summary>Each channel's rendering of a notification, against <c>Golden/alert-{case}.txt</c> (set <c>UPDATE_GOLDEN=1</c> to rewrite).</summary>
    [Theory]
    [MemberData(nameof(MessageCases))]
    public void Messages_match_the_golden_files(string name)
    {
        var rule = new AlertRule
        {
            Id = 7,
            Title = "Checkout <errors> & timeouts",
            Query = name.StartsWith("group-", StringComparison.Ordinal)
                ? "select avg(Elapsed) where Elapsed > 100 group by @Service, Region"
                : "select avg(Elapsed) where @Service = 'checkout' and Elapsed > 100",
            Operator = AlertOperator.GreaterThanOrEqual,
            Threshold = 250,
            Window = TimeSpan.FromMinutes(5),
        };
        if (name == "firing")
        {
            // Narrowed by signals: listed by group (OR) after the ungrouped ones, and carried by the events link.
            rule.Signals =
            [
                new() { Id = 4, Title = "Web", Filter = "@Service = 'web'", Group = "Service" },
                new() { Id = 2, Title = "Slow <calls>", Filter = "Elapsed > 1000" },
                new() { Id = 3, Title = "Api", Filter = "@Service = 'api'", Group = "Service" },
            ];
        }

        if (name == "error-groups-firing")
        {
            // New and regressed groups: listed (titles escaped), past the list a count, the link to the Errors page of the service.
            (rule.Kind, rule.Query, rule.ErrorGroupService, rule.Interval) = (AlertRuleKind.ErrorGroups, "", "checkout", TimeSpan.FromMinutes(1));
        }

        // A group of a grouped rule: named in the title, a fact of its own and the payload; the link narrowed to it.
        if (name.StartsWith("anomaly-", StringComparison.Ordinal))
        {
            // An anomaly rule: what the baseline expected and its usual range, instead of a threshold.
            rule.Condition = AlertConditionKind.Anomaly;
            rule.AnomalySensitivity = 3;
            rule.AnomalyDirection = AnomalyDirection.Above;
            rule.AnomalyMinHistory = TimeSpan.FromDays(7);
            rule.AnomalyMinDeviation = 10;
            rule.Window = TimeSpan.FromHours(1);
            if (name == "anomaly-group-firing")
            {
                rule.Query = "select avg(Elapsed) where Elapsed > 100 group by @Service, Region";
            }
        }

        var group = AlertGroupKey.From([("@Service", JsonSerializer.SerializeToElement("checkout")), ("Region", JsonSerializer.SerializeToElement<string?>(null))]);
        var notification = name switch
        {
            "group-firing" => new AlertNotification(AlertNotificationKind.Firing, rule, 312.5, T0, T0, Group: group),
            "group-resolved" => new AlertNotification(AlertNotificationKind.Resolved, rule, null, T0.AddHours(1), T0, Group: group),
            "anomaly-firing" => new AlertNotification(AlertNotificationKind.Firing, rule, 312.5, T0, T0) { Band = Band },
            "anomaly-group-firing" => new AlertNotification(AlertNotificationKind.Firing, rule, 312.5, T0, T0, Group: group) { Band = Band },

            // Resolved with no baseline to judge it by: not a recovery, and it says why.
            "anomaly-resolved-without-baseline" => new AlertNotification(AlertNotificationKind.Resolved, rule, 90, T0.AddDays(1), T0)
            {
                Reason = "Resolved after 1d without a baseline to judge it by (the rule changed and is being learned again, or the series is no longer learned).",
            },
            "error-groups-firing" => new AlertNotification(AlertNotificationKind.Firing, rule, 3, T0, T0)
            {
                ErrorGroups =
                [
                    new("0123456789abcdef", "System.InvalidOperationException: Order <b>|*1*</b> has no lines", "System.InvalidOperationException", "Orders.OrderService.PlaceAsync", false),
                    new("fedcba9876543210", "PaymentDeclined: card declined", "PaymentDeclined", "POST /pay", true),
                ],
            },
            "firing" => new AlertNotification(AlertNotificationKind.Firing, rule, 312.5, T0, T0),
            "reminder" => new AlertNotification(AlertNotificationKind.Firing, rule, 280, T0.AddMinutes(30), T0, Reminder: true),
            "resolved" => new AlertNotification(AlertNotificationKind.Resolved, rule, null, T0.AddHours(1), T0),
            _ => new AlertNotification(AlertNotificationKind.Test, rule, null, T0, null),
        };
        var message = AlertMessage.From(notification, name == "resolved" ? null : "https://logs.example.com/telltail");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var mime = EmailNotifier.Compose(message, new MimeKit.MailboxAddress("TellTail", "alerts@example.com"), ["ops@example.com"]);
        var actual = new StringBuilder()
            .Append("== slack ==\n").Append(SlackNotifier.Payload(message).ToJsonString(json)).Append('\n')
            .Append("== teams ==\n").Append(TeamsNotifier.Payload(message).ToJsonString(json)).Append('\n')
            .Append("== webhook ==\n").Append(JsonSerializer.Serialize(WebhookNotifier.Payload(message), json)).Append('\n')
            .Append("== email subject ==\n").Append(mime.Subject).Append('\n')
            .Append("== email text ==\n").Append(EmailNotifier.Text(message))
            .Append("== email html ==\n").Append(EmailNotifier.Html(message))
            .Append("== default body template ==\n").Append(AlertTemplate.Render(AlertTemplate.DefaultBody, message)).Append('\n')
            .ToString().ReplaceLineEndings("\n");

        var path = Path.Combine(GoldenDirectory(), $"alert-{name}.txt");
        if (Environment.GetEnvironmentVariable("UPDATE_GOLDEN") == "1")
        {
            File.WriteAllText(path, actual);
        }

        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), actual);
    }

    private static string GoldenDirectory([CallerFilePath] string source = "") => Path.Combine(Path.GetDirectoryName(source)!, "Golden");

    [Fact]
    public async Task Migration_turns_each_rule_webhook_into_a_linked_channel()
    {
        var dataPath = Directory.CreateTempSubdirectory("telltail-migrate-").FullName;
        try
        {
            var options = new DbContextOptionsBuilder<SqliteMetadataDbContext>().UseSqlite(SqliteMetadataDbContext.ConnectionString(dataPath)).Options;
            await using (var db = new SqliteMetadataDbContext(options))
            {
                await db.GetService<IMigrator>().MigrateAsync("20261203041615_AuditLog", Ct);
                await db.Database.ExecuteSqlRawAsync(
                    """
                    INSERT INTO AlertRules (Id, Title, Query, Operator, Threshold, Window, Interval, SuppressFor, Muted, WebhookUrl, WebhookSecret,
                        CreatedAt, UpdatedAt, Status, FiringNotified)
                    VALUES
                        (3, 'Errors', '@Level = ''Error''', 'GreaterThan', 3, '00:01:00', '00:00:10', '00:05:00', 0,
                            'https://hooks.example.com/a?token=x', 's3cret', '2026-12-01 10:00:00+00:00', '2026-12-02 10:00:00+00:00', 'Firing', 1),
                        (5, 'Quiet', '', 'LessThan', 1, '00:05:00', '00:01:00', '00:00:00', 1,
                            NULL, NULL, '2026-12-01 10:00:00+00:00', '2026-12-01 10:00:00+00:00', 'Ok', 0);
                    INSERT INTO AlertHistory (RuleId, At, Kind, Value, Delivery, Detail)
                    VALUES (3, '2026-12-02 10:00:00+00:00', 'Fired', 4, 'Sent', NULL);
                    """,
                    Ct);
            }

            await using (var db = new SqliteMetadataDbContext(options))
            {
                await db.Database.MigrateAsync(Ct);
                var rules = await db.AlertRules.Include(r => r.Channels).OrderBy(r => r.Id).ToListAsync(Ct);
                Assert.Equal([3, 5], rules.Select(r => r.Id));
                var channel = Assert.Single(rules[0].Channels);
                Assert.Equal(
                    ("Errors webhook", ChannelKind.Webhook, "https://hooks.example.com/a?token=x", "s3cret", (string?)null),
                    (channel.Name, channel.Kind, channel.Url, channel.Secret, channel.Recipients));
                Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), channel.CreatedAt);
                Assert.Equal((AlertStatus.Firing, true), (rules[0].Status, rules[0].FiringNotified));
                Assert.Empty(rules[1].Channels);
                Assert.Equal(1, await db.AlertHistory.CountAsync(h => h.RuleId == 3, Ct));

                // New channels don't collide with the migrated ids.
                db.NotificationChannels.Add(new NotificationChannel { Name = "New", Kind = ChannelKind.Slack, Url = "https://hooks.slack.com/x" });
                await db.SaveChangesAsync(Ct);
                Assert.Equal(2, await db.NotificationChannels.CountAsync(Ct));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dataPath, recursive: true);
        }
    }
}
