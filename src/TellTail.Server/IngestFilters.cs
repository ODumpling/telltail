using System.Collections.Concurrent;
using TellTail.Core.Events;
using TellTail.Core.Filters;
using TellTail.Data.ApiKeys;
using TellTail.Data.IngestFilters;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// Drops ingested events by TQL filter: the global filters apply to every event (every format, with or without a key),
/// then the request key's own filters. In each list an event is dropped when a <see cref="IngestFilterMode.Drop"/> filter
/// matches it, or when the list has <see cref="IngestFilterMode.Keep"/> filters and none matches it. Filters are tested with
/// <see cref="EventPredicate"/>, so they match exactly what a search with the same text matches.
/// </summary>
/// <remarks>
/// Runs after the minimum level and applied properties, before redaction (dropped events are never redacted or stored).
/// The global filters are cached and reloaded every <see cref="RefreshInterval"/> (other nodes' changes) or at once after a
/// change here; compiled filters are cached by content. A stored filter that no longer parses (or fails while tested) is
/// skipped with one warning, never failing ingest.
/// </remarks>
public sealed partial class IngestFilters(
    IServiceProvider services, IServiceScopeFactory scopes, IngestMetrics metrics, TimeProvider time, ILogger<IngestFilters> logger)
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(10);

    private const int MaxCachedSets = 1000;
    private const int MaxWarned = 1000;

    private readonly SemaphoreSlim _reload = new(1, 1);
    private readonly ConcurrentDictionary<string, FilterSet> _sets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);
    private volatile Loaded? _global;

    private sealed record Loaded(FilterSet Filters, DateTimeOffset At);

    /// <summary>
    /// The events the filters keep (<paramref name="events"/> itself when they keep all); dropped ones are counted in
    /// <c>telltail.ingest.events.filtered</c>.
    /// </summary>
    public async ValueTask<IReadOnlyList<LogEvent>> ApplyAsync(IReadOnlyList<LogEvent> events, ApiKey? key, CancellationToken cancellationToken)
    {
        if (events.Count == 0)
        {
            return events;
        }

        var global = await GetGlobalAsync(cancellationToken);
        var own = key is null || key.IngestFilters.Count == 0 ? FilterSet.Empty : await CompileAsync(key.IngestFilters, cancellationToken);
        if (global.IsEmpty && own.IsEmpty)
        {
            return events;
        }

        List<LogEvent>? kept = null;
        Span<int> dropped = stackalloc int[4];
        for (var i = 0; i < events.Count; i++)
        {
            var e = events[i];
            var (scope, mode) = global.Rejects(e) is { } g ? (0, g) : own.Rejects(e) is { } k ? (1, k) : (-1, default);
            if (scope < 0)
            {
                kept?.Add(e);
                continue;
            }

            kept ??= [.. events.Take(i)];
            dropped[(scope * 2) + (int)mode]++;
        }

        if (kept is null)
        {
            return events;
        }

        for (var i = 0; i < dropped.Length; i++)
        {
            if (dropped[i] > 0)
            {
                metrics.Filtered(i < 2 ? "global" : "key", (IngestFilterMode)(i % 2) == IngestFilterMode.Drop ? "drop" : "keep", dropped[i]);
            }
        }

        return kept;
    }

    /// <summary>Forgets the cached global filters, so the next batch reads them again.</summary>
    public void Invalidate() => _global = null;

    private async ValueTask<FilterSet> GetGlobalAsync(CancellationToken cancellationToken)
    {
        if (_global is { } cached && time.GetUtcNow() - cached.At < RefreshInterval)
        {
            return cached.Filters;
        }

        await _reload.WaitAsync(cancellationToken);
        try
        {
            if (_global is { } fresh && time.GetUtcNow() - fresh.At < RefreshInterval)
            {
                return fresh.Filters;
            }

            var at = time.GetUtcNow();
            IReadOnlyList<IngestFilter> filters;
            await using (var scope = scopes.CreateAsyncScope())
            {
                filters = await scope.ServiceProvider.GetRequiredService<IngestFilterService>().GetGlobalAsync(cancellationToken);
            }

            var loaded = new Loaded(await CompileAsync(filters, cancellationToken), at);
            _global = loaded;
            return loaded.Filters;
        }
        finally
        {
            _reload.Release();
        }
    }

    private async ValueTask<FilterSet> CompileAsync(IReadOnlyList<IngestFilter> filters, CancellationToken cancellationToken)
    {
        if (filters.Count == 0)
        {
            return FilterSet.Empty;
        }

        var cacheKey = string.Join('\n', filters.Select(f => $"{(int)f.Mode}{f.Filter.ReplaceLineEndings(" ")}"));
        if (_sets.TryGetValue(cacheKey, out var set))
        {
            return set;
        }

        List<Func<LogEvent, bool>> drop = [];
        List<Func<LogEvent, bool>> keep = [];
        var exact = true;
        foreach (var filter in filters)
        {
            var (test, storeCase) = await CompileAsync(filter, cancellationToken);
            exact &= storeCase;
            if (test is not null)
            {
                (filter.Mode == IngestFilterMode.Keep ? keep : drop).Add(test);
            }
        }

        set = new FilterSet([.. drop], [.. keep]);
        if (!exact)
        {
            // Compiled without the store's case mapping: not cached, so it is read again next time.
            return set;
        }

        if (_sets.Count >= MaxCachedSets)
        {
            _sets.Clear();
        }

        return _sets.GetOrAdd(cacheKey, set);
    }

    /// <summary>
    /// The filter's test, or null (logged once) when it can't be compiled; <c>StoreCase</c> is false when it changes case
    /// but the store's case mapping couldn't be read.
    /// </summary>
    private async ValueTask<(Func<LogEvent, bool>? Test, bool StoreCase)> CompileAsync(IngestFilter filter, CancellationToken cancellationToken)
    {
        Predicate predicate;
        try
        {
            predicate = Parse(filter.Filter);
        }
        catch (TqlException ex)
        {
            Warn(filter.Filter, () => LogInvalid(filter.Filter, ex.Message));
            return (null, true);
        }

        // ci_contains, lower() and upper() change case as the store does, so a filter drops what a search would find.
        CaseMapping? caseMapping = null;
        var storeCase = true;
        if (EventPredicate.ChangesCase(predicate))
        {
            try
            {
                // Read when first needed: the store is the one storage registered (none in some test hosts).
                if (services.GetService<IEventQuery>() is { } store)
                {
                    caseMapping = await store.CaseMappingAsync(cancellationToken);
                }
            }
            catch (InvalidOperationException ex)
            {
                storeCase = false;
                Warn("case mapping", () => LogCaseMappingFailed(ex));
            }
        }

        Func<LogEvent, bool> test;
        try
        {
            test = EventPredicate.Compile(predicate, caseMapping, time);
        }
        catch (NotSupportedException ex)
        {
            Warn(filter.Filter, () => LogInvalid(filter.Filter, ex.Message));
            return (null, true);
        }

        // A drop filter that fails keeps the event; so does a keep filter (it counts as matching).
        var failed = filter.Mode == IngestFilterMode.Keep;
        var text = filter.Filter;
        Func<LogEvent, bool> guarded = e =>
        {
            try
            {
                return test(e);
            }
            catch (Exception ex)
            {
                Warn(text, () => LogTestFailed(ex, text));
                return failed;
            }
        };
        return (guarded, storeCase);
    }

    /// <summary>Parses a filter as stored: a TQL filter, never an aggregate query.</summary>
    /// <exception cref="TqlException">It isn't a valid filter.</exception>
    internal static Predicate Parse(string filter) =>
        TqlParser.IsAggregate(filter)
            ? throw new TqlException("Expected a filter, not a select query.", new TextSpan(0, filter.Length))
            : TqlParser.Parse(filter);

    private void Warn(string what, Action log)
    {
        if (_warned.Count < MaxWarned && _warned.TryAdd(what, 0))
        {
            log();
        }
    }

    [LoggerMessage(LogLevel.Warning, "Ingest filter {Filter} is skipped: {Error}")]
    private partial void LogInvalid(string filter, string error);

    [LoggerMessage(LogLevel.Warning, "Ingest filter {Filter} failed on an event and is treated as not dropping it")]
    private partial void LogTestFailed(Exception exception, string filter);

    [LoggerMessage(LogLevel.Warning, "Ingest filters couldn't read how the event store changes case; ci_contains, lower() and upper() use the embedded store's mapping")]
    private partial void LogCaseMappingFailed(Exception exception);

    /// <summary>One list's compiled filters.</summary>
    private sealed class FilterSet(Func<LogEvent, bool>[] drop, Func<LogEvent, bool>[] keep)
    {
        public static readonly FilterSet Empty = new([], []);

        public bool IsEmpty => drop.Length == 0 && keep.Length == 0;

        /// <summary>Why the list drops the event (the mode of the filter that decided), or null when it keeps it.</summary>
        public IngestFilterMode? Rejects(LogEvent e)
        {
            foreach (var test in drop)
            {
                if (test(e))
                {
                    return IngestFilterMode.Drop;
                }
            }

            if (keep.Length == 0)
            {
                return null;
            }

            foreach (var test in keep)
            {
                if (test(e))
                {
                    return null;
                }
            }

            return IngestFilterMode.Keep;
        }
    }
}
