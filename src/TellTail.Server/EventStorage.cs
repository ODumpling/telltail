using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

public static class EventStorage
{
    /// <summary>Registers the embedded DuckDB store as <see cref="IEventStore"/> and <see cref="IEventQuery"/>.</summary>
    public static IHostApplicationBuilder AddEventStorage(this IHostApplicationBuilder builder)
    {
        builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.SectionName));

        builder.Services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<StorageOptions>>().Value;
            var contentRoot = sp.GetRequiredService<IHostEnvironment>().ContentRootPath;
            return DuckDbEventStore.Open(Path.GetFullPath(options.DataPath, contentRoot));
        });
        builder.Services.AddSingleton<IEventStore>(sp => sp.GetRequiredService<DuckDbEventStore>());
        builder.Services.AddSingleton<IEventQuery>(sp => sp.GetRequiredService<DuckDbEventStore>());

        return builder;
    }
}
