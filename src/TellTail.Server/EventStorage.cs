using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Core.Traces;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

public static class EventStorage
{
    /// <summary>
    /// Registers the embedded DuckDB store as <see cref="IEventStore"/>, <see cref="IEventQuery"/>, <see cref="ISpanStore"/>
    /// and <see cref="ITraceQuery"/> (plus the autocomplete <see cref="PropertyCatalogCache"/>), plus the background jobs that seal hot events and spans into Parquet segments and
    /// apply retention.
    /// </summary>
    public static IHostApplicationBuilder AddEventStorage(this IHostApplicationBuilder builder)
    {
        builder.AddStorageOptions();

        builder.Services.AddSingleton(sp => DuckDbEventStore.Open(ResolveDataPath(sp)));
        builder.Services.AddSingleton<IEventStore>(sp => sp.GetRequiredService<DuckDbEventStore>());
        builder.Services.AddSingleton<IEventQuery>(sp => sp.GetRequiredService<DuckDbEventStore>());
        builder.Services.AddSingleton<ISpanStore>(sp => sp.GetRequiredService<DuckDbEventStore>());
        builder.Services.AddSingleton<ITraceQuery>(sp => sp.GetRequiredService<DuckDbEventStore>());
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<PropertyCatalogCache>();
        builder.Services.AddHostedService<SegmentSealer>();
        builder.Services.AddSingleton<RetentionRunner>();
        builder.Services.AddHostedService<RetentionJob>();

        return builder;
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
