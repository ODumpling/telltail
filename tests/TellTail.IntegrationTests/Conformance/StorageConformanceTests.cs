using TellTail.Core.Events;
using TellTail.Query;

namespace TellTail.IntegrationTests;

/// <summary>
/// The storage conformance suite: every filter, aggregate, paging and lookup case runs against each event store and
/// must give the same results there; every filter is also checked against the live-tail predicate
/// (<see cref="EventPredicate"/>). Store-specific behavior (segment pruning, schema, retention) is tested elsewhere.
/// Add new query tests here, not per backend.
/// </summary>
public abstract partial class StorageConformanceTests<TBackend> : IClassFixture<TBackend>
    where TBackend : StorageBackend
{
    protected StorageConformanceTests(TBackend backend) => Backend = backend;

    protected TBackend Backend { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Runs <paramref name="filter"/> on the store and, as the live tail does, in memory over the committed events;
    /// both must match the same events. Returns the stored matches, newest first.
    /// </summary>
    private static async Task<IReadOnlyList<LogEvent>> FilterAsync(Dataset data, string filter)
    {
        var parsed = TqlParser.Parse(filter);
        var stored = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct);
        var live = data.Committed.ToArray().Where(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct))).Select(e => e.Id);
        Assert.Equal(live.Order(), stored.Select(e => e.Id).Order());
        return stored;
    }

    private static async Task<string[]> MessagesAsync(Dataset data, string filter) =>
        [.. (await FilterAsync(data, filter)).Select(e => e.Message)];
}

/// <summary>Embedded DuckDB, segments plus the hot table.</summary>
public sealed class EmbeddedConformanceTests(EmbeddedBackend backend) : StorageConformanceTests<EmbeddedBackend>(backend);

/// <summary>Embedded DuckDB, everything sealed into Parquet segments.</summary>
public sealed class SealedEmbeddedConformanceTests(SealedEmbeddedBackend backend) : StorageConformanceTests<SealedEmbeddedBackend>(backend);

/// <summary>Embedded DuckDB, everything sealed, some segments with shredded properties (typed columns), some without.</summary>
public sealed class ShreddedEmbeddedConformanceTests(ShreddedEmbeddedBackend backend) : StorageConformanceTests<ShreddedEmbeddedBackend>(backend);

/// <summary>Embedded DuckDB, everything sealed, text searches skipping segments by bloom sidecars (some missing or corrupt).</summary>
public sealed class BloomEmbeddedConformanceTests(BloomEmbeddedBackend backend) : StorageConformanceTests<BloomEmbeddedBackend>(backend);

/// <summary>Embedded DuckDB, sealed then compacted into merged segments.</summary>
public sealed class CompactedEmbeddedConformanceTests(CompactedEmbeddedBackend backend) : StorageConformanceTests<CompactedEmbeddedBackend>(backend);

/// <summary>Embedded DuckDB, everything sealed then archived to object storage (a fake), read through a small cache.</summary>
public sealed class ArchivedEmbeddedConformanceTests(ArchivedEmbeddedBackend backend) : StorageConformanceTests<ArchivedEmbeddedBackend>(backend);

/// <summary>ClickHouse (Testcontainers).</summary>
public sealed class ClickHouseConformanceTests(ClickHouseBackend backend) : StorageConformanceTests<ClickHouseBackend>(backend);

/// <summary>A current ClickHouse release (Testcontainers; see <see cref="CurrentClickHouseBackend"/>).</summary>
public sealed class CurrentClickHouseConformanceTests(CurrentClickHouseBackend backend) : StorageConformanceTests<CurrentClickHouseBackend>(backend);

/// <summary>ClickHouse 26.9, which refuses the old analyzer (Testcontainers; see <see cref="ClickHouse269Backend"/>).</summary>
public sealed class ClickHouse269ConformanceTests(ClickHouse269Backend backend) : StorageConformanceTests<ClickHouse269Backend>(backend);

/// <summary>ClickHouse opened as a tenant's own user (Testcontainers; see <see cref="TenantUserClickHouseBackend"/>).</summary>
public sealed class TenantUserClickHouseConformanceTests(TenantUserClickHouseBackend backend) : StorageConformanceTests<TenantUserClickHouseBackend>(backend);

/// <summary>Written embedded, then migrated to ClickHouse (Testcontainers).</summary>
public sealed class MigratedConformanceTests(MigratedBackend backend) : StorageConformanceTests<MigratedBackend>(backend);

/// <summary>The conformance suite on data migrated to a current ClickHouse release (26.11, #327).</summary>
public sealed class CurrentMigratedConformanceTests(CurrentMigratedBackend backend) : StorageConformanceTests<CurrentMigratedBackend>(backend);
