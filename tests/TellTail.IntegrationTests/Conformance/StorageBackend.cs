using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using DotNet.Testcontainers.Builders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.ClickHouse;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Traces;
using TellTail.Data.Tenants;
using TellTail.Server;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>One batch of a data set: JSON posted to the ingest API, or events, spans, metric data points or profile samples appended to the store as they are.</summary>
public sealed record Batch(
    string? Json, IReadOnlyList<LogEvent>? Events, IReadOnlyList<Span>? Spans = null, IReadOnlyList<MetricPoint>? Points = null,
    IReadOnlyList<ProfileSample>? Samples = null)
{
    public static implicit operator Batch(string json) => new(json, null);

    public static implicit operator Batch(LogEvent[] events) => new(null, events);

    public static implicit operator Batch(Span[] spans) => new(null, null, spans);

    public static implicit operator Batch(MetricPoint[] points) => new(null, null, null, points);

    public static implicit operator Batch(ProfileSample[] samples) => new(null, null, null, null, samples);
}

/// <summary>The events the ingest writer commits, as the live tail receives them.</summary>
public sealed class CommittedEvents : ICommittedEventsListener
{
    private readonly List<LogEvent> _events = [];

    public int Count
    {
        get
        {
            lock (_events)
            {
                return _events.Count;
            }
        }
    }

    public void OnCommitted(IReadOnlyList<LogEvent> events)
    {
        lock (_events)
        {
            _events.AddRange(events);
        }
    }

    public LogEvent[] ToArray()
    {
        lock (_events)
        {
            return [.. _events];
        }
    }
}

/// <summary>A server on its own store, with a signed-in admin client and the events committed to it.</summary>
public sealed class Dataset(TellTailFactory server, CommittedEvents committed)
{
    private HttpClient? _client;

    public TellTailFactory Server { get; private set; } = server;

    public HttpClient Client => _client ??= Server.CreateAuthenticatedClient();

    public IEventStore Store => Server.Services.GetRequiredService<IEventStore>();

    public IEventQuery Query => Server.Services.GetRequiredService<StoreReads>().Events;

    public ITraceQuery Traces => Server.Services.GetRequiredService<StoreReads>().Traces;

    public IMetricQuery Metrics => Server.Services.GetRequiredService<StoreReads>().Metrics;

    public IProfileQuery Profiles => Server.Services.GetRequiredService<StoreReads>().Profiles;

    public IServicePerformanceQuery ServicePerformance => Server.Services.GetRequiredService<StoreReads>().ServicePerformance;

    /// <summary>Every event written so far, as committed (before the store saw it).</summary>
    public CommittedEvents Committed => committed;

    /// <summary>Continues on <paramref name="next"/> (e.g. the same data folder after a migration).</summary>
    public void MoveTo(TellTailFactory next)
    {
        Server = next;
        _client = null;
    }

