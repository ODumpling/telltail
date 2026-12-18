using Microsoft.Extensions.Options;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Query;

namespace TellTail.Server;

public static class PropertyEndpoints
{
    public static RouteGroupBuilder MapPropertyEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/properties", Get).WithName("ListProperties").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped);
        return api;
    }

    /// <summary>
    /// Attribute paths and resource keys with their common values, sampled from the newest events, for query
    /// autocomplete: <c>{ sampled, attributes: [{ path, values }], resource: [{ key, values }] }</c>. Cached briefly. Under an
    /// access policy, from the newest events the caller may read, without hidden attributes.
    /// </summary>
    private static async Task<IResult> Get(PropertyCatalogCache cache, RequestAccessScope access, CancellationToken cancellationToken) =>
        TypedResults.Ok(await cache.GetAsync(await access.GetAsync(cancellationToken), cancellationToken));
}

/// <summary>
/// The <see cref="PropertyCatalog"/> of the newest <c>Query:Properties:SampleSize</c> events (default 1000), reused
/// for <c>Query:Properties:CacheDuration</c> (default 1 minute). Concurrent requests share one refresh, bounded by
/// <c>Query:Timeout</c> (a caller that leaves doesn't stop it); a failed refresh isn't cached. One per access scope (#181):
/// a restricted caller's is sampled from what they may read (<see cref="StoreReads.EventsFor"/>), never reused when their
/// scope's filter uses <c>now()</c>.
/// </summary>
public sealed class PropertyCatalogCache(StoreReads reads, TimeProvider time, IConfiguration configuration, IOptions<QueryLimitOptions> limits)
{
    private readonly int _sampleSize = Math.Clamp(configuration.GetValue("Query:Properties:SampleSize", EventSearch.MaxLimit), 1, EventSearch.MaxLimit);
    /// <summary>Default <c>Query:Properties:CacheDuration</c>.</summary>
    public static readonly TimeSpan DefaultCacheDuration = TimeSpan.FromMinutes(1);

    private readonly TimeSpan _duration = configuration.GetValue("Query:Properties:CacheDuration", DefaultCacheDuration);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (Task<PropertyCatalog> Catalog, DateTimeOffset Expires)> _entries = new(StringComparer.Ordinal);

    // Scopes cached at once: past it, expired entries go (then all, if none had).
    private const int MaxScopes = 256;

    /// <summary>The catalog <paramref name="scope"/> may read.</summary>
    public Task<PropertyCatalog> GetAsync(AccessScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        scope.Demand(AccessNeed.Scoped);
        var events = reads.EventsFor(scope);
        if (scope.EventFilter?.UsesNow() == true)
        {
            // A filter on time (@Timestamp >= now() - 1h) reads other events as time passes: never reused.
            return QueryTimeout.RunAsync(limits.Value.Timeout, ct => events.ListPropertiesAsync(_sampleSize, ct), cancellationToken);
        }

        Task<PropertyCatalog> catalog;
        lock (_lock)
        {
            var now = time.GetUtcNow();
            if (!_entries.TryGetValue(scope.Key, out var entry)
                || entry.Catalog.IsFaulted || entry.Catalog.IsCanceled || (entry.Catalog.IsCompleted && now >= entry.Expires))
            {
                if (_entries.Count >= MaxScopes)
                {
                    foreach (var key in _entries.Where(e => e.Value.Catalog.IsCompleted && now >= e.Value.Expires).Select(e => e.Key).ToList())
                    {
                        _entries.Remove(key);
                    }

                    if (_entries.Count >= MaxScopes)
                    {
                        _entries.Clear();
                    }
                }

                // Not tied to this request: other callers may be waiting for the same refresh.
                _entries[scope.Key] = entry = (QueryTimeout.RunAsync(limits.Value.Timeout, ct => events.ListPropertiesAsync(_sampleSize, ct), CancellationToken.None), now + _duration);
            }

            catalog = entry.Catalog;
        }

        return catalog.WaitAsync(cancellationToken);
    }
}
