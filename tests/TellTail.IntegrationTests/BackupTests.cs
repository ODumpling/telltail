using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Users;
using TellTail.Migration;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Metadata backups: every table round-trips through an encrypted archive; wrong passphrases, changed archives, newer
/// schemas and archives without an Admin are refused without changing anything; older schemas restore with defaults;
/// Admins only; audited without the passphrase; sessions follow the restored users; scheduled backups and retention.
/// </summary>
public sealed class BackupTests : IDisposable
{
    internal const string Passphrase = "a long backup passphrase";

    /// <summary>Every table of the model: backed up, or deliberately not. A new entity fails this until it's in one list.</summary>
    private static readonly string[] BackedUp =
    [
        "AccessPolicies", "AlertBaselines", "AlertGroups", "AlertHistory", "AlertRuleChannels", "AlertRuleSignals", "AlertRules", "ApiKeys", "AspNetRoleClaims", "AspNetRoles",
        "AspNetUserClaims", "AspNetUserLogins", "AspNetUserRoles", "AspNetUserTokens", "AspNetUsers", "ComputedFields", "Dashboards",
        "AssistantSettings", "ErrorGroups",
        "ForwardingOutputs", "HttpChecks", "IngestFilterSettings", "LookupTables", "NotificationChannels", "PinnedEvents", "PipelineSettings",
        "PluginInstances", "QueryHistory", "RedactionSettings", "ReportChannels", "ReportSignals", "Reports", "RetentionSettings", "Rollups", "Signals", "UserAccessTokens", "WorkspaceDashboards",
        "WorkspaceDefaults", "WorkspaceSignals", "Workspaces",
    ];

