using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using DotNet.Testcontainers.Builders;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>One Postgres container per test class; each test gets its own database. Unavailable without Docker.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;

    public bool Available => _container is not null;

    public async ValueTask InitializeAsync()
    {
        try
        {
            var container = new PostgreSqlBuilder("postgres:17-alpine").Build();
            await container.StartAsync();
            _container = container;
        }
        catch (DockerUnavailableException)
        {
        }
    }

    /// <summary>A connection string for a new, not yet created database (EF migrations create it).</summary>
    public string NewDatabase() =>
        new NpgsqlConnectionStringBuilder(_container!.GetConnectionString()) { Database = $"telltail_{Guid.NewGuid():N}" }.ToString();

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}

/// <summary><c>Metadata:Provider=Postgres</c> and <c>telltail migrate metadata --to postgres</c>.</summary>
public sealed class PostgresMetadataTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly JsonSerializerOptions DumpOptions = new() { Converters = { new UtcConverter() } };

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        NpgsqlConnection.ClearAllPools();
        Directory.Delete(_dataPath, recursive: true);
    }

    [Fact]
    public void Both_migration_sets_match_the_model()
    {
        using var sqlite = Sqlite(":memory:");
        using var pg = Postgres("Host=localhost;Database=unused");

        const string hint = "migrations are behind the model: add a migration for both providers (CLAUDE.md, 'New metadata migration')";
        Assert.False(sqlite.Database.HasPendingModelChanges(), $"SQLite {hint}");
        Assert.False(pg.Database.HasPendingModelChanges(), $"Postgres {hint}");
    }

    [Theory]
    [InlineData("migrate")]
    [InlineData("migrate Host=x;Password=hunter2")]
    [InlineData("migrate metadata --to postgres --connection Host=x --hunter2")]
    [InlineData("migrate events --to postgres --connection Host=x")]
    [InlineData("migrate metadata --connection Host=x")]
    [InlineData("migrate metadata --to mysql --connection Host=x")]
    [InlineData("migrate metadata --to postgres")]
    [InlineData("migrate metadata --to postgres --connection Host=x --bogus hunter2")]
    [InlineData("migrate metadata --to postgres --connection Host=x;Password=hunter2;Nonsense=1")]
    public async Task Migrate_rejects_bad_arguments_without_echoing_secrets(string commandLine)
    {
        var (code, output) = await RunMigrate(commandLine.Split(' '));

        Assert.Equal(2, code);
        Assert.DoesNotContain("hunter2", output);
    }

    [Fact]
    public async Task Migrate_refuses_a_target_whose_only_metadata_is_a_changed_seed_row()
    {
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            server.CreateAuthenticatedClient();
        }

        SqliteConnection.ClearAllPools();
        var connection = NewDatabase();

        // A server that ran on the target saved a retention policy and nothing else: same row count as the seed.
        await using (var target = Postgres(connection))
        {
            await target.Database.MigrateAsync(Ct);
            var retention = await target.RetentionSettings.SingleAsync(Ct);
            retention.EventsDays = 14;
            await target.SaveChangesAsync(Ct);
        }

        var (code, output) = await RunMigrate(["migrate", "metadata", "--to", "postgres", "--connection", connection]);

        Assert.Equal(1, code);
        Assert.Contains("RetentionSettings", output);
        Assert.Contains("--overwrite", output);
        await using (var target = Postgres(connection))
        {
            Assert.Equal(14, (await target.RetentionSettings.SingleAsync(Ct)).EventsDays);
        }

        // An untouched seed row is not data: a freshly migrated target is still accepted.
        var fresh = NewDatabase();
        await using (var target = Postgres(fresh))
        {
            await target.Database.MigrateAsync(Ct);
        }

        (code, output) = await RunMigrate(["migrate", "metadata", "--to", "postgres", "--connection", fresh]);
        Assert.True(code == 0, output);
    }

    [Fact]
    public async Task Migrate_names_values_too_long_for_postgres_and_changes_nothing()
    {
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            server.CreateAuthenticatedClient();

            // A user saved before user names were capped (SQLite doesn't enforce the column's length).
            using var scope = server.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<TellTailUser>>();
            Assert.True((await users.CreateAsync(new TellTailUser(new string('x', TellTailUser.MaxUserNameLength + 1)), TellTailFactory.AdminPassword)).Succeeded);
        }

        SqliteConnection.ClearAllPools();
        var connection = NewDatabase();

        var (code, output) = await RunMigrate(["migrate", "metadata", "--to", "postgres", "--connection", connection]);

        Assert.Equal(1, code);
        Assert.Contains("AspNetUsers.UserName value over 256 characters", output);
        Assert.Contains("AspNetUsers.NormalizedUserName value over 256 characters", output);
        await using var target = Postgres(connection);
        Assert.False(await target.Database.CanConnectAsync(Ct));
    }

    [Fact]
    public async Task Migrate_refuses_a_data_folder_without_metadata()
    {
        var (code, output) = await RunMigrate(["migrate", "metadata", "--to", "postgres", "--connection", "Host=localhost;Database=x"]);

        Assert.Equal(1, code);
        Assert.Contains("No metadata database", output);
    }

    [Fact]
    public async Task A_dashboard_saved_by_another_request_mid_save_is_a_conflict_on_postgres()
    {
        var connection = NewDatabase();
        var race = new RaceOnSave("Dashboards");
        await using var server = TellTailFactory.WithDataPath(
            _dataPath, PostgresSettings(connection), services: services => services.ConfigureDbContext<PostgresMetadataDbContext>(o => o.AddInterceptors(race)));
        var admin = server.CreateAuthenticatedClient();
        var id = await CreateDashboard(admin, "Ops");
        var version = (await admin.GetFromJsonAsync<JsonElement>($"/api/dashboards/{id}", Ct)).GetProperty("version").GetInt32();
        object Edit(string title) => new
        {
            title,
            panels = new[] { new { title = "Errors", query = "select count(*)", visualization = "value", width = 3, height = 1 } },
            version,
        };

        // Another request commits a save after this one read the dashboard (READ COMMITTED: nothing held it back).
        race.Arm(connection, db => db.Dashboards.Where(d => d.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.Title, "Theirs").SetProperty(d => d.Version, d => d.Version + 1), Ct));
        var response = await admin.PutAsJsonAsync($"/api/dashboards/{id}", Edit("Mine"), Ct);

        Assert.Equal(1, race.Changed);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var saved = await admin.GetFromJsonAsync<JsonElement>($"/api/dashboards/{id}", Ct);
        Assert.Equal(("Theirs", version + 1), (saved.GetProperty("title").GetString(), saved.GetProperty("version").GetInt32()));
        var audit = await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=dashboard.update", Ct);
        Assert.Empty(audit.GetProperty("entries").EnumerateArray());
    }

    [Fact]
    public async Task An_alert_rule_whose_channel_is_deleted_mid_save_is_a_conflict_on_postgres()
    {
        var connection = NewDatabase();
        var race = new RaceOnSave("AlertRuleChannels");
        await using var server = TellTailFactory.WithDataPath(
            _dataPath, PostgresSettings(connection), services: services => services.ConfigureDbContext<PostgresMetadataDbContext>(o => o.AddInterceptors(race)));
        var admin = server.CreateAuthenticatedClient();
        var channel = await admin.PostAsJsonAsync("/api/alerts/channels", new { name = "Hook", kind = "webhook", url = "https://example.com/hook" }, Ct);
        var channelId = (await channel.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        // The insert fails on the foreign key; the request's transaction must still answer the "which channel" query.
        race.Arm(connection, db => db.NotificationChannels.Where(c => c.Id == channelId).ExecuteDeleteAsync(Ct));
        var response = await admin.PostAsJsonAsync("/api/alerts", Alert(channelId), Ct);

        Assert.Equal(1, race.Changed);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("A chosen channel no longer exists; reload and choose again.", problem.GetProperty("errors").GetProperty("channelIds")[0].GetString());
        Assert.Empty((await admin.GetFromJsonAsync<JsonElement>("/api/alerts", Ct)).EnumerateArray());
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/alerts", Alert(), Ct)).StatusCode);
    }

    [Fact]
    public async Task Server_keeps_its_metadata_in_postgres()
    {
        var settings = PostgresSettings(NewDatabase());
        string token;
        int dashboardId;
        await using (var server = TellTailFactory.WithDataPath(_dataPath, settings, requireApiKey: true))
        {
            var admin = server.CreateAuthenticatedClient();
            using (var scope = server.Services.CreateScope())
            {
                Assert.IsType<PostgresMetadataDbContext>(scope.ServiceProvider.GetRequiredService<MetadataDbContext>());
            }

            Assert.False(File.Exists(Path.Combine(_dataPath, SqliteMetadataDbContext.FileName)));
            token = await CreateApiKey(admin);
            await Ingest(server.CreateClient(), token);
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/alerts", Alert(), Ct)).StatusCode);
            dashboardId = await CreateDashboard(admin, "Ops");

            // timestamptz takes only UTC: a range with another offset must still work.
            var audit = await admin.GetAsync($"/api/audit?from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-1).ToOffset(TimeSpan.FromHours(10)).ToString("O"))}", Ct);
            Assert.Equal(HttpStatusCode.OK, audit.StatusCode);
            Assert.NotEmpty((await audit.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("entries").EnumerateArray());
        }

        await using (var server = TellTailFactory.WithDataPath(_dataPath, settings, requireApiKey: true))
        {
            var admin = server.CreateAuthenticatedClient();
            await Ingest(server.CreateClient(), token);
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/dashboards/{dashboardId}", Ct)).StatusCode);
            Assert.Single((await admin.GetFromJsonAsync<JsonElement>("/api/alerts", Ct)).EnumerateArray());
        }
    }

    [Fact]
    public async Task Migrate_copies_every_metadata_table_into_postgres()
    {
        string token;
        int dashboardId;
        int checkId;
        DateTimeOffset checkRunAt;
        await using (var server = TellTailFactory.WithDataPath(_dataPath, requireApiKey: true))
        {
            var admin = server.CreateAuthenticatedClient();
            server.CreateAuthenticatedClient(Role.Viewer);
            token = await CreateApiKey(admin);
            (await admin.PutAsJsonAsync("/api/retention", new { eventsDays = 30, auditDays = 90 }, Ct)).EnsureSuccessStatusCode();
            (await admin.PutAsJsonAsync("/api/ingest-filters", new { filters = new[] { new { filter = "Noise = true", mode = "drop" } } }, Ct)).EnsureSuccessStatusCode();
            var forwardTo = new { name = "Central", kind = "clef", url = "https://central.example.com/ingest/clef", apiKey = "forward-key", filter = "@Level = 'Error'", enabled = false };
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/forwarding/outputs", forwardTo, Ct)).StatusCode);
            // A plugin instance (the webhook plugin built with the tests, installed in the data folder) and an output using it.
            CopyFolder(Path.Combine(AppContext.BaseDirectory, "TestPlugins", "webhook"), Path.Combine(_dataPath, "plugins", "webhook"));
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
            dashboardId = await CreateDashboard(admin, "Ops");
            var signal = await admin.PostAsJsonAsync("/api/signals", new { title = "Errors", filter = "@Level = 'Error'" }, Ct);
            Assert.Equal(HttpStatusCode.Created, signal.StatusCode);
            var signalId = (await signal.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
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
            await Ingest(server.CreateClient(), token);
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
                LastSeenAt = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.FromHours(2)),
                FiringSince = new DateTimeOffset(2026, 12, 1, 11, 59, 0, TimeSpan.FromHours(2)),
                FiringNotified = true,
                Muted = true,
                Channels = [new AlertGroupChannel { ChannelId = channelId, Revision = 7, FiringNotified = true, LastNotifiedAt = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero) }],
            });
            db.DataProtectionKeys.Add(new DataProtectionKey { FriendlyName = "key-1", Xml = "<key id=\"1\" />" });
            await db.SaveChangesAsync(Ct);
        }

        SqliteConnection.ClearAllPools();
        var connection = NewDatabase();
        var password = new NpgsqlConnectionStringBuilder(connection).Password!;

        // Safe on a new (empty) target.
        var (code, output) = await RunMigrate(["migrate", "metadata", "--to", "postgres", "--connection", connection]);
        Assert.True(code == 0, output);
        Assert.DoesNotContain(password, output);

        var source = await DumpAsync(Sqlite(SqliteMetadataDbContext.ConnectionString(_dataPath)));
        Assert.All(source, table => Assert.True(table.Value.Count > 0, $"{table.Key} has no rows; add one to this test"));
        Assert.Equal(source, await DumpAsync(Postgres(connection)));

        // A target with metadata is refused, unless overwriting.
        (code, output) = await RunMigrate(["migrate", "metadata", "--to", "postgres", "--connection", connection]);
        Assert.Equal(1, code);
        Assert.Contains("--overwrite", output);
        (code, output) = await RunMigrate(["migrate", "metadata", "--to", "postgres", "--connection", connection, "--overwrite"]);
        Assert.True(code == 0, output);
        Assert.Equal(source, await DumpAsync(Postgres(connection)));

        // The server on Postgres sees the copied users, keys, dashboards and audit log, and new ids follow the copied ones.
        await using (var server = TellTailFactory.WithDataPath(_dataPath, PostgresSettings(connection), requireApiKey: true))
        {
            var admin = server.CreateAuthenticatedClient();
            server.CreateAuthenticatedClient(Role.Viewer, "viewer2");
            var viewer = server.CreateClient();
            viewer.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
            (await viewer.PostAsJsonAsync("/api/auth/login", new { userName = "viewer", password = TellTailFactory.AdminPassword }, Ct)).EnsureSuccessStatusCode();
            await Ingest(server.CreateClient(), token);

            Assert.Equal("Ops", (await admin.GetFromJsonAsync<JsonElement>($"/api/dashboards/{dashboardId}", Ct)).GetProperty("title").GetString());
            Assert.Equal(dashboardId + 1, await CreateDashboard(admin, "After"));
            var migratedAlert = Assert.Single((await admin.GetFromJsonAsync<JsonElement>("/api/alerts", Ct)).EnumerateArray());
            Assert.Equal(1, migratedAlert.GetProperty("signalIds").GetArrayLength());
            var migratedGroup = Assert.Single((await admin.GetFromJsonAsync<JsonElement>($"/api/alerts/{migratedAlert.GetProperty("id").GetInt32()}/groups", Ct)).EnumerateArray());
            Assert.Equal(
                (@"@Service = check\u0000out", "check\0out"),
                (migratedGroup.GetProperty("name").GetString(), migratedGroup.GetProperty("values").GetProperty("@Service").GetString()));
            using (var scope = server.Services.CreateScope())
            {
                var stored = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AlertGroups.AsNoTracking().SingleAsync(Ct);
                Assert.Equal(["@Service"], stored.Shortened);
            }

            Assert.Equal("Errors", (await admin.GetFromJsonAsync<JsonElement>("/api/signals", Ct))[0].GetProperty("title").GetString());
            var team = (await admin.GetFromJsonAsync<JsonElement>("/api/workspaces", Ct))[0];
            Assert.Equal(("Team", true, 1, 1), (team.GetProperty("title").GetString(), team.GetProperty("isDefault").GetBoolean(), team.GetProperty("signalIds").GetArrayLength(), team.GetProperty("dashboardIds").GetArrayLength()));
            Assert.Equal("@Level = 'Error'", team.GetProperty("queries")[0].GetProperty("query").GetString());
            var retention = await admin.GetFromJsonAsync<JsonElement>("/api/retention", Ct);
            Assert.Equal(30, retention.GetProperty("eventsDays").GetInt32());
            var audit = await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=apikey&limit=500", Ct);
            Assert.NotEmpty(audit.GetProperty("entries").EnumerateArray());

            // The check's latest result was copied, and a run on Postgres saves a new one (ExecuteUpdate).
            var lastRun = (await admin.GetFromJsonAsync<JsonElement>($"/api/http-checks/{checkId}", Ct)).GetProperty("lastRun");
            Assert.Equal("blocked", lastRun.GetProperty("outcome").GetString());
            AssertSameTime(checkRunAt, lastRun.GetProperty("at").GetDateTimeOffset());
            var ranAt = await RunCheck(admin, checkId);
            lastRun = (await admin.GetFromJsonAsync<JsonElement>($"/api/http-checks/{checkId}", Ct)).GetProperty("lastRun");
            Assert.True(ranAt > checkRunAt);
            Assert.Equal("blocked", lastRun.GetProperty("outcome").GetString());
            AssertSameTime(ranAt, lastRun.GetProperty("at").GetDateTimeOffset());
            Assert.Contains("HttpChecks:AllowLoopback", lastRun.GetProperty("error").GetString(), StringComparison.Ordinal);

            var instance = (await admin.GetFromJsonAsync<JsonElement>("/api/plugins/instances", Ct)).GetProperty("instances")[0];
            Assert.Equal(("Hook plugin", "secret", "Via plugin"), (instance.GetProperty("name").GetString(), instance.GetProperty("secretsSet")[0].GetString(), instance.GetProperty("usedBy").GetProperty("outputs")[0].GetString()));
        }
    }

    private static void CopyFolder(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    /// <summary>Postgres keeps microseconds.</summary>
    private static void AssertSameTime(DateTimeOffset expected, DateTimeOffset actual) =>
        Assert.True((expected - actual).Duration() < TimeSpan.FromMilliseconds(1), $"{expected:O} != {actual:O}");

    /// <summary>Runs the check now; returns when the run started (its result's <c>at</c>).</summary>
    private static async Task<DateTimeOffset> RunCheck(HttpClient admin, int id)
    {
        var response = await admin.PostAsync($"/api/http-checks/{id}/run", null, Ct);
        response.EnsureSuccessStatusCode();
        var run = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("blocked", run.GetProperty("outcome").GetString());
        return run.GetProperty("at").GetDateTimeOffset();
    }

    private string NewDatabase()
    {
        if (!postgres.Available)
        {
            Assert.Skip("Docker is not available.");
        }

        return postgres.NewDatabase();
    }

    private static Dictionary<string, string> PostgresSettings(string connection) => new()
    {
        ["Metadata:Provider"] = "Postgres",
        ["Metadata:ConnectionString"] = connection,
    };

    private async Task<(int Code, string Output)> RunMigrate(string[] args)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:DataPath"] = _dataPath })
            .Build();
        using var output = new StringWriter();
        var code = await MigrateCommand.RunAsync(args, configuration, _dataPath, output, output, Ct);
        return (code, output.ToString());
    }

    private static async Task<string> CreateApiKey(HttpClient admin)
    {
        var response = await admin.PostAsJsonAsync("/api/apikeys", new { title = "app" }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString()!;
    }

    private static async Task Ingest(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/json") { Content = JsonContent.Create(new[] { new { message = "hello" } }) };
        request.Headers.Authorization = new("Bearer", token);
        var response = await client.SendAsync(request, Ct);
        Assert.True(response.IsSuccessStatusCode, $"ingest: {response.StatusCode}");
    }

    private static async Task<int> CreateDashboard(HttpClient admin, string title)
    {
        var response = await admin.PostAsJsonAsync("/api/dashboards", new
        {
            title,
            timeRange = "1h",
            panels = new[] { new { title = "Errors", query = "select count(*) group by time(5m)", visualization = "chart", width = 12, height = 2 } },
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    private static object Alert(params int[] channelIds) => new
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

    private static SqliteMetadataDbContext Sqlite(string connection) =>
        new(new DbContextOptionsBuilder<SqliteMetadataDbContext>().UseSqlite(connection).Options);

    private static PostgresMetadataDbContext Postgres(string connection) =>
        new(new DbContextOptionsBuilder<PostgresMetadataDbContext>().UseNpgsql(connection).Options);

    /// <summary>Every table in the model (owned types inside their owner) as sorted JSON rows, times in UTC to the microsecond.</summary>
    private static async Task<Dictionary<string, List<string>>> DumpAsync(MetadataDbContext db)
    {
        await using (db)
        {
            var dump = new Dictionary<string, List<string>>();
            var load = typeof(PostgresMetadataTests).GetMethod(nameof(RowsAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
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

    /// <summary>Once armed, commits an action on its own connection just before the next save that touches <c>table</c>.</summary>
    internal sealed class RaceOnSave(string table) : SaveChangesInterceptor
    {
        private Func<PostgresMetadataDbContext, Task<int>>? _action;
        private string? _connection;

        /// <summary>Rows the action changed; -1 until it ran.</summary>
        public int Changed { get; private set; } = -1;

        public void Arm(string connection, Func<PostgresMetadataDbContext, Task<int>> action) => (_connection, _action) = (connection, action);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_action is { } action && eventData.Context!.ChangeTracker.Entries()
                .Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted && e.Metadata.GetTableName() == table))
            {
                _action = null;
                await using var other = Postgres(_connection!);
                Changed = await action(other);
            }

            return result;
        }
    }

    private sealed class UtcConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            // Postgres keeps microseconds.
            writer.WriteStringValue(value.UtcDateTime.AddTicks(-(value.Ticks % 10)).ToString("O"));
    }
}
