using System.Collections.Concurrent;
using TellTail.Data.LookupTables;
using TellTail.Ingest.Pipelines;

namespace TellTail.Server;

/// <summary>
/// The lookup tables parsing pipelines use, parsed and held in memory for <c>lookup</c> processors. Tables live in the
/// metadata store, so every node has them; a node holds only those a pipeline's lookup processor names (the global
/// pipeline's and every key's), with the indexes those processors look up by built. It compares the tables' versions (not
/// their contents) with the ones it holds at most every <see cref="RefreshInterval"/> (other nodes' changes), and reads
/// only the tables that changed.
/// </summary>
/// <remarks>
/// Ingest never waits for a refresh but the first one after startup (at most <see cref="FirstLoadWait"/>): when the
/// tables are due, <see cref="WhenReadyAsync"/> starts one in the background and the batch uses the tables held, so
/// reading and parsing a table never runs on the ingest path. Changes made here (a table uploaded or deleted, a pipeline
/// saved) refresh at once, on that request (<see cref="Invalidate"/>, then <see cref="RefreshAsync"/>). A failed refresh
/// keeps the tables held (logged), and never fails ingest.
/// </remarks>
public sealed partial class LookupTableCache(
    IServiceScopeFactory scopes, TimeProvider time, IHostApplicationLifetime lifetime, ILogger<LookupTableCache> logger) : ILookupTableSource
{
    public static readonly TimeSpan RefreshInterval = IngestFilters.RefreshInterval;

    /// <summary>The longest ingest waits for the tables' first load after startup (they are used without waiting after that).</summary>
    public static readonly TimeSpan FirstLoadWait = TimeSpan.FromSeconds(5);

    /// <summary>How soon after a refresh a lookup of a table that is stored but not held starts another.</summary>
    private static readonly TimeSpan MissRefreshInterval = TimeSpan.FromSeconds(1);

    private const int MaxWarned = 1000;

    private readonly SemaphoreSlim _reload = new(1, 1);
    private readonly TaskCompletionSource _firstLoad = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);
    private Snapshot _snapshot = new([], [], [], DateTimeOffset.MinValue, DateTimeOffset.MinValue);
    private int _generation;
    private int _failing;
    private int _background;

    /// <summary>A table's version and parsed data.</summary>
    private sealed record Loaded(Guid Version, LookupTableData Data);

    /// <summary>
    /// The tables held (those pipelines use), the names of every stored table, and the versions of those that didn't parse
    /// (not read again until they change), as compared with the store at <paramref name="CheckedAt"/>
    /// (<paramref name="ReadAt"/>: when last read, even if since marked out of date).
    /// </summary>
    private sealed record Snapshot(
        Dictionary<string, Loaded> Tables, HashSet<string> Stored, Dictionary<string, Guid> Unreadable, DateTimeOffset CheckedAt, DateTimeOffset ReadAt);

    /// <summary>
    /// The table for a lookup processor. One that is stored but not held yet (a pipeline saved on another node started
    /// using it) starts a refresh; one that isn't stored is logged (once per name, until it appears); one that doesn't
    /// parse was logged when read.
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
        else if (tables.Stored.Contains(name) || tables.ReadAt == DateTimeOffset.MinValue)
        {
            if (time.GetUtcNow() - tables.ReadAt >= MissRefreshInterval)
            {
                MarkStale();
                StartRefresh();
            }
        }
        else if (!_warned.ContainsKey(name) && _warned.Count < MaxWarned && _warned.TryAdd(name, 0))
        {
            LogMissing(name);
        }

        return null;
    }

    /// <summary>The table as held now (only tables pipelines use are held), without logging a missing one.</summary>
    public LookupTableData? Get(string name) => Current.Tables.GetValueOrDefault(name)?.Data;

    /// <summary>The table as held now when it is the stored <paramref name="version"/>, or null.</summary>
    public LookupTableData? Get(string name, Guid version) =>
        Current.Tables.TryGetValue(name, out var loaded) && loaded.Version == version ? loaded.Data : null;

    /// <summary>
    /// The table as held, or else read and parsed from the store without keeping it (for a pipeline's test or a save's
    /// warnings, on that request); null when there is none or it doesn't parse.
    /// </summary>
    public async Task<LookupTableData?> GetOrReadAsync(string name, CancellationToken cancellationToken)
    {
        if (Get(name) is { } held)
        {
            return held;
        }

        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<LookupTableService>().FindAsync(name, cancellationToken) is { } table
            ? Parse(table)?.Data
            : null;
    }

    /// <summary>Forgets when the tables were compared, so the next refresh reads the store (a table or pipeline changed here).</summary>
    public void Invalidate()
    {
        Interlocked.Increment(ref _generation);
        MarkStale();
    }

    /// <summary>
    /// For ingest: starts a refresh in the background when the tables are due for one, and waits (at most
    /// <see cref="FirstLoadWait"/>) only for the first load after startup.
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

        try
        {
            await _firstLoad.Task.WaitAsync(FirstLoadWait, cancellationToken);
        }
        catch (TimeoutException)
        {
            // Still loading (a slow store): these events go without; later ones get the tables.
        }
    }

    /// <summary>
    /// Brings the tables up to date with the store when they were compared over <see cref="RefreshInterval"/> ago (or
    /// invalidated). Reads and parses tables: never awaited on the ingest path but for the first load.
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
            await using (var scope = scopes.CreateAsyncScope())
            {
                var service = scope.ServiceProvider.GetRequiredService<LookupTableService>();
                versions = await service.VersionsAsync(cancellationToken);
                var references = await service.ReferencesAsync(cancellationToken);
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
                        : await service.FindAsync(name, cancellationToken) is { } table ? Parse(table) : null;
                    if (parsed is null)
                    {
                        unreadable[name] = version;
                    }

                    if ((parsed ?? held.Tables.GetValueOrDefault(name)) is { } usable)
                    {
                        tables[name] = usable;
                    }
                }

                // The indexes lookups use are built here, not by the first event that needs one.
                foreach (var (name, keyColumn, ignoreCase) in references)
                {
                    if (tables.TryGetValue(name, out var loaded))
                    {
                        loaded.Data.Prepare(loaded.Data.ColumnIndex(keyColumn), ignoreCase);
                    }
                }
            }

            foreach (var name in versions.Keys)
            {
                _warned.TryRemove(name, out _);
            }

            // Changed here meanwhile: what was read may be older than the change, so it is compared again next time.
            var current = Volatile.Read(ref _generation) == generation;
            var read = new Snapshot(tables, [.. versions.Keys], unreadable, current ? at : DateTimeOffset.MinValue, at);
            Update(_ => read);
            Volatile.Write(ref _failing, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The store is unavailable: the tables held are used, and compared again after the interval.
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

    private Loaded? Parse(LookupTable table)
    {
        try
        {
            return new Loaded(table.Version, LookupTableData.Parse(table.Content));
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
}
