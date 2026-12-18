using System.Data.Common;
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
using TellTail.Data.Tenants;
using TellTail.Data.Users;
using TellTail.Server;

using static TellTail.IntegrationTests.MetadataSamples;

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

    [Fact]
    public void Both_migration_sets_of_the_tenant_registry_match_its_model()
    {
        using var sqlite = new SqliteTenantRegistryDbContext(SqliteTenantRegistryDbContext.OptionsFor(_dataPath));
        using var pg = new PostgresTenantRegistryDbContext(PostgresTenantRegistryDbContext.OptionsFor("Host=localhost;Database=unused"));

        const string hint = "registry migrations are behind the model: add a migration for both providers (CLAUDE.md, 'New tenant registry migration')";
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
    public async Task A_rollup_name_taken_by_another_request_mid_save_is_refused_on_postgres()
    {
        var connection = NewDatabase();
        var race = new RaceOnSave("Rollups");
        await using var server = TellTailFactory.WithDataPath(
            _dataPath, PostgresSettings(connection), services: services => services.ConfigureDbContext<PostgresMetadataDbContext>(o => o.AddInterceptors(race)));
        var admin = server.CreateAuthenticatedClient();
        async Task<int> Create(string name)
        {
            var created = await admin.PostAsJsonAsync("/api/rollups", new { name, query = "select count(*)", interval = "1h" }, Ct);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            return (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        }

        var mine = await Create("Mine");
        var theirs = await Create("Theirs");
        // Another request takes the name after this one checked it; the unique index refuses the save, and the request's
        // transaction (rolled back to EF Core's savepoint) must still answer whether the name is taken.
        Func<PostgresMetadataDbContext, Task<int>> Rename(string name) => db => db.Rollups.Where(r => r.Id == theirs)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.Name, name).SetProperty(r => r.NormalizedName, name.ToUpperInvariant()), Ct);
        async Task AssertTaken(HttpResponseMessage response, string name)
        {
            Assert.Equal(1, race.Changed);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal($"There's already a rollup called {name} (names ignore case).", problem.GetProperty("errors").GetProperty("name")[0].GetString());
        }

        race.Arm(connection, Rename("Errors"));
        await AssertTaken(await admin.PutAsJsonAsync($"/api/rollups/{mine}", new { name = "errors", query = "select count(*)", interval = "1h" }, Ct), "errors");
        race.Arm(connection, Rename("Warnings"));
        await AssertTaken(await admin.PostAsJsonAsync("/api/rollups", new { name = "warnings", query = "select count(*)", interval = "1h" }, Ct), "warnings");

        var names = (await admin.GetFromJsonAsync<JsonElement>("/api/rollups", Ct)).EnumerateArray().Select(r => r.GetProperty("name").GetString()).ToList();
        Assert.Equal(["Mine", "Warnings"], names);
        var audit = await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=rollup.update", Ct);
        Assert.Empty(audit.GetProperty("entries").EnumerateArray());
    }

    // An hour noted again just as the leader deletes the note it built it from: the new note waits behind the hours noted
    // since, as one saved before or after does, rather than taking the turn of a note already built.
    [Fact]
    public async Task An_hour_noted_again_while_its_note_is_deleted_waits_its_turn_on_postgres()
    {
        var connection = NewDatabase();
        var race = new AfterDelete("RollupLateHours");
        await using var server = TellTailFactory.WithDataPath(
            _dataPath, PostgresSettings(connection), services: services => services.ConfigureDbContext<PostgresMetadataDbContext>(o => o.AddInterceptors(race)));
        var admin = server.CreateAuthenticatedClient();
        var hour = RollupPlanner.AlignDown(DateTimeOffset.UtcNow.AddHours(-5), TimeSpan.FromHours(1));
        async Task IngestAsync(int minute) =>
            (await admin.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = hour.AddMinutes(minute), message = "m" } }, Ct)).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("/api/rollups", new { name = "count", query = "select count(*)", interval = "1h" }, Ct)).EnsureSuccessStatusCode();
        var runner = server.Services.GetRequiredService<RollupRunner>();
        var late = server.Services.GetRequiredService<RollupLateEvents>();
        await IngestAsync(10);
        Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);
        await late.FlushAsync(Ct);
        await IngestAsync(20);

        // The save of that event's note starts once the leader has deleted the first, and waits for the leader's commit.
        Task? saving = null;
        race.Arm(async () =>
        {
            saving = Task.Run(() => late.FlushAsync(Ct), Ct);
            await using var watching = new NpgsqlConnection(connection);
            await watching.OpenAsync(Ct);
            await using var waiting = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", watching);
            while (!saving.IsCompleted && (long)(await waiting.ExecuteScalarAsync(Ct))! == 0)
            {
                await Task.Delay(10, Ct);
            }
        });
        var pass = await runner.RunAsync(cancellationToken: Ct);
        Assert.Equal((1, (string?)null), (pass.LateHours, pass.Error));
        Assert.NotNull(saving);
        await saving;

        await using var db = Postgres(connection);
        Assert.Null((await db.RollupLateHours.AsNoTracking().SingleAsync(Ct)).Queued);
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
    public async Task A_scheduled_report_is_claimed_sent_and_released_on_postgres()
    {
        var mailer = new FakeReportMailer();
        var race = new RaceOnSave("ReportChannels");
        var connection = NewDatabase();
        var settings = new Dictionary<string, string>(PostgresSettings(connection))
        {
            ["Alerts:Enabled"] = "false",
            ["Reports:Enabled"] = "false",
            ["Alerts:Email:Host"] = "127.0.0.1",
            ["Alerts:Email:From"] = "alerts@example.com",
        };
        await using var server = TellTailFactory.WithDataPath(_dataPath, settings, services: services =>
        {
            services.AddSingleton<IReportMailer>(mailer);
            services.ConfigureDbContext<PostgresMetadataDbContext>(o => o.AddInterceptors(race));
        });
        var admin = server.CreateAuthenticatedClient();
        object Report(int[] channels) => new
        {
            title = "Levels",
            kind = "query",
            query = "select count(*) group by @Level",
            format = "csv",
            intervalMinutes = 60,
            timeRange = "24h",
            recipients = "ops@example.com",
            channels,
        };

        // A channel deleted as a report that uses it is saved: an error, not a failure.
        var channel = await AlertTests.CreateChannel(admin, "Ops mail", "email", recipients: "team@example.com");
        race.Arm(connection, db => db.NotificationChannels.Where(c => c.Id == channel).ExecuteDeleteAsync(Ct));
        var gone = await admin.PostAsJsonAsync("/api/reports", Report([channel]), Ct);
        Assert.Equal(1, race.Changed);
        Assert.Equal(HttpStatusCode.BadRequest, gone.StatusCode);
        Assert.Contains("A channel doesn't exist", await gone.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // The claim is compared with what Postgres keeps of its time (microseconds). A tick's time has more.
        var report = (await (await admin.PostAsJsonAsync("/api/reports", Report([]), Ct)).Content.ReadFromJsonAsync<ReportDto>(Ct))!;
        var scheduler = server.Services.GetRequiredService<ReportScheduler>();
        for (var slot = 0; slot < 2; slot++)
        {
            await scheduler.RunDueAsync(report.NextRunAt!.Value.AddSeconds(3).AddTicks(7), Ct);
            Assert.True(mailer.Messages.TryDequeue(out _));
            Assert.Empty(mailer.Messages);
            var next = (await admin.GetFromJsonAsync<ReportDto>($"/api/reports/{report.Id}", Ct))!;
            Assert.Equal("sent", next.LastStatus);
            Assert.False(next.Running);
            Assert.Equal(report.NextRunAt!.Value.AddHours(1), next.NextRunAt);
            report = next;
        }

        // Sent by hand: marked, and unmarked again.
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/reports/{report.Id}/send", null, Ct)).StatusCode);
            Assert.True(mailer.Messages.TryDequeue(out _));
            Assert.False((await admin.GetFromJsonAsync<ReportDto>($"/api/reports/{report.Id}", Ct))!.Running);
        }
    }

    [Fact]
    public async Task What_a_report_picks_up_as_it_is_deleted_stays_on_postgres()
    {
        var race = new RaceOnDelete();
        var settings = new Dictionary<string, string>(PostgresSettings(NewDatabase()))
        {
            ["Alerts:Enabled"] = "false",
            ["Reports:Enabled"] = "false",
            ["Alerts:Email:Host"] = "127.0.0.1",
            ["Alerts:Email:From"] = "alerts@example.com",
        };
        await using var server = TellTailFactory.WithDataPath(
            _dataPath, settings, services: services => services.ConfigureDbContext<PostgresMetadataDbContext>(o => o.AddInterceptors(race)));
        var admin = server.CreateAuthenticatedClient();
        var dashboard = await CreateDashboard(admin, "Ops");
        var signal = (await (await admin.PostAsJsonAsync("/api/signals", new { title = "Errors", filter = "@Level = 'Error'" }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct))
            .GetProperty("id").GetInt32();
        var channel = await AlertTests.CreateChannel(admin, "Ops mail", "email", recipients: "team@example.com");
        async Task SaveAsync(object report) => Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/reports", report, Ct)).StatusCode);

        foreach (var (what, table, path, report) in new (string, string, string, object)[]
        {
            ("dashboard", "Dashboards", $"/api/dashboards/{dashboard}", new { title = "R1", kind = "dashboard", dashboardId = dashboard, format = "pdf", intervalMinutes = 60, timeRange = "1h", recipients = "a@example.com" }),
            ("signal", "Signals", $"/api/signals/{signal}", new { title = "R2", kind = "query", query = "", signals = new[] { signal }, format = "csv", intervalMinutes = 60, timeRange = "1h", recipients = "a@example.com" }),
            ("channel", "NotificationChannels", $"/api/alerts/channels/{channel}", new { title = "R3", kind = "query", query = "", format = "csv", intervalMinutes = 60, timeRange = "1h", channels = new[] { channel } }),
        })
        {
            race.Arm(table, () => SaveAsync(report));
            var response = await admin.DeleteAsync(path, Ct);
            Assert.False(race.Armed);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.StartsWith($"Scheduled reports still use this {what}: ", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString(), StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(what == "dashboard" ? path : path[..path.LastIndexOf('/')], Ct)).StatusCode);
        }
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
            await IngestAsync(server.CreateClient(), token);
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
            await IngestAsync(server.CreateClient(), token);
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/dashboards/{dashboardId}", Ct)).StatusCode);
            Assert.Single((await admin.GetFromJsonAsync<JsonElement>("/api/alerts", Ct)).EnumerateArray());
        }
    }

    [Fact]
    public async Task Migrate_copies_every_metadata_table_into_postgres()
    {
        MetadataSamples.Sample sample;
        await using (var server = TellTailFactory.WithDataPath(_dataPath, NoAlertScheduler, requireApiKey: true))
        {
            sample = await MetadataSamples.PopulateAsync(server, _dataPath);
        }

        var (token, dashboardId, checkId, checkRunAt) = sample;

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
            await IngestAsync(server.CreateClient(), token);

            var dashboard = await admin.GetFromJsonAsync<JsonElement>($"/api/dashboards/{dashboardId}", Ct);
            Assert.Equal("Ops", dashboard.GetProperty("title").GetString());
            // Panel options (nested in the panels' JSON) are copied too.
            var options = dashboard.GetProperty("panels")[1].GetProperty("options");
            Assert.Equal(
                ("gauge", "ms", "teal", "red"),
                (dashboard.GetProperty("panels")[1].GetProperty("visualization").GetString(), options.GetProperty("unit").GetString(),
                    options.GetProperty("colors")[0].GetString(), options.GetProperty("thresholds")[0].GetProperty("color").GetString()));
            // Variables (their own JSON column) are copied too.
            var variables = dashboard.GetProperty("variables");
            Assert.Equal(
                ("service", "api|web", "api", "select count(*) where @Service in {{service}} group by host"),
                (variables[0].GetProperty("name").GetString(), string.Join('|', variables[0].GetProperty("options").EnumerateArray().Select(o => o.GetString())),
                    variables[0].GetProperty("default")[0].GetString(), variables[1].GetProperty("query").GetString()));
            Assert.Equal(dashboardId + 1, await CreateDashboard(admin, "After"));
            var migratedAlerts = (await admin.GetFromJsonAsync<JsonElement>("/api/alerts", Ct)).EnumerateArray().ToList();
            Assert.Equal(3, migratedAlerts.Count);
            var migratedAlert = Assert.Single(migratedAlerts, a => a.GetProperty("title").GetString() == "Errors");
            var anomalyRule = Assert.Single(migratedAlerts, a => a.GetProperty("title").GetString() == "Unusual errors").GetProperty("anomaly");
            Assert.Equal(
                (4.0, "above", "3d", 2.0),
                (anomalyRule.GetProperty("sensitivity").GetDouble(), anomalyRule.GetProperty("direction").GetString(), anomalyRule.GetProperty("minHistory").GetString(), anomalyRule.GetProperty("minDeviation").GetDouble()));
            var errorGroupRule = Assert.Single(migratedAlerts, a => a.GetProperty("title").GetString() == "New errors");
            Assert.Equal(
                ("errorGroups", "billing", "prod"),
                (errorGroupRule.GetProperty("kind").GetString(), errorGroupRule.GetProperty("service").GetString(), errorGroupRule.GetProperty("environment").GetString()));
            Assert.Equal(1, migratedAlert.GetProperty("signalIds").GetArrayLength());
            var migratedGroup = Assert.Single((await admin.GetFromJsonAsync<JsonElement>($"/api/alerts/{migratedAlert.GetProperty("id").GetInt32()}/groups", Ct)).EnumerateArray());
            Assert.Equal(
                (@"@Service = check\u0000out", "check\0out"),
                (migratedGroup.GetProperty("name").GetString(), migratedGroup.GetProperty("values").GetProperty("@Service").GetString()));
            using (var scope = server.Services.CreateScope())
            {
                var stored = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AlertGroups.AsNoTracking().SingleAsync(Ct);
                Assert.Equal(["@Service"], stored.Shortened);
                Assert.Equal("The baseline learned the new level as normal", Assert.Single(stored.Channels).ResolveReason);
                var errorGroupsRule = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AlertRules.AsNoTracking()
                    .SingleAsync(r => r.Title == "New errors", Ct);
                Assert.NotNull(errorGroupsRule.ErrorGroupsCheckedUntil);

                // The anomaly rule's condition and its learned baseline (whose basis isn't the rule's: the API calls it pending).
                var anomalyStored = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AlertRules.AsNoTracking()
                    .SingleAsync(r => r.Title == "Unusual errors", Ct);
                Assert.Equal(
                    (AlertConditionKind.Anomaly, AnomalyDirection.Above, TimeSpan.FromDays(3)),
                    (anomalyStored.Condition, anomalyStored.AnomalyDirection, anomalyStored.AnomalyMinHistory));
                var baseline = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AlertBaselines.AsNoTracking()
                    .SingleAsync(b => b.RuleId == anomalyStored.Id, Ct);
                Assert.Equal((672, true, "wd"), (baseline.Samples, baseline.Shortened, baseline.Slots.Sources[..2]));
                AssertSameTime(new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero), baseline.LearnedFrom);
                AssertSameTime(new DateTimeOffset(2026, 11, 28, 6, 0, 0, TimeSpan.Zero), Assert.NotNull(baseline.Slots.ShiftedAt));
                AssertSameTime(new DateTimeOffset(2026, 11, 5, 18, 0, 0, TimeSpan.Zero), Assert.NotNull(baseline.Slots.StoppedAt));
                AssertSameTime(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero), Assert.NotNull(baseline.Slots.OutageSince));
                Assert.Equal(
                    ((double?)4.5, (double?)1.25, (double?)0, (double?)1, (double?)null),
                    (baseline.Slots.Expected[0], baseline.Slots.Spread[0], baseline.Slots.Expected[1], baseline.Slots.Spread[1], baseline.Slots.Expected[2]));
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

    /// <summary>Postgres keeps microseconds.</summary>
    private static void AssertSameTime(DateTimeOffset expected, DateTimeOffset actual) =>
        Assert.True((expected - actual).Duration() < TimeSpan.FromMilliseconds(1), $"{expected:O} != {actual:O}");

    private string NewDatabase()
    {
        if (!postgres.Available)
        {
            Assert.Skip("Docker is not available.");
        }

        return postgres.NewDatabase();
    }

    /// <summary>
    /// No alert scheduler: an evaluation changes the alert state these tests copy and read back (it drops the group
    /// <see cref="MetadataSamples"/> stores for its ungrouped rule) whenever a tick lands, sooner or later on a slow runner.
    /// </summary>
    private static readonly Dictionary<string, string> NoAlertScheduler = new() { ["Alerts:Enabled"] = "false" };

    private static Dictionary<string, string> PostgresSettings(string connection) => new(NoAlertScheduler)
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

    private static SqliteMetadataDbContext Sqlite(string connection) =>
        new(new DbContextOptionsBuilder<SqliteMetadataDbContext>().UseSqlite(connection).Options);

    private static PostgresMetadataDbContext Postgres(string connection) =>
        new(new DbContextOptionsBuilder<PostgresMetadataDbContext>().UseNpgsql(connection).Options);

    /// <summary>Once armed, runs an action just before the next delete from a table is executed.</summary>
    private sealed class RaceOnDelete : DbCommandInterceptor
    {
        private string _table = "";
        private Func<Task>? _action;

        public bool Armed => _action is not null;

        public void Arm(string table, Func<Task> action) => (_table, _action) = (table, action);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await RunAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await RunAsync(command);
            return result;
        }

        private async Task RunAsync(System.Data.Common.DbCommand command)
        {
            if (_action is { } action && command.CommandText.Contains($"DELETE FROM \"{_table}\"", StringComparison.Ordinal))
            {
                _action = null;
                await action();
            }
        }
    }

    /// <summary>Once armed, runs an action just after the next delete from <c>table</c>, inside its transaction.</summary>
    private sealed class AfterDelete(string table) : DbCommandInterceptor
    {
        private Func<Task>? _action;

        public void Arm(Func<Task> action) => _action = action;

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains($"DELETE FROM \"{table}\"", StringComparison.Ordinal) && Interlocked.Exchange(ref _action, null) is { } action)
            {
                await action();
            }

            return result;
        }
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
}