    private static readonly string[] NotBackedUp = ["AuditEntries", "DataProtectionKeys", "RollupLateHours", "S3InputObjects", "S3Inputs", "UsedSamlMessages"];

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dataPath, recursive: true);
    }

    [Fact]
    public async Task Every_table_is_backed_up_or_deliberately_left_out()
    {
        await using var server = BackupServer(_dataPath);
        using var scope = server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var model = db.GetService<IDesignTimeModel>().Model;
        var tables = model.GetEntityTypes().Where(t => !t.IsOwned()).Select(t => t.GetTableName()!).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(BackedUp.Concat(NotBackedUp).Order(StringComparer.Ordinal), tables);
        Assert.Equal(BackedUp.Order(StringComparer.Ordinal), MetadataBackup.Tables(db).Select(t => t.GetTableName()!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_backup_restores_every_table_after_changes_and_reloads_the_caches()
    {
        await using var server = BackupServer(_dataPath, requireApiKey: true);
        var sample = await MetadataSamples.PopulateAsync(server, _dataPath);
        var admin = server.CreateAuthenticatedClient();
        var before = await DumpAsync(server);
        Assert.All(before, table => Assert.True(table.Value.Count > 0, $"{table.Key} has no rows; add one to MetadataSamples"));

        var archive = await CreateAsync(admin);
        Assert.True(BackupCipher.LooksLikeArchive(archive));
        Assert.Equal(-1, archive.AsSpan().IndexOf("AspNetUsers"u8));
        // Channel tokens are in the backup (so the channels keep working after a restore), but only encrypted.
        Assert.Contains(before["NotificationChannels"], row => row.Contains("\"jira-token\"", StringComparison.Ordinal));
        Assert.Equal(-1, archive.AsSpan().IndexOf("jira-token"u8));
        Assert.Equal(-1, archive.AsSpan().IndexOf("routing-key"u8));

        // Changes after the backup: a new user signed in, a dashboard deleted, settings and filters changed, a key revoked.
        var late = server.CreateAuthenticatedClient(Role.Editor, "late");
        (await admin.DeleteAsync($"/api/dashboards/{sample.DashboardId}", Ct)).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync("/api/retention", new { eventsDays = 1 }, Ct)).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync("/api/ingest-filters", new { filters = Array.Empty<object>() }, Ct)).EnsureSuccessStatusCode();

        // Ingest reads (and caches) the filters: none now, so noise is kept.
        var warm = Guid.NewGuid().ToString("N");
        await IngestAsync(server, sample.Token, new Dictionary<string, object> { ["message"] = "noise", ["Noise"] = true, ["run"] = warm });
        Assert.Equal(["noise"], await WaitForEventsAsync(admin, $"run = '{warm}'", 1));
        var keys = await admin.GetFromJsonAsync<List<JsonElement>>("/api/apikeys", Ct);
        (await admin.DeleteAsync($"/api/apikeys/{keys![0].GetProperty("id").GetInt32()}", Ct)).EnsureSuccessStatusCode();
        Assert.NotEqual(before, await DumpAsync(server));

        var response = await RestoreAsync(admin, archive);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var restored = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(before.Sum(t => t.Value.Count), restored.GetProperty("rows").GetInt32());
        Assert.Equal("Sqlite", restored.GetProperty("provider").GetString());
        Assert.Equal(before, await DumpAsync(server));

        // The restoring admin's session holds (same user and security stamp); the user added since is signed out.
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/users", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await late.GetAsync("/api/signals", Ct)).StatusCode);

        // The restored ingest filter (Noise = true is dropped) applies at once: the filter cache was reloaded.
        var run = Guid.NewGuid().ToString("N");
        await IngestAsync(server, sample.Token, new Dictionary<string, object> { ["message"] = "noise", ["Noise"] = true, ["run"] = run }, new Dictionary<string, object> { ["message"] = "kept", ["run"] = run });
        var events = await WaitForEventsAsync(admin, $"run = '{run}'", 1);
        Assert.Equal(["kept"], events);

        // New rows get new ids (no id handed out twice).
        var dashboard = await admin.PostAsJsonAsync("/api/dashboards", new { title = "After", panels = Array.Empty<object>() }, Ct);
        Assert.True((await dashboard.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32() > sample.DashboardId);
    }

    // How far retention may have deleted events is about the events stored here, not the backup's: a restore keeps it, with
    // what the retention it replaces may have deleted, so rollups never build late events in again before it.
    [Fact]
    public async Task A_restore_keeps_how_far_retention_may_have_deleted_events()
    {
        await using var server = BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        var archive = await CreateAsync(admin);
        (await admin.PutAsJsonAsync("/api/retention", new { eventsDays = 7 }, Ct)).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync("/api/retention", new { eventsDays = 7, eventRules = new[] { new { filter = "@Level = 'Debug'", days = 1 } } }, Ct)).EnsureSuccessStatusCode();
        var before = DateTimeOffset.UtcNow;

        Assert.Equal(HttpStatusCode.OK, (await RestoreAsync(admin, archive)).StatusCode);

        var after = DateTimeOffset.UtcNow;
        using var scope = server.Services.CreateScope();
        var retention = await scope.ServiceProvider.GetRequiredService<TellTail.Data.Retention.RetentionSettingsService>().GetAsync(Ct);
        Assert.Empty(retention.EventRules);
        var events = Assert.Single(retention.DeletedBefore, b => b.Filter is null);
        Assert.InRange(events.Before, before.AddDays(-7).AddMinutes(-1), after.AddDays(-7));
        var debug = Assert.Single(retention.DeletedBefore, b => b.Filter == "@Level = 'Debug'");
        Assert.InRange(debug.Before, before.AddDays(-1), after.AddDays(-1));
    }

    // A rollup deleted since the backup missed late events meanwhile (noted only for rollups there are): restored, it is
    // built again from the events under a new data key, not read from the buckets it left; one built all along keeps its.
    [Fact]
    public async Task A_restored_rollup_no_longer_built_here_is_built_again_from_the_events()
    {
        await using var server = BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        var hour = TellTail.Server.RollupPlanner.AlignDown(DateTimeOffset.UtcNow.AddHours(-5), TimeSpan.FromHours(1));
        (await admin.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = hour.AddMinutes(10), service = "a", message = "m" } }, Ct)).EnsureSuccessStatusCode();
        async Task<int> CreateRollupAsync(string name, string query)
        {
            var created = await admin.PostAsJsonAsync("/api/rollups", new { name, query, interval = "1h" }, Ct);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            return (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        }

        var deleted = await CreateRollupAsync("count", "select count(*)");
        await CreateRollupAsync("services", "select count(*) group by @Service");
        var runner = server.Services.GetRequiredService<RollupRunner>();
        Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);
        Dictionary<string, Guid> KeysNow()
        {
            using var scope = server.Services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Rollups.AsNoTracking().ToDictionary(r => r.Name, r => r.DataKey);
        }

        // One nothing has built yet: were it only kept if event storage lists nothing for it, it could still have been built,
        // missed late events and gone between that listing and the restore.
        var unbuilt = await CreateRollupAsync("levels", "select count(*) group by @Level");
        var before = KeysNow();
        var archive = await CreateAsync(admin);
        (await admin.DeleteAsync($"/api/rollups/{deleted}", Ct)).EnsureSuccessStatusCode();
        (await admin.DeleteAsync($"/api/rollups/{unbuilt}", Ct)).EnsureSuccessStatusCode();

        // A late event in a bucket both built, built in again for the rollup there is only.
        (await admin.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = hour.AddMinutes(20), service = "a", message = "late" } }, Ct)).EnsureSuccessStatusCode();
        await server.Services.GetRequiredService<RollupLateEvents>().FlushAsync(Ct);
        var pass = await runner.RunAsync(cancellationToken: Ct);
        Assert.Equal((1, 1, (string?)null), (pass.LateHours, pass.Written, pass.Error));

        Assert.Equal(HttpStatusCode.OK, (await RestoreAsync(admin, archive)).StatusCode);
        var after = KeysNow();
        Assert.NotEqual(before["count"], after["count"]);
        Assert.NotEqual(before["levels"], after["levels"]);
        Assert.Equal(before["services"], after["services"]);
        Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);
        admin = server.CreateAuthenticatedClient();
        foreach (var query in new[] { "select count(*)", "select count(*) group by @Service" })
        {
            var body = new { query, from = hour.AddHours(-1), to = hour.AddHours(2) };
            var raw = await (await admin.PostAsJsonAsync("/api/query", new { body.query, body.from, body.to, rollups = false }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
            var fast = await (await admin.PostAsJsonAsync("/api/query", body, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.True(fast.TryGetProperty("rollup", out _), $"No rollup answered {query}.");
            Assert.Equal(raw.GetProperty("rows").GetRawText(), fast.GetProperty("rows").GetRawText());
        }
    }

    // A snapshot holds the rollups' buckets and progress: restored into a new server, they wait (past the grace unused
    // buckets get) for the metadata backup that defines them, which keeps their data keys; built on from there, they still
    // count the events retention had deleted before the snapshot, and late events sent meanwhile. A rollup changed between
    // the snapshot and the backup is built again from the events; the buckets nothing claims go once they've waited long enough.
    [Fact]
    public async Task Rollups_restored_from_a_snapshot_keep_their_buckets_through_the_metadata_restore()
    {
        var restoredPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;
        var destination = Directory.CreateTempSubdirectory("telltail-snapshot-dest-").FullName;
        try
        {
            var settings = new Dictionary<string, string> { ["Rollups:Enabled"] = "false" };
            var now = DateTimeOffset.UtcNow;
            var hour = TimeSpan.FromHours(1);
            const string Query = "select count(*) group by @Service";
            byte[] archive;
            string before;
            Dictionary<string, Guid> keys;
            var target = new TellTail.Storage.Embedded.DirectorySnapshotTarget(destination);
            await using (var original = BackupServer(_dataPath, settings))
            {
                var admin = original.CreateAuthenticatedClient();
                var duck = original.Services.GetRequiredService<TellTail.Storage.Embedded.DuckDbEventStore>();
                await IngestEveryFiveMinutesAsync(admin, now.AddDays(-6), now.AddDays(-4));
                await duck.SealAsync(Ct);
                await IngestEveryFiveMinutesAsync(admin, now.AddDays(-1), now.AddHours(-2));
                await duck.SealAsync(Ct);
                foreach (var (name, query) in new[] { ("kept", Query), ("changed", "select count(*)") })
                {
                    Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/rollups", new { name, query, interval = "1h" }, Ct)).StatusCode);
                }

                var originalRunner = original.Services.GetRequiredService<RollupRunner>();
                Assert.Null((await originalRunner.RunAsync(now, Ct)).Error);
                (await admin.PutAsJsonAsync("/api/retention", new { eventsDays = 3 }, Ct)).EnsureSuccessStatusCode();
                await original.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct);
                before = (await QueryRowsAsync(admin, Query, now.AddDays(-7), rollup: "kept")).Rows;

                var snapshot = await TellTail.Storage.Embedded.EventSnapshots.CreateAsync(duck, target, now, "test", Ct);
                Assert.Equal((TellTail.Storage.Embedded.EventSnapshots.Format, 2L), (snapshot.Format, snapshot.Rollups));

                // Changed after the snapshot: the backup's definition has a data key the snapshot doesn't.
                var changed = (await admin.GetFromJsonAsync<JsonElement>("/api/rollups", Ct)).EnumerateArray().Single(r => r.GetProperty("name").GetString() == "changed");
                var id = changed.GetProperty("id").GetInt32();
                (await admin.PutAsJsonAsync($"/api/rollups/{id}", new { name = "changed", query = "select count(*), sum(Bytes)", interval = "1h" }, Ct)).EnsureSuccessStatusCode();
                keys = RollupKeys(original);
                archive = await CreateAsync(admin);
            }

            var restoredAt = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond)).AddMinutes(5);
            await TellTail.Storage.Embedded.EventSnapshots.RestoreAsync(
                target, restoredPath, new TellTail.Storage.Embedded.SnapshotRestoreOptions { Now = restoredAt }, Ct);
            await using var server = BackupServer(restoredPath, settings);
            var client = server.CreateAuthenticatedClient();
            var store = server.Services.GetRequiredService<TellTail.Core.Rollups.IRollupStore>();
            var restored = await store.ListRollupsAsync(Ct);
            Assert.Equal(2, restored.Count);
            Assert.All(restored.Values, p => Assert.Equal(restoredAt, p.Restored));
            Assert.Contains(keys["kept"], restored.Keys);
            Assert.DoesNotContain(keys["changed"], restored.Keys);

            // No definition here has them yet: well past the grace unused buckets get, they stay.
            var runner = server.Services.GetRequiredService<RollupRunner>();
            Assert.Equal(0, (await runner.RunAsync(now.AddMinutes(10), Ct)).Deleted);
            Assert.Equal(0, (await runner.RunAsync(now.AddHours(2), Ct)).Deleted);
            Assert.Equal(restored.Keys.Order(), (await store.ListRollupsAsync(Ct)).Keys.Order());

            // A late event sent before the metadata is restored, while a rollup made here is built: built into that one,
            // and noted again for the restored ones.
            Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/rollups", new { name = "local", query = "select count(*)", interval = "1h" }, Ct)).StatusCode);
            Assert.Equal(1, (await runner.RunAsync(cancellationToken: Ct)).Started);
            var late = RollupPlanner.AlignDown(now.AddHours(-5), hour).AddMinutes(1);
            (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = late, service = "a", message = "late" } }, Ct)).EnsureSuccessStatusCode();
            await server.Services.GetRequiredService<RollupLateEvents>().FlushAsync(Ct);
            Assert.Equal(1, (await runner.RunAsync(cancellationToken: Ct)).LateHours);
            using (var scope = server.Services.CreateScope())
            {
                var notes = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().RollupLateHours.AsNoTracking().ToListAsync(Ct);
                Assert.Equal(restored.Keys.Order(), notes.Select(n => n.DataKey!.Value).Order());
            }

            Assert.Equal(HttpStatusCode.OK, (await RestoreAsync(client, archive)).StatusCode);
            var after = RollupKeys(server);
            Assert.Equal(keys["kept"], after["kept"]);
            Assert.NotEqual(keys["changed"], after["changed"]);
            var pass = await runner.RunAsync(cancellationToken: Ct);
            Assert.Null(pass.Error);
            Assert.Equal((1, 1), (pass.Started, pass.LateHours));
            var progress = await store.ListRollupsAsync(Ct);
            Assert.Null(progress[keys["kept"]].Restored);
            Assert.Null(progress[after["changed"]].Restored);

            // The buckets of events retention deleted before the snapshot still count them (the events here don't).
            client = server.CreateAuthenticatedClient();
            var kept = await QueryRowsAsync(client, Query, now.AddDays(-7), rollup: "kept");
            var events = await QueryRowsAsync(client, Query, now.AddDays(-7), rollup: null);
            Assert.NotEqual(events.Rows, kept.Rows);
            Assert.Contains("\"a\"", before, StringComparison.Ordinal);
            var counts = JsonSerializer.Deserialize<JsonElement>(before).EnumerateArray().ToDictionary(r => r[0].GetString()!, r => r[1].GetInt64());
            counts["a"]++;
            Assert.Equal(counts, JsonSerializer.Deserialize<JsonElement>(kept.Rows).EnumerateArray().ToDictionary(r => r[0].GetString()!, r => r[1].GetInt64()));

            // Over the times the events are still here, the rollups give what they give (the late event too).
            Assert.Equal((await QueryRowsAsync(client, Query, now.AddDays(-2), rollup: null)).Rows, (await QueryRowsAsync(client, Query, now.AddDays(-2), rollup: "kept")).Rows);
            const string Sums = "select count(*), sum(Bytes)";
            Assert.Equal((await QueryRowsAsync(client, Sums, now.AddDays(-2), rollup: null)).Rows, (await QueryRowsAsync(client, Sums, now.AddDays(-2), rollup: "changed")).Rows);

            // The buckets of the definition the backup no longer had: unclaimed, they go once they've waited long enough.
            var orphan = Assert.Single(progress, p => p.Value.Restored is not null).Key;
            var later = restoredAt + RollupRunner.RestoredKeep + hour;
            await runner.RunAsync(later, Ct);
            Assert.Equal(1, (await runner.RunAsync(later + runner.OrphanGrace, Ct)).Deleted);
            Assert.DoesNotContain(orphan, (await store.ListRollupsAsync(Ct)).Keys);
            Assert.Contains(keys["kept"], (await store.ListRollupsAsync(Ct)).Keys);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(restoredPath, recursive: true);
            Directory.Delete(destination, recursive: true);
        }

        static Dictionary<string, Guid> RollupKeys(TellTailFactory server)
        {
            using var scope = server.Services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Rollups.AsNoTracking().ToDictionary(r => r.Name, r => r.DataKey);
        }
    }

    // A snapshot carries how far its server's retention may have deleted its events: a policy shortened (and applied) after
    // the metadata backup and before the snapshot keeps late events out of the hours it emptied once both are restored, so
    // the restored buckets still count the deleted events, whether the server takes the snapshot's record in before the
    // metadata restore or after it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_snapshot_carries_how_far_retention_may_have_deleted_its_events_past_the_metadata_restore(bool adoptedFirst)
    {
        var restoredPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;
        var destination = Directory.CreateTempSubdirectory("telltail-snapshot-dest-").FullName;
        try
        {
            var settings = new Dictionary<string, string> { ["Rollups:Enabled"] = "false" };
            var now = DateTimeOffset.UtcNow;
            const string Query = "select count(*) group by @Service";
            byte[] archive;
            string before;
            var target = new TellTail.Storage.Embedded.DirectorySnapshotTarget(destination);
            await using (var original = BackupServer(_dataPath, settings))
            {
                var admin = original.CreateAuthenticatedClient();
                var duck = original.Services.GetRequiredService<TellTail.Storage.Embedded.DuckDbEventStore>();
                await IngestEveryFiveMinutesAsync(admin, now.AddDays(-6), now.AddDays(-4));
                await duck.SealAsync(Ct);
                await IngestEveryFiveMinutesAsync(admin, now.AddDays(-1), now.AddHours(-2));
                await duck.SealAsync(Ct);
                Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/rollups", new { name = "kept", query = Query, interval = "1h" }, Ct)).StatusCode);
                Assert.Null((await original.Services.GetRequiredService<RollupRunner>().RunAsync(now, Ct)).Error);

                // The backup first: what the shorter policy deletes after it isn't in its record.
                archive = await CreateAsync(admin);
                (await admin.PutAsJsonAsync("/api/retention", new { eventsDays = 3 }, Ct)).EnsureSuccessStatusCode();
                await original.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct);
                before = (await QueryRowsAsync(admin, Query, now.AddDays(-7), rollup: "kept")).Rows;
                Assert.NotEqual((await QueryRowsAsync(admin, Query, now.AddDays(-7), rollup: null)).Rows, before);

                var scopes = original.Services.GetRequiredService<IServiceScopeFactory>();
                var snapshot = await TellTail.Storage.Embedded.EventSnapshots.CreateAsync(
                    duck,
                    target,
                    new TellTail.Storage.Embedded.SnapshotCreateOptions
                    {
                        Now = now,
                        ServerVersion = "test",
                        Retention = token => RestoredRetention.ForSnapshotAsync(scopes, duck, TimeProvider.System, token),
                    },
                    Ct);
                var reach = Assert.Single(snapshot.Retention!);
                Assert.Null(reach.Filter);
                Assert.InRange(reach.Before, now.AddDays(-3), DateTimeOffset.UtcNow.AddDays(-3));
                Assert.Equal(reach.Before.AddDays(3), reach.Settled);
            }

            await TellTail.Storage.Embedded.EventSnapshots.RestoreAsync(target, restoredPath, new TellTail.Storage.Embedded.SnapshotRestoreOptions(), Ct);
            await using var server = BackupServer(restoredPath, settings);
            var client = server.CreateAuthenticatedClient();
            var store = server.Services.GetRequiredService<TellTail.Core.Rollups.IRollupStore>();
            Assert.Single(await store.ListRestoredRetentionAsync(Ct));
            var runner = server.Services.GetRequiredService<RollupRunner>();
            if (adoptedFirst)
            {
                Assert.True(await runner.AdoptRestoredRetentionAsync(Ct));
                Assert.Empty(await store.ListRestoredRetentionAsync(Ct));
            }

            Assert.Equal(HttpStatusCode.OK, (await RestoreAsync(client, archive)).StatusCode);
            Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);
            Assert.Empty(await store.ListRestoredRetentionAsync(Ct));
            using (var scope = server.Services.CreateScope())
            {
                var retention = await scope.ServiceProvider.GetRequiredService<TellTail.Data.Retention.RetentionSettingsService>().GetAsync(Ct);
                Assert.Null(retention.EventsDays);
                var deleted = Assert.Single(retention.DeletedBefore);
                Assert.Null(deleted.Filter);
                Assert.InRange(deleted.Before, now.AddDays(-3), DateTimeOffset.UtcNow.AddDays(-3));
            }

            // A late event in an hour the original server's retention emptied: built in, it would drop what the restored
            // bucket counts of the events deleted there.
            client = server.CreateAuthenticatedClient();
            var late = RollupPlanner.AlignDown(now.AddDays(-5), TimeSpan.FromHours(1)).AddMinutes(1);
            (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = late, service = "a", message = "late" } }, Ct)).EnsureSuccessStatusCode();
            await server.Services.GetRequiredService<RollupLateEvents>().FlushAsync(Ct);
            var pass = await runner.RunAsync(cancellationToken: Ct);
            Assert.Equal((1, (string?)null), (pass.LateHours, pass.Error));
            Assert.Equal(before, (await QueryRowsAsync(client, Query, now.AddDays(-7), rollup: "kept")).Rows);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(restoredPath, recursive: true);
            Directory.Delete(destination, recursive: true);
        }
    }

    private static async Task IngestEveryFiveMinutesAsync(HttpClient client, DateTimeOffset from, DateTimeOffset to)
    {
        var events = new List<object>();
        var i = 0;
        for (var t = from; t < to; t += TimeSpan.FromMinutes(5), i++)
        {
            events.Add(new { timestamp = t, service = i % 2 == 0 ? "a" : "b", message = "m", Bytes = i });
        }

        (await client.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
    }

    // The rows (JSON) of the query from the rollup named (and checked to be), or from the events (null).
    private static async Task<(string Rows, string? Rollup)> QueryRowsAsync(HttpClient client, string query, DateTimeOffset from, string? rollup)
    {
        var response = await client.PostAsJsonAsync("/api/query", new { query, from, rollups = rollup is not null }, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var used = body.TryGetProperty("rollup", out var r) ? r.GetProperty("name").GetString() : null;
        Assert.Equal(rollup, used);
        return (body.GetProperty("rows").GetRawText(), used);
    }

    // Preflights answer from cached origins: a restore drops them on this node, so a public key it removes stops at once.
    [Fact]
    public async Task A_restore_drops_the_cached_preflight_origins()
    {
        await using var server = BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        var archive = await CreateAsync(admin);
        var key = await admin.PostAsJsonAsync("/api/apikeys", new { title = "web shop", @public = true, allowedOrigins = new[] { "https://shop.example.com" } }, Ct);
        Assert.Equal(HttpStatusCode.Created, key.StatusCode);
        var client = server.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await PreflightAsync(client)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await RestoreAsync(admin, archive)).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await PreflightAsync(client)).StatusCode);

        static Task<HttpResponseMessage> PreflightAsync(HttpClient client)
        {
            var request = new HttpRequestMessage(HttpMethod.Options, "/v1/logs");
            request.Headers.Add("Origin", "https://shop.example.com");
            request.Headers.Add("Access-Control-Request-Method", "POST");
            return client.SendAsync(request, Ct);
        }
    }

    [Fact]
    public async Task A_backup_restored_into_another_server_replaces_its_users_and_signs_them_out()
    {
        var other = Directory.CreateTempSubdirectory("telltail-data-").FullName;
        try
        {
            byte[] archive;
            Dictionary<string, List<string>> source;
            await using (var server = BackupServer(_dataPath, requireApiKey: true))
            {
                await MetadataSamples.PopulateAsync(server, _dataPath);
                archive = await CreateAsync(server.CreateAuthenticatedClient());
                source = await DumpAsync(server);
            }

            await using (var target = BackupServer(other))
            {
                // Its own first admin: a different user id than the backup's admin.
                var admin = target.CreateAuthenticatedClient();
                Assert.Equal(HttpStatusCode.OK, (await RestoreAsync(admin, archive)).StatusCode);
                Assert.Equal(source, await DumpAsync(target));
                Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/api/users", Ct)).StatusCode);

                // The backup's admin signs in (the same password here) and finds the restore in this server's audit log.
                var restoredAdmin = target.CreateAuthenticatedClient();
                var audit = await restoredAdmin.GetFromJsonAsync<JsonElement>("/api/audit?action=backup.restore", Ct);
                Assert.Single(audit.GetProperty("entries").EnumerateArray());
            }

            // Kept across a restart.
            SqliteConnection.ClearAllPools();
            await using (var restarted = BackupServer(other))
            {
                Assert.Equal(source, await DumpAsync(restarted));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(other, recursive: true);
        }
    }

    [Fact]
    public async Task A_wrong_passphrase_a_changed_archive_or_another_file_is_refused_and_changes_nothing()
    {
        await using var server = BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        var archive = await CreateAsync(admin);
        (await admin.PostAsJsonAsync("/api/signals", new { title = "Kept", filter = "@Level = 'Error'" }, Ct)).EnsureSuccessStatusCode();

        await AssertRefusedAsync(admin, archive, "not the right passphrase", HttpStatusCode.BadRequest, "wrong_passphrase");
        foreach (var offset in new[] { 13, 20, 35, archive.Length / 2, archive.Length - 1 })
        {
            // The iteration count, the salt, the nonce, the ciphertext and the tag.
            var changed = archive.ToArray();
            changed[offset] ^= 0x01;
            await AssertRefusedAsync(admin, changed, Passphrase, HttpStatusCode.BadRequest, "wrong_passphrase");
        }

        await AssertRefusedAsync(admin, archive[..^1], Passphrase, HttpStatusCode.BadRequest, "wrong_passphrase");
        await AssertRefusedAsync(admin, archive[..30], Passphrase, HttpStatusCode.BadRequest, "damaged");
        await AssertRefusedAsync(admin, "{\"not\":\"a backup\"}"u8.ToArray(), Passphrase, HttpStatusCode.BadRequest, "not_a_backup");

        // A newer envelope version; version 0 (never written) or an unknown key derivation is damage.
        var newer = archive.ToArray();
        newer[8] = 2;
        await AssertRefusedAsync(admin, newer, Passphrase, HttpStatusCode.Conflict, "newer_format");
        var zero = archive.ToArray();
        zero[8] = 0;
        await AssertRefusedAsync(admin, zero, Passphrase, HttpStatusCode.BadRequest, "damaged");
        var otherKdf = archive.ToArray();
        otherKdf[9] = 2;
        await AssertRefusedAsync(admin, otherKdf, Passphrase, HttpStatusCode.BadRequest, "damaged");

        // A document format below 1, and two rows with one key.
        await AssertRefusedAsync(admin, Rewrite(archive, document => document["format"] = 0), Passphrase, HttpStatusCode.BadRequest, "damaged");
        var twice = Rewrite(archive, document =>
        {
            var users = document["tables"]!["AspNetUsers"]!.AsArray();
            users.Add(users[0]!.DeepClone());
        });
        Assert.Contains("AspNetUsers", await AssertRefusedAsync(admin, twice, Passphrase, HttpStatusCode.BadRequest, "invalid"), StringComparison.Ordinal);

        Assert.Single(await admin.GetFromJsonAsync<List<JsonElement>>("/api/signals", Ct) ?? []);
        var failures = await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=backup.restore&outcome=failure&limit=50", Ct);
        Assert.Equal(14, failures.GetProperty("entries").GetArrayLength());
        Assert.Contains(failures.GetProperty("entries").EnumerateArray(), e => e.GetProperty("details").GetString() == "Refused: wrong passphrase or changed backup");

        var missing = new MultipartFormDataContent { { new StringContent(Passphrase), "passphrase" } };
        var noFile = await admin.PostAsync("/api/admin/backup/restore", missing, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noFile.StatusCode);
        Assert.True((await noFile.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("archive", out _));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/backup", new { passphrase = "short" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_backup_is_a_snapshot_that_holds_back_neither_writers_nor_readers_while_it_is_read()
    {
        await using var server = BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        (await admin.PostAsJsonAsync("/api/signals", new { title = "Before", filter = "@Level = 'Error'" }, Ct)).EnsureSuccessStatusCode();
        using var scope = server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();

        // Once the snapshot is taken (before it is read), a change commits and a read after it sees it, without waiting
        // for the backup (on SQLite a reader lock held meanwhile would make the commit hold back every new reader).
        var (archive, summary) = await MetadataBackup.CreateAsync(db, Passphrase, null, DateTimeOffset.UtcNow, BackupCipher.MinIterations, async () =>
        {
            var timeout = TimeSpan.FromSeconds(10);
            var created = await admin.PostAsJsonAsync("/api/signals", new { title = "During", filter = "@Level = 'Error'" }, Ct).WaitAsync(timeout, Ct);
            created.EnsureSuccessStatusCode();
            var signals = await admin.GetFromJsonAsync<List<JsonElement>>("/api/signals", Ct).WaitAsync(timeout, Ct);
            Assert.Equal(2, signals!.Count);
        }, Ct);

        // The backup is what was there when the snapshot was taken.
        using var input = new GZipStream(new MemoryStream(BackupCipher.Decrypt(archive, Passphrase)), CompressionMode.Decompress);
        var document = JsonNode.Parse(input)!;
        Assert.Equal(["Before"], document["tables"]!["Signals"]!.AsArray().Select(s => s!["Title"]!.GetValue<string>()));
        Assert.Equal(1, summary.Tables.Single(t => t.Table == "Signals").Rows);
    }

    [Fact]
    public async Task A_backup_whose_contents_are_larger_than_a_restore_takes_is_refused_as_too_large()
    {
        await using var server = BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        using var compressed = new MemoryStream();
        await using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var zeros = new byte[1024 * 1024];
            for (var i = 0; i <= MetadataBackup.MaxDocumentBytes / zeros.Length; i++)
            {
                gzip.Write(zeros);
            }
        }

        var archive = BackupCipher.Encrypt(compressed.ToArray(), Passphrase, BackupCipher.MinIterations);
        Assert.Contains("256 MiB", await AssertRefusedAsync(admin, archive, Passphrase, HttpStatusCode.Conflict, "too_large"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_newer_schema_or_an_archive_without_an_enabled_admin_is_refused()
    {
        await using var server = BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        server.CreateAuthenticatedClient(Role.Editor, "editor");
        var archive = await CreateAsync(admin);

        var newer = Rewrite(archive, document => document["migration"] = "29991231235959_FromTheFuture");
        var refused = await AssertRefusedAsync(admin, newer, Passphrase, HttpStatusCode.Conflict, "newer_schema");
        Assert.Contains("FromTheFuture", refused, StringComparison.Ordinal);

        var newerFormat = Rewrite(archive, document => document["format"] = MetadataBackup.Format + 1);
        await AssertRefusedAsync(admin, newerFormat, Passphrase, HttpStatusCode.Conflict, "newer_format");

        // Every user disabled, or the admin demoted: no one could manage the server.
        var disabled = Rewrite(archive, document =>
        {
            foreach (var user in document["tables"]!["AspNetUsers"]!.AsArray())
            {
                user!["Disabled"] = true;
            }
        });
        await AssertRefusedAsync(admin, disabled, Passphrase, HttpStatusCode.BadRequest, "no_admin");
        var demoted = Rewrite(archive, document =>
        {
            foreach (var link in document["tables"]!["AspNetUserRoles"]!.AsArray())
            {
                link!["RoleId"] = Role.Id(Role.Viewer);
            }
        });
        await AssertRefusedAsync(admin, demoted, Passphrase, HttpStatusCode.BadRequest, "no_admin");

        // Rows that don't fit (a role link to a user that isn't there) roll the whole restore back.
        var dangling = Rewrite(archive, document => document["tables"]!["AspNetUserRoles"]!.AsArray().Add(new JsonObject { ["UserId"] = "nobody", ["RoleId"] = Role.Id(Role.Viewer) }));
        await AssertRefusedAsync(admin, dangling, Passphrase, HttpStatusCode.BadRequest, "invalid");
        var unknownColumn = Rewrite(archive, document => document["tables"]!["Signals"]!.AsArray().Add(new JsonObject { ["Id"] = 1, ["Nonsense"] = 1 }));
        await AssertRefusedAsync(admin, unknownColumn, Passphrase, HttpStatusCode.BadRequest, "damaged");

        Assert.Equal(2, (await admin.GetFromJsonAsync<List<JsonElement>>("/api/users", Ct))!.Count);
    }

    [Fact]
    public async Task A_backup_from_an_older_schema_restores_with_what_was_added_since_at_its_defaults()
    {
        await using var server = BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        (await admin.PostAsJsonAsync("/api/alerts", new { title = "Errors", query = "@Level = 'Error'", @operator = ">", threshold = 3, window = "1m", interval = "1m", suppressFor = "5m" }, Ct))
            .EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync("/api/redaction", new { rules = new[] { new { pattern = "pin", action = "mask" } } }, Ct)).EnsureSuccessStatusCode();
        var archive = await CreateAsync(admin);

        // As taken before per-group alerts: no AlertGroups table or group columns. (The redaction settings table is left
        // out too, to show a table missing from a backup gets the rows a new database starts with.)
        var older = Rewrite(archive, document =>
        {
            document["migration"] = "20261206105215_Plugins";
            var tables = document["tables"]!.AsObject();
            tables.Remove("AlertGroups");
            tables.Remove("RedactionSettings");
            foreach (var rule in tables["AlertRules"]!.AsArray())
            {
                rule!.AsObject().Remove("GroupsCapped");
            }
        });

        // Columns or tables this schema doesn't have would be lost: refused, older or not.
        var extraColumn = Rewrite(older, document => document["tables"]!["AlertRules"]![0]!["WebhookUrl"] = "https://hooks.example.com/x");
        Assert.Contains("WebhookUrl", await AssertRefusedAsync(admin, extraColumn, Passphrase, HttpStatusCode.BadRequest, "damaged"), StringComparison.Ordinal);
        var extraTable = Rewrite(older, document => document["tables"]!["AlertWebhooks"] = new JsonArray());
        Assert.Contains("AlertWebhooks", await AssertRefusedAsync(admin, extraTable, Passphrase, HttpStatusCode.BadRequest, "damaged"), StringComparison.Ordinal);

        var response = await RestoreAsync(admin, older);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Plugins", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("schema").GetString());
        Assert.Equal("Errors", (await admin.GetFromJsonAsync<List<JsonElement>>("/api/alerts", Ct))![0].GetProperty("title").GetString());
        var redaction = await admin.GetFromJsonAsync<JsonElement>("/api/redaction", Ct);
        Assert.Equal(redaction.GetProperty("defaults").GetRawText(), redaction.GetProperty("rules").GetRawText());
    }

    [Fact]
    public async Task A_backup_older_than_the_last_migration_that_moved_data_is_refused()
    {
        await using var server = BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        (await admin.PostAsJsonAsync("/api/signals", new { title = "Kept", filter = "@Level = 'Error'" }, Ct)).EnsureSuccessStatusCode();
        var archive = await CreateAsync(admin);

        // Before NotificationChannels moved the rules' webhooks into channels (and AlertChannelDelivery copied each
        // rule's delivery state onto its links): restoring it with defaults would drop them. Its rows here are today's,
        // as a forged or hand-made backup's would be; the schema alone decides.
        var tooOld = Rewrite(archive, document => document["migration"] = "20261203044618_NotificationChannels");
        var title = await AssertRefusedAsync(admin, tooOld, Passphrase, HttpStatusCode.Conflict, "older_schema");
        Assert.Contains(MetadataBackup.RestorableFrom, title, StringComparison.Ordinal);
        var postgresOnly = Rewrite(archive, document => document["migration"] = "20261203050922_InitialPostgres");
        await AssertRefusedAsync(admin, postgresOnly, Passphrase, HttpStatusCode.Conflict, "older_schema");
        Assert.Single(await admin.GetFromJsonAsync<List<JsonElement>>("/api/signals", Ct) ?? []);

        // The floor itself restores; it is a migration of both providers.
        var floor = Rewrite(archive, document => document["migration"] = "20261203210149_" + MetadataBackup.RestorableFrom);
        Assert.Equal(HttpStatusCode.OK, (await RestoreAsync(admin, floor)).StatusCode);
        var migrations = typeof(MetadataDbContext).Assembly.GetTypes()
            .Select(t => (Context: t.GetCustomAttribute<DbContextAttribute>()?.ContextType, Id: t.GetCustomAttribute<MigrationAttribute>()?.Id))
            .Where(m => m.Id is not null)
            .ToList();
        Assert.Contains(migrations, m => m.Context == typeof(SqliteMetadataDbContext) && m.Id!.EndsWith("_" + MetadataBackup.RestorableFrom, StringComparison.Ordinal));
        Assert.Contains(migrations, m => m.Context == typeof(PostgresMetadataDbContext) && m.Id!.EndsWith("_" + MetadataBackup.RestorableFrom, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_backup_or_restore_while_a_writer_holds_the_store_is_refused_as_busy_and_leaves_no_copy()
    {
        byte[] archive;
        await using (var server = BackupServer(_dataPath))
        {
            archive = await CreateAsync(server.CreateAuthenticatedClient());
        }

        // Requests wait a second for a lock (not 30), and with sign-in off nothing else reads the store while it's held.
        var database = new SqliteConnectionStringBuilder(SqliteMetadataDbContext.ConnectionString(_dataPath)) { DefaultTimeout = 1, Pooling = false }.ToString();
        await using var open = BackupServer(
            _dataPath,
            new Dictionary<string, string> { ["Auth:Enabled"] = "false" },
            services: services => services.ConfigureDbContext<SqliteMetadataDbContext>(options => options.UseSqlite(database)));
        open.Services.GetRequiredService<MetadataBackups>().BusyTimeout = TimeSpan.FromSeconds(1);
        var client = open.CreateClient();
        var copies = Path.Combine(_dataPath, ".backup-tmp");

        async Task AssertBusyAsync(string backupRefused)
        {
            // The refusal itself is recorded best effort (the store is still busy): 409, never 500.
            var created = await client.PostAsJsonAsync("/api/admin/backup", new { passphrase = Passphrase }, Ct);
            Assert.Equal(HttpStatusCode.Conflict, created.StatusCode);
            var problem = await created.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal("busy", problem.GetProperty("code").GetString());
            Assert.Contains(backupRefused, problem.GetProperty("title").GetString(), StringComparison.Ordinal);
            Assert.Empty(Directory.Exists(copies) ? Directory.EnumerateDirectories(copies, MetadataBackup.CopyFolderPrefix + "*") : []);
            await AssertRefusedAsync(client, archive, Passphrase, HttpStatusCode.Conflict, "busy");
        }

        // What follows relies on WAL, where a writer doesn't hold back readers.
        await using (var mode = new SqliteConnection(database))
        {
            await mode.OpenAsync(Ct);
            await using var query = mode.CreateCommand();
            query.CommandText = "PRAGMA journal_mode";
            Assert.True("wal".Equals(await query.ExecuteScalarAsync(Ct) as string, StringComparison.OrdinalIgnoreCase), "The metadata store isn't in WAL mode: a writer would hold back the backup's copy.");
        }

        // A writer holds the store (WAL: readers go on): the copy is taken, but the backup can't be recorded, so it isn't
        // handed out; the restore can't take the write lock.
        await using (var writer = await LockAsync(database, "BEGIN EXCLUSIVE"))
        {
            await AssertBusyAsync("couldn't be recorded");
        }

        // Readers are held back too: the copy can't be taken.
        await using (var holder = await LockAsync(database, "PRAGMA locking_mode=EXCLUSIVE; BEGIN EXCLUSIVE; UPDATE \"RetentionSettings\" SET \"Id\" = \"Id\""))
        {
            await AssertBusyAsync("no backup was made");
        }

        // Once the lock is gone both work, and the copy is made beside the database and deleted.
        Assert.True(BackupCipher.LooksLikeArchive(await CreateAsync(client)));
        Assert.True(Directory.Exists(copies));
        Assert.Empty(Directory.EnumerateDirectories(copies, MetadataBackup.CopyFolderPrefix + "*"));
        Assert.Equal(HttpStatusCode.OK, (await RestoreAsync(client, archive)).StatusCode);

        static async Task<SqliteConnection> LockAsync(string database, string sql)
        {
            var connection = new SqliteConnection(database);
            await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(Ct);
            return connection;
        }
    }

    [Fact]
    public async Task A_backup_deletes_copies_a_crash_left_once_they_are_an_hour_old()
    {
        await using var server = BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        var copies = Path.Combine(_dataPath, ".backup-tmp");
        var stale = Directory.CreateDirectory(Path.Combine(copies, MetadataBackup.CopyFolderPrefix + "stale"));
        File.WriteAllText(Path.Combine(stale.FullName, "metadata.db"), "left behind");
        stale.LastWriteTimeUtc = DateTime.UtcNow.AddHours(-2);
        var recent = Directory.CreateDirectory(Path.Combine(copies, MetadataBackup.CopyFolderPrefix + "recent"));
        var other = Directory.CreateDirectory(Path.Combine(copies, "not-a-copy"));
        other.LastWriteTimeUtc = DateTime.UtcNow.AddHours(-2);

        await CreateAsync(admin);

        Assert.Equal([other.FullName, recent.FullName], Directory.EnumerateDirectories(copies).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_backup_file_larger_than_a_restore_takes_is_refused_as_too_large()
    {
        await using var server = BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        using var form = new MultipartFormDataContent
        {
            { new StreamContent(new ZeroStream(MetadataBackup.MaxArchiveBytes + 1)), "archive", "backup.ttbackup" },
            { new StringContent(Passphrase), "passphrase" },
        };

        var response = await admin.PostAsync("/api/admin/backup/restore", form, Ct);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("too_large", problem.GetProperty("code").GetString());
        Assert.Contains("256 MiB", problem.GetProperty("title").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restore_form_that_cant_be_read_is_invalid_not_too_large()
    {
        await using var server = BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        var archive = await CreateAsync(admin);

        // A multipart type without a boundary: the form can't be read, whatever its size.
        using var content = new ByteArrayContent(archive);
        content.Headers.ContentType = new("multipart/form-data");
        var response = await admin.PostAsync("/api/admin/backup/restore", content, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(problem.GetProperty("errors").TryGetProperty("archive", out _));
        Assert.False(problem.TryGetProperty("code", out _));
    }

    [Fact]
    public async Task A_restore_waits_for_saves_in_progress_runs_one_at_a_time_and_drops_what_was_read_before_it()
    {
        await using var server = BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        var archive = await CreateAsync(admin);
        var restores = server.Services.GetRequiredService<MetadataRestoreGate>();

        // An alert evaluation (or HTTP check run) on this node is saving: the restore waits for it.
        var readBefore = restores.Generation;
        var saving = await restores.TryEnterAsync(readBefore, Ct);
        Assert.NotNull(saving);
        var first = RestoreAsync(admin, archive);
        await WaitUntilAsync(() => restores.Generation != readBefore);
        await Task.Delay(200, Ct);
        Assert.False(first.IsCompleted);

        // Meanwhile another restore is refused, and nothing saves.
        await AssertRefusedAsync(admin, archive, Passphrase, HttpStatusCode.Conflict, "busy");
        var waiting = restores.TryEnterAsync(restores.Generation, Ct);
        Assert.False(waiting.IsCompleted);

        saving!.Dispose();
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);

        // What was read before or during the restore isn't saved over the restored rows.
        Assert.Null(await waiting);
        Assert.Null(await restores.TryEnterAsync(readBefore, Ct));
        using var after = await restores.TryEnterAsync(restores.Generation, Ct);
        Assert.NotNull(after);
    }

    [Fact]
    public async Task An_alert_evaluation_that_read_its_rule_before_a_restore_is_not_saved()
    {
        await using var server = BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        var created = await admin.PostAsJsonAsync("/api/alerts", new { title = "Errors", query = "@Level = 'Error'", @operator = ">", threshold = 3, window = "1m", interval = "1m", suppressFor = "5m" }, Ct);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        var restores = server.Services.GetRequiredService<MetadataRestoreGate>();
        var runner = server.Services.GetRequiredService<TellTail.Alerts.AlertRunner>();

        async Task<DateTimeOffset?> LastEvaluatedAsync()
        {
            using var scope = server.Services.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AlertRules.AsNoTracking().SingleAsync(r => r.Id == id, Ct)).LastEvaluatedAt;
        }

        // Read and evaluated while the metadata is being restored: its outcome waits, then is dropped.
        Task<bool> evaluation;
        using (await restores.PauseAsync(Ct))
        {
            evaluation = runner.EvaluateAsync(id, DateTimeOffset.UtcNow, Ct);
            await Task.Delay(500, Ct);
            Assert.False(evaluation.IsCompleted);
        }

        Assert.True(await evaluation);
        Assert.Null(await LastEvaluatedAsync());

        Assert.True(await runner.EvaluateAsync(id, DateTimeOffset.UtcNow, Ct));
        Assert.NotNull(await LastEvaluatedAsync());
    }

    [Fact]
    public async Task A_restore_whose_audit_entry_fails_changes_nothing_and_unexpected_failures_are_audited()
    {
        var audit = new SwitchableAuditLog();
        await using var server = BackupServer(_dataPath, services: services => services.AddSingleton<IAuditLog>(audit));
        var admin = server.CreateAuthenticatedClient();
        var archive = await CreateAsync(admin);
        (await admin.PostAsJsonAsync("/api/signals", new { title = "Kept", filter = "@Level = 'Error'" }, Ct)).EnsureSuccessStatusCode();

        // The restore's own entry fails: the restore is rolled back, and the failure is recorded (here: tried).
        audit.FailOn = AuditOutcome.Success;
        try
        {
            Assert.Equal(HttpStatusCode.InternalServerError, (await RestoreAsync(admin, archive)).StatusCode);
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Audit store unavailable", StringComparison.Ordinal))
        {
            // The test server rethrows what the request threw.
        }

        Assert.Single(await admin.GetFromJsonAsync<List<JsonElement>>("/api/signals", Ct) ?? []);
        Assert.Contains(audit.Recorded, e => e is (AuditActions.BackupRestore, AuditOutcome.Failure, "Failed: unexpected error (see the server log); nothing was restored"));

        audit.FailOn = null;
        Assert.Equal(HttpStatusCode.OK, (await RestoreAsync(admin, archive)).StatusCode);
        Assert.Empty(await admin.GetFromJsonAsync<List<JsonElement>>("/api/signals", Ct) ?? []);
    }

    [Fact]
    public async Task A_restore_that_times_out_waiting_for_a_lock_is_refused_as_busy_and_audited()
    {
        // As PostgreSQL's command timeout ends the restore's LOCK TABLE behind a long reader (or its commit): here the
        // restore's audit entry, written in its transaction, times out the same way.
        var audit = new SwitchableAuditLog
        {
            Failure = _ => new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt")),
        };
        await using var server = BackupServer(_dataPath, services: services => services.AddSingleton<IAuditLog>(audit));
        var admin = server.CreateAuthenticatedClient();
        var archive = await CreateAsync(admin);
        (await admin.PostAsJsonAsync("/api/signals", new { title = "Kept", filter = "@Level = 'Error'" }, Ct)).EnsureSuccessStatusCode();

        audit.FailOn = AuditOutcome.Success;
        await AssertRefusedAsync(admin, archive, Passphrase, HttpStatusCode.Conflict, "busy");
        Assert.Single(await admin.GetFromJsonAsync<List<JsonElement>>("/api/signals", Ct) ?? []);
        Assert.Contains(audit.Recorded, e => e is (AuditActions.BackupRestore, AuditOutcome.Failure, "Refused: busy (another restore, or a database lock)"));
        Assert.DoesNotContain(audit.Recorded, e => e.Details?.Contains("unexpected error", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void Lock_and_command_timeouts_are_busy()
    {
        Assert.True(MetadataBackup.IsBusy(new NpgsqlException("Exception while reading from stream", new TimeoutException())));
        Assert.True(MetadataBackup.IsBusy(new InvalidOperationException("Wrapped.", Postgres(PostgresErrorCodes.LockNotAvailable))));
        Assert.True(MetadataBackup.IsBusy(Postgres(PostgresErrorCodes.DeadlockDetected)));
        Assert.True(MetadataBackup.IsBusy(new SqliteException("database is locked", 5)));
        Assert.False(MetadataBackup.IsBusy(new NpgsqlException("Exception while reading from stream", new IOException())));
        Assert.False(MetadataBackup.IsBusy(Postgres(PostgresErrorCodes.QueryCanceled)));
        Assert.False(MetadataBackup.IsBusy(null));

        static PostgresException Postgres(string sqlState) => new("Refused.", "ERROR", "ERROR", sqlState);
    }

    [Fact]
    public async Task Only_admins_back_up_and_restore_and_both_are_audited_without_the_passphrase()
    {
        await using var server = BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        foreach (var role in new[] { Role.Editor, Role.Viewer })
        {
            var client = server.CreateAuthenticatedClient(role);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/backup", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/admin/backup", new { passphrase = Passphrase }, Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await RestoreAsync(client, [1, 2, 3])).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await server.CreateClient().GetAsync("/api/admin/backup", Ct)).StatusCode);

        var created = await admin.PostAsJsonAsync("/api/admin/backup", new { passphrase = Passphrase }, Ct);
        Assert.Contains("no-store", created.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        Assert.Matches(@"^telltail-metadata-\d{8}-\d{6}-\d{3}\.ttbackup$", created.Content.Headers.ContentDisposition!.FileNameStar);
        Assert.Equal(HttpStatusCode.OK, (await RestoreAsync(admin, await created.Content.ReadAsByteArrayAsync(Ct))).StatusCode);

        var entries = (await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=backup", Ct)).GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal([AuditActions.BackupRestore, AuditActions.BackupCreate], entries.Select(e => e.GetProperty("action").GetString()));
        Assert.All(entries, e => Assert.Equal("admin", e.GetProperty("actor").GetProperty("name").GetString()));
        Assert.Matches(@"^\d+ rows in 40 tables; schema \w+$", entries[1].GetProperty("details").GetString());
        Assert.Matches(@"^\d+ rows in 40 tables from a backup taken .+ \(schema \w+, Sqlite\)$", entries[0].GetProperty("details").GetString());
        Assert.DoesNotContain(Passphrase, string.Join("\n", entries.Select(e => e.GetRawText())), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scheduled_backups_are_written_at_startup_then_kept_by_count_and_age()
    {
        var folder = Path.Combine(_dataPath, "backups");
        Directory.CreateDirectory(folder);
        var old = Path.Combine(folder, "telltail-metadata-20200101-000000-000.ttbackup");
        await File.WriteAllBytesAsync(old, [1], Ct);
        await File.WriteAllBytesAsync(Path.Combine(folder, "notes.txt"), [1], Ct);
        await using var server = BackupServer(_dataPath, new Dictionary<string, string>
        {
            ["Backup:Enabled"] = "true",
            ["Backup:Passphrase"] = Passphrase,
            ["Backup:Retain"] = "2",
            ["Backup:MaxAge"] = "7.00:00:00",
        });
        var admin = server.CreateAuthenticatedClient();
        var backups = server.Services.GetRequiredService<MetadataBackups>();

        // The newest in the folder is years old: one is due at once (and the old one is past MaxAge).
        await WaitUntilAsync(() => backups.LastRun is not null);
        Assert.True(backups.LastRun!.Succeeded, backups.LastRun.Error);
        Assert.False(File.Exists(old));

        await backups.RunScheduledAsync(Ct);
        var last = await backups.RunScheduledAsync(Ct);
        Assert.True(last.Succeeded, last.Error);
        var files = Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(3, files.Count);
        Assert.Contains("notes.txt", files);
        Assert.Equal(last.File, files[^1]);

        var status = await admin.GetFromJsonAsync<JsonElement>("/api/admin/backup", Ct);
        Assert.True(status.GetProperty("schedule").GetProperty("enabled").GetBoolean());
        Assert.Equal(Path.GetFullPath(folder), status.GetProperty("schedule").GetProperty("directory").GetString());
        Assert.Equal(last.File, status.GetProperty("files")[0].GetProperty("name").GetString());
        Assert.Equal(2, status.GetProperty("files").GetArrayLength());
        Assert.True(status.GetProperty("lastRun").GetProperty("succeeded").GetBoolean());
        Assert.True(status.GetProperty("nextRunAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddHours(23));

        // A scheduled backup restores with the configured passphrase; writing them is audited as the system.
        Assert.Equal(HttpStatusCode.OK, (await RestoreAsync(admin, await File.ReadAllBytesAsync(Path.Combine(folder, last.File!), Ct))).StatusCode);
        var audit = await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=backup.create", Ct);
        Assert.All(audit.GetProperty("entries").EnumerateArray(), e =>
        {
            Assert.Equal(("system", "scheduled backup"), (e.GetProperty("actor").GetProperty("type").GetString(), e.GetProperty("actor").GetProperty("name").GetString()));
            Assert.StartsWith("Scheduled: telltail-metadata-", e.GetProperty("details").GetString(), StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Retention_keeps_the_backup_just_written_even_when_another_file_is_named_newer()
    {
        // A file named for a time ahead of this server's clock (copied from another server, or a clock set back).
        var folder = Path.Combine(_dataPath, "backups");
        Directory.CreateDirectory(folder);
        var ahead = Path.Combine(folder, "telltail-metadata-29990101-000000-000.ttbackup");
        await File.WriteAllBytesAsync(ahead, [1], Ct);
        await using var server = BackupServer(_dataPath, new Dictionary<string, string> { ["Backup:Passphrase"] = Passphrase, ["Backup:Retain"] = "1" });

        var run = await server.Services.GetRequiredService<MetadataBackups>().RunScheduledAsync(Ct);
        Assert.True(run.Succeeded, run.Error);
        Assert.Equal([run.File], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_scheduled_backup_deletes_only_temporary_files_older_than_an_interval()
    {
        // A crash left the old one; the new one may be another leader's, still being written to a shared folder.
        var folder = Path.Combine(_dataPath, "backups");
        Directory.CreateDirectory(folder);
        var crashed = Path.Combine(folder, "telltail-metadata-20200101-000000-000.ttbackup.tmp");
        var writing = Path.Combine(folder, "telltail-metadata-29990101-000000-000.ttbackup.tmp");
        await File.WriteAllBytesAsync(crashed, [1], Ct);
        await File.WriteAllBytesAsync(writing, [1], Ct);
        File.SetLastWriteTimeUtc(crashed, DateTime.UtcNow.AddDays(-2));
        await using var server = BackupServer(_dataPath, new Dictionary<string, string> { ["Backup:Passphrase"] = Passphrase });

        var run = await server.Services.GetRequiredService<MetadataBackups>().RunScheduledAsync(Ct);
        Assert.True(run.Succeeded, run.Error);
        Assert.False(File.Exists(crashed));
        Assert.True(File.Exists(writing));
    }

    [Fact]
    public async Task A_failed_scheduled_backup_is_logged_audited_and_degrades_health_until_one_succeeds()
    {
        var passphraseFile = Path.Combine(_dataPath, "passphrase.txt");
        await using var server = BackupServer(_dataPath, new Dictionary<string, string>
        {
            ["Backup:Enabled"] = "true",
            ["Backup:PassphraseFile"] = passphraseFile,
        });
        var admin = server.CreateAuthenticatedClient();
        var backups = server.Services.GetRequiredService<MetadataBackups>();
        await WaitUntilAsync(() => backups.LastRun is not null);

        var failed = backups.LastRun!;
        Assert.False(failed.Succeeded);
        Assert.Contains("passphrase.txt", failed.Error, StringComparison.Ordinal);
        Assert.Equal("Degraded", await server.CreateClient().GetStringAsync("/health/ready", Ct));
        var status = await admin.GetFromJsonAsync<JsonElement>("/api/admin/backup", Ct);
        Assert.False(status.GetProperty("lastRun").GetProperty("succeeded").GetBoolean());
        Assert.Empty(status.GetProperty("files").EnumerateArray());
        var audit = await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=backup.create&outcome=failure", Ct);
        Assert.Single(audit.GetProperty("entries").EnumerateArray());

        await File.WriteAllTextAsync(passphraseFile, "short\n", Ct);
        Assert.Contains("at least 12 characters", (await backups.RunScheduledAsync(Ct)).Error, StringComparison.Ordinal);
        await File.WriteAllTextAsync(passphraseFile, Passphrase + "\n", Ct);
        var run = await backups.RunScheduledAsync(Ct);
        Assert.True(run.Succeeded, run.Error);
        Assert.Equal("Healthy", await server.CreateClient().GetStringAsync("/health/ready", Ct));
        Assert.Equal(HttpStatusCode.OK, (await RestoreAsync(admin, await File.ReadAllBytesAsync(Path.Combine(_dataPath, "backups", run.File!), Ct))).StatusCode);
    }

    [Theory]
    [InlineData("Interval", "00:00:30", "Interval must be from 1 minute to 30 days")]
    [InlineData("Retain", "0", "Retain must be at least 1")]
    [InlineData("Enabled", "true", "Enabled needs Passphrase")]
    public void Invalid_settings_stop_the_server(string key, string value, string message)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Testing" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [$"Backup:{key}"] = value });
        builder.AddMetadataBackups();
        using var host = builder.Build();
        var error = Assert.Throws<OptionsValidationException>(() => host.Services.GetRequiredService<IOptions<BackupOptions>>().Value);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    /// <summary>A server on <paramref name="dataPath"/> whose backups use the fewest key derivation iterations allowed (fast tests).</summary>
    internal static TellTailFactory BackupServer(
        string dataPath, IReadOnlyDictionary<string, string>? settings = null, bool requireApiKey = false, Action<IServiceCollection>? services = null)
    {
        var all = new Dictionary<string, string>(settings ?? new Dictionary<string, string>()) { ["Alerts:Enabled"] = "false" };
        var server = TellTailFactory.WithDataPath(dataPath, all, requireApiKey, services);
        server.Services.GetRequiredService<MetadataBackups>().Iterations = BackupCipher.MinIterations;
        return server;
    }

    internal static async Task<byte[]> CreateAsync(HttpClient admin)
    {
        var response = await admin.PostAsJsonAsync("/api/admin/backup", new { passphrase = Passphrase }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadAsByteArrayAsync(Ct);
    }

    internal static async Task<HttpResponseMessage> RestoreAsync(HttpClient client, byte[] archive, string passphrase = Passphrase)
    {
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(archive), "archive", "backup.ttbackup" },
            { new StringContent(passphrase), "passphrase" },
        };
        return await client.PostAsync("/api/admin/backup/restore", form, Ct);
    }

    /// <summary>
    /// Every table a backup holds (not the audit log, which each request adds to, the sign-in keys, the used SAML messages,
    /// the object storage inputs' progress or the late events' hours) as sorted JSON rows; the retention settings without
    /// how far retention may have deleted events (about the server's own events: a restore keeps it, adding the backup's), and
    /// rollups without their data key (a restore gives a new one to each the server doesn't build).
    /// </summary>
    internal static async Task<Dictionary<string, List<string>>> DumpAsync(TellTailFactory server)
    {
        using var scope = server.Services.CreateScope();
        var dump = await MetadataSamples.DumpAsync(scope.ServiceProvider.GetRequiredService<MetadataDbContext>());
        dump.Remove("AuditEntries");
        dump.Remove("DataProtectionKeys");
        dump.Remove("UsedSamlMessages");
        dump.Remove("S3Inputs");
        dump.Remove("S3InputObjects");
        dump.Remove("RollupLateHours");
        void Without(string table, params string[] columns) => dump[table] = [.. dump[table].Select(row =>
        {
            var values = JsonNode.Parse(row)!.AsObject();
            foreach (var column in columns)
            {
                values.Remove(column);
            }

            return values.ToJsonString();
        })];
        Without("RetentionSettings", nameof(TellTail.Data.Retention.RetentionSettings.DeletedBefore));
        Without("Rollups", nameof(TellTail.Data.Rollups.RollupDefinition.DataKey), nameof(TellTail.Data.Rollups.RollupDefinition.DataKeyAt));
        return dump;
    }

    /// <summary>The archive with its JSON document changed by <paramref name="change"/>, encrypted again.</summary>
    private static byte[] Rewrite(byte[] archive, Action<JsonObject> change)
    {
        using var input = new GZipStream(new MemoryStream(BackupCipher.Decrypt(archive, Passphrase)), CompressionMode.Decompress);
        var document = JsonNode.Parse(input)!.AsObject();
        change(document);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(document.ToJsonString()));
        }

        return BackupCipher.Encrypt(output.ToArray(), Passphrase, BackupCipher.MinIterations);
    }

    /// <summary>Asserts the restore is refused with <paramref name="status"/> and <paramref name="code"/>; returns its title.</summary>
    private static async Task<string> AssertRefusedAsync(HttpClient admin, byte[] archive, string passphrase, HttpStatusCode status, string code)
    {
        var response = await RestoreAsync(admin, archive, passphrase);
        Assert.Equal(status, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(code, problem.GetProperty("code").GetString());
        return problem.GetProperty("title").GetString()!;
    }

    private static async Task IngestAsync(TellTailFactory server, string token, params object[] events)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/json") { Content = JsonContent.Create(events) };
        request.Headers.Authorization = new("Bearer", token);
        (await server.CreateClient().SendAsync(request, Ct)).EnsureSuccessStatusCode();
    }

    /// <summary>The messages of the events matching <paramref name="filter"/>, once at least <paramref name="count"/> are stored (and a moment more).</summary>
    private static async Task<List<string>> WaitForEventsAsync(HttpClient client, string filter, int count)
    {
        for (var attempt = 0; ; attempt++)
        {
            var page = await client.GetFromJsonAsync<EventPageDto>($"/api/events?filter={Uri.EscapeDataString(filter)}", Ct);
            if (page!.Events.Count >= count || attempt >= 100)
            {
                await Task.Delay(200, Ct);
                page = await client.GetFromJsonAsync<EventPageDto>($"/api/events?filter={Uri.EscapeDataString(filter)}", Ct);
                return [.. page!.Events.Select(e => e.Message)];
            }

            await Task.Delay(100, Ct);
        }
    }

    /// <summary>Keeps what is recorded; throws (as a lost database connection would) for entries of <see cref="FailOn"/>.</summary>
    private sealed class SwitchableAuditLog : IAuditLog
    {
        public AuditOutcome? FailOn { get; set; }

        /// <summary>What it throws (default: an <see cref="InvalidOperationException"/>).</summary>
        public Func<string, Exception> Failure { get; set; } = action => new InvalidOperationException($"Audit store unavailable ({action}).");

        public System.Collections.Concurrent.ConcurrentQueue<(string Action, AuditOutcome Outcome, string? Details)> Recorded { get; } = new();

        public Task RecordAsync(
            string action,
            AuditTarget? target = null,
            string? details = null,
            AuditOutcome outcome = AuditOutcome.Success,
            AuditActor? actor = null,
            CancellationToken cancellationToken = default)
        {
            if (FailOn == outcome)
            {
                throw Failure(action);
            }

            Recorded.Enqueue((action, outcome, details));
            return Task.CompletedTask;
        }
    }

    /// <summary><paramref name="length"/> zero bytes, read without holding them.</summary>
    private sealed class ZeroStream(long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, length - _position);
            Array.Clear(buffer, offset, read);
            _position += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; !condition(); attempt++)
        {
            Assert.True(attempt < 300, "Timed out waiting.");
            await Task.Delay(50, Ct);
        }
    }
}
