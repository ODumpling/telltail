using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TellTail.Data.ApiKeys;
using TellTail.Data.Audit;
using TellTail.Data.Tenants;
using TellTail.Migration.Events;
using TellTail.Server;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>TellTail.Server migrate events|metadata --tenant|--all-tenants</c> and <c>migrate registry</c>: tenants made on the
/// embedded store and SQLite, moved to ClickHouse and Postgres, one at a time while the server runs on its new settings.
/// </summary>
[Collection(NpgsqlPoolsCollection.Name)]
public sealed class TenantMigrationTests(ClusterFixture cluster) : IClassFixture<ClusterFixture>, IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _data = Directory.CreateTempSubdirectory("telltail-tenant-moves-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        NpgsqlConnection.ClearAllPools();
        Directory.Delete(_data, recursive: true);
    }

    /// <summary>Where the server keeps tenants at first: the embedded store and SQLite.</summary>
    private Dictionary<string, string> Before() => Tenancy.Settings(("Storage:DataPath", _data));

    /// <summary>The server's new settings: ClickHouse and, unless <paramref name="metadata"/> is false, Postgres; one node.</summary>
    private Dictionary<string, string> After(bool metadata = true)
    {
        var settings = Before();
        var shared = cluster.ClusterSettings();
        settings["Storage:Provider"] = "ClickHouse";
        settings["Storage:ClickHouse:ConnectionString"] = shared["Storage:ClickHouse:ConnectionString"];
        if (metadata)
        {
            settings["Metadata:Provider"] = "Postgres";
            settings["Metadata:ConnectionString"] = shared["Metadata:ConnectionString"];
        }

        return settings;
    }

    private async Task<(int ExitCode, string Output)> Migrate(Dictionary<string, string> settings, params string[] args)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings!).Build();
        var output = new StringWriter();
        var exitCode = await MigrateCommand.RunAsync(["migrate", .. args], configuration, _data, output, output, Ct);
        return (exitCode, output.ToString());
    }

    /// <summary>Tenants made on the embedded store, each with an event and a signal of its own; the server stopped after.</summary>
    private async Task MakeAsync(params string[] slugs)
    {
        await using var server = TellTailFactory.WithDataPath(_data, Before());
        var root = await server.SuperAdminAsync();
        foreach (var slug in slugs)
        {
            var admin = await server.CreateTenantAsync(root, slug);
            Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(server.Tenant(slug), await Tenancy.ApiKeyAsync(admin), $"{slug}'s"));
            await Tenancy.EventuallyAsync(async () => (await Tenancy.MessagesAsync(admin)).Count == 1, $"{slug}'s event");
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/signals", new { title = $"{slug}'s signal", filter = "@Level = 'Error'" }, Ct)).StatusCode);
        }

        // Sealed into a segment, which the copy takes, and the rest left in the hot table, which the cutover seals.
        await server.TenantServices(slugs[0]).GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
    }

    private async Task AssertServedAsync(TellTailFactory server, string slug)
    {
        await Tenancy.EventuallyAsync(async () => (await server.Tenant(slug).GetAsync("/api/version", Ct)).IsSuccessStatusCode, $"{slug} to start");
        var admin = await server.SignInAsync(slug);
        Assert.Equal([$"{slug}'s"], await Tenancy.MessagesAsync(admin));
        Assert.Equal($"{slug}'s signal", Assert.Single((await admin.GetFromJsonAsync<JsonElement>("/api/signals", Ct)).EnumerateArray()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task A_tenant_moves_to_clickhouse_and_postgres_while_the_server_runs_and_starts_without_a_restart()
    {
        await MakeAsync("acme");

        // The key of an authenticator app can't come along (it is encrypted with the console's key ring, which stays behind);
        // the recovery codes, which are hashes, do.
        await using (var before = TellTailFactory.WithDataPath(_data, Before()))
        {
            await before.ConsoleAsync();
            Assert.True((await before.Services.GetRequiredService<TenantRegistry>().EnableTwoFactorAsync(1, null, "not a key", 5, [ApiKeyTokens.Hash("keptkeptkeptkept")], null, Ct)).Enabled);
        }

        var after = After();

        // Not before the registry: the server on Postgres wouldn't know the tenant.
        var (early, refused) = await Migrate(after, "metadata", "--to", "postgres", "--tenant", "acme");
        Assert.True(early == 1 && refused.Contains("migrate registry --to postgres", StringComparison.Ordinal), refused);

        var (exitCode, output) = await Migrate(after, "registry", "--to", "postgres");
        Assert.True(exitCode == 0, output);
        Assert.Contains("Tenants: 1 rows", output, StringComparison.Ordinal);
        Assert.Contains("RecoveryCodes: 1 rows", output, StringComparison.Ordinal);
        Assert.Contains("Two-factor sign-in must be set up again by root", output, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_data, "tenants", "registry.db")));
        Assert.True(File.Exists(Path.Combine(_data, "tenants", "registry.db.migrated")));
        Assert.Equal(1, (await Migrate(after, "registry", "--to", "postgres")).ExitCode);

        // The super-admin came along.
        await using var server = TellTailFactory.WithDataPath(_data, after);
        // Without their app, but neither the password alone nor a code gets in: the password and a recovery code they kept
        // open a session that can only set it up again, until they do or are reset.
        var registry = server.Services.GetRequiredService<TenantRegistry>();
        var moved = Assert.Single(await registry.ListSuperAdminsAsync(Ct));
        Assert.False(moved.TwoFactor);
        Assert.True(moved.MustSetUpTwoFactor);
        await server.ConsoleAsync();
        var setUp = server.At(Tenancy.ConsoleHost);
        var signIn = await setUp.PostAsJsonAsync("/api/console/session", new { userName = Tenancy.SuperAdmin, password = Tenancy.SuperAdminPassword }, Ct);
        var asked = await signIn.JsonAsync();
        Assert.True(asked.GetProperty("recoveryCodeOnly").GetBoolean());
        var challenge = asked.GetProperty("challenge").GetString();

        // A code of the app left behind says what to do instead, and isn't counted.
        var appCode = await setUp.PostAsJsonAsync("/api/console/session/two-factor", new { challenge, code = "123456" }, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, appCode.StatusCode);
        Assert.Contains("recovery codes", (await appCode.JsonAsync()).GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, (await registry.FindSuperAdminAsync(moved.Id, Ct))!.FailedCodes);
        var kept = await setUp.PostAsJsonAsync("/api/console/session/two-factor", new { challenge, code = "kept-kept-kept-kept" }, Ct);
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        Assert.True((await kept.JsonAsync()).GetProperty("twoFactorSetupRequired").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await setUp.GetAsync("/api/tenants", Ct)).StatusCode);
        Assert.True((await registry.RemoveTwoFactorAsync(moved.Id, Ct)).Had);
        var root = await server.SuperAdminAsync();

        // The console says what to run.
        JsonElement tenant = default;
        await Tenancy.EventuallyAsync(
            async () => (tenant = await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("status").GetString() == "failed", "acme to fail");
        var error = tenant.GetProperty("error").GetString()!;
        Assert.Contains(
            "TellTail.Server migrate events --to clickhouse --tenant acme, then TellTail.Server migrate metadata --to postgres --tenant acme", error, StringComparison.Ordinal);

        (exitCode, output) = await Migrate(after, "events", "--to", "clickhouse", "--tenant", "acme");
        Assert.True(exitCode == 0, output);
        Assert.Contains("It starts once the rest of its data is moved too: TellTail.Server migrate metadata", output, StringComparison.Ordinal);
        (exitCode, output) = await Migrate(after, "metadata", "--to", "postgres", "--tenant", "acme");
        Assert.True(exitCode == 0, output);
        Assert.Contains("A running server starts it within seconds.", output, StringComparison.Ordinal);
        await AssertServedAsync(server, "acme");

        // There already: refused when named, skipped among all.
        (exitCode, output) = await Migrate(after, "events", "--to", "clickhouse", "--tenant", "acme");
        Assert.True(exitCode == 1 && output.Contains("Its events are in ClickHouse already.", StringComparison.Ordinal), output);
        (exitCode, output) = await Migrate(after, "metadata", "--to", "postgres", "--all-tenants");
        Assert.True(exitCode == 0 && output.Contains("There already: acme.", StringComparison.Ordinal), output);

        var moves = (await server.Services.GetRequiredService<TenantRegistry>().AuditAsync(null, 100, Ct)).Where(e => e.Action == TenantAuditActions.TenantMigrate).ToList();
        Assert.Equal(["events → ClickHouse", "metadata → Postgres"], moves.Select(e => e.Details).Order());
        Assert.All(moves, e => Assert.Equal((AuditOutcome.Success, "acme"), (e.Outcome, e.TargetId)));
    }

    [Fact]
    public async Task With_database_users_a_moved_tenant_opens_its_databases_as_its_own_user()
    {
        await MakeAsync("acme");
        var after = After();
        after["Tenants:DatabaseUsers:Enabled"] = "true";
        after["Tenants:DatabaseUsers:Secret"] = "the tenants' database users' secret, for the moves' tests";
        Assert.Equal(0, (await Migrate(after, "registry", "--to", "postgres")).ExitCode);

        // Copied in as the server's user, then handed to its own users once it is all moved, before it starts.
        foreach (var (what, to) in new[] { ("events", "clickhouse"), ("metadata", "postgres") })
        {
            var (exitCode, output) = await Migrate(after, what, "--to", to, "--tenant", "acme");
            Assert.True(exitCode == 0 && !output.Contains("database users couldn't be made", StringComparison.Ordinal), output);
        }

        var storage = new TenantStorage(new ConfigurationBuilder().AddInMemoryCollection(after!).Build(), _data);
        var tenant = (await new TenantRegistry(storage, TimeProvider.System).FindAsync("acme", Ct))!;
        Assert.False(File.Exists(EventMigrationState.PathIn(storage.Of(tenant).DataPath)));
        await using (var postgres = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(after["Metadata:ConnectionString"]) { Database = tenant.DatabaseName, Pooling = false }.ConnectionString))
        {
            await postgres.OpenAsync(Ct);
            await using var owners = new NpgsqlCommand(
                """
                SELECT (SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname = current_database()),
                       (SELECT count(*) FROM pg_tables WHERE schemaname = 'public' AND tableowner <> @user)
                """, postgres);
            owners.Parameters.AddWithValue("user", tenant.DatabaseName);
            await using var reader = await owners.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            Assert.Equal((tenant.DatabaseName, 0L), (reader.GetString(0), reader.GetInt64(1)));
        }

        using (var clickHouse = new ClickHouse.Driver.ClickHouseClient(storage.Of(tenant).ClickHouse!))
        {
            Assert.Equal(1UL, Convert.ToUInt64(await clickHouse.ExecuteScalarAsync("SELECT count() FROM events", cancellationToken: Ct), System.Globalization.CultureInfo.InvariantCulture));
        }

        // Left by a run cut off after recording its move: a later one deletes it.
        var leftover = EventMigrationState.PathIn(storage.Of(tenant).DataPath);
        Directory.CreateDirectory(Path.GetDirectoryName(leftover)!);
        await File.WriteAllTextAsync(leftover, "{}", Ct);
        var (there, said) = await Migrate(after, "events", "--to", "clickhouse", "--all-tenants");
        Assert.True(there == 0 && said.Contains("There already: acme.", StringComparison.Ordinal), said);
        Assert.Contains("What its move left (its state file) is deleted now.", said, StringComparison.Ordinal);
        Assert.False(File.Exists(leftover));
        var cleaned = (await new TenantRegistry(storage, TimeProvider.System).AuditAsync(null, 100, Ct)).First(e => e.Action == TenantAuditActions.TenantMigrate);
        Assert.Equal((AuditOutcome.Success, "events → ClickHouse: there already; its state file deleted"), (cleaned.Outcome, cleaned.Details));

        await using var server = TellTailFactory.WithDataPath(_data, after);
        await server.SuperAdminAsync();
        await AssertServedAsync(server, "acme");
        var stores = server.Services.GetRequiredService<TenantStorage>().Of(tenant);
        Assert.Equal(tenant.DatabaseName, new ClickHouse.Driver.ADO.ClickHouseConnectionStringBuilder(stores.ClickHouse!).Username);
        Assert.Equal(tenant.DatabaseName, new NpgsqlConnectionStringBuilder(stores.Postgres).Username);

        // And it writes there as them.
        var admin = await server.SignInAsync("acme");
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/signals", new { title = "after the move", filter = "@Level = 'Warning'" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(server.Tenant("acme"), await Tenancy.ApiKeyAsync(admin), "after the move"));
        await Tenancy.EventuallyAsync(async () => (await Tenancy.MessagesAsync(admin)).Contains("after the move"), "the new event");
    }

    [Fact]
    public async Task A_move_whose_database_users_cant_be_made_is_recorded_and_says_whats_left()
    {
        await MakeAsync("acme");
        var after = After(metadata: false);
        after["Tenants:DatabaseUsers:Enabled"] = "true";
        after["Tenants:DatabaseUsers:Secret"] = "too short";

        var (exitCode, output) = await Migrate(after, "events", "--to", "clickhouse", "--all-tenants");
        Assert.True(exitCode == 1, output);
        Assert.Contains("Moved, but its database users couldn't be made: Tenants:DatabaseUsers:Secret must be set", output, StringComparison.Ordinal);
        Assert.Contains("Moved or there, with something left to do: acme.", output, StringComparison.Ordinal);

        var storage = new TenantStorage(new ConfigurationBuilder().AddInMemoryCollection(after!).Build(), _data);
        var registry = new TenantRegistry(storage, TimeProvider.System);
        var tenant = (await registry.FindAsync("acme", Ct))!;
        Assert.Equal("ClickHouse", tenant.StorageProvider);
        Assert.False(File.Exists(EventMigrationState.PathIn(storage.AsServer(tenant).DataPath)));
        var entry = Assert.Single(await registry.AuditAsync(null, 100, Ct), e => e.Action == TenantAuditActions.TenantMigrate);
        Assert.Equal(AuditOutcome.Success, entry.Outcome);
        Assert.Contains("; left to do: its database users couldn't be made", entry.Details, StringComparison.Ordinal);

        // The server makes them as it starts it: a later run has nothing to do for it.
        (exitCode, output) = await Migrate(after, "events", "--to", "clickhouse", "--all-tenants");
        Assert.True(exitCode == 0 && output.Contains("There already: acme.", StringComparison.Ordinal), output);

        // It doesn't start a disabled one: a later run makes them then.
        Assert.NotNull(await registry.SetStateAsync(tenant.Id, [TenantState.Active], TenantState.Disabled, Ct));
        (exitCode, output) = await Migrate(after, "events", "--to", "clickhouse", "--all-tenants");
        Assert.True(exitCode == 1 && output.Contains("But its database users couldn't be made", StringComparison.Ordinal), output);
        Assert.Contains("once it is enabled, or run the same command again", output, StringComparison.Ordinal);
        after["Tenants:DatabaseUsers:Secret"] = "the tenants' database users' secret, for the moves' tests";

        // Only to its own database, as a start does; with its state file not deletable either (a folder in its place), both are
        // left, and the audit log still finds the users among them.
        using (var server = new ClickHouse.Driver.ClickHouseClient(new ClickHouse.Driver.ADO.ClickHouseConnectionStringBuilder(after["Storage:ClickHouse:ConnectionString"]) { Database = "default" }.ConnectionString))
        {
            await server.ExecuteNonQueryAsync($"RENAME TABLE {tenant.DatabaseName}.{TenantStorage.OwnerTable} TO {tenant.DatabaseName}.away", cancellationToken: Ct);
            var stuck = EventMigrationState.PathIn(storage.AsServer(tenant).DataPath);
            Directory.CreateDirectory(stuck);
            (exitCode, output) = await Migrate(after, "events", "--to", "clickhouse", "--all-tenants");
            Assert.True(exitCode == 1 && output.Contains("isn't there, or isn't marked as its own", StringComparison.Ordinal), output);
            Assert.Contains("couldn't be deleted", output, StringComparison.Ordinal);
            Assert.Contains("And its database users couldn't be made", output, StringComparison.Ordinal);
            Directory.Delete(stuck);
            await server.ExecuteNonQueryAsync($"RENAME TABLE {tenant.DatabaseName}.away TO {tenant.DatabaseName}.{TenantStorage.OwnerTable}", cancellationToken: Ct);
        }

        (exitCode, output) = await Migrate(after, "events", "--to", "clickhouse", "--all-tenants");
        Assert.True(exitCode == 0 && output.Contains("There already: acme.", StringComparison.Ordinal), output);
        Assert.Contains("Its databases are checked to be its users' (Tenants:DatabaseUsers).", output, StringComparison.Ordinal);
        var details = (await registry.AuditAsync(null, 100, Ct)).Where(e => e.Action == TenantAuditActions.TenantMigrate).Select(e => (e.Outcome, e.Details)).ToList();
        Assert.Equal([AuditOutcome.Success, AuditOutcome.Failure, AuditOutcome.Failure, AuditOutcome.Success], details.Select(d => d.Outcome));
        Assert.Equal("events → ClickHouse: there already; its databases handed to its users", details[0].Details);
        Assert.Contains("isn't there, or isn't marked as its own", details[1].Details, StringComparison.Ordinal);
        Assert.Contains("couldn't be deleted", details[1].Details, StringComparison.Ordinal);
        Assert.Contains("And its database users couldn't be made", details[1].Details, StringComparison.Ordinal);
        Assert.Contains("Secret must be set", details[2].Details, StringComparison.Ordinal);
        Assert.All(details.Skip(1).Take(2), d => Assert.Contains("; left to do: ", d.Details, StringComparison.Ordinal));

        // Once: a later run, which checks them again, finds nothing left to record.
        (exitCode, output) = await Migrate(after, "events", "--to", "clickhouse", "--all-tenants");
        Assert.True(exitCode == 0, output);
        Assert.Equal(details.Count, (await registry.AuditAsync(null, 100, Ct)).Count(e => e.Action == TenantAuditActions.TenantMigrate));
        var own = new TenantStorage(new ConfigurationBuilder().AddInMemoryCollection(after!).Build(), _data);
        using var clickHouse = new ClickHouse.Driver.ClickHouseClient(own.Of(tenant).ClickHouse!);
        Assert.Equal(1UL, Convert.ToUInt64(await clickHouse.ExecuteScalarAsync("SELECT count() FROM events", cancellationToken: Ct), System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_audit_log_tells_a_tenant_from_an_earlier_one_of_its_slug_by_order_not_time(bool postgres)
    {
        var registry = new TenantRegistry(new TenantStorage(new ConfigurationBuilder().AddInMemoryCollection((postgres ? After() : Before())!).Build(), _data), TimeProvider.System);
        await registry.InitializeAsync(Ct);
        var now = DateTimeOffset.UtcNow;
        Task AppendAsync(string action, string details, DateTimeOffset at, AuditOutcome outcome = AuditOutcome.Success) => registry.AppendAsync(
            new AuditEntry
            {
                Timestamp = at,
                ActorType = AuditActorType.System,
                ActorName = "test",
                Action = action,
                TargetType = AuditTargets.Tenant,
                TargetId = "acme",
                TargetName = "Acme",
                Outcome = outcome,
                Details = details,
            },
            Ct);

        // An earlier acme's entry, then this one's creation: none of its own yet.
        await AppendAsync(TenantAuditActions.TenantMigrate, "the earlier one's", now);
        var acme = (await registry.AddAsync("acme", "Acme", Ct, TenantState.Active))!;
        await AppendAsync(TenantAuditActions.TenantCreate, "", now);
        Assert.Null(await registry.LastAuditAsync(TenantAuditActions.TenantMigrate, acme, Ct));

        // Its own, stamped by a node whose clock is behind; a failed creation of its slug meanwhile doesn't hide it.
        await AppendAsync(TenantAuditActions.TenantMigrate, "its own", now - TimeSpan.FromHours(1));
        await AppendAsync(TenantAuditActions.TenantCreate, "taken", now, AuditOutcome.Failure);
        Assert.Equal("its own", (await registry.LastAuditAsync(TenantAuditActions.TenantMigrate, acme, Ct))?.Details);
    }

    [Fact]
    public async Task A_run_cut_off_before_the_registry_recorded_it_is_done_again()
    {
        await MakeAsync("acme");
        var after = After();
        Assert.Equal(0, (await Migrate(after, "registry", "--to", "postgres")).ExitCode);

        // The last step fails: everything is copied, and nothing recorded.
        await PostgresAsync(after, $"""
            CREATE FUNCTION refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'on purpose'; END $$;
            CREATE TRIGGER refuse BEFORE UPDATE ON {PostgresTenantRegistryDbContext.Schema}."Tenants" FOR EACH ROW EXECUTE FUNCTION refuse();
            """);
        foreach (var what in new[] { "events", "metadata" })
        {
            var (failed, why) = await Migrate(after, what, "--to", what == "events" ? "clickhouse" : "postgres", "--tenant", "acme");
            Assert.True(failed == 1 && why.Contains("on purpose", StringComparison.Ordinal) && why.Contains("Run the same command again", StringComparison.Ordinal), why);
        }

        await PostgresAsync(after, $"""DROP TRIGGER refuse ON {PostgresTenantRegistryDbContext.Schema}."Tenants" """);
        await using var server = TellTailFactory.WithDataPath(_data, after);
        await server.ConsoleAsync();
        var registry = server.Services.GetRequiredService<TenantRegistry>();
        Assert.Equal(("Embedded", "Sqlite"), ((await registry.FindAsync("acme", Ct))!.StorageProvider, (await registry.FindAsync("acme", Ct))!.MetadataProvider));

        var (exitCode, output) = await Migrate(after, "events", "--to", "clickhouse", "--tenant", "acme");
        Assert.True(exitCode == 0 && output.Contains("copied and verified by an earlier run", StringComparison.Ordinal), output);
        (exitCode, output) = await Migrate(after, "metadata", "--to", "postgres", "--tenant", "acme");
        Assert.True(exitCode == 0 && output.Contains("again (an earlier run didn't finish)", StringComparison.Ordinal), output);
        await AssertServedAsync(server, "acme");

        // Newest first.
        var outcomes = (await registry.AuditAsync(null, 100, Ct)).Where(e => e.Action == TenantAuditActions.TenantMigrate).Select(e => e.Outcome).ToList();
        Assert.Equal([AuditOutcome.Success, AuditOutcome.Success, AuditOutcome.Failure, AuditOutcome.Failure], outcomes);
    }

    [Fact]
    public async Task A_copy_cut_off_part_way_goes_on_from_its_state()
    {
        await MakeAsync("acme");
        var after = After(metadata: false);

        // The database made and the copy begun, by a run that was then killed.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(after!).Build();
        var storage = new TenantStorage(configuration, _data);
        var registry = new TenantRegistry(storage, TimeProvider.System);
        await registry.InitializeAsync(Ct);
        var stores = storage.Of((await registry.FindAsync("acme", Ct))!);
        Assert.False(await storage.PrepareClickHouseAsync(stores.Tenant, Ct));
        using (var migration = await ClickHouseMigration.OpenAsync(stores.DataPath, stores.ClickHouse, Ct))
        {
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
        }

        // Back on its old settings, the server doesn't start it: it would write to ClickHouse too.
        await using (var old = TellTailFactory.WithDataPath(_data, Before()))
        {
            var root = await old.SuperAdminAsync();
            JsonElement entry = default;
            await Tenancy.EventuallyAsync(
                async () => (entry = await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("status").GetString() == "failed", "acme to fail");
            Assert.Contains("was started and didn't finish. Finish it with TellTail.Server migrate events", entry.GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.Contains($"drop its ClickHouse database {stores.Tenant.DatabaseName}", entry.GetProperty("error").GetString(), StringComparison.Ordinal);
        }

        var (exitCode, output) = await Migrate(after, "events", "--to", "clickhouse", "--tenant", "acme");
        Assert.True(exitCode == 0 && output.Contains("An earlier run didn't finish", StringComparison.Ordinal), output);
        await using var server = TellTailFactory.WithDataPath(_data, after);
        await server.SuperAdminAsync();
        await AssertServedAsync(server, "acme");
    }

    [Fact]
    public async Task A_copy_cut_off_isnt_resumed_on_another_server_or_from_a_state_that_cant_be_read()
    {
        await MakeAsync("acme");
        var after = After(metadata: false);
        var storage = new TenantStorage(new ConfigurationBuilder().AddInMemoryCollection(after!).Build(), _data);
        var registry = new TenantRegistry(storage, TimeProvider.System);
        await registry.InitializeAsync(Ct);
        var stores = storage.Of((await registry.FindAsync("acme", Ct))!);
        Assert.False(await storage.PrepareClickHouseAsync(stores.Tenant, Ct));
        using (var migration = await ClickHouseMigration.OpenAsync(stores.DataPath, stores.ClickHouse, Ct))
        {
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
        }

        // The server's settings now name another ClickHouse server: the one it began on is named, and nothing is made.
        var began = new ClickHouse.Driver.ADO.ClickHouseConnectionStringBuilder(after["Storage:ClickHouse:ConnectionString"]);
        var elsewhere = new Dictionary<string, string>(after)
        {
            ["Storage:ClickHouse:ConnectionString"] = new ClickHouse.Driver.ADO.ClickHouseConnectionStringBuilder(began.ConnectionString) { Port = (ushort)(began.Port + 1) }.ConnectionString,
        };
        var (refused, said) = await Migrate(elsewhere, "events", "--to", "clickhouse", "--tenant", "acme");
        Assert.True(refused == 1 && said.Contains($"another ClickHouse server ({began.Host}:{began.Port};", StringComparison.Ordinal), said);

        // Damaged: neither resumed nor started over.
        var state = EventMigrationState.PathIn(stores.DataPath);
        var saved = await File.ReadAllTextAsync(state, Ct);
        var noServer = System.Text.Json.Nodes.JsonNode.Parse(saved)!;
        noServer["connectionString"] = null;
        foreach (var content in new[] { "{ not json", "null", noServer.ToJsonString() })
        {
            await File.WriteAllTextAsync(state, content, Ct);
            (refused, said) = await Migrate(after, "events", "--to", "clickhouse", "--tenant", "acme");
            Assert.True(refused == 1 && said.Contains($"{state}, left by an earlier run, can't be read.", StringComparison.Ordinal), said);
        }

        await File.WriteAllTextAsync(state, saved, Ct);
        var (exitCode, output) = await Migrate(after, "events", "--to", "clickhouse", "--tenant", "acme");
        Assert.True(exitCode == 0 && output.Contains("An earlier run didn't finish", StringComparison.Ordinal), output);
    }

    [Fact]
    public async Task A_copy_cut_off_whose_database_is_gone_isnt_resumed()
    {
        await MakeAsync("acme");
        var after = After(metadata: false);
        var storage = new TenantStorage(new ConfigurationBuilder().AddInMemoryCollection(after!).Build(), _data);
        var registry = new TenantRegistry(storage, TimeProvider.System);
        await registry.InitializeAsync(Ct);
        var stores = storage.Of((await registry.FindAsync("acme", Ct))!);
        Assert.False(await storage.PrepareClickHouseAsync(stores.Tenant, Ct));
        using (var migration = await ClickHouseMigration.OpenAsync(stores.DataPath, stores.ClickHouse, Ct))
        {
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
        }

        // Only half given up: what was copied is gone, the state that says it was copied isn't.
        var clickHouseServer = new ClickHouse.Driver.ADO.ClickHouseConnectionStringBuilder(after["Storage:ClickHouse:ConnectionString"]) { Database = "default" };
        (int, string) refusal;
        using (var clickHouse = new ClickHouse.Driver.ClickHouseClient(clickHouseServer.ConnectionString))
        {
            // First its mark is gone, then it says another tenant's: that one isn't to be dropped on the command's word.
            var database = stores.Tenant.DatabaseName;
            await clickHouse.ExecuteNonQueryAsync($"RENAME TABLE {database}.{TenantStorage.OwnerTable} TO {database}.away", cancellationToken: Ct);
            refusal = await Migrate(after, "events", "--to", "clickhouse", "--tenant", "acme");
            Assert.True(refusal is (1, var unmarked) && unmarked.Contains("isn't marked as its own any more", StringComparison.Ordinal), refusal.Item2);
            Assert.Equal((true, (bool?)null), await storage.ClickHouseMarkAsync(stores.Tenant, Ct));

            await clickHouse.ExecuteNonQueryAsync($"CREATE TABLE {database}.{TenantStorage.OwnerTable} (id String) ENGINE = MergeTree ORDER BY id", cancellationToken: Ct);
            await clickHouse.ExecuteNonQueryAsync($"INSERT INTO {database}.{TenantStorage.OwnerTable} (id) VALUES ('{Guid.NewGuid():N}')", cancellationToken: Ct);
            refusal = await Migrate(after, "events", "--to", "clickhouse", "--tenant", "acme");
            Assert.True(
                refusal is (1, var others) && others.Contains("is marked as another tenant's. Nothing is done", StringComparison.Ordinal)
                && !others.Contains("drop it", StringComparison.Ordinal) && !others.Contains("delete that file", StringComparison.Ordinal),
                refusal.Item2);
            Assert.Equal((true, (bool?)false), await storage.ClickHouseMarkAsync(stores.Tenant, Ct));

            await clickHouse.ExecuteNonQueryAsync($"DROP DATABASE {database} SYNC", cancellationToken: Ct);
        }

        var (refused, said) = await Migrate(after, "events", "--to", "clickhouse", "--tenant", "acme");
        Assert.True(refused == 1 && said.Contains("isn't there any more", StringComparison.Ordinal), said);
        Assert.Equal((false, (bool?)null), await storage.ClickHouseMarkAsync(stores.Tenant, Ct));

        File.Delete(EventMigrationState.PathIn(stores.DataPath));
        var (exitCode, output) = await Migrate(after, "events", "--to", "clickhouse", "--tenant", "acme");
        Assert.True(exitCode == 0 && !output.Contains("An earlier run didn't finish", StringComparison.Ordinal), output);
        await using var server = TellTailFactory.WithDataPath(_data, after);
        await server.SuperAdminAsync();
        await AssertServedAsync(server, "acme");
    }

    [Fact]
    public async Task All_tenants_go_on_past_one_that_fails_and_a_later_run_skips_those_moved()
    {
        await MakeAsync("acme", "globex", "initech");
        var after = After(metadata: false);

        // The server, on its old settings, still runs globex: its store is open.
        var folder = Assert.Single(Directory.GetDirectories(Path.Combine(_data, "tenants"), "globex-*"));
        (int ExitCode, string Output) first;
        using (DuckDbEventStore.Open(folder))
        {
            first = await Migrate(after, "events", "--to", "clickhouse", "--all-tenants");
        }

        Assert.True(first.ExitCode == 1, first.Output);
        Assert.Contains("is in use", first.Output, StringComparison.Ordinal);
        Assert.Contains("Moved: acme, initech. There already: none. Failed: globex.", first.Output, StringComparison.Ordinal);

        var (exitCode, output) = await Migrate(after, "events", "--to", "clickhouse", "--all-tenants");
        Assert.True(exitCode == 0, output);
        Assert.Contains("Moved: globex. There already: acme, initech. Failed: none.", output, StringComparison.Ordinal);

        await using var server = TellTailFactory.WithDataPath(_data, after);
        await server.SuperAdminAsync();
        foreach (var slug in new[] { "acme", "globex", "initech" })
        {
            await AssertServedAsync(server, slug);
        }
    }

    [Fact]
    public async Task A_tenant_in_use_or_being_deleted_isnt_moved_and_the_audit_log_says_why()
    {
        await MakeAsync("acme", "globex");
        var after = After();
        Assert.Equal(0, (await Migrate(after, "registry", "--to", "postgres")).ExitCode);

        // A server on the old settings still has acme's metadata open.
        var acme = Assert.Single(Directory.GetDirectories(Path.Combine(_data, "tenants"), "acme-*"));
        await using (var open = new SqliteConnection($"Data Source={Path.Combine(acme, "telltail.db")};Pooling=False"))
        {
            await open.OpenAsync(Ct);
            await using var write = open.CreateCommand();
            write.CommandText = "BEGIN IMMEDIATE";
            await write.ExecuteNonQueryAsync(Ct);
            var (inUse, why) = await Migrate(after, "metadata", "--to", "postgres", "--tenant", "acme");
            Assert.True(inUse == 1 && why.Contains("is in use", StringComparison.Ordinal), why);
        }

        await PostgresAsync(after, $"""UPDATE {PostgresTenantRegistryDbContext.Schema}."Tenants" SET "State" = 'Deleting' WHERE "Slug" = 'globex'""");
        var (deleting, said) = await Migrate(after, "metadata", "--to", "postgres", "--all-tenants");
        Assert.True(deleting == 1 && said.Contains("It is being deleted", StringComparison.Ordinal) && said.Contains("Moved: acme.", StringComparison.Ordinal), said);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(after!).Build();
        var registry = new TenantRegistry(new TenantStorage(configuration, _data), TimeProvider.System);
        var failed = (await registry.AuditAsync(null, 100, Ct)).Where(e => e.Action == TenantAuditActions.TenantMigrate && e.Outcome == AuditOutcome.Failure).ToList();
        Assert.Equal(["acme", "globex"], failed.Select(e => e.TargetId).Order());
        Assert.Contains("is in use", failed.Single(e => e.TargetId == "acme").Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cutover_not_recorded_whose_database_is_gone_isnt_recorded_until_copied_again()
    {
        await MakeAsync("acme");
        var after = After(metadata: false);

        // Cut over, but not recorded; then its database is dropped.
        var registryFile = Path.Combine(_data, "tenants", "registry.db");
        await SqliteAsync(registryFile, "CREATE TRIGGER refuse BEFORE UPDATE ON Tenants BEGIN SELECT RAISE(ABORT, 'on purpose'); END");
        var (failed, why) = await Migrate(after, "events", "--to", "clickhouse", "--tenant", "acme");
        Assert.True(failed == 1 && why.Contains("on purpose", StringComparison.Ordinal), why);
        await SqliteAsync(registryFile, "DROP TRIGGER refuse");

        // A server back on its old settings doesn't start it: what it stored would be missing in ClickHouse.
        await using (var old = TellTailFactory.WithDataPath(_data, Before()))
        {
            var root = await old.SuperAdminAsync();
            JsonElement entry = default;
            await Tenancy.EventuallyAsync(
                async () => (entry = await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("status").GetString() == "failed", "acme to fail");
            Assert.Contains(
                "stopped before it was recorded. Finish it with TellTail.Server migrate events --to clickhouse --tenant acme",
                entry.GetProperty("error").GetString(), StringComparison.Ordinal);
        }

        var storage = new TenantStorage(new ConfigurationBuilder().AddInMemoryCollection(after!).Build(), _data);
        var tenant = (await new TenantRegistry(storage, TimeProvider.System).FindAsync("acme", Ct))!;
        var clickHouseServer = new ClickHouse.Driver.ADO.ClickHouseConnectionStringBuilder(after["Storage:ClickHouse:ConnectionString"]) { Database = "default" };
        using (var clickHouse = new ClickHouse.Driver.ClickHouseClient(clickHouseServer.ConnectionString))
        {
            await clickHouse.ExecuteNonQueryAsync($"DROP DATABASE {tenant.DatabaseName} SYNC", cancellationToken: Ct);
        }

        var (refused, said) = await Migrate(after, "events", "--to", "clickhouse", "--tenant", "acme");
        Assert.True(refused == 1 && said.Contains("isn't there any more", StringComparison.Ordinal), said);
        Assert.Equal("Embedded", (await new TenantRegistry(storage, TimeProvider.System).FindAsync("acme", Ct))!.StorageProvider);

        // Told to, it copies again.
        File.Delete(Path.Combine(storage.Of(tenant).DataPath, "migration", "clickhouse.json"));
        var (exitCode, output) = await Migrate(after, "events", "--to", "clickhouse", "--tenant", "acme");
        Assert.True(exitCode == 0, output);
        await using var server = TellTailFactory.WithDataPath(_data, after);
        await server.SuperAdminAsync();
        await AssertServedAsync(server, "acme");
    }

    private static async Task SqliteAsync(string file, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={file};Pooling=False");
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // the test's own text
        command.CommandText = sql;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(Ct);
    }

    [Fact]
    public async Task The_registry_isnt_copied_over_one_that_lists_tenants_or_from_one_in_use()
    {
        await MakeAsync("acme");
        var after = After();
        var registry = Path.Combine(_data, "tenants", "registry.db");

        // A super-admin's access token comes along, their session doesn't, nor the console's single sign-on keys.
        var sqlite = new TenantRegistry(new TenantStorage(new ConfigurationBuilder().AddInMemoryCollection(Before()!).Build(), _data), TimeProvider.System);
        var admin = Assert.Single(await sqlite.ListSuperAdminsAsync(Ct));
        var session = (await sqlite.CreateSessionAsync(admin, Ct))!;
        var sessionId = (await sqlite.FindTokenAsync(session, SuperAdminTokenKind.Session, Ct))!.Id;
        var (_, token) = (await sqlite.CreateTokenAsync(admin.Id, sessionId, "deploys", TimeSpan.FromDays(1), Ct))!.Value;
        sqlite.AddConsoleKey("key-1", "<key id=\"1\" />");
        var usedSaml = new string('a', ConsoleSamlMessage.IdLength);
        Assert.True(await sqlite.UseSamlMessageAsync(usedSaml, DateTimeOffset.UtcNow.AddHours(1), Ct));
        Assert.False(await sqlite.UseSamlMessageAsync(usedSaml, DateTimeOffset.UtcNow.AddHours(1), Ct));
        SqliteConnection.ClearAllPools();

        await using (var open = new SqliteConnection($"Data Source={registry};Pooling=False"))
        {
            await open.OpenAsync(Ct);
            await using var read = open.CreateCommand();
            read.CommandText = "BEGIN IMMEDIATE";
            await read.ExecuteNonQueryAsync(Ct);
            var (inUse, why) = await Migrate(after, "registry", "--to", "postgres");
            Assert.True(inUse == 1 && why.Contains("is in use: stop the server first", StringComparison.Ordinal), why);
        }

        // A server on Postgres that has tenants of its own.
        var postgres = new TenantRegistry(new TenantStorage(new ConfigurationBuilder().AddInMemoryCollection(after!).Build(), Path.Combine(_data, "elsewhere")), TimeProvider.System);
        await postgres.InitializeAsync(Ct);
        await postgres.AddAsync("globex", "Globex", Ct);
        postgres.AddConsoleKey("key-2", "<key id=\"2\" />");
        var (exitCode, output) = await Migrate(after, "registry", "--to", "postgres");
        Assert.True(exitCode == 1 && output.Contains("lists tenants already", StringComparison.Ordinal), output);
        Assert.True(File.Exists(registry));

        (exitCode, output) = await Migrate(after, "registry", "--to", "postgres", "--overwrite");
        Assert.True(exitCode == 0, output);
        Assert.Equal(["acme"], (await postgres.ListAsync(Ct)).Select(t => t.Slug));
        Assert.Single(await postgres.ListSuperAdminsAsync(Ct));
        Assert.NotNull(await postgres.FindTokenAsync(token, SuperAdminTokenKind.Access, Ct));
        Assert.Null(await postgres.FindTokenAsync(session, SuperAdminTokenKind.Session, Ct));
        Assert.Empty(postgres.ConsoleKeys());

        // Nor the SAML messages its single sign-on used: none can be used again without the keys left behind.
        Assert.True(await postgres.UseSamlMessageAsync(usedSaml, DateTimeOffset.UtcNow.AddHours(1), Ct));
        Assert.Contains(await postgres.AuditAsync(null, 100, Ct), e => e.Action == TenantAuditActions.TenantCreate && e.TargetId == "acme");
    }

    [Theory]
    [InlineData("metadata --to postgres --tenant acme --all-tenants", "not both")]
    [InlineData("metadata --to postgres --tenant acme --connection Host=x", "--connection doesn't go with --tenant")]
    [InlineData("events --to clickhouse --all-tenants --connection Host=x", "--connection doesn't go with --tenant")]
    [InlineData("metadata --to postgres --tenant", "Unknown or incomplete option")]
    [InlineData("registry --to postgres --connection Host=x", "Unknown or incomplete option")]
    [InlineData("registry --to postgres --tenant acme", "Unknown or incomplete option")]
    [InlineData("registry --to clickhouse", "Only --to postgres is supported for registry")]
    [InlineData("registry", "--to is missing")]
    public async Task Bad_arguments_are_refused_with_the_usage(string commandLine, string why)
    {
        var (exitCode, output) = await Migrate(Before(), commandLine.Split(' '));
        Assert.Equal(2, exitCode);
        Assert.Contains(why, output, StringComparison.Ordinal);
        Assert.Contains("migrate registry --to postgres [--overwrite]", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Host=x", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_new_settings_nothing_is_moved()
    {
        var (exitCode, output) = await Migrate(Before(), "events", "--to", "clickhouse", "--all-tenants");
        Assert.True(exitCode == 2 && output.Contains("Storage:Provider=ClickHouse", StringComparison.Ordinal), output);
        (exitCode, output) = await Migrate(Before(), "metadata", "--to", "postgres", "--tenant", "acme");
        Assert.True(exitCode == 2 && output.Contains("Metadata:Provider=Postgres", StringComparison.Ordinal), output);
        (exitCode, output) = await Migrate(Before(), "registry", "--to", "postgres");
        Assert.True(exitCode == 2 && output.Contains("Metadata:Provider=Postgres", StringComparison.Ordinal), output);
    }

    private static async Task PostgresAsync(Dictionary<string, string> settings, string sql)
    {
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(settings["Metadata:ConnectionString"]) { Pooling = false }.ConnectionString);
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // the test's own text
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(Ct);
    }
}
