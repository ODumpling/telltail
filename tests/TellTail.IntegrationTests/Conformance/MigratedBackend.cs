using Microsoft.Extensions.DependencyInjection;
using TellTail.Migration.Events;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Data written to the embedded store, then migrated to ClickHouse: the conformance suite on it proves the migration
/// keeps query results identical. The first checkpoint (after sealing) starts the migration and backfills, so later
/// batches are dual-written by the running server; after the last batch the server stops, the migration cuts over
/// (sealing and copying the rest, rows already dual-written skipped) and a server on the same data folder, with no
/// provider configured, comes up on ClickHouse. A data set written without seeding stays embedded. Every other seal
/// writes the format from before profile frame ids (stacks of names), so the migration sends both.
/// </summary>
public sealed class MigratedBackend : StorageBackend
{
    private readonly ClickHouseBackend _clickHouse = new();
    private readonly Dictionary<TellTailFactory, (IReadOnlyDictionary<string, string> Settings, Action<IServiceCollection> Services)> _embedded = [];
    private readonly List<string> _folders = [];
    private int _seals;

    public override ValueTask InitializeAsync() => _clickHouse.InitializeAsync();

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _clickHouse.DisposeAsync();
        foreach (var folder in _folders)
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    public override async Task CheckpointAsync(TellTailFactory server)
    {
        if (server.Services.GetService<DuckDbEventStore>() is not { } store)
        {
            return;
        }

        store.WriteFormat = Interlocked.Increment(ref _seals) % 2 == 0 ? SegmentInfo.CurrentFormat : SegmentInfo.FrameIdsFormat - 1;
        await store.SealAsync(TestContext.Current.CancellationToken);
        await store.SealSpansAsync(TestContext.Current.CancellationToken);
        await store.SealMetricsAsync(TestContext.Current.CancellationToken);
        await store.SealProfilesAsync(TestContext.Current.CancellationToken);
        if (EventMigrationState.Read(server.DataPath) is null)
        {
            using var migration = await StartAsync(server.DataPath);
            await migration.BackfillAsync(cancellationToken: TestContext.Current.CancellationToken);
        }
    }

    protected override TellTailFactory CreateServer(IReadOnlyDictionary<string, string> settings, Action<IServiceCollection> services)
    {
        var folder = Directory.CreateTempSubdirectory("telltail-data-").FullName;
        _folders.Add(folder);
        var server = TellTailFactory.WithDataPath(folder, settings, services: services);
        _embedded[server] = (settings, services);
        return server;
    }

    protected override async Task FinishAsync(Dataset dataset)
    {
        if (!_embedded.Remove(dataset.Server, out var setup))
        {
            return;
        }

        var dataPath = dataset.Server.DataPath;
        await StopAsync(dataset.Server);
        using (var migration = await StartAsync(dataPath))
        using (var store = DuckDbEventStore.Open(dataPath))
        {
            var days = await migration.CutOverAsync(store, cancellationToken: TestContext.Current.CancellationToken);
            Assert.All(days, d => Assert.Equal(d.Embedded, d.ClickHouse));
        }

        dataset.MoveTo(Track(TellTailFactory.WithDataPath(dataPath, setup.Settings, services: setup.Services)));
        Assert.IsType<Storage.ClickHouse.ClickHouseEventStore>(dataset.Store);
    }

    private Task<ClickHouseMigration> StartAsync(string dataPath) =>
        ClickHouseMigration.OpenAsync(
            dataPath, _clickHouse.ConnectionString("t" + Path.GetFileName(dataPath).Replace("-", "", StringComparison.Ordinal)),
            TestContext.Current.CancellationToken);
}
