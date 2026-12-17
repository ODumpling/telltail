using System.Collections.Concurrent;
using System.Diagnostics;
using TellTail.Core.Pipelines;
using TellTail.Data.LookupTables;
using TellTail.Ingest.Pipelines;

namespace TellTail.Server;

/// <summary>
/// The lookup tables parsing pipelines use, parsed and held in memory for <c>lookup</c> processors. Tables live in the
/// metadata store, so every node has them; a node holds only those a pipeline's lookup processor names (the global
/// pipeline's and every key's), with only the indexes those processors look up by. It compares the tables' versions (not
/// their contents) with the ones it holds at most every <see cref="RefreshInterval"/> (other nodes' changes), and reads
/// only the tables that changed.
/// </summary>
/// <remarks>
/// <para>
/// Ingest never reads, parses or indexes a table. It waits only for the first load after startup, and only until
/// <see cref="FirstLoadWait"/> after the first batch that waited (a shared deadline: after it, no batch waits). When the
/// tables are due, <see cref="WhenReadyAsync"/> starts a refresh in the background and the batch uses the tables held. A
/// lookup by a key column not indexed here yet (a pipeline saved on another node, before this node's refresh) does nothing
/// and starts a refresh, which builds the index (<see cref="NotIndexed"/>). Changes made here (a table uploaded or deleted,
/// a pipeline saved) refresh at once, on that request (<see cref="Invalidate"/>, then <see cref="RefreshAsync"/>); a
/// pipeline's save also holds and indexes what its lookups use before it commits (<see cref="PrepareAsync"/>). A failed
/// refresh keeps the tables held (logged), and never fails ingest; while the store fails, nothing refreshes more often
/// than every <see cref="RefreshInterval"/>.
/// </para>
/// <para>
/// The pipelines are cached on their own timer (<see cref="ParsingPipelines"/>), so a pipeline loaded before a change can
/// run for up to <see cref="RefreshInterval"/> after this node's tables saw it. An index (and a table) no saved pipeline
/// uses any more is therefore kept for <see cref="KeepUnusedFor"/> after the refresh that first found it unused, and only
/// then dropped: a pipeline loaded before a key column or table change loses no lookups. (One loaded after it, before
/// this node's tables refresh, is the <see cref="NotIndexed"/> case.)
/// </para>
/// <para>
/// A pipeline's test and a save's warnings get a temporary view of a table (<see cref="GetOrReadAsync"/>), so an index they
/// build is theirs and freed with the request; a table no pipeline uses is read for them and kept for
/// <see cref="RecentFor"/> (at most <see cref="MaxRecent"/> such tables), never with an index.
/// </para>
/// </remarks>
public sealed partial class LookupTableCache(
    IServiceScopeFactory scopes, TimeProvider time, IHostApplicationLifetime lifetime, ILogger<LookupTableCache> logger) : ILookupTableSource
{
    public static readonly TimeSpan RefreshInterval = IngestFilters.RefreshInterval;

    /// <summary>The longest ingest waits for the tables' first load after startup, from the first batch that waits.</summary>
    public static readonly TimeSpan FirstLoadWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long an index or table no saved pipeline uses any more is kept, from the refresh that first found it unused:
    /// twice <see cref="RefreshInterval"/>, so a pipeline loaded before the change (cached on its own timer) never runs
    /// without it.
    /// </summary>
    public static readonly TimeSpan KeepUnusedFor = 2 * RefreshInterval;

    /// <summary>How long a table no pipeline uses, read for a test or a save's warnings, is kept for the next ones.</summary>
    public static readonly TimeSpan RecentFor = TimeSpan.FromMinutes(1);

    /// <summary>The most tables no pipeline uses kept after a test or a save's warnings read them.</summary>
    public const int MaxRecent = 2;

    /// <summary>How soon after a refresh a lookup of a table that is stored but not held (or not indexed) starts another.</summary>
    private static readonly TimeSpan MissRefreshInterval = TimeSpan.FromSeconds(1);

    private const int MaxWarned = 1000;

    private readonly SemaphoreSlim _reload = new(1, 1);
    private readonly TaskCompletionSource _firstLoad = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Reference, byte> _unindexed = new();
    private readonly ConcurrentDictionary<(string Table, string? KeyColumn, bool IgnoreCase), DateTimeOffset> _misses = new();
    private readonly ConcurrentDictionary<Reference, DateTimeOffset> _released = new();
    private HashSet<Reference> _used = [];
    private readonly Lock _recentLock = new();
    private readonly List<Recent> _recent = [];
    private Snapshot _snapshot = new([], null, [], DateTimeOffset.MinValue, DateTimeOffset.MinValue);
    private long _firstLoadDeadline;
    private int _firstLoadMissed;
    private int _generation;
    private int _failing;
    private int _background;

    /// <summary>A lookup's table, key column and case setting.</summary>
    private readonly record struct Reference(string Table, string KeyColumn, bool IgnoreCase);

    /// <summary>A table's version and parsed data.</summary>
    private sealed record Loaded(Guid Version, LookupTableData Data);

    /// <summary>A table no pipeline uses, read for a test or a save's warnings at <paramref name="ReadAt"/>.</summary>
    private sealed record Recent(string Name, Guid Version, LookupTableData Data, DateTimeOffset ReadAt);

    /// <summary>
    /// The tables held (those pipelines use), the names of every stored table (null until a read succeeds: unknown), and
    /// the versions of those that didn't parse (not read again until they change), as compared with the store at
    /// <paramref name="CheckedAt"/> (<paramref name="ReadAt"/>: when last read or tried, even if since marked out of date).
    /// </summary>
    private sealed record Snapshot(
        Dictionary<string, Loaded> Tables, HashSet<string>? Stored, Dictionary<string, Guid> Unreadable, DateTimeOffset CheckedAt, DateTimeOffset ReadAt);

    /// <summary>
    /// The table for a lookup processor. One that is stored but not held yet (a pipeline saved on another node started
    /// using it) starts a refresh; one that isn't stored is logged (once per name, until it appears); one that doesn't
    /// parse was logged when read. Before the store has been read once, nothing is logged as missing.
    /// </summary>
    public LookupTableData? Find(string name)
    {
        var tables = Current;
        if (tables.Tables.TryGetValue(name, out var loaded))
        {
            return loaded.Data;
        }

        if (tables.Unreadable.ContainsKey(name))
        {
            // Logged when it was read.
        }
        else if (tables.Stored is null)
        {
            // Not read yet (or every read so far failed, which was logged): the first load, or the next refresh, tells.
            if (tables.ReadAt == DateTimeOffset.MinValue)
            {
                StartRefresh();
            }
        }
        else if (tables.Stored.Contains(name))
        {
            Missed((name, null, false));
        }
        else if (!_warned.ContainsKey(name) && _warned.Count < MaxWarned && _warned.TryAdd(name, 0))
        {
            LogMissing(name);
        }

        return null;
    }

    /// <summary>
    /// A lookup in a held table by a key column it has no index for: a pipeline saved on another node started using it and
    /// this node hasn't refreshed since, or (rarely) a pipeline loaded here before a change still uses one dropped
    /// <see cref="KeepUnusedFor"/> after no saved pipeline did. Logged once per table and column (again after a refresh
    /// indexes it, or once no pipeline uses it), and a refresh (which builds the index) is started; the index is never
    /// built on the ingest path.
    /// </summary>
    public void NotIndexed(string name, string keyColumn, bool ignoreCase)
    {
        var reference = new Reference(name, keyColumn, ignoreCase);
        if (!_unindexed.ContainsKey(reference) && _unindexed.Count < MaxWarned && _unindexed.TryAdd(reference, 0))
        {
            LogNotIndexed(name, keyColumn, ignoreCase, KeepUnusedFor.TotalSeconds);
        }

        Missed((name, keyColumn, ignoreCase));
    }

    /// <summary>How many tables no pipeline uses are kept for tests and save warnings (for tests).</summary>
    internal int RecentCount
    {
        get
        {
            lock (_recentLock)
            {
                return _recent.Count;
            }
        }
    }

    /// <summary>The table as held now (only tables pipelines use are held), without logging a missing one.</summary>
    public LookupTableData? Get(string name) => Current.Tables.GetValueOrDefault(name)?.Data;

    /// <summary>The table as held now when it is the stored <paramref name="version"/>, or null.</summary>
    public LookupTableData? Get(string name, Guid version) =>
        Current.Tables.TryGetValue(name, out var loaded) && loaded.Version == version ? loaded.Data : null;

    /// <summary>
    /// A temporary view of the table for one request (a pipeline's test, a save's warnings): of the one held, or else of
    /// one read from the store (kept for <see cref="RecentFor"/>, at most <see cref="MaxRecent"/>, for the next request).
    /// An index the request looks up by is built in the view only, never kept. Null when there is none or it doesn't parse.
    /// </summary>
    public async Task<LookupTableData?> GetOrReadAsync(string name, CancellationToken cancellationToken)
    {
        if (Get(name) is { } held)
        {
            return held.Temporary();
        }

        await using var scope = scopes.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<LookupTableService>();
        if (await service.FindInfoAsync(name, cancellationToken) is not { } info)
        {
            return null;
        }

        return await ReadAsync(name, info.Version, service, cancellationToken);
    }

    /// <summary>
    /// As <see cref="GetOrReadAsync(string, CancellationToken)"/>, of the table as stored now (its stored
    /// <paramref name="version"/>, just read): the one held only when it is that version, so a query never looks up a table
    /// another node replaced since this node's last refresh.
    /// </summary>
    public async Task<LookupTableData?> GetOrReadAsync(string name, Guid version, CancellationToken cancellationToken)
    {
        if (Get(name, version) is { } held)
        {
            return held.Temporary();
        }

        await using var scope = scopes.CreateAsyncScope();
        return await ReadAsync(name, version, scope.ServiceProvider.GetRequiredService<LookupTableService>(), cancellationToken);
    }

    // The table at version as read for a request before (see RecentFor), or read from the store now (a newer version, if it
    // changed again meanwhile).
    private async Task<LookupTableData?> ReadAsync(string name, Guid version, LookupTableService service, CancellationToken cancellationToken)
    {
        if (RecentlyRead(name, version) is { } recent)
        {
            return recent.Temporary();
        }

        if (await service.FindAsync(name, cancellationToken) is not { } table || Parse(table) is not { } parsed)
        {
            return null;
        }

        Remember(new Recent(name, parsed.Version, parsed.Data, time.GetUtcNow()));
        return parsed.Data.Temporary();
    }

    /// <summary>
    /// For a pipeline's save, before it commits: holds the tables its <paramref name="lookups"/> use and builds their
    /// indexes now, so the saved pipeline never runs here without them. They are kept as if no longer used (for
    /// <see cref="KeepUnusedFor"/>) until a refresh reads the saved pipeline, so a save that fails keeps them only that
    /// long; what the pipeline used before is kept as well, for the batches still running it. A store that fails leaves it
    /// to the refresh after the save.
    /// </summary>
    public async Task PrepareAsync(IEnumerable<LookupProcessor> lookups, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var any = false;
        foreach (var lookup in lookups)
        {
            _released[new Reference(lookup.Table.Trim(), lookup.KeyColumn.Trim(), lookup.IgnoreCase)] = now;
            any = true;
        }

        if (any)
        {
            Invalidate();
            await RefreshAsync(CancellationToken.None).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Forgets when the tables were compared, so the next refresh reads the store (a table or pipeline changed here).</summary>
    public void Invalidate()
    {
        Interlocked.Increment(ref _generation);
        MarkStale();
    }

    /// <summary>
    /// For ingest: starts a refresh in the background when the tables are due for one, and waits only for the first load
    /// after startup, until <see cref="FirstLoadWait"/> after the first batch that waited (logged once when it passes).
    /// </summary>
    public async ValueTask WhenReadyAsync(CancellationToken cancellationToken)
    {
        if (!IsCurrent(Current))
        {
            StartRefresh();
        }

        if (_firstLoad.Task.IsCompleted)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var deadline = Interlocked.CompareExchange(ref _firstLoadDeadline, now + (long)(FirstLoadWait.TotalSeconds * Stopwatch.Frequency), 0);
        if (deadline == 0)
        {
            deadline = Volatile.Read(ref _firstLoadDeadline);
        }

        var left = TimeSpan.FromSeconds((deadline - now) / (double)Stopwatch.Frequency);
        try
        {
            if (left > TimeSpan.Zero)
            {
                await _firstLoad.Task.WaitAsync(left, cancellationToken);
                return;
            }
        }
        catch (TimeoutException)
        {
            // Passed while waiting.
        }

        // Still loading (a slow store): events go without until it's done, and no batch waits any more.
        if (!_firstLoad.Task.IsCompleted && Interlocked.Exchange(ref _firstLoadMissed, 1) == 0)
        {
            LogFirstLoadSlow(FirstLoadWait.TotalSeconds);
        }
    }

    /// <summary>
    /// Brings the tables up to date with the store when they were compared over <see cref="RefreshInterval"/> ago (or
    /// invalidated): reads and parses the changed tables, builds the indexes the pipelines' lookups use and drops those
    /// none has used for <see cref="KeepUnusedFor"/>. Never awaited on the ingest path but for the first load.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (IsCurrent(Current))
        {
            return;
        }

        await _reload.WaitAsync(cancellationToken);
        try
        {
            var held = Current;
            if (IsCurrent(held))
            {
                return;
            }

            var generation = Volatile.Read(ref _generation);
            var at = time.GetUtcNow();
            var tables = new Dictionary<string, Loaded>(StringComparer.Ordinal);
            var unreadable = new Dictionary<string, Guid>(StringComparer.Ordinal);
            Dictionary<string, Guid> versions;
            HashSet<Reference> references;
            await using (var scope = scopes.CreateAsyncScope())
            {
                var service = scope.ServiceProvider.GetRequiredService<LookupTableService>();
                versions = await service.VersionsAsync(cancellationToken);
                references = Keep([.. (await service.ReferencesAsync(cancellationToken)).Select(r => new Reference(r.Table, r.KeyColumn, r.IgnoreCase))], at);
                foreach (var name in references.Select(r => r.Table).Distinct(StringComparer.Ordinal))
                {
                    if (!versions.TryGetValue(name, out var version))
                    {
                        continue;
                    }

                    if (held.Tables.TryGetValue(name, out var loaded) && loaded.Version == version)
                    {
                        tables[name] = loaded;
                        continue;
                    }

                    // One that didn't parse is kept as it was (the version before, if any) until it changes.
                    var parsed = held.Unreadable.GetValueOrDefault(name) == version ? null
                        : (RecentlyRead(name, version) is { } recent ? new Loaded(version, recent) : null)
                            ?? (await service.FindAsync(name, cancellationToken) is { } table ? Parse(table) : null);
                    if (parsed is null)
                    {
                        unreadable[name] = version;
                    }

                    if ((parsed ?? held.Tables.GetValueOrDefault(name)) is { } usable)
                    {
                        tables[name] = usable;
                    }
                }

                // Each table keeps only the indexes lookups use (or used within KeepUnusedFor), built here, not by the first
                // event that needs one.
                foreach (var (name, loaded) in tables.ToList())
                {
                    var used = references.Where(r => r.Table == name)
                        .Select(r => (Column: loaded.Data.ColumnIndex(r.KeyColumn), r.IgnoreCase))
                        .Where(r => r.Column >= 0)
                        .ToHashSet();
                    var kept = loaded.Data.Keeping(used);
                    foreach (var (column, ignoreCase) in used)
                    {
                        kept.Prepare(column, ignoreCase);
                    }

                    tables[name] = kept == loaded.Data ? loaded : loaded with { Data = kept };
                }
            }

            foreach (var name in versions.Keys)
            {
                _warned.TryRemove(name, out _);
            }

            // A lookup not indexed is logged again once it has been indexed, or once no pipeline uses it (a later one is new).
            foreach (var (reference, _) in _unindexed)
            {
                if (Serves(tables, reference.Table, reference.KeyColumn, reference.IgnoreCase) || !references.Contains(reference))
                {
                    _unindexed.TryRemove(reference, out _);
                }
            }

            // A miss this refresh served, or one first seen an interval ago, may start another.
            foreach (var (miss, first) in _misses)
            {
                if (Serves(tables, miss.Table, miss.KeyColumn, miss.IgnoreCase) || at - first >= RefreshInterval)
                {
                    _misses.TryRemove(new KeyValuePair<(string, string?, bool), DateTimeOffset>(miss, first));
                }
            }

            // A held table no longer needs its recent copy; an old one goes.
            lock (_recentLock)
            {
                _recent.RemoveAll(r => tables.ContainsKey(r.Name) || at - r.ReadAt >= RecentFor);
            }

            // Changed here meanwhile: what was read may be older than the change, so it is compared again next time.
            var current = Volatile.Read(ref _generation) == generation;
            var read = new Snapshot(tables, [.. versions.Keys], unreadable, current ? at : DateTimeOffset.MinValue, at);
            Update(_ => read);
            Volatile.Write(ref _failing, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The store is unavailable: the tables held are used, and compared again after the interval. What is stored
            // stays as last read (unknown if never), so nothing is called missing on a failed read.
            var now = time.GetUtcNow();
            Update(s => s with { CheckedAt = now, ReadAt = now });
            if (Interlocked.Exchange(ref _failing, 1) == 0)
            {
                LogRefreshFailed(ex);
            }
        }
        finally
        {
            _reload.Release();
            _firstLoad.TrySetResult();
        }
    }

    private Snapshot Current => Volatile.Read(ref _snapshot);

    private void MarkStale() => Update(s => s with { CheckedAt = DateTimeOffset.MinValue });

    /// <summary>
    /// The references to hold indexes for, at the refresh at <paramref name="at"/>: those the saved pipelines use, and
    /// those no longer used (or expected by <see cref="PrepareAsync"/>) within <see cref="KeepUnusedFor"/>. Called under
    /// the refresh lock.
    /// </summary>
    private HashSet<Reference> Keep(HashSet<Reference> used, DateTimeOffset at)
    {
        foreach (var reference in _used)
        {
            if (!used.Contains(reference))
            {
                _released.TryAdd(reference, at);
            }
        }

        foreach (var reference in used)
        {
            _released.TryRemove(reference, out _);
        }

        foreach (var (reference, since) in _released)
        {
            if (at - since >= KeepUnusedFor)
            {
                _released.TryRemove(new KeyValuePair<Reference, DateTimeOffset>(reference, since));
            }
        }

        _used = used;
        return [.. used, .. _released.Keys];
    }

    /// <summary>Whether <paramref name="tables"/> serve a lookup in the table (by the key column, when one is given).</summary>
    private static bool Serves(Dictionary<string, Loaded> tables, string name, string? keyColumn, bool ignoreCase) =>
        tables.TryGetValue(name, out var loaded)
        && (keyColumn is null || loaded.Data.IsIndexed(loaded.Data.ColumnIndex(keyColumn), ignoreCase));

    /// <summary>
    /// A lookup the tables held can't serve (a table stored but not held, or a key column not indexed): starts a refresh,
    /// unless one is running, or one started since this miss was first seen (it read the pipelines after the one that
    /// missed was loaded, so another would find no more before the interval), or one ran within
    /// <see cref="MissRefreshInterval"/> (<see cref="RefreshInterval"/> while the store fails).
    /// </summary>
    private void Missed((string Table, string? KeyColumn, bool IgnoreCase) miss)
    {
        if (Volatile.Read(ref _background) != 0)
        {
            return;
        }

        var now = time.GetUtcNow();
        var first = _misses.TryGetValue(miss, out var seen) ? seen : _misses.Count < MaxWarned ? _misses.GetOrAdd(miss, now) : now;
        var read = Current.ReadAt;
        var wait = Volatile.Read(ref _failing) != 0 ? RefreshInterval : MissRefreshInterval;
        if (read < first && now - read >= wait)
        {
            MarkStale();
            StartRefresh();
        }
    }

    /// <summary>Replaces the snapshot with what <paramref name="change"/> makes of it (again if another change came first).</summary>
    private void Update(Func<Snapshot, Snapshot> change)
    {
        Snapshot before;
        do
        {
            before = Current;
        }
        while (Interlocked.CompareExchange(ref _snapshot, change(before), before) != before);
    }

    /// <summary>Starts a refresh in the background unless one is running.</summary>
    private void StartRefresh()
    {
        if (Interlocked.CompareExchange(ref _background, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshAsync(lifetime.ApplicationStopping);
            }
            catch (OperationCanceledException)
            {
                // Stopping.
            }
            finally
            {
                Volatile.Write(ref _background, 0);
            }
        });
    }

    private bool IsCurrent(Snapshot snapshot) => time.GetUtcNow() - snapshot.CheckedAt < RefreshInterval;

    /// <summary>The table no pipeline uses read at <paramref name="version"/> within <see cref="RecentFor"/>, or null.</summary>
    private LookupTableData? RecentlyRead(string name, Guid version)
    {
        var now = time.GetUtcNow();
        lock (_recentLock)
        {
            _recent.RemoveAll(r => now - r.ReadAt >= RecentFor);
            return _recent.Find(r => r.Name == name && r.Version == version)?.Data;
        }
    }

    /// <summary>
    /// Keeps a table read for a request, dropping another of its name, those kept for <see cref="RecentFor"/> already and
    /// the oldest beyond <see cref="MaxRecent"/>.
    /// </summary>
    private void Remember(Recent recent)
    {
        lock (_recentLock)
        {
            _recent.RemoveAll(r => r.Name == recent.Name || recent.ReadAt - r.ReadAt >= RecentFor);
            _recent.Add(recent);
            if (_recent.Count > MaxRecent)
            {
                _recent.RemoveRange(0, _recent.Count - MaxRecent);
            }
        }
    }

    /// <summary>Parses a stored table as held: it builds indexes only when <see cref="RefreshAsync"/> prepares them.</summary>
    private Loaded? Parse(LookupTable table)
    {
        try
        {
            return new Loaded(table.Version, LookupTableData.Parse(table.Content, indexOnFirstLookup: false));
        }
        catch (CsvException ex)
        {
            // Checked when uploaded; only a table saved by a version with other rules (or changed in the store) gets here.
            LogUnreadable(table.Name, ex.Line);
            return null;
        }
    }

    [LoggerMessage(LogLevel.Warning, "Lookup table {Name} is used by a parsing pipeline but doesn't exist; its lookup processors do nothing until it does")]
    private partial void LogMissing(string name);

    [LoggerMessage(LogLevel.Error, "Lookup table {Name} can't be read (line {Line}); its lookup processors use the version held before, if any")]
    private partial void LogUnreadable(string name, int line);

    [LoggerMessage(LogLevel.Warning, "Couldn't read the lookup tables from the metadata store; the ones held are used until it's available")]
    private partial void LogRefreshFailed(Exception exception);

    [LoggerMessage(LogLevel.Warning, "The lookup tables weren't read within {Seconds} s of the first events after startup; lookup processors do nothing until they are")]
    private partial void LogFirstLoadSlow(double seconds);

    [LoggerMessage(
        LogLevel.Information,
        "A lookup in table {Name} by {KeyColumn} (ignore case: {IgnoreCase}) found no index for that column on this node and did nothing: either a pipeline saved on another node started using it and this node's tables haven't been refreshed since (a refresh, started now, builds the index), or a pipeline loaded here before a change still uses it though no saved pipeline has for over {Seconds} s (until that pipeline is reloaded)")]
    private partial void LogNotIndexed(string name, string keyColumn, bool ignoreCase, double seconds);
}
