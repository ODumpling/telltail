using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TellTail.Core.Cluster;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Core.Traces;
using TellTail.Migration.Events;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

public static class EventStorage
{
    /// <summary>
    /// Registers the event store selected by <c>Storage:Provider</c> as <see cref="IEventStore"/> and <see cref="IEventQuery"/>
    /// and <see cref="ISpanStore"/> / <see cref="ITraceQuery"/> (plus the autocomplete <see cref="PropertyCatalogCache"/>
    /// and the retention job). Embedded (default): DuckDB, with the background job that seals hot events and spans into
    /// Parquet segments; its writes go through <see cref="DualWriteStore"/>. ClickHouse: one database, no sealing. Without a
    /// configured provider, a cut-over event migration (<see cref="EventMigrationState"/>) selects ClickHouse.
    /// </summary>
    public static IHostApplicationBuilder AddEventStorage(this IHostApplicationBuilder builder)
    {
        builder.AddStorageOptions();
        builder.AddQueryLimits();
        var provider = builder.Configuration[$"{StorageOptions.SectionName}:{nameof(StorageOptions.Provider)}"];
        var migration = provider is null ? EventMigrationState.Read(ResolveDataPath(builder)) : null;
        provider ??= migration?.Phase == EventMigrationPhase.CutOver ? StorageOptions.ClickHouseProvider : StorageOptions.EmbeddedProvider;
        if (provider.Equals(StorageOptions.ClickHouseProvider, StringComparison.OrdinalIgnoreCase))
        {
            builder.AddClickHouseStorage(migration?.ConnectionString);
        }
        else if (provider.Equals(StorageOptions.EmbeddedProvider, StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.AddSingleton(sp => DuckDbEventStore.Open(ResolveDataPath(sp)));
            builder.Services.AddSingleton(sp => new DualWriteStore(
                sp.GetRequiredService<DuckDbEventStore>(), ResolveDataPath(sp), TimeProvider.System, sp.GetRequiredService<ILogger<DualWriteStore>>()));
            builder.Services.AddSingleton<IEventStore>(sp => sp.GetRequiredService<DualWriteStore>());
            builder.Services.AddSingleton<IEventQuery>(sp => sp.GetRequiredService<DuckDbEventStore>());
            builder.Services.AddSingleton<ISpanStore>(sp => sp.GetRequiredService<DualWriteStore>());
            builder.Services.AddSingleton<ITraceQuery>(sp => sp.GetRequiredService<DuckDbEventStore>());
            builder.Services.AddHostedService<SegmentSealer>();
            builder.Services.AddSingleton(sp => new StorageMigration(
                sp.GetRequiredService<DuckDbEventStore>(), sp.GetRequiredService<DualWriteStore>(), ResolveDataPath(sp), TimeProvider.System,
                sp.GetRequiredService<ILogger<StorageMigration>>()));
            builder.Services.AddHostedService(sp => sp.GetRequiredService<StorageMigration>());
        }
        else
        {
            throw new InvalidOperationException(
                $"Unknown Storage:Provider '{provider}'; use '{StorageOptions.EmbeddedProvider}' or '{StorageOptions.ClickHouseProvider}'.");
        }

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<PropertyCatalogCache>();
        builder.Services.TryAddSingleton<ILeaderElection, SingleNodeLeaderElection>();
        builder.Services.AddSingleton<RetentionRunner>();
        builder.Services.AddHostedService<RetentionJob>();

        return builder;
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

        builder.Services.AddSingleton(_ => ClickHouseEventStore.OpenAsync(options).GetAwaiter().GetResult());
        builder.Services.AddSingleton<IEventStore>(sp => sp.GetRequiredService<ClickHouseEventStore>());
        builder.Services.AddSingleton<IEventQuery>(sp => sp.GetRequiredService<ClickHouseEventStore>());
        builder.Services.AddSingleton<ISpanStore>(sp => sp.GetRequiredService<ClickHouseEventStore>());
        builder.Services.AddSingleton<ITraceQuery>(sp => sp.GetRequiredService<ClickHouseEventStore>());
    }

    internal static void AddStorageOptions(this IHostApplicationBuilder builder) =>
        builder.Services.AddOptions<StorageOptions>().BindConfiguration(StorageOptions.SectionName);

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
