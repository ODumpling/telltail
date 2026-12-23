using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClickHouse.Driver.ADO;
using DuckDB.NET.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
using TellTail.Core.Rollups;
using TellTail.Core.Storage;
using TellTail.Migration.Events;
using TellTail.Query;
using TellTail.Query.Rollups;
using TellTail.Server;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Rollups through an event migration to ClickHouse (#354): the cutover copies their buckets and progress, so buckets of
/// events retention deleted still answer after it; a cutover run again copies only the rollups changed since, deletes
/// those gone, and refuses when one changes during it. That queries answer the same after a cut-over is
/// <see cref="MigratedConformanceTests"/> (<c>Rollups_built_before_the_cut_over_answer_as_before</c>).
/// </summary>
public sealed class RollupMigrationTests(ClickHouseBackend clickHouse) : IClassFixture<ClickHouseBackend>, IDisposable
{
    private const string Query = "select count(*) group by @Service";
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-01T10:00:00Z", CultureInfo.InvariantCulture);

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-rollup-migrate-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Buckets_of_events_retention_deleted_answer_after_the_cut_over_and_are_built_on()
    {
        var database = "r" + Guid.NewGuid().ToString("N");
        JsonElement before;
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var store = server.Services.GetRequiredService<DuckDbEventStore>();
            await PostAsync(server, $$"""[{ "timestamp": "{{T0:O}}", "service": "api", "message": "e" }, { "timestamp": "{{T0:O}}", "service": "api", "message": "e" }, { "timestamp": "{{T0:O}}", "service": "web", "message": "e" }]""");
            await store.SealAsync(Ct);
            await PostAsync(server, $$"""[{ "timestamp": "{{T0.AddDays(1):O}}", "service": "api", "message": "e" }, { "timestamp": "{{T0.AddDays(1):O}}", "service": "web", "message": "e" }]""");
            await store.SealAsync(Ct);
            var admin = server.CreateAuthenticatedClient();
            (await admin.PostAsJsonAsync("/api/rollups", new { name = "services", query = Query, interval = "1h" }, Ct)).EnsureSuccessStatusCode();
            Assert.Equal(1, (await server.Services.GetRequiredService<RollupRunner>().RunAsync(T0.AddDays(2), Ct)).Started);

            // The first day's events deleted: the rollup still counts them, the events don't.
            await store.ApplyRetentionAsync(new RetentionPolicy(TimeSpan.FromDays(1), null), T0.AddDays(1).AddHours(12), Ct);
            before = await QueryAsync(admin, new { query = Query });
            var raw = await QueryAsync(admin, new { query = Query, rollups = false });
            Assert.True(before.TryGetProperty("rollup", out _));
            Assert.NotEqual(raw.GetProperty("rows").GetRawText(), before.GetProperty("rows").GetRawText());
        }

        var (code, output) = await RunAsync("migrate", "events", "--to", "clickhouse", "--connection", clickHouse.ConnectionString(database), "--cutover");
        Assert.True(code == 0, output);
        Assert.Contains("Copied the buckets and progress of 1 rollup(s).", output);

        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            Assert.IsType<ClickHouseEventStore>(server.Services.GetRequiredService<IRollupStore>());
            var admin = server.CreateAuthenticatedClient();
            var after = await QueryAsync(admin, new { query = Query });
            Assert.Equal(before.GetProperty("rollup").GetRawText(), after.GetProperty("rollup").GetRawText());
            Assert.Equal(before.GetProperty("rows").GetRawText(), after.GetProperty("rows").GetRawText());

            // Built on from the copy, not started again from the events left.
            var pass = await server.Services.GetRequiredService<RollupRunner>().RunAsync(T0.AddDays(2).AddHours(1), Ct);
            Assert.Equal((null, 0), (pass.Error, pass.Started));
            Assert.Equal(before.GetProperty("rows").GetRawText(), (await QueryAsync(admin, new { query = Query })).GetProperty("rows").GetRawText());
        }
    }

    [Fact]
    public async Task A_cutover_run_again_copies_only_the_rollups_changed_since_and_refuses_one_changed_during_it()
    {
        var database = "r" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        Guid[] keys = [.. Enumerable.Range(1, 4).Select(i => Guid.Parse($"00000000-0000-0000-0000-00000000000{i}"))];
        var (a, b, c, d) = (keys[0], keys[1], keys[2], keys[3]);
        var shape = RollupShape.Parse(Query, TimeSpan.FromHours(1));
        var (start, end) = (T0, T0.AddHours(6));
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([.. Enumerable.Range(0, 10).Select(i => Event(T0.AddMinutes(30 * i), i % 3 == 0 ? "web" : "api"))], Ct);
            await store.SealAsync(Ct);
            foreach (var key in keys)
            {
                await store.StartRollupAsync(key, shape.Signature, start, cancellationToken: Ct);
                await store.WriteRollupAsync(new RollupWrite(key, shape, start, end, Advance: true), Ct);
            }
        }

        // D restored from an event data snapshot (as a restore marks it), its definition not restored yet.
        var restoredAt = DateTimeOffset.Parse("2026-11-20T08:00:00Z", CultureInfo.InvariantCulture);
        using (var duck = new DuckDBConnection($"DataSource={Path.Combine(_dataPath, DuckDbEventStore.FileName)}"))
        {
            await duck.OpenAsync(Ct);
            await using var mark = duck.CreateCommand();
            mark.CommandText = $"UPDATE rollup_state SET restored = $at WHERE key = '{d}'::UUID";
            mark.Parameters.Add(new DuckDBParameter("at", restoredAt));
            Assert.Equal(1, await mark.ExecuteNonQueryAsync(Ct));
        }

        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            // Cut off once three are copied.
            var copied = new List<Guid>();
            using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
            {
                await migration.BackfillAsync(cancellationToken: Ct);
                migration.RollupCopied = key =>
                {
                    copied.Add(key);
                    if (copied.Count == 3)
                    {
                        throw new IOException("cut off");
                    }
                };
                await Assert.ThrowsAsync<IOException>(() => migration.CutOverAsync(store, cancellationToken: Ct));
            }

            Assert.Equal([a, b, c], copied);
            Assert.Equal(EventMigrationPhase.Backfilling, EventMigrationState.Read(_dataPath)!.Phase);

            // Since: A's oldest buckets expired, B deleted. Then, while the cutover runs again, C is built further after
            // the copy: refused, with A and D copied (and B deleted in ClickHouse), C not again.
            await store.ExpireRollupAsync(a, T0.AddHours(2), Ct);
            await store.DeleteRollupAsync(b, Ct);
            copied.Clear();
            using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
            {
                migration.RollupCopied = key =>
                {
                    copied.Add(key);
                    if (key == d)
                    {
                        store.AdvanceRollupAsync(c, end, end.AddHours(1), Ct).GetAwaiter().GetResult();
                    }
                };
                var refused = await Assert.ThrowsAsync<RetryableMigrationException>(() => migration.CutOverAsync(store, cancellationToken: Ct));
                Assert.Contains(c.ToString(), refused.Message);
                Assert.Equal(2, migration.RollupsCopied);
            }

            Assert.Equal([a, d], copied);
            Assert.Equal(EventMigrationPhase.Backfilling, EventMigrationState.Read(_dataPath)!.Phase);
            copied.Clear();
            using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
            {
                migration.RollupCopied = copied.Add;
                await migration.CutOverAsync(store, cancellationToken: Ct);
                Assert.Equal(1, migration.RollupsCopied);
            }

            Assert.Equal([c], copied);
            Assert.Equal(EventMigrationPhase.CutOver, EventMigrationState.Read(_dataPath)!.Phase);

            // ClickHouse holds what the store does: A, C and D, each as one build, with their progress (A's floor, D's
            // restored mark), and answers alike from them.
            using var target = ClickHouseEventStore.Connect(connection);
            var embedded = await store.ListRollupsAsync(Ct);
            var there = await target.ListRollupsAsync(Ct);
            Assert.Equal(embedded.OrderBy(r => r.Key), there.OrderBy(r => r.Key));
            Assert.Equal([a, c, d], there.Keys.Order());
            Assert.Equal(T0.AddHours(2), there[a].Floor);
            Assert.Equal(restoredAt, there[d].Restored);
            using var ch = clickHouse.Client(database);
            Assert.Equal(3L, Convert.ToInt64(await ch.ExecuteScalarAsync("SELECT uniqExact(key, build) FROM rollup_rows", null, null, Ct), CultureInfo.InvariantCulture));
            foreach (var key in new[] { a, c, d })
            {
                var progress = embedded[key];
                var aggregation = new RollupAggregation
                {
                    Key = key,
                    Match = RollupMatcher.Match(TqlParser.ParseAggregate(Query), shape)!,
                    Events = new EventAggregation { Query = TqlParser.ParseAggregate(Query), From = progress.Floor ?? start, To = progress.Watermark },
                    RowsFrom = progress.Floor ?? start,
                    RowsTo = progress.Watermark,
                };
                Assert.Equal(Rows(await store.AggregateRollupAsync(aggregation, Ct)), Rows(await target.AggregateRollupAsync(aggregation, Ct)));
            }

            // A definition here claims D: its mark goes.
            await target.AdoptRollupAsync(d, Ct);
            Assert.Null((await target.ListRollupsAsync(Ct))[d].Restored);
        }
    }

    private static List<string> Rows(AggregateResult result) => [.. result.Rows.Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal)];

    private static LogEvent Event(DateTimeOffset at, string service) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = at,
        IngestedAt = at,
        Level = "Information",
        MessageTemplate = "e",
        Message = "e",
        TemplateHash = 1,
        Service = service,
    };

    private static async Task PostAsync(TellTailFactory server, string json)
    {
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        (await server.CreateClient().PostAsync("/api/ingest/json", content, Ct)).EnsureSuccessStatusCode();
    }

    private static async Task<JsonElement> QueryAsync(HttpClient admin, object body)
    {
        var response = await admin.PostAsJsonAsync("/api/query", body, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private async Task<(int Code, string Output)> RunAsync(params string[] args)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:DataPath"] = _dataPath })
            .Build();
        using var output = new StringWriter();
        var code = await MigrateCommand.RunAsync(args, configuration, _dataPath, output, output, Ct);
        return (code, output.ToString());
    }
}
