using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TellTail.Data;
using TellTail.Data.Signals;
using static TellTail.IntegrationTests.BackupTests;

namespace TellTail.IntegrationTests;

/// <summary>Metadata backups between SQLite and PostgreSQL, both ways; identity sequences after a restore. Unavailable without Docker.</summary>
public sealed class PostgresBackupTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _sqlitePath = Directory.CreateTempSubdirectory("telltail-data-").FullName;
    private readonly string _postgresPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;
    private readonly string _copyPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        NpgsqlConnection.ClearAllPools();
        foreach (var path in new[] { _sqlitePath, _postgresPath, _copyPath })
        {
            Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task A_sqlite_backup_restores_into_postgres_and_back_with_every_row()
    {
        if (!postgres.Available)
        {
            Assert.Skip("Docker is not available.");
        }

        var settings = new Dictionary<string, string>
        {
            ["Metadata:Provider"] = "Postgres",
            ["Metadata:ConnectionString"] = postgres.NewDatabase(),
        };
        byte[] archive;
        Dictionary<string, List<string>> source;
        MetadataSamples.Sample sample;
        await using (var server = BackupServer(_sqlitePath, requireApiKey: true))
        {
            sample = await MetadataSamples.PopulateAsync(server, _sqlitePath);
            archive = await CreateAsync(server.CreateAuthenticatedClient());
            source = await DumpAsync(server);
        }

        byte[] fromPostgres;
        await using (var server = BackupServer(_postgresPath, settings))
        {
            var admin = server.CreateAuthenticatedClient();

            // Ids used on this server before the restore aren't handed out again.
            for (var i = 0; i < sample.DashboardId + 3; i++)
            {
                (await admin.PostAsJsonAsync("/api/dashboards", new { title = $"Before {i}", panels = Array.Empty<object>() }, Ct)).EnsureSuccessStatusCode();
            }

            var response = await RestoreAsync(admin, archive);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("Sqlite", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("provider").GetString());
            Assert.Equal(source, await DumpAsync(server));

            // This server's first admin was replaced by the backup's (the same name and password here).
            Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/api/users", Ct)).StatusCode);
            admin = server.CreateAuthenticatedClient();
            var created = await admin.PostAsJsonAsync("/api/dashboards", new { title = "After", panels = Array.Empty<object>() }, Ct);
            Assert.Equal(sample.DashboardId + 4, (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32());
            (await admin.DeleteAsync($"/api/dashboards/{sample.DashboardId + 4}", Ct)).EnsureSuccessStatusCode();

            // Restoring again over metadata that is already there.
            Assert.Equal(HttpStatusCode.OK, (await RestoreAsync(admin, archive)).StatusCode);
            Assert.Equal(source, await DumpAsync(server));
            fromPostgres = await CreateAsync(admin);
        }

        await using (var server = BackupServer(_copyPath))
        {
            var admin = server.CreateAuthenticatedClient();
            var response = await RestoreAsync(admin, fromPostgres);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("Postgres", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("provider").GetString());
            Assert.Equal(source, await DumpAsync(server));
        }
    }

    [Fact]
    public async Task A_refused_restore_leaves_postgres_unchanged()
    {
        if (!postgres.Available)
        {
            Assert.Skip("Docker is not available.");
        }

        var settings = new Dictionary<string, string>
        {
            ["Metadata:Provider"] = "Postgres",
            ["Metadata:ConnectionString"] = postgres.NewDatabase(),
        };
        await using var server = BackupServer(_postgresPath, settings);
        var admin = server.CreateAuthenticatedClient();
        var archive = await CreateAsync(admin);
        (await admin.PostAsJsonAsync("/api/signals", new { title = "Kept", filter = "@Level = 'Error'" }, Ct)).EnsureSuccessStatusCode();
        var before = await DumpAsync(server);

        Assert.Equal(HttpStatusCode.BadRequest, (await RestoreAsync(admin, archive, "not the right passphrase")).StatusCode);
        byte[] tooLong;
        Assert.Equal(before, await DumpAsync(server));

        // A value PostgreSQL refuses (longer than its column) fails the insert: the transaction rolls back.
        await using (var sqlite = BackupServer(_sqlitePath))
        {
            var sqliteAdmin = sqlite.CreateAuthenticatedClient();
            (await sqliteAdmin.PostAsJsonAsync("/api/signals", new { title = "Long", filter = "@Level = 'Error'" }, Ct)).EnsureSuccessStatusCode();
            using (var scope = sqlite.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
                var signal = db.Signals.Single();
                signal.Title = new string('x', Signal.MaxTitleLength + 1);
                await db.SaveChangesAsync(Ct);
            }

            tooLong = await CreateAsync(sqliteAdmin);
        }

        var refused = await RestoreAsync(admin, tooLong);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("invalid", (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        Assert.Equal(before, await DumpAsync(server));
    }
}
