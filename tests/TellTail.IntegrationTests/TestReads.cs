using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>Stand-ins for the embedded store's reads, where every reader gets them (<see cref="StoreReads"/>).</summary>
internal static class TestReads
{
    /// <summary>
    /// Replaces the embedded store's event reads with <paramref name="events"/>: requests read them through their access
    /// scope, as they read the store's; live tail, ingest filters and alerts read them as they are.
    /// </summary>
    public static IServiceCollection ReadEventsWith(this IServiceCollection services, Func<IServiceProvider, IEventQuery> events) =>
        services.AddSingleton(sp =>
        {
            var store = sp.GetRequiredService<DuckDbEventStore>();
            return new StoreReads(events(sp), store, store, store, store, store);
        });
}
