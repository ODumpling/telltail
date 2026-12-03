using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TellTail.Core.Cluster;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Core.Traces;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

public static class EventStorage
{
    /// <summary>
    /// Registers the event store selected by <c>Storage:Provider</c> as <see cref="IEventStore"/> and <see cref="IEventQuery"/>
    /// (plus the autocomplete <see cref="PropertyCatalogCache"/> and the retention job). Embedded (default): DuckDB, also
    /// <see cref="ISpanStore"/> / <see cref="ITraceQuery"/>, with the background job that seals hot events and spans into
    /// Parquet segments. ClickHouse: events only; spans are refused (see <see cref="UnsupportedSpanStore"/>).
    /// </summary>
    public static IHostApplicationBuilder AddEventStorage(this IHostApplicationBuilder builder)
    {
        builder.AddStorageOptions();
        var provider = builder.Configuration[$"{StorageOptions.SectionName}:{nameof(StorageOptions.Provider)}"] ?? StorageOptions.EmbeddedProvider;
        if (provider.Equals(StorageOptions.ClickHouseProvider, StringComparison.OrdinalIgnoreCase))
        {
            builder.AddClickHouseStorage();
        }
        else if (provider.Equals(StorageOptions.EmbeddedProvider, StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.AddSingleton(sp => DuckDbEventStore.Open(ResolveDataPath(sp)));
            builder.Services.AddSingleton<IEventStore>(sp => sp.GetRequiredService<DuckDbEventStore>());
            builder.Services.AddSingleton<IEventQuery>(sp => sp.GetRequiredService<DuckDbEventStore>());
            builder.Services.AddSingleton<ISpanStore>(sp => sp.GetRequiredService<DuckDbEventStore>());
            builder.Services.AddSingleton<ITraceQuery>(sp => sp.GetRequiredService<DuckDbEventStore>());
            builder.Services.AddHostedService<SegmentSealer>();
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

    // The schema is migrated when the store is first resolved, which the ingest writer does at startup.
    private static void AddClickHouseStorage(this IHostApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(ClickHouseOptions.SectionName).Get<ClickHouseOptions>() ?? new ClickHouseOptions();
        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            throw new InvalidOperationException($"Storage:Provider is ClickHouse but {ClickHouseOptions.SectionName}:ConnectionString is not set.");
        }

        builder.Services.AddSingleton(_ => ClickHouseEventStore.OpenAsync(options).GetAwaiter().GetResult());
        builder.Services.AddSingleton<IEventStore>(sp => sp.GetRequiredService<ClickHouseEventStore>());
        builder.Services.AddSingleton<IEventQuery>(sp => sp.GetRequiredService<ClickHouseEventStore>());
        builder.Services.AddSingleton<UnsupportedSpanStore>();
        builder.Services.AddSingleton<ISpanStore>(sp => sp.GetRequiredService<UnsupportedSpanStore>());
        builder.Services.AddSingleton<ITraceQuery>(sp => sp.GetRequiredService<UnsupportedSpanStore>());
    }

    internal static void AddStorageOptions(this IHostApplicationBuilder builder) =>
        builder.Services.AddOptions<StorageOptions>().BindConfiguration(StorageOptions.SectionName);

    /// <summary>Absolute data folder: <c>Storage:DataPath</c> resolved against the content root.</summary>
    internal static string ResolveDataPath(IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        var contentRoot = services.GetRequiredService<IHostEnvironment>().ContentRootPath;
        return Path.GetFullPath(options.DataPath, contentRoot);
    }
}

/// <summary>Span storage for backends that don't store traces yet: every call fails with a clear message.</summary>
public sealed class UnsupportedSpanStore : ISpanStore, ITraceQuery
{
    public const string Message = "Traces are not supported on the ClickHouse storage backend yet.";

    public Task AppendAsync(IReadOnlyList<Span> spans, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(Message);

    public Task<IReadOnlyList<Span>> GetTraceAsync(string traceId, int limit = ITraceQuery.MaxSpans, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(Message);

    public Task<IReadOnlyList<TraceSummary>> ListTracesAsync(TraceSearch search, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(Message);
}
