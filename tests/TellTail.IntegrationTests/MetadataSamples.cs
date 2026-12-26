using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Errors;
using TellTail.Data.Inputs;
using TellTail.Data.Reports;
using TellTail.Data.Rollups;
using TellTail.Data.Users;

namespace TellTail.IntegrationTests;

/// <summary>
/// Metadata in every table of the model (shared by the metadata copy and backup tests), and a dump of it to compare.
/// A new entity needs a row here: the tests fail on an empty table.
/// </summary>
internal static class MetadataSamples
{
    private static readonly JsonSerializerOptions DumpOptions = new() { Converters = { new UtcConverter() } };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <param name="Token">An API key (ingest) the sample created.</param>
    /// <param name="CheckRunAt">When the sample's HTTP check last ran.</param>
    public sealed record Sample(string Token, int DashboardId, int CheckId, DateTimeOffset CheckRunAt);

    /// <summary>
    /// Fills every metadata table through <paramref name="server"/> (whose data folder is <paramref name="dataPath"/>): an
    /// admin and a viewer, keys, settings, outputs, a plugin instance, a check, alerts, dashboards, signals, reports, a workspace,
    /// a pin, query history, a token, and rows nothing in the API creates (external logins, claims, alert history, ...).
    /// </summary>
    public static async Task<Sample> PopulateAsync(TellTailFactory server, string dataPath)
    {
        string token;
        int dashboardId;
        int checkId;
        DateTimeOffset checkRunAt;
        var admin = server.CreateAuthenticatedClient();
        server.CreateAuthenticatedClient(Role.Viewer);
        token = await CreateApiKey(admin);
        // An access policy, on a read key of its own and the admin (whom it never restricts), so policies are copied too.
        var reader = await admin.PostAsJsonAsync("/api/apikeys", new { title = "reports", permissions = new[] { "read" } }, Ct);
        Assert.Equal(HttpStatusCode.Created, reader.StatusCode);
        var readerId = (await reader.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("apiKey").GetProperty("id").GetInt32();
        var adminId = (await admin.GetFromJsonAsync<JsonElement>("/api/users", Ct)).EnumerateArray()
            .Single(u => u.GetProperty("userName").GetString() == TellTailFactory.AdminUserName).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync(
            "/api/access-policies",
            new { name = "Billing only", description = "Reports", filter = "@Service = 'billing'", hiddenAttributes = new[] { "Secret", "@Resource.host.name" }, userIds = new[] { adminId }, apiKeyIds = new[] { readerId } },
            Ct)).StatusCode);
        // With a Windows group listed by name (#403): its SID and the name it was looked up from are copied together.
        await using (var policyScope = server.Services.CreateAsyncScope())
        {
            var policies = policyScope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var policy = await policies.AccessPolicies.SingleAsync(p => p.Name == "Billing only", Ct);
            policy.Groups = ["S-1-5-21-1-2-3-1107", "contractors"];
            policy.GroupNames = new() { ["S-1-5-21-1-2-3-1107"] = @"CORP\Billing" };
            await policies.SaveChangesAsync(Ct);
        }

