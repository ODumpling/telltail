using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using TellTail.Core.Access;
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
/// change here; each key's compiled filters are cached by key id and compared with the key's filters on use. Filters never
/// fail ingest, and an error never drops an event: a stored filter that no longer compiles is logged once and, for a drop
/// filter, skipped; a keep filter that doesn't compile makes its list keep every event. A filter that throws while tested
/// doesn't drop the event (a keep filter counts as matching).
/// </remarks>
public sealed partial class IngestFilters(
    IServiceProvider services, IServiceScopeFactory scopes, IngestMetrics metrics, TimeProvider time, ILogger<IngestFilters> logger)
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long filters compiled without the store's case mapping (not read yet, or failed) are used before they are compiled
    /// again.
    /// </summary>
    private static readonly TimeSpan InexactRefreshInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The longest ingest waits for the store's case mapping, and only the first time it's needed: until it arrives, filters
    /// that change case use the embedded store's mapping (as close as it gets) and are compiled again.
    /// </summary>
    private static readonly TimeSpan CaseMappingWait = TimeSpan.FromSeconds(2);

    private const int MaxCachedKeys = 1000;
    private const int MaxWarned = 1000;

    private readonly SemaphoreSlim _reload = new(1, 1);
    private readonly ConcurrentDictionary<int, Compiled> _keys = new();
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);
    private volatile Compiled? _global;
    private int _generation;
    private int _waited;

    /// <summary>
    /// A list's filters, compiled at <paramref name="At"/>; <paramref name="Exact"/> is false when one changes case and the
    /// store's case mapping wasn't available.
    /// </summary>
    private sealed record Compiled(IngestFilter[] Filters, FilterSet Set, bool Exact, DateTimeOffset At);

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
        var own = key is null || key.IngestFilters.Count == 0 ? FilterSet.Empty : await GetKeyAsync(key, cancellationToken);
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
    public void Invalidate()
    {
        // A reload that read the filters before this doesn't store them (see GetGlobalAsync).
        Interlocked.Increment(ref _generation);
        _global = null;
    }

    /// <summary>Whether <paramref name="exception"/> says a filter can't be an ingest filter (it is never thrown for other reasons).</summary>
    internal static bool IsInvalid(Exception exception) => exception is TqlException or NotSupportedException or ArgumentException;

    /// <summary>Parses a filter as stored: a TQL filter, never an aggregate query.</summary>
    /// <exception cref="TqlException">It isn't a valid filter.</exception>
    internal static Predicate Parse(string filter) =>
        TqlParser.IsAggregate(filter)
            ? throw new TqlException("Expected a filter, not a select or piped query.", new TextSpan(0, filter.Length))
            : TqlParser.Parse(filter);

    /// <summary>Why the text can't be a filter tested on arriving events (it must parse, and be testable in memory), or null.</summary>
    internal static string? Check(string text)
    {
        try
        {
            _ = EventPredicate.Compile(Parse(text));
            return null;
        }
        catch (TqlException ex)
        {
            return ex.Message;
        }
        catch (Exception ex) when (IsInvalid(ex))
        {
            return "This filter can't be tested as events arrive.";
        }
    }

    /// <summary>
    /// Compiles a stored filter as ingest filters are (also used by event forwarding): <c>StoreCase</c> is false when it
    /// changes case but the store's case mapping isn't available yet (the embedded store's is used; compile it again later).
    /// </summary>
    /// <exception cref="Exception">It isn't a valid filter (<see cref="IsInvalid"/>).</exception>
    internal async ValueTask<(Func<LogEvent, bool> Test, bool StoreCase)> CompileAsync(string filter, CancellationToken cancellationToken)
    {
        var predicate = Parse(filter);

        // ci_contains, lower() and upper() change case as the store does, so a filter drops what a search would find.
        CaseMapping? caseMapping = null;
        var storeCase = true;
        if (EventPredicate.ChangesCase(predicate))
        {
            (caseMapping, storeCase) = await CaseMappingAsync(cancellationToken);
        }

        return (EventPredicate.Compile(predicate, caseMapping, time), storeCase);
    }

    /// <summary>
    /// <paramref name="test"/>, except that when it throws it reports the exception and returns <paramref name="onFailure"/>:
    /// false for a drop filter (the event isn't dropped), true for a keep filter (it counts as matching).
    /// </summary>
    internal static Func<LogEvent, bool> Guard(Func<LogEvent, bool> test, bool onFailure, Action<Exception> report) => e =>
    {
        try
        {
            return test(e);
        }
        catch (Exception ex)
        {
            report(ex);
            return onFailure;
        }
    };

    private bool IsCurrent(Compiled compiled, TimeSpan refresh) =>
        time.GetUtcNow() - compiled.At < (compiled.Exact ? refresh : InexactRefreshInterval);

    private async ValueTask<FilterSet> GetGlobalAsync(CancellationToken cancellationToken)
    {
        if (_global is { } cached && IsCurrent(cached, RefreshInterval))
        {
            return cached.Set;
        }

        await _reload.WaitAsync(cancellationToken);
        try
        {
            if (_global is { } fresh && IsCurrent(fresh, RefreshInterval))
            {
                return fresh.Set;
            }

            var generation = Volatile.Read(ref _generation);
            var at = time.GetUtcNow();
            IReadOnlyList<IngestFilter> filters;
            await using (var scope = scopes.CreateAsyncScope())
            {
                filters = await scope.ServiceProvider.GetRequiredService<IngestFilterService>().GetGlobalAsync(cancellationToken);
            }

            var compiled = await CompileAsync(filters, "global", at, cancellationToken);

            // Invalidated meanwhile (saved on this node): what was read may be older than the save, so it isn't kept.
            if (Volatile.Read(ref _generation) == generation)
            {
                _global = compiled;
            }

            return compiled.Set;
        }
        finally
        {
            _reload.Release();
        }
    }

    private async ValueTask<FilterSet> GetKeyAsync(ApiKey key, CancellationToken cancellationToken)
    {
        // The key is read for each request: its compiled filters are reused while its filters are the same.
        if (_keys.TryGetValue(key.Id, out var cached)
            && (cached.Exact || IsCurrent(cached, TimeSpan.Zero))
            && cached.Filters.AsSpan().SequenceEqual(CollectionsMarshal.AsSpan(key.IngestFilters)))
        {
            return cached.Set;
        }

        var compiled = await CompileAsync(key.IngestFilters, $"API key {key.Id}", time.GetUtcNow(), cancellationToken);
        if (_keys.Count >= MaxCachedKeys)
        {
            _keys.Clear();
        }

        _keys[key.Id] = compiled;
        return compiled.Set;
    }

    private async ValueTask<Compiled> CompileAsync(IReadOnlyList<IngestFilter> filters, string scope, DateTimeOffset at, CancellationToken cancellationToken)
    {
        IngestFilter[] copy = [.. filters];
        if (copy.Length == 0)
        {
            return new Compiled(copy, FilterSet.Empty, true, at);
        }

        List<Func<LogEvent, bool>> drop = [];
        List<Func<LogEvent, bool>> keep = [];
        var keepAll = false;
        var exact = true;
        for (var i = 0; i < copy.Length; i++)
        {
            var (test, storeCase) = await CompileAsync(copy[i], scope, i, cancellationToken);
            exact &= storeCase;
            if (test is not null)
            {
                (copy[i].Mode == IngestFilterMode.Keep ? keep : drop).Add(test);
            }
            else if (copy[i].Mode == IngestFilterMode.Keep)
            {
                // Fails open, as a keep filter that throws does: the list keeps every event rather than fewer than meant.
                keepAll = true;
            }
        }

        return new Compiled(copy, new FilterSet([.. drop], keepAll ? [] : [.. keep]), exact, at);
    }

    /// <summary>
    /// The filter's test, or null (logged once) when it can't be compiled; <c>StoreCase</c> is false when it changes case
    /// but the store's case mapping isn't available (the embedded store's is used).
    /// </summary>
    private async ValueTask<(Func<LogEvent, bool>? Test, bool StoreCase)> CompileAsync(
        IngestFilter filter, string scope, int index, CancellationToken cancellationToken)
    {
        Func<LogEvent, bool> test;
        bool storeCase;
        try
        {
            (test, storeCase) = await CompileAsync(filter.Filter, cancellationToken);
        }
        catch (Exception ex) when (IsInvalid(ex))
        {
            // Logged by position, never by text: filters hold values (user ids, paths), and TQL errors quote tokens.
            var position = (ex as TqlException)?.Span.Start;
            Warn($"invalid\0{scope}\0{index}\0{filter.Mode}\0{filter.Filter}", () =>
            {
                if (filter.Mode == IngestFilterMode.Keep)
                {
                    LogInvalidKeep(scope, index, position);
                }
                else
                {
                    LogInvalidDrop(scope, index, position);
                }
            });
            return (null, true);
        }

        var warnKey = $"failed\0{scope}\0{index}\0{filter.Filter}";
        return (Guard(test, filter.Mode == IngestFilterMode.Keep, ex => Warn(warnKey, () => LogTestFailed(scope, index, ex.GetType().Name))), storeCase);
    }

    /// <summary>
    /// The store's case mapping, and whether it is the store's: null (the embedded store's) with false when it couldn't be
    /// read, or isn't read yet after <see cref="CaseMappingWait"/>.
    /// </summary>
    private async ValueTask<(CaseMapping? Mapping, bool Exact)> CaseMappingAsync(CancellationToken cancellationToken)
    {
        // Read when first needed: the store is the one storage registered (none in some test hosts).
        if (services.GetService<StoreReads>()?.Events is not { } store)
        {
            return (null, true);
        }

        try
        {
            var read = store.CaseMappingAsync(CancellationToken.None);
            if (!read.IsCompleted)
            {
                // Ingest waits once per process, briefly: later compiles don't wait, even when the store reads again (a
                // hanging server), and use the embedded store's mapping until the read completes.
                if (Interlocked.Exchange(ref _waited, 1) != 0)
                {
                    return (null, false);
                }

                try
                {
                    return (await read.WaitAsync(CaseMappingWait, time, cancellationToken), true);
                }
                catch (TimeoutException)
                {
                    return (null, false);
                }
            }

            return (await read, true);
        }
        catch (InvalidOperationException ex)
        {
            Warn("case mapping", () => LogCaseMappingFailed(ex));
            return (null, false);
        }
    }

    private void Warn(string what, Action log)
    {
        // ContainsKey first (lock-free; Count takes every lock): a filter failing on every event takes no locks once logged.
        if (!_warned.ContainsKey(what) && _warned.Count < MaxWarned && _warned.TryAdd(what, 0))
        {
            log();
        }
    }

    [LoggerMessage(LogLevel.Warning, "Ingest filter filters[{Index}] ({Scope}, drop) is not valid (error at position {Position}) and is skipped: it drops nothing")]
    private partial void LogInvalidDrop(string scope, int index, int? position);

    [LoggerMessage(LogLevel.Warning, "Ingest filter filters[{Index}] ({Scope}, keep) is not valid (error at position {Position}): the list keeps every event until it is fixed")]
    private partial void LogInvalidKeep(string scope, int index, int? position);

    [LoggerMessage(LogLevel.Warning, "Ingest filter filters[{Index}] ({Scope}) failed on an event ({ExceptionType}) and is treated as not dropping it")]
    private partial void LogTestFailed(string scope, int index, string exceptionType);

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