    /// <summary>Posts to the ingest API and waits until the listeners have seen the events (they run after the response).</summary>
    public async Task PostAsync(string json)
    {
        var before = committed.Count;
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await Client.PostAsync("/api/ingest/json", content, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var ingested = (await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("ingested").GetInt32();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (committed.Count < before + ingested)
        {
            Assert.True(DateTime.UtcNow < deadline, "Committed events were not reported.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Every stored event, newest first.</summary>
    public Task<IReadOnlyList<LogEvent>> AllAsync() =>
        Query.SearchAsync(new EventSearch { Limit = EventSearch.MaxLimit }, TestContext.Current.CancellationToken);

    internal async Task<EventPageDto> PageAsync(string query) =>
        (await Client.GetFromJsonAsync<EventPageDto>("/api/events" + query, TestContext.Current.CancellationToken))!;
}

/// <summary>
/// The event store a <see cref="StorageConformanceTests{TBackend}"/> class runs against. A named data set is one server
/// on a fresh store, seeded once in batches and shared by the class's tests; every server is disposed with the backend.
/// </summary>
public abstract class StorageBackend : IAsyncLifetime
{
    private readonly Dictionary<string, Dataset> _datasets = [];
    private readonly List<TellTailFactory> _servers = [];

    public virtual ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public virtual async ValueTask DisposeAsync()
    {
        foreach (var server in _servers)
        {
            await server.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Called between batches. Embedded seals what is hot (events, spans, metric points and profile samples) into segments, so reads merge segments and the hot table;
    /// ClickHouse has one table, so nothing.
    /// </summary>
    public abstract Task CheckpointAsync(TellTailFactory server);

    /// <summary>
    /// Called after a rollup pass. The embedded backends whose reads come from segments seal every rollup bucket (of any
    /// age, up to the watermark or past it) into rollup segment files, so rollup reads come from them too.
    /// </summary>
    public virtual Task RollupsBuiltAsync(TellTailFactory server) => Task.CompletedTask;

    /// <summary>A server on a new, empty store, with optional settings and service overrides.</summary>
    public Dataset New(IReadOnlyDictionary<string, string>? settings = null, Action<IServiceCollection>? services = null)
    {
        var committed = new CommittedEvents();
        var server = CreateServer(settings ?? new Dictionary<string, string>(), s =>
        {
            s.AddSingleton<ICommittedEventsListener>(committed);
            services?.Invoke(s);
        });
        return new Dataset(Track(server), committed);
    }

    /// <summary>The data set <paramref name="name"/>, seeded with <paramref name="batches"/> on first use.</summary>
    public Task<Dataset> DatasetAsync(string name, params Batch[] batches) => DatasetAsync(name, null, batches);

    /// <summary>The data set <paramref name="name"/>, on a server with <paramref name="settings"/>, seeded with <paramref name="batches"/> on first use.</summary>
    public async Task<Dataset> DatasetAsync(string name, IReadOnlyDictionary<string, string>? settings, params Batch[] batches)
    {
        if (!_datasets.TryGetValue(name, out var dataset))
        {
            dataset = New(settings);
            await SeedAsync(dataset, batches);
            _datasets[name] = dataset;
        }

        return dataset;
    }

    /// <summary>Writes the batches in order with a <see cref="CheckpointAsync"/> between each two.</summary>
    public Task SeedAsync(Dataset dataset, params Batch[] batches) => SeedAsync(dataset, null, batches);

    /// <summary>
    /// Writes the batches in order with a <see cref="CheckpointAsync"/> between each two, then runs
    /// <paramref name="beforeFinish"/> on the data set before it is finished (on <see cref="MigratedBackend"/>: on the
    /// embedded store, before the cut-over to ClickHouse).
    /// </summary>
    public async Task SeedAsync(Dataset dataset, Func<Dataset, Task>? beforeFinish, params Batch[] batches)
    {
        for (var i = 0; i < batches.Length; i++)
        {
            if (i > 0)
            {
                await CheckpointAsync(dataset.Server);
            }

            if (batches[i].Json is { } json)
            {
                await dataset.PostAsync(json);
            }
            else if (batches[i].Spans is { } spans)
            {
                await dataset.Server.Services.GetRequiredService<ISpanStore>().AppendAsync(spans, TestContext.Current.CancellationToken);
            }
            else if (batches[i].Points is { } points)
            {
                await dataset.Server.Services.GetRequiredService<IMetricStore>().AppendAsync(points, TestContext.Current.CancellationToken);
            }
            else if (batches[i].Samples is { } samples)
            {
                await dataset.Server.Services.GetRequiredService<IProfileStore>().AppendAsync(samples, TestContext.Current.CancellationToken);
            }
            else
            {
                await dataset.Store.AppendAsync(batches[i].Events!, TestContext.Current.CancellationToken);
                dataset.Committed.OnCommitted(batches[i].Events!);
            }
        }

        if (beforeFinish is not null)
        {
            await beforeFinish(dataset);
        }

        await FinishAsync(dataset);
    }

    protected abstract TellTailFactory CreateServer(IReadOnlyDictionary<string, string> settings, Action<IServiceCollection> services);

    /// <summary>Disposes <paramref name="server"/> with the backend.</summary>
    protected TellTailFactory Track(TellTailFactory server)
    {
        _servers.Add(server);
        return server;
    }

    /// <summary>Disposes <paramref name="server"/> now.</summary>
    protected async Task StopAsync(TellTailFactory server)
    {
        _servers.Remove(server);
        await server.DisposeAsync();
    }

    /// <summary>Called after the last batch.</summary>
    protected virtual Task FinishAsync(Dataset dataset) => Task.CompletedTask;
}

/// <summary>Embedded DuckDB: every batch but the last sealed into its own Parquet segment, the last one hot.</summary>
public class EmbeddedBackend : StorageBackend
{
    /// <summary>Seals every rollup bucket the store holds into rollup segment files (and merges them).</summary>
    protected static async Task SealRollupsAsync(TellTailFactory server)
    {
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var pass = await store.SealRollupsAsync(DateTimeOffset.UtcNow.AddYears(100), RollupSealing.All, TestContext.Current.CancellationToken);
        Assert.False(pass.More);
        var files = await store.ListRollupSegmentsAsync(null, TestContext.Current.CancellationToken);
        foreach (var (key, size) in await store.RollupSizesAsync(TestContext.Current.CancellationToken))
        {
            Assert.Equal(size.Rows, files.Where(f => f.Key == key).Sum(f => f.Rows));
        }
    }

    public override async Task CheckpointAsync(TellTailFactory server)
    {
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        await store.SealAsync(TestContext.Current.CancellationToken);
        await store.SealSpansAsync(TestContext.Current.CancellationToken);
        await store.SealMetricsAsync(TestContext.Current.CancellationToken);
        await store.SealProfilesAsync(TestContext.Current.CancellationToken);
    }

    protected override TellTailFactory CreateServer(IReadOnlyDictionary<string, string> settings, Action<IServiceCollection> services) =>
        TellTailFactory.With(settings, services);
}

/// <summary>Embedded DuckDB with every batch sealed: reads come from segments only, every one scanned (no bloom sidecars).</summary>
public sealed class SealedEmbeddedBackend : EmbeddedBackend
{
    public override Task RollupsBuiltAsync(TellTailFactory server) => SealRollupsAsync(server);

    protected override Task FinishAsync(Dataset dataset) => CheckpointAsync(dataset.Server);

    protected override TellTailFactory CreateServer(IReadOnlyDictionary<string, string> settings, Action<IServiceCollection> services) =>
        base.CreateServer(new Dictionary<string, string>(settings) { ["Storage:Bloom:Enabled"] = "false" }, services);
}

/// <summary>
/// Embedded DuckDB with every batch sealed and text searches skipping segments by their bloom sidecars (at a tiny
/// false-positive rate, so they skip whenever they can); of every four segments one loses its sidecar and one gets a
/// corrupt one, so reads mix skipped segments with scanned ones.
/// </summary>
public sealed class BloomEmbeddedBackend : EmbeddedBackend
{
    private int _seals;

    public override async Task CheckpointAsync(TellTailFactory server)
    {
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var segment = await store.SealAsync(TestContext.Current.CancellationToken);
        await store.SealSpansAsync(TestContext.Current.CancellationToken);
        await store.SealMetricsAsync(TestContext.Current.CancellationToken);
        await store.SealProfilesAsync(TestContext.Current.CancellationToken);
        var sidecar = segment?.Bloom is { } bloom ? Path.Combine(server.DataPath, bloom) : null;
        switch (sidecar is null ? -1 : Interlocked.Increment(ref _seals) % 4)
        {
            case 2:
                File.Delete(sidecar!);
                break;
            case 3:
                var bytes = File.ReadAllBytes(sidecar!);
                bytes[^1] ^= 1;
                File.WriteAllBytes(sidecar!, bytes);
                break;
        }
    }

    protected override Task FinishAsync(Dataset dataset) => CheckpointAsync(dataset.Server);

    protected override TellTailFactory CreateServer(IReadOnlyDictionary<string, string> settings, Action<IServiceCollection> services) =>
        base.CreateServer(new Dictionary<string, string>(settings) { ["Storage:Bloom:FalsePositiveRate"] = "0.000001" }, services);
}

/// <summary>
/// Embedded DuckDB with every batch sealed, the seals shredding all, none, one, then two properties in turn: queries read
/// segments with typed columns, without, and with different ones at once. Each server's seals alternate between the
/// format from before profile frame ids (stacks of names), first, and the current one, so profile reads mix both, and a
/// data set's first batch is in the older format whatever ran before it.
/// </summary>
public sealed class ShreddedEmbeddedBackend : EmbeddedBackend
{
    private static readonly int[] Shredded = [int.MaxValue, 0, 1, 2];
    private readonly ConditionalWeakTable<TellTailFactory, StrongBox<int>> _serverSeals = [];
    private int _seals;

    public override Task CheckpointAsync(TellTailFactory server)
    {
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        store.ShreddedProperties = Shredded[Interlocked.Increment(ref _seals) % Shredded.Length];
        store.WriteFormat = Interlocked.Increment(ref _serverSeals.GetOrCreateValue(server).Value) % 2 == 0
            ? SegmentInfo.CurrentFormat
            : SegmentInfo.FrameIdsFormat - 1;
        return base.CheckpointAsync(server);
    }

    protected override Task FinishAsync(Dataset dataset) => CheckpointAsync(dataset.Server);
}

/// <summary>
/// Embedded DuckDB with every batch sealed, then compacted as if days had passed: reads come from merged segments (the
/// data sets span days, so several), each written through the same rewrite path compaction uses. Every other seal writes
/// the format from before profile frame ids, so merges turn stacks of names into frame ids beside ones already so.
/// </summary>
public sealed class CompactedEmbeddedBackend : EmbeddedBackend
{
    private int _seals;

    public override Task CheckpointAsync(TellTailFactory server)
    {
        server.Services.GetRequiredService<DuckDbEventStore>().WriteFormat =
            Interlocked.Increment(ref _seals) % 2 == 0 ? SegmentInfo.CurrentFormat : SegmentInfo.FrameIdsFormat - 1;
        return base.CheckpointAsync(server);
    }

    protected override async Task FinishAsync(Dataset dataset)
    {
        await CheckpointAsync(dataset.Server);
        var store = dataset.Server.Services.GetRequiredService<DuckDbEventStore>();
        store.WriteFormat = SegmentInfo.CurrentFormat;
        var before = await store.ListSegmentsAsync(TestContext.Current.CancellationToken);
        var result = await store.CompactAsync(
            Core.Storage.RetentionPolicy.KeepForever, DateTimeOffset.UtcNow.AddYears(50), long.MaxValue, TestContext.Current.CancellationToken);
        Assert.Equal(0, result.RowsDropped);
        Assert.True(before.Count < 2 || result.SegmentsMerged > 0, "Nothing was compacted.");
    }
}

/// <summary>
/// ClickHouse 25.8 in one container per test class (Testcontainers, random host port); each server gets its own database.
/// Without Docker the tests are skipped, except in CI (<c>CI</c> set), where they fail.
/// </summary>
public class ClickHouseBackend : StorageBackend
{
    internal const string Username = "telltail";
    internal const string Password = "telltail-test";

    private ClickHouseContainer? _container;

    /// <summary>The server's image.</summary>
    protected virtual string Image => "clickhouse/clickhouse-server:25.8";

    /// <summary>More of the container's setup (configuration files), for a backend of its own.</summary>
    protected virtual ClickHouseBuilder Configure(ClickHouseBuilder builder) => builder;

    public override async ValueTask InitializeAsync()
    {
        try
        {
            var builder = new ClickHouseBuilder(Image)
                .WithUsername(Username)
                .WithPassword(Password)
                // SQL access management, for tests that read as a user of their own (with a role).
                .WithEnvironment("CLICKHOUSE_DEFAULT_ACCESS_MANAGEMENT", "1");
            _container = Configure(builder).Build();
            await _container.StartAsync(TestContext.Current.CancellationToken);
        }
        catch (DockerUnavailableException) when (Environment.GetEnvironmentVariable("CI") is null)
        {
            _container = null;
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    public override Task CheckpointAsync(TellTailFactory server) => Task.CompletedTask;

    public string ConnectionString(string database)
    {
        if (_container is null)
        {
            Assert.Skip("Docker is not available.");
        }

        return $"Host={_container.Hostname};Port={_container.GetMappedPublicPort(8123)};Protocol=http;Database={database};Username={Username};Password={Password}";
    }

    /// <summary>A server on a new database; disposed with the backend.</summary>
    public TellTailFactory Server(out string database, IReadOnlyDictionary<string, string>? settings = null) =>
        Track(Create(out database, settings, null));

    public ClickHouseClient Client(string database) => new(ConnectionString(database));

    /// <summary>A new database's name, and how a server opens it (here: as the container's user; made by the server).</summary>
    protected virtual (string Database, string ConnectionString) NewStore()
    {
        var database = "t" + Guid.NewGuid().ToString("N");
        return (database, ConnectionString(database));
    }

    protected override TellTailFactory CreateServer(IReadOnlyDictionary<string, string> settings, Action<IServiceCollection> services) =>
        Create(out _, settings, services);

    private TellTailFactory Create(out string database, IReadOnlyDictionary<string, string>? settings, Action<IServiceCollection>? services)
    {
        (database, var connectionString) = NewStore();
        var all = new Dictionary<string, string>
        {
            ["Storage:Provider"] = "ClickHouse",
            ["Storage:ClickHouse:ConnectionString"] = connectionString,
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string>())
        {
            all[key] = value;
        }

        return TellTailFactory.With(all, services);
    }
}

/// <summary>
/// Embedded DuckDB with every batch sealed, then every segment (events, spans, metric points, profile samples) archived
/// to object storage (an in-memory fake): reads download them through a cache too small to hold more than one, so
/// queries evict as they go. Text searches prune by the sidecars, which stay local.
/// </summary>
public sealed class ArchivedEmbeddedBackend : EmbeddedBackend
{
    public override Task RollupsBuiltAsync(TellTailFactory server) => SealRollupsAsync(server);

    protected override async Task FinishAsync(Dataset dataset)
    {
        await CheckpointAsync(dataset.Server);
        var store = dataset.Server.Services.GetRequiredService<DuckDbEventStore>();
        var result = await store.ArchiveAsync(
            DateTimeOffset.MaxValue, Core.Storage.RetentionPolicy.KeepForever, DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        Assert.False(result.Paused);
        var segments = (await store.GetUsageAsync(TestContext.Current.CancellationToken)).Segments;
        Assert.All(segments, s => Assert.NotNull(s.ArchiveKey));
    }

    protected override TellTailFactory CreateServer(IReadOnlyDictionary<string, string> settings, Action<IServiceCollection> services) =>
        base.CreateServer(
            new Dictionary<string, string>(settings)
            {
                ["Storage:Archive:Bucket"] = "conformance",
                // Queries read past the tiny cache: MaxQueryBytes, unset, is at least 10 GiB whatever the cache's size.
                ["Storage:Archive:CacheBytes"] = "1",
                // So the access tests read through a caller's scope over archived segments too (by default such a caller
                // reads none: ArchiveAccessStoreTests).
                ["Storage:Archive:RestrictedReads"] = "true",
            },
            s =>
            {
                s.AddSingleton<ISegmentArchive>(new FakeSegmentArchive());
                services(s);
            });
}

/// <summary>
/// A current ClickHouse release (26.11), where the old query analysis is gone (26.10) and a query can't turn the analyzer
/// off (26.9): the conformance suite on it, since TellTail supports every release from 24.3 (#210).
/// </summary>
public sealed class CurrentClickHouseBackend : ClickHouseBackend
{
    protected override string Image => "clickhouse/clickhouse-server:26.11.1.2942";
}

/// <summary>
/// ClickHouse 26.9, the release that refuses to turn the analyzer off (#210): the conformance suite on it, whose trace tests
/// check, on a real server, that heavy trace searches that ask for the old analyzer are run again without it (#327).
/// </summary>
public sealed class ClickHouse269Backend : ClickHouseBackend
{
    protected override string Image => "clickhouse/clickhouse-server:26.9.51.8";
}

/// <summary>
/// ClickHouse 25.8 with each server's store opened as a tenant's own user (<c>Tenants:DatabaseUsers</c>, #372), made by
/// <see cref="TenantStorage"/> as for a tenant: what it is granted is all the store needs (TTL merges, system tables,
/// cancelling its own queries, snapshots).
/// </summary>
public class TenantUserClickHouseBackend : ClickHouseBackend
{
    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-tenant-users-").FullName;

    /// <summary>
    /// Settings of the server's: system tables only with a grant, as the docs recommend (what the store reads is granted to
    /// tenants' users).
    /// </summary>
    protected virtual string AccessControl => """
        <select_from_system_db_requires_grant>true</select_from_system_db_requires_grant>
        <select_from_information_schema_requires_grant>true</select_from_information_schema_requires_grant>
        """;

    protected override ClickHouseBuilder Configure(ClickHouseBuilder builder) =>
        builder.WithResourceMapping(
            Encoding.UTF8.GetBytes($"<clickhouse><access_control_improvements>{AccessControl}</access_control_improvements></clickhouse>"),
            FilePath.Of("/etc/clickhouse-server/config.d/access-control.xml"));

    /// <summary>A new database and its tenant user's connection string, for tests of the store's own.</summary>
    public (string Database, string ConnectionString) NewTenantStore() => NewStore();

    protected override (string Database, string ConnectionString) NewStore()
    {
        var id = Guid.NewGuid();
        var tenant = new Tenant
        {
            Id = id,
            Slug = "conformance",
            Name = "Conformance",
            StorageName = Tenant.StorageNameOf("conformance", id),
            StorageProvider = "ClickHouse",
            MetadataProvider = "Sqlite",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:Provider"] = "ClickHouse",
            ["Storage:ClickHouse:ConnectionString"] = ConnectionString("default"),
            ["Tenants:DatabaseUsers:Enabled"] = "true",
            ["Tenants:DatabaseUsers:Secret"] = "a secret of the conformance tests' own, 32+ characters",
        }).Build();
        var storage = new TenantStorage(configuration, _dataPath);
        var stores = storage.Of(tenant);
        storage.CreateAsync(stores, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        Assert.Equal(tenant.DatabaseName, new ClickHouseClientSettings(stores.ClickHouse!).Username);
        return (tenant.DatabaseName, stores.ClickHouse!);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        Directory.Delete(_dataPath, recursive: true);
    }
}

/// <summary>
/// <see cref="TenantUserClickHouseBackend"/> on a server whose users without a row policy read no rows of a table that has
/// one (<c>users_without_row_policies_can_read_rows</c> off, as older configurations have it): tenants' users' row
/// policies must leave every other user as it was.
/// </summary>
public sealed class StrictTenantUserClickHouseBackend : TenantUserClickHouseBackend
{
    protected override string AccessControl => base.AccessControl + "<users_without_row_policies_can_read_rows>false</users_without_row_policies_can_read_rows>";
}
