using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TellTail.Core.Templates;
using TellTail.Data;
using TellTail.Data.Rollups;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Template imports on a Postgres metadata store: all or nothing with savepoints (an object that fails in the database
/// rolls back only itself, and the import goes on to report the rest), and one import at a time across nodes (the
/// advisory lock, waited for however long the other import takes). Skipped without Docker.
/// </summary>
public sealed class TemplatePostgresTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        NpgsqlConnection.ClearAllPools();
    }

    [Fact]
    public async Task An_import_with_one_invalid_object_in_the_middle_saves_nothing_on_postgres()
    {
        await using var server = Server(NewDatabase());
        var client = server.CreateAuthenticatedClient();

        var (status, result) = await ImportAsync(client, """
            {"kind":"Bundle","version":1,
             "signals":[{"title":"First","filter":"a = 1"},{"title":"Broken","filter":"a ="},{"title":"Last","filter":"b = 1"}],
             "channels":[{"name":"Hook","kind":"webhook","secrets":["url"]}],
             "dashboards":[{"title":"Ops","panels":[{"title":"Count","query":"select count(*)","visualization":"value","width":3,"height":1}]}],
             "alerts":[{"title":"Spike","query":"select count(*)","operator":">","threshold":1,"window":"5m","interval":"1m","signals":["First","Last"],"channels":["Hook"]}]}
            """);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.False(result.Applied);
        Assert.Equal(new TemplateSummary(Create: 6, Update: 0, Unchanged: 0, Skip: 0, Invalid: 1), result.Summary);
        Assert.True(result.Items.Single(i => i.Name == "Broken").Errors.ContainsKey("filter"));
        Assert.All(result.Items.Where(i => i.Name != "Broken"), i => Assert.Empty(i.Errors));

        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        Assert.Equal(0, await db.Signals.CountAsync(Ct));
        Assert.Equal(0, await db.NotificationChannels.CountAsync(Ct));
        Assert.Equal(0, await db.Dashboards.CountAsync(Ct));
        Assert.Equal(0, await db.AlertRules.CountAsync(Ct));
    }

    [Fact]
    public async Task An_alert_rule_whose_channel_is_missing_or_deleted_mid_import_is_a_conflict_on_postgres()
    {
        var connection = NewDatabase();
        var race = new PostgresMetadataTests.RaceOnSave("AlertRuleChannels");
        await using var server = TellTailFactory.With(
            Settings(connection), services => services.ConfigureDbContext<PostgresMetadataDbContext>(o => o.AddInterceptors(race)));
        var client = server.CreateAuthenticatedClient();
        var channel = await client.PostAsJsonAsync("/api/alerts/channels", new { name = "Hook", kind = "webhook", url = "https://example.com/hook" }, Ct);
        var channelId = (await channel.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        // The rule's insert fails on the foreign key: its savepoint is rolled back, and the import goes on.
        race.Arm(connection, db => db.NotificationChannels.Where(c => c.Id == channelId).ExecuteDeleteAsync(Ct));
        var (status, result) = await ImportAsync(client, """
            {"kind":"Bundle","version":1,
             "signals":[{"title":"Errors","filter":"@Level = 'Error'"}],
             "alerts":[
               {"title":"Deleted","query":"select count(*)","operator":">","threshold":1,"window":"5m","interval":"1m","channels":["Hook"]},
               {"title":"Missing","query":"select count(*)","operator":">","threshold":1,"window":"5m","interval":"1m","channels":["Nowhere"]},
               {"title":"Fine","query":"select count(*)","operator":">","threshold":1,"window":"5m","interval":"1m","signals":["Errors"]}
             ]}
            """);

        Assert.Equal(1, race.Changed);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Contains("no longer exists", Assert.Single(Item(result, "Deleted").Errors["channels"]), StringComparison.Ordinal);
        Assert.Contains("No channel named “Nowhere”", Assert.Single(Item(result, "Missing").Errors["channels"]), StringComparison.Ordinal);
        Assert.Empty(Item(result, "Fine").Errors);
        Assert.Empty(Item(result, "Errors").Errors);

        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        Assert.Equal(0, await db.Signals.CountAsync(Ct));
        Assert.Equal(0, await db.AlertRules.CountAsync(Ct));
    }

    [Fact]
    public async Task Imports_on_separate_nodes_run_one_after_the_other_on_postgres()
    {
        // Every request gets its own gate, as if each ran on another node: only the advisory lock keeps them apart.
        await using var server = Server(NewDatabase(), services => services.AddTransient<TemplateGate>());
        var first = server.CreateAuthenticatedClient();
        var second = server.CreateAuthenticatedClient();

        // Without the lock both often find no such signals and both create them.
        for (var round = 0; round < 5; round++)
        {
            var titles = Enumerable.Range(0, 3).Select(i => string.Create(CultureInfo.InvariantCulture, $"Round {round} signal {i}")).ToList();
            var body = JsonSerializer.Serialize(new { kind = "Bundle", version = 1, signals = titles.Select(t => new { title = t, filter = "a = 1" }) });
            var results = await Task.WhenAll(ImportAsync(first, body), ImportAsync(second, body));

            Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
            Assert.Equal(3, results.Sum(r => r.Result.Summary.Create));
            Assert.Equal(3, results.Sum(r => r.Result.Summary.Unchanged));
            await using var scope = server.Services.CreateAsyncScope();
            Assert.Equal(3, await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Signals.CountAsync(s => titles.Contains(s.Title), Ct));
        }
    }

    [Fact]
    public async Task An_import_waits_for_another_nodes_import_longer_than_the_command_timeout()
    {
        // Commands time out after 2 s here; the import waits for the lock however long it is held.
        var connection = new NpgsqlConnectionStringBuilder(NewDatabase()) { CommandTimeout = 2 }.ToString();
        await using var server = Server(connection);
        var client = server.CreateAuthenticatedClient();

        await using var other = new NpgsqlConnection(connection);
        await other.OpenAsync(Ct);
        await using var transaction = await other.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", other, transaction))
        {
            command.Parameters.AddWithValue("key", TemplateGate.LockKey);
            await command.ExecuteNonQueryAsync(Ct);
        }

        var import = ImportAsync(client, """{"kind":"Signal","version":1,"spec":{"title":"Waited","filter":"a = 1"}}""");
        await Task.Delay(TimeSpan.FromSeconds(4), Ct);
        Assert.False(import.IsCompleted);

        await transaction.CommitAsync(Ct);
        var (status, result) = await import;
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(result.Applied);
        Assert.Equal(1, result.Summary.Create);
    }

    [Fact]
    public async Task An_import_takes_the_computed_field_lock_before_its_first_write_on_postgres()
    {
        var connection = NewDatabase();
        await using var server = Server(connection);
        var client = server.CreateAuthenticatedClient();
        await ComputedFieldTests.CreateAsync(client, new { name = "user", kind = "expression", expression = "User" });
        var plain = await SignalTests.CreateAsync(client, "Plain", "a = 1");

        // A save on another node holds the lock.
        await using var other = new NpgsqlConnection(connection);
        await other.OpenAsync(Ct);
        await using var transaction = await other.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", other, transaction))
        {
            command.Parameters.AddWithValue("key", TellTail.Data.Computed.ComputedFieldStore.LockKey);
            await command.ExecuteNonQueryAsync(Ct);
        }

        var import = ImportAsync(client, """
            {"kind":"Bundle","version":1,
             "signals":[{"title":"Plain","filter":"a = 2"},{"title":"Alice","filter":"$user = 'alice'"}]}
            """);
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.False(import.IsCompleted);

        // The import waits for the lock before it writes: the save holding it can still write the signal. (Taking the
        // lock only for "Alice", it would have updated "Plain" first and held its row: the save waiting for that row,
        // and the import for the lock, deadlocked.)
        await using (var command = new NpgsqlCommand("SET LOCAL lock_timeout = '2s'", other, transaction))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using (var command = new NpgsqlCommand("""UPDATE "Signals" SET "Filter" = 'a = 3' WHERE "Id" = @id""", other, transaction))
        {
            command.Parameters.AddWithValue("id", plain.Id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
        }

        await transaction.CommitAsync(Ct);
        var (status, result) = await import;
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(result.Applied);
        Assert.Equal((1, 1), (result.Summary.Create, result.Summary.Update));
    }

    [Fact]
    public async Task Rollups_past_the_most_roll_back_and_a_managing_import_deletes_the_ones_no_longer_declared_on_postgres()
    {
        await using var server = Server(NewDatabase());
        var client = server.CreateAuthenticatedClient();

        // The last one is past the most there are: its savepoint (and the count's advisory lock taken in it) is rolled
        // back, the import goes on and saves nothing.
        var many = string.Join(',', Enumerable.Range(0, RollupDefinition.MaxCount + 1).Select(i => $$"""{"name":"R{{i}}","query":"select count(*)","interval":"5m"}"""));
        var (status, tooMany) = await ImportAsync(client, $$"""{"kind":"Bundle","version":1,"rollups":[{{many}}]}""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Equal(1, tooMany.Summary.Invalid);
        Assert.True(Item(tooMany, $"R{RollupDefinition.MaxCount}").Errors.ContainsKey("name"));
        Assert.Equal(0, await CountAsync());

        // A managing import (as at startup) marks what it declares; the next deletes what it no longer declares.
        var declared = await ManageAsync("""{"kind":"Bundle","version":1,"rollups":[{"name":"Keep","query":"select count(*)","interval":"5m"},{"name":"Drop","query":"select count(*)","interval":"1h"}]}""");
        Assert.True(declared.Applied);
        Assert.Equal(2, declared.Summary.Create);
        var pruned = await ManageAsync("""{"kind":"Rollup","version":1,"spec":{"name":"Keep","query":"select count(*)","interval":"5m"}}""");
        Assert.True(pruned.Applied);
        Assert.Equal((0, 1, 1), (pruned.Summary.Create, pruned.Summary.Unchanged, pruned.Summary.Delete));
        Assert.Equal(("rollup", "delete"), (Item(pruned, "Drop").Kind, Item(pruned, "Drop").Action));
        Assert.EndsWith(", deleted 1", TemplateService.Describe(pruned.Summary), StringComparison.Ordinal);
        Assert.Equal(1, await CountAsync());

        // An ordinary import never deletes.
        var (_, byHand) = await ImportAsync(client, """{"kind":"Bundle","version":1,"rollups":[]}""");
        Assert.Equal(0, byHand.Summary.Delete);
        Assert.Equal(1, await CountAsync());

        async Task<TemplateImportResult> ManageAsync(string json)
        {
            var errors = new List<TemplateError>();
            var bundle = TemplateDocuments.Parse(json, "test", errors)!;
            await using var scope = server.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<TemplateService>()
                .ImportAsync(bundle, new TemplateImportOptions(Actor: TemplateStartup.Actor, Source: "test", Manage: true), Ct);
        }

        async Task<int> CountAsync()
        {
            await using var scope = server.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Rollups.CountAsync(Ct);
        }
    }

    private string NewDatabase()
    {
        if (!postgres.Available)
        {
            Assert.Skip("Docker is not available.");
        }

        return postgres.NewDatabase();
    }

    private static Dictionary<string, string> Settings(string connection) => new()
    {
        ["Metadata:Provider"] = "Postgres",
        ["Metadata:ConnectionString"] = connection,
    };

    private static TellTailFactory Server(string connection, Action<IServiceCollection>? services = null) =>
        TellTailFactory.With(Settings(connection), services);

    private static async Task<(HttpStatusCode Status, TemplateImportResult Result)> ImportAsync(HttpClient client, string body)
    {
        var response = await client.PostAsync("/api/templates/import", new StringContent(body, Encoding.UTF8, "application/json"), Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.UnprocessableEntity, text);
        return (response.StatusCode, JsonSerializer.Deserialize<TemplateImportResult>(text, Json)!);
    }

    private static TemplateItem Item(TemplateImportResult result, string name) => result.Items.Single(i => i.Name == name);
}
