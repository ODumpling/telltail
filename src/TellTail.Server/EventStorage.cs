using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TellTail.Core.Access;
using TellTail.Core.Cluster;
using TellTail.Core.Errors;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Rollups;
using TellTail.Core.Storage;
using TellTail.Core.Traces;
using TellTail.Migration.Events;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

public static partial class EventStorage
{
    /// <summary>
    /// Registers the event store selected by <c>Storage:Provider</c> as <see cref="IEventStore"/>, <see cref="ISpanStore"/>,
    /// <see cref="IMetricStore"/>, <see cref="IProfileStore"/> and <see cref="IRollupStore"/>, and its read side as <see cref="StoreReads"/> (requests read
    /// through the caller's access policy: <see cref="AccessControl.AddAccessControl"/>) (plus the autocomplete <see cref="PropertyCatalogCache"/>
    /// and the retention job). Embedded (default): DuckDB, with the background jobs that seal hot events and spans into
    /// Parquet segments and compact them; its writes go through <see cref="DualWriteStore"/>. ClickHouse: one database, no sealing. Without a
    /// configured provider, a cut-over event migration (<see cref="EventMigrationState"/>) selects ClickHouse.
    /// </summary>
    public static IHostApplicationBuilder AddEventStorage(this IHostApplicationBuilder builder)
    {
        builder.AddAccessControl();
        builder.AddStorageOptions();
        builder.AddQueryLimits();
        var provider = builder.Configuration[$"{StorageOptions.SectionName}:{nameof(StorageOptions.Provider)}"];
        var migration = provider is null ? ReadMigration(ResolveDataPath(builder)) : null;
        provider ??= migration?.Phase == EventMigrationPhase.CutOver ? StorageOptions.ClickHouseProvider : StorageOptions.EmbeddedProvider;

        // Checked against the store actually used: after a cutover with Storage:Provider unset, that is ClickHouse.
        builder.Services.AddSingleton<IValidateOptions<StorageOptions>>(new ArchiveOptionsValidator(provider));
        builder.Services.AddOptions<StorageOptions>().ValidateOnStart();
        builder.AddEventSnapshots(provider);
        if (provider.Equals(StorageOptions.ClickHouseProvider, StringComparison.OrdinalIgnoreCase))
        {
            builder.AddClickHouseStorage(migration?.ConnectionString);
        }
        else if (provider.Equals(StorageOptions.EmbeddedProvider, StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.AddSingleton(sp =>
            {
                var options = sp.GetRequiredService<IOptions<StorageOptions>>().Value;
                var store = OpenEmbedded(ResolveDataPath(sp), options.ShreddedProperties, options.Bloom, options.MemoryBytes, options.Threads);
                SegmentArchiving.UseConfiguredArchive(store, sp);
                var logger = sp.GetRequiredService<ILogger<DuckDbEventStore>>();
                if (store.UpgradedHotProfileRows is { } upgraded)
                {
                    LogHotProfilesUpgraded(logger, upgraded);
                }

                store.UnknownFrames = (count, example) => LogUnknownFrames(logger, count, example);
                return store;
            });
            builder.Services.AddSingleton(sp => new DualWriteStore(
                sp.GetRequiredService<DuckDbEventStore>(), ResolveDataPath(sp), TimeProvider.System, sp.GetRequiredService<ILogger<DualWriteStore>>()));
            builder.Services.AddSingleton<IEventStore>(sp => sp.GetRequiredService<DualWriteStore>());
            builder.Services.AddSingleton(sp => StoreReadsOf(sp.GetRequiredService<DuckDbEventStore>()));
            builder.Services.AddSingleton<ISpanStore>(sp => sp.GetRequiredService<DualWriteStore>());
            builder.Services.AddSingleton<IMetricStore>(sp => sp.GetRequiredService<DualWriteStore>());
            builder.Services.AddSingleton<IProfileStore>(sp => sp.GetRequiredService<DualWriteStore>());
            builder.Services.AddSingleton<IRollupStore>(sp => sp.GetRequiredService<DuckDbEventStore>());
            builder.Services.AddHostedService<SegmentSealer>();
            builder.Services.AddSingleton<SegmentCompactor>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<SegmentCompactor>());
            builder.AddSegmentArchiving();
            if (builder.Tenant() is null)
            {
                // Not in a tenant: its Admin would choose the database server this one connects to, and the tenant would leave
                // the stores its registry entry names.
                builder.Services.AddSingleton(sp => new StorageMigration(
                    sp.GetRequiredService<DuckDbEventStore>(), sp.GetRequiredService<DualWriteStore>(), ResolveDataPath(sp), TimeProvider.System,
                    sp.GetRequiredService<ILogger<StorageMigration>>(), sp.GetService<RollupRunner>()));
                builder.Services.AddHostedService(sp => sp.GetRequiredService<StorageMigration>());
            }
        }
        else
        {
            throw new InvalidOperationException(
                $"Unknown Storage:Provider '{provider}'; use '{StorageOptions.EmbeddedProvider}' or '{StorageOptions.ClickHouseProvider}'.");
        }

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<PropertyCatalogCache>();
        builder.Services.AddSingleton<RateChangeGate>();
        builder.Services.TryAddSingleton<ILeaderElection, SingleNodeLeaderElection>();
        builder.Services.AddSingleton<RetentionRunner>();
        builder.Services.AddHostedService<RetentionJob>();
        builder.Services.AddSingleton<StorageTotals>();
        builder.Services.AddSingleton<StorageQuota>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<StorageQuota>());

