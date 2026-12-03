using Microsoft.Extensions.Options;
using TellTail.Core.Events;

namespace TellTail.Server;

public static class PropertyEndpoints
{
    public static RouteGroupBuilder MapPropertyEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/properties", Get).WithName("ListProperties").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits();
        return api;
    }

    /// <summary>
    /// Attribute paths and resource keys with their common values, sampled from the newest events, for query
    /// autocomplete: <c>{ sampled, attributes: [{ path, values }], resource: [{ key, values }] }</c>. Cached briefly.
    /// </summary>
    private static async Task<IResult> Get(PropertyCatalogCache cache, CancellationToken cancellationToken) =>
        TypedResults.Ok(await cache.GetAsync(cancellationToken));
}

/// <summary>
/// The <see cref="PropertyCatalog"/> of the newest <c>Query:Properties:SampleSize</c> events (default 1000), reused
/// for <c>Query:Properties:CacheDuration</c> (default 1 minute). Concurrent requests share one refresh, bounded by
/// <c>Query:Timeout</c> (a caller that leaves doesn't stop it); a failed refresh isn't cached.
/// </summary>
public sealed class PropertyCatalogCache(IEventQuery events, TimeProvider time, IConfiguration configuration, IOptions<QueryLimitOptions> limits)
{
    private readonly int _sampleSize = Math.Clamp(configuration.GetValue("Query:Properties:SampleSize", EventSearch.MaxLimit), 1, EventSearch.MaxLimit);
    /// <summary>Default <c>Query:Properties:CacheDuration</c>.</summary>
    public static readonly TimeSpan DefaultCacheDuration = TimeSpan.FromMinutes(1);

    private readonly TimeSpan _duration = configuration.GetValue("Query:Properties:CacheDuration", DefaultCacheDuration);
    private readonly Lock _lock = new();
    private (Task<PropertyCatalog> Catalog, DateTimeOffset Expires)? _entry;

    public Task<PropertyCatalog> GetAsync(CancellationToken cancellationToken)
    {
        Task<PropertyCatalog> catalog;
        lock (_lock)
        {
            var now = time.GetUtcNow();
            if (_entry is not { } entry || entry.Catalog.IsFaulted || entry.Catalog.IsCanceled || (entry.Catalog.IsCompleted && now >= entry.Expires))
            {
                // Not tied to this request: other callers may be waiting for the same refresh.
                _entry = entry = (QueryTimeout.RunAsync(limits.Value.Timeout, ct => events.ListPropertiesAsync(_sampleSize, ct), CancellationToken.None), now + _duration);
            }

            catalog = entry.Catalog;
        }

        return catalog.WaitAsync(cancellationToken);
    }
}