        // A public (browser) key, so its origins and rate limits are copied too.
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync(
            "/api/apikeys",
            new { title = "web", @public = true, allowedOrigins = new[] { "https://shop.example.com", "https://*.example.org" }, requestsPerMinute = 300, clientRequestsPerMinute = 20 },
            Ct)).StatusCode);
        // Saved twice: the first's limits are noted as what retention may have deleted, and settled by a pass applying the
        // second.
        (await admin.PutAsJsonAsync("/api/retention", new { eventsDays = 60, eventRules = new[] { new { filter = "@Level = 'Debug'", days = 7 } } }, Ct)).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync("/api/retention", new { eventsDays = 30, auditDays = 90 }, Ct)).EnsureSuccessStatusCode();
        Assert.Null((await server.Services.GetRequiredService<TellTail.Server.RetentionRunner>().RunAsync(Ct)).Error);
        (await admin.PutAsJsonAsync("/api/ingest-filters", new { filters = new[] { new { filter = "Noise = true", mode = "drop" } } }, Ct)).EnsureSuccessStatusCode();
        // A lookup table, and a pipeline using it (on events the sample doesn't send, so they are stored as sent).
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync(
            "/api/lookup-tables/teams", new StringContent("service,team\nbilling,payments\n", System.Text.Encoding.UTF8, "text/csv"), Ct)).StatusCode);
        object[] processors =
        [
            new { type = "kv", condition = "@Level = 'Debug'" },
            new { type = "lookup", field = "Service", table = "teams", keyColumn = "service", condition = "@Level = 'Debug'" },
        ];
        (await admin.PutAsJsonAsync("/api/pipelines", new { processors }, Ct)).EnsureSuccessStatusCode();
        var forwardTo = new { name = "Central", kind = "clef", url = "https://central.example.com/ingest/clef", apiKey = "forward-key", filter = "@Level = 'Error'", enabled = false };
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/forwarding/outputs", forwardTo, Ct)).StatusCode);
        // The assistant: on, with a key (write-only) and data sharing.
        (await admin.PutAsJsonAsync(
            "/api/assistant/settings",
            new { enabled = true, provider = "anthropic", baseUrl = "https://models.example.com", model = "claude-opus-5-5", apiKey = "assistant-key", dataSharing = true },
            Ct)).EnsureSuccessStatusCode();
        // A plugin instance (the webhook plugin built with the tests, installed in the data folder) and an output using it.
        CopyFolder(Path.Combine(AppContext.BaseDirectory, "TestPlugins", "webhook"), Path.Combine(dataPath, "plugins", "webhook"));
        var plugin = await admin.PostAsJsonAsync(
            "/api/plugins/instances",
            new { name = "Hook plugin", pluginId = "webhook", enabled = false, settings = new { url = "https://example.com/hook", secret = "plugin-secret" } },
            Ct);
        Assert.Equal(HttpStatusCode.Created, plugin.StatusCode);
        var pluginInstanceId = (await plugin.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        Assert.Equal(
            HttpStatusCode.Created,
            (await admin.PostAsJsonAsync("/api/forwarding/outputs", new { name = "Via plugin", kind = "plugin", pluginInstanceId, enabled = false }, Ct)).StatusCode);
        // localhost is loopback, which checks can't reach here: a run (below) is blocked at once, offline, and saves its result.
        var check = new { name = "Health", url = "http://localhost:9/health", headers = new[] { new { name = "Authorization", value = "Bearer probe" } }, properties = new { team = "ops" }, enabled = false };
        var createdCheck = await admin.PostAsJsonAsync("/api/http-checks", check, Ct);
        Assert.Equal(HttpStatusCode.Created, createdCheck.StatusCode);
        checkId = (await createdCheck.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        // A channel with every setting of the issue kinds (token, project, labels, templates...), so they are copied too.
        var jira = new { name = "Jira", kind = "jira", url = "https://example.atlassian.net", token = "jira-token", project = "OPS", issueType = "Bug", labels = "alerts", username = "bot@example.com", titleTemplate = "{{title}}", bodyTemplate = "{{summary}}" };
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/alerts/channels", jira, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/alerts/channels", new { name = "Pager", kind = "pagerduty", token = "routing-key", severity = "critical" }, Ct)).StatusCode);
        var channel = await admin.PostAsJsonAsync("/api/alerts/channels", new { name = "Hook", kind = "webhook", url = "https://example.com/hook", secret = "s3cret" }, Ct);
        Assert.Equal(HttpStatusCode.Created, channel.StatusCode);
        var channelId = (await channel.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        var alert = await admin.PostAsJsonAsync("/api/alerts", Alert(channelId), Ct);
        Assert.Equal(HttpStatusCode.Created, alert.StatusCode);
        var alertId = (await alert.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        var anomaly = await admin.PostAsJsonAsync(
            "/api/alerts",
            new { title = "Unusual errors", query = "select count(*) where @Level = 'Error' group by @Service", window = "1h", interval = "1m", suppressFor = "5m", channelIds = new[] { channelId }, anomaly = new { sensitivity = 4, direction = "above", minHistory = "3d", minDeviation = 2 } },
            Ct);
        Assert.Equal(HttpStatusCode.Created, anomaly.StatusCode);
        var anomalyId = (await anomaly.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        // An error-group rule: its kind, filters and read cursor.
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync(
            "/api/alerts", new { title = "New errors", kind = "errorGroups", interval = "1m", service = "billing", environment = "prod", channelIds = new[] { channelId } }, Ct)).StatusCode);
        // Before "Ops" (tests delete that one, which a report using it would refuse), so "Ops" keeps the highest id.
        var reportedId = await CreateDashboard(admin, "Reported");
        dashboardId = await CreateDashboard(admin, "Ops");
        var signal = await admin.PostAsJsonAsync("/api/signals", new { title = "Errors", filter = "@Level = 'Error'" }, Ct);
        Assert.Equal(HttpStatusCode.Created, signal.StatusCode);
        var signalId = (await signal.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        Assert.Equal(
            HttpStatusCode.Created,
            (await admin.PostAsJsonAsync("/api/computed-fields", new { name = "user", kind = "regex", source = "@Message", pattern = @"user=(\w+)", description = "Who" }, Ct)).StatusCode);
        Assert.Equal(
            HttpStatusCode.Created,
            (await admin.PostAsJsonAsync("/api/rollups", new { name = "Levels", query = "select count(*), avg(Elapsed) group by @Level", interval = "5m", retainDays = 400, description = "By level" }, Ct)).StatusCode);
        var narrowed = await admin.PutAsJsonAsync(
            $"/api/alerts/{alertId}",
            new { channelIds = new[] { channelId }, signalIds = new[] { signalId }, title = "Errors", query = "@Level = 'Error'", @operator = ">", threshold = 3, window = "1m", interval = "10s", suppressFor = "5m" },
            Ct);
        Assert.Equal(HttpStatusCode.OK, narrowed.StatusCode);
        var workspace = await admin.PostAsJsonAsync(
            "/api/workspaces",
            new
            {
                title = "Team",
                shared = true,
                signalIds = new[] { signalId },
                dashboardIds = new[] { dashboardId },
                queries = new[] { new { title = "Errors", kind = "events", query = "@Level = 'Error'" } },
            },
            Ct);
        Assert.Equal(HttpStatusCode.Created, workspace.StatusCode);
        var workspaceId = (await workspace.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        (await admin.PutAsJsonAsync("/api/workspaces/default", new { workspaceId }, Ct)).EnsureSuccessStatusCode();
        await IngestAsync(server.CreateClient(), token);
        var eventId = (await admin.GetFromJsonAsync<EventPageDto>("/api/events", Ct))!.Events.Single().Id;
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/pins", new { eventId = eventId.ToString(), note = "kept" }, Ct)).StatusCode);
        (await admin.PostAsJsonAsync("/api/query-history", new { kind = "events", query = "@Level = 'Error'" }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/auth/tokens", new { name = "cli", expiresInDays = 30 }, Ct)).StatusCode);

        // After the event searches above: the run stores an event too.
        checkRunAt = await RunCheck(admin, checkId);

        // Rows nothing above creates (external logins, claims, tokens, alert history), so every table has some.
        using var scope = server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var user = await db.Users.SingleAsync(u => u.UserName == TellTailFactory.AdminUserName, Ct);
        db.UserLogins.Add(new IdentityUserLogin<string> { LoginProvider = "oidc", ProviderKey = "sub-1", ProviderDisplayName = "SSO", UserId = user.Id });
        db.UserClaims.Add(new IdentityUserClaim<string> { UserId = user.Id, ClaimType = "team", ClaimValue = "ops" });
        db.UserTokens.Add(new IdentityUserToken<string> { UserId = user.Id, LoginProvider = "oidc", Name = "refresh", Value = "token" });
        db.RoleClaims.Add(new IdentityRoleClaim<string> { RoleId = Role.Id(Role.Admin), ClaimType = "scope", ClaimValue = "all" });
        // A group whose key has a NUL (Postgres refuses it in text): its name has it written out, its values JSON-escaped.
        var group = TellTail.Alerts.AlertGroupKey.From([("@Service", JsonSerializer.SerializeToElement("check\0out"))]);
        db.AlertHistory.Add(new AlertHistoryEntry
        {
            RuleId = alertId,
            At = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.FromHours(2)),
            Kind = AlertHistoryKind.Fired,
            Value = 5,
            Delivery = AlertDelivery.Sent,
            GroupId = group.Id,
            GroupName = group.Name,
        });
        db.AlertGroups.Add(new AlertGroupState
        {
            RuleId = alertId,
            Id = group.Id,
            Name = group.Name,
            Values = group.Values,
            Shortened = ["@Service"],
            Status = AlertStatus.Firing,
            LastValue = 5,
            BandlessSince = new DateTimeOffset(2026, 12, 1, 11, 30, 0, TimeSpan.Zero),
            LastSeenAt = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.FromHours(2)),
            FiringSince = new DateTimeOffset(2026, 12, 1, 11, 59, 0, TimeSpan.FromHours(2)),
            FiringNotified = true,
            Muted = true,
            Channels = [new AlertGroupChannel { ChannelId = channelId, Revision = 7, FiringNotified = true, LastNotifiedAt = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero), ResolveReason = "The baseline learned the new level as normal" }],
        });
        // A learned baseline: a group's, with an hour of the week from weeks, one from days and the rest unknown, learned
        // since a level shift.
        var expected = new double?[BaselineSlots.Count];
        var spread = new double?[BaselineSlots.Count];
        (expected[0], spread[0], expected[1], spread[1]) = (4.5, 1.25, 0, 1);
        var service = TellTail.Alerts.AlertGroupKey.From([("@Service", JsonSerializer.SerializeToElement("api"))]);
        db.AlertBaselines.Add(new AlertBaseline
        {
            RuleId = anomalyId,
            SeriesId = service.Id,
            Name = service.Name,
            Values = service.Values,
            Basis = new string('b', AlertBaseline.BasisLength),
            ComputedAt = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero),
            HistoryFrom = new DateTimeOffset(2026, 11, 3, 9, 0, 0, TimeSpan.Zero),
            LearnedFrom = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero),
            Shortened = true,
            Samples = 672,
            Slots = new BaselineSlots(expected, spread, "wd" + new string('-', BaselineSlots.Count - 2), new DateTimeOffset(2026, 11, 28, 6, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 5, 18, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero)),
        });

        // Late-event marks for the rollups' leader job (2026-12-01 12:00): for every rollup, and one to try again for one.
        var lateHour = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds() / 3600;
        db.RollupLateHours.Add(new RollupLateHour { Hour = lateHour, FromTicks = TimeSpan.FromMinutes(17).Ticks, Queued = 3 });
        db.RollupLateHours.Add(new RollupLateHour { Hour = lateHour, DataKey = Guid.Parse("8d2c47b3-6f1e-4a09-b5d8-3c7e91a0f264") });

        // An error group (the sample ingests no exception), with every status column set.
        db.ErrorGroups.Add(new ErrorGroup
        {
            Fingerprint = "0123456789abcdef",
            Source = ErrorGroupSource.Span,
            Title = "PaymentDeclined: card declined",
            Type = "PaymentDeclined",
            Culprit = "POST /pay",
            FirstSeenAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.FromHours(2)),
            CreatedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 5, TimeSpan.Zero),
            Status = ErrorGroupStatus.Ignored,
            ResolvedAt = new DateTimeOffset(2026, 12, 1, 11, 0, 0, TimeSpan.Zero),
            IgnoredUntil = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
            RegressedAt = new DateTimeOffset(2026, 12, 1, 11, 30, 0, TimeSpan.Zero),
            StatusChangedAt = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero),
            StatusChangedBy = TellTailFactory.AdminUserName,
        });
        // Scheduled reports: a dashboard one sent to a channel, a query one narrowed by a signal. Both off, so the
        // scheduler (on in these servers) leaves them as they are.
        var reportChannel = await db.NotificationChannels.SingleAsync(c => c.Id == channelId, Ct);
        var reportSignal = await db.Signals.SingleAsync(s => s.Id == signalId, Ct);
        db.Reports.Add(new Report
        {
            Title = "Daily ops",
            Kind = ReportKind.Dashboard,
            DashboardId = reportedId,
            Variables = new() { ["service"] = ["api", "web"] },
            Format = ReportFormat.Pdf,
            Cron = "0 8 * * 1-5",
            TimeZone = "Europe/Berlin",
            TimeRange = "previous-day",
            Recipients = "ops@example.com, lead@example.com",
            Channels = [reportChannel],
            OwnerId = user.Id,
            OwnerName = user.UserName,
            CreatedAt = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(1)),
            UpdatedAt = new DateTimeOffset(2026, 12, 1, 9, 5, 0, TimeSpan.Zero),
            Version = 2,
            LastSlot = new DateTimeOffset(2026, 12, 1, 7, 0, 0, TimeSpan.Zero),
            LastRunAt = new DateTimeOffset(2026, 11, 30, 7, 0, 9, TimeSpan.Zero),
            LastStatus = ReportRunStatus.Partial,
            LastError = "Couldn't send to “Hook”: it isn't an email channel any more.",
            Enabled = false,
        });
        db.Reports.Add(new Report
        {
            Title = "Hourly errors",
            Kind = ReportKind.Query,
            Query = "select count(*) group by @Service",
            Signals = [reportSignal],
            Format = ReportFormat.Csv,
            IntervalMinutes = 60,
            TimeRange = "1h",
            Recipients = "ops@example.com",
            Enabled = false,
            CreatedAt = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero),
        });
        db.DataProtectionKeys.Add(new DataProtectionKey { FriendlyName = "key-1", Xml = "<key id=\"1\" />" });
        db.UsedSamlMessages.Add(new UsedSamlMessage { Id = new string('a', UsedSamlMessage.IdLength), ExpiresAt = new DateTimeOffset(2026, 12, 1, 12, 5, 0, TimeSpan.Zero) });
        db.S3Inputs.Add(new S3InputState
        {
            Name = "archive",
            Bucket = "logs",
            Prefix = "app/",
            Endpoint = "http://minio:9000/",
            Since = new DateTimeOffset(2026, 12, 1, 11, 0, 0, TimeSpan.Zero),
            CreatedAt = new DateTimeOffset(2026, 12, 1, 11, 0, 0, TimeSpan.Zero),
        });
        db.S3InputObjects.Add(new S3InputObject
        {
            Input = "archive",
            Key = "app/2026/12/01/part-0001.json.gz",
            ETag = "\"9b2cf535f27731c974343645a3985328\"",
            Lines = 1000,
            Offset = 0,
            Completed = true,
            Unreadable = true,
            Failures = 5,
            Error = "Reading app/2026/12/01/part-0001.json.gz failed: The connection was reset.",
            UpdatedAt = new DateTimeOffset(2026, 12, 1, 11, 30, 0, TimeSpan.Zero),
        });
        await db.SaveChangesAsync(Ct);
        return new Sample(token, dashboardId, checkId, checkRunAt);
    }

    /// <summary>Every table in the model (owned types inside their owner) as sorted JSON rows, times in UTC to the microsecond.</summary>
    public static async Task<Dictionary<string, List<string>>> DumpAsync(MetadataDbContext db)
    {
        await using (db)
        {
            var dump = new Dictionary<string, List<string>>();
            var load = typeof(MetadataSamples).GetMethod(nameof(RowsAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
            foreach (var type in db.GetService<IDesignTimeModel>().Model.GetEntityTypes().Where(t => t.BaseType is null && !t.IsOwned()))
            {
                dump[type.GetTableName()!] = await (Task<List<string>>)load.MakeGenericMethod(type.ClrType).Invoke(null, [db, type])!;
            }

            return dump;
        }
    }

    private static async Task<List<string>> RowsAsync<T>(DbContext db, IEntityType type)
        where T : class
    {
        var rows = await (type.HasSharedClrType ? db.Set<T>(type.Name) : db.Set<T>()).AsNoTracking().ToListAsync(Ct);
        return [.. rows.Select(r => JsonSerializer.Serialize(r, DumpOptions)).Order(StringComparer.Ordinal)];
    }

    public static void CopyFolder(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    /// <summary>Runs the check now; returns when the run started (its result's <c>at</c>).</summary>
    public static async Task<DateTimeOffset> RunCheck(HttpClient admin, int id)
    {
        var response = await admin.PostAsync($"/api/http-checks/{id}/run", null, Ct);
        response.EnsureSuccessStatusCode();
        var run = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("blocked", run.GetProperty("outcome").GetString());
        return run.GetProperty("at").GetDateTimeOffset();
    }

    public static async Task<string> CreateApiKey(HttpClient admin)
    {
        var response = await admin.PostAsJsonAsync("/api/apikeys", new { title = "app" }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        // A pipeline of its own (one that leaves the sample event as sent), so key pipelines are copied too.
        var id = created.GetProperty("apiKey").GetProperty("id").GetInt32();
        var pipeline = new { processors = new object[] { new { type = "set", field = "app", value = 1, condition = "Missing = true" } } };
        (await admin.PutAsJsonAsync($"/api/apikeys/{id}/pipeline", pipeline, Ct)).EnsureSuccessStatusCode();
        return created.GetProperty("token").GetString()!;
    }

    public static async Task IngestAsync(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/json") { Content = JsonContent.Create(new[] { new { message = "hello" } }) };
        request.Headers.Authorization = new("Bearer", token);
        var response = await client.SendAsync(request, Ct);
        Assert.True(response.IsSuccessStatusCode, $"ingest: {response.StatusCode}");
    }

    public static async Task<int> CreateDashboard(HttpClient admin, string title)
    {
        var response = await admin.PostAsJsonAsync("/api/dashboards", new
        {
            title,
            timeRange = "1h",
            // Variables (their own JSON column, with lists inside) are copied with the dashboard.
            variables = new object[]
            {
                new { name = "service", kind = "list", label = "Service", options = new[] { "api", "web" }, multi = true, includeAll = true, @default = new[] { "api" } },
                new { name = "host", kind = "query", query = "select count(*) where @Service in {{service}} group by host" },
            },
            panels = new object[]
            {
                new { title = "Errors", query = "select count(*) where @Service in {{service}} group by time(5m)", visualization = "chart", width = 12, height = 2 },
                // Nested options (a list of thresholds) are copied with the dashboard.
                new
                {
                    title = "Latency", query = "select avg(Elapsed)", visualization = "gauge", width = 4, height = 1,
                    options = new { max = 2000.0, unit = "ms", colors = new[] { "teal" }, thresholds = new[] { new { value = 1000.0, color = "red" } } },
                },
            },
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    public static object Alert(params int[] channelIds) => new
    {
        channelIds,
        title = "Errors",
        query = "@Level = 'Error'",
        @operator = ">",
        threshold = 3,
        window = "1m",
        interval = "10s",
        suppressFor = "5m",
    };

    private sealed class UtcConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        // Postgres keeps microseconds.
        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.UtcDateTime.AddTicks(-(value.Ticks % 10)).ToString("O"));
    }
}