        return builder;
    }

    /// <summary>
    /// The embedded store, refusing segment rewrites (compaction, per-filter retention) while a migration to ClickHouse
    /// is copying segments: the migration snapshots and checkpoints segment files, so their set may only shrink then
    /// (whole-segment retention, which it tolerates). Checked again right before each rewrite commits. An unreadable
    /// state file refuses them too.
    /// </summary>
    public static DuckDbEventStore OpenEmbedded(
        string dataPath, int shreddedProperties = StorageOptions.DefaultShreddedProperties, BloomOptions? bloom = null, long? memoryBytes = null,
        int? threads = null)
    {
        var store = DuckDbEventStore.Open(dataPath, memoryBytes, threads);
        store.ShreddedProperties = shreddedProperties;
        store.Bloom = bloom ?? new BloomOptions();
        store.RewritesAllowed = () =>
            !File.Exists(EventMigrationState.PathIn(dataPath)) || ReadMigration(dataPath) is { Phase: EventMigrationPhase.CutOver };
        return store;
    }

    [LoggerMessage(LogLevel.Information, "ClickHouse spilling, from the server's settings: {Spilling}")]
    private static partial void LogServerSpilling(ILogger logger, string spilling);

    [LoggerMessage(LogLevel.Warning, "The ClickHouse server's settings couldn't be read ({Reason}), so heavy queries take the shapes that run on every release until a restart: {Spilling}")]
    private static partial void LogServerSpillingUnread(ILogger logger, string reason, string spilling);

    [LoggerMessage(LogLevel.Warning, "Spill limits at or above the most memory a ClickHouse query may use, this user's cap or the server's limit ({Spilling}): {Limits}. Their queries reach it before they spill, and fail: set them well below it")]
    private static partial void LogSpillLimitsPastCap(ILogger logger, string limits, string spilling);

    [LoggerMessage(LogLevel.Warning, "Key batches are off for {Limits}: {Whose} leaves no room above them ({Spilling}), so on this release their queries spill as before key batches and the largest take several times as long. Set them to {Bytes} or less to turn the batches on")]
    private static partial void LogSpillLimitsWithoutBatches(ILogger logger, string limits, string whose, string spilling, long bytes);

    [LoggerMessage(LogLevel.Information, "Converted {Rows} hot profile samples to frame ids (stored before this version as frame names)")]
    private static partial void LogHotProfilesUpgraded(ILogger logger, long rows);

    [LoggerMessage(LogLevel.Warning, "A profile read found {Count} frame ids with no name (one: {Example:x16}); they show as <unknown frame>. A profile segment's frames file (seg-<id>.frames) is missing, or lacks names its segment uses.")]
    private static partial void LogUnknownFrames(ILogger logger, int count, ulong example);

    // Unreadable: the server starts on the embedded store; StorageMigration logs why and the wizard shows it.
    private static EventMigrationState? ReadMigration(string dataPath)
    {
        try
        {
            return EventMigrationState.Read(dataPath);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The schema is migrated when the store is first resolved, which the ingest writer does at startup. Selected by a
    // migration's cutover, the store is the database that migration filled and verified.
    private static void AddClickHouseStorage(this IHostApplicationBuilder builder, string? migratedTo)
    {
        var options = builder.Configuration.GetSection(ClickHouseOptions.SectionName).Get<ClickHouseOptions>() ?? new ClickHouseOptions();
        if (migratedTo is not null)
        {
            options.ConnectionString = migratedTo;
        }

        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            throw new InvalidOperationException($"Storage:Provider is ClickHouse but {ClickHouseOptions.SectionName}:ConnectionString is not set.");
        }

        if (options.Validate().ToList() is [_, ..] problems)
        {
            throw new InvalidOperationException(string.Join(" ", problems));
        }

        builder.Services.AddSingleton(sp =>
        {
            var store = ClickHouseEventStore.OpenAsync(options).GetAwaiter().GetResult();
            var logger = sp.GetRequiredService<ILogger<ClickHouseEventStore>>();
            if (store.ServerSpillingUnread is { } unread)
            {
                LogServerSpillingUnread(logger, unread, store.ServerSpilling);
            }
            else
            {
                LogServerSpilling(logger, store.ServerSpilling);
            }

            if (store.SpillLimitsPastCap is [_, ..] past)
            {
                LogSpillLimitsPastCap(logger, string.Join(", ", past.Select(name => $"{ClickHouseOptions.SectionName}:{name}")), store.ServerSpilling);
            }

            if (store.SpillLimitsWithoutBatches is [_, ..] withoutBatches)
            {
                LogSpillLimitsWithoutBatches(
                    logger, string.Join(", ", withoutBatches.Select(name => $"{ClickHouseOptions.SectionName}:{name}")),
                    store.BatchRoomIsTheUsersCap ? "this ClickHouse user's memory cap" : "the ClickHouse server's memory", store.ServerSpilling, store.BatchesOnAtOrBelow);
            }

            return store;
        });
        builder.Services.AddSingleton<IEventStore>(sp => sp.GetRequiredService<ClickHouseEventStore>());
        builder.Services.AddSingleton(sp => StoreReadsOf(sp.GetRequiredService<ClickHouseEventStore>()));
        builder.Services.AddSingleton<ISpanStore>(sp => sp.GetRequiredService<ClickHouseEventStore>());
        builder.Services.AddSingleton<IMetricStore>(sp => sp.GetRequiredService<ClickHouseEventStore>());
        builder.Services.AddSingleton<IProfileStore>(sp => sp.GetRequiredService<ClickHouseEventStore>());
        builder.Services.AddSingleton<IRollupStore>(sp => sp.GetRequiredService<ClickHouseEventStore>());
    }

    private static StoreReads StoreReadsOf<TStore>(TStore store)
        where TStore : IEventQuery, ITraceQuery, IMetricQuery, IProfileQuery, IServicePerformanceQuery, IErrorGroupQuery =>
        new(store, store, store, store, store, store);

    internal static void AddStorageOptions(this IHostApplicationBuilder builder) =>
        builder.Services.AddOptions<StorageOptions>()
            .BindConfiguration(StorageOptions.SectionName)
            .Validate(
                o => o.MemoryBytes is null or >= StorageOptions.MinMemoryBytes && o.Threads is null or > 0 && o.MaxBytes is null or > 0,
                $"Storage: MemoryBytes must be at least {StorageOptions.MinMemoryBytes} (640 MiB), Threads and MaxBytes positive.");

    private static string ResolveDataPath(IHostApplicationBuilder builder) => Path.GetFullPath(
        builder.Configuration[$"{StorageOptions.SectionName}:{nameof(StorageOptions.DataPath)}"] ?? new StorageOptions().DataPath,
        builder.Environment.ContentRootPath);

    /// <summary>Absolute data folder: <c>Storage:DataPath</c> resolved against the content root.</summary>
    internal static string ResolveDataPath(IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        var contentRoot = services.GetRequiredService<IHostEnvironment>().ContentRootPath;
        return Path.GetFullPath(options.DataPath, contentRoot);
    }
}
