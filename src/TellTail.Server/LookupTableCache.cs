using System.Collections.Concurrent;
using TellTail.Data.LookupTables;
using TellTail.Ingest.Pipelines;

namespace TellTail.Server;

/// <summary>
/// Every lookup table, parsed and held in memory for <c>lookup</c> processors. Tables live in the metadata store, so every
/// node has them: each node compares the tables' versions (not their contents) with the ones it holds at most every
/// <see cref="RefreshInterval"/> (other nodes' changes) or at once after a change here (<see cref="Invalidate"/>), and
/// reads only the tables that changed. Ingest refreshes before running a pipeline with a lookup processor; a failed
/// refresh keeps the tables held (logged), and never fails ingest.
/// </summary>
public sealed partial class LookupTableCache(IServiceScopeFactory scopes, TimeProvider time, ILogger<LookupTableCache> logger) : ILookupTableSource
{
    public static readonly TimeSpan RefreshInterval = IngestFilters.RefreshInterval;

    private const int MaxWarned = 1000;

    private readonly SemaphoreSlim _reload = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);
    private volatile Snapshot _tables = new([], DateTimeOffset.MinValue);
    private int _generation;
    private int _failing;

    /// <summary>A table's version and parsed data.</summary>
    private sealed record Loaded(Guid Version, LookupTableData Data);

    /// <summary>The tables held, as compared with the store at <paramref name="CheckedAt"/>.</summary>
    private sealed record Snapshot(Dictionary<string, Loaded> Tables, DateTimeOffset CheckedAt);

    /// <summary>The table for a lookup processor; a missing one is logged (once per name, until it appears).</summary>
    public LookupTableData? Find(string name)
    {
        if (_tables.Tables.TryGetValue(name, out var loaded))
        {
            return loaded.Data;
        }

        if (!_warned.ContainsKey(name) && _warned.Count < MaxWarned && _warned.TryAdd(name, 0))
        {
            LogMissing(name);
        }

        return null;
    }

    /// <summary>The table as held now (refresh first), without logging a missing one.</summary>
    public LookupTableData? Get(string name) => _tables.Tables.GetValueOrDefault(name)?.Data;

    /// <summary>Forgets when the tables were compared, so the next refresh reads the store (a table changed here).</summary>
    public void Invalidate()
    {
        Interlocked.Increment(ref _generation);
        _tables = _tables with { CheckedAt = DateTimeOffset.MinValue };
    }

    /// <summary>Brings the tables up to date with the store when they were compared over <see cref="RefreshInterval"/> ago.</summary>
    public async ValueTask RefreshAsync(CancellationToken cancellationToken)
    {
        if (IsCurrent(_tables))
        {
            return;
        }

        await _reload.WaitAsync(cancellationToken);
        try
        {
            var held = _tables;
            if (IsCurrent(held))
            {
                return;
            }

            var generation = Volatile.Read(ref _generation);
            var at = time.GetUtcNow();
            var tables = new Dictionary<string, Loaded>(StringComparer.Ordinal);
            await using (var scope = scopes.CreateAsyncScope())
            {
                var service = scope.ServiceProvider.GetRequiredService<LookupTableService>();
                foreach (var (name, version) in await service.VersionsAsync(cancellationToken))
                {
                    if (held.Tables.TryGetValue(name, out var loaded) && loaded.Version == version)
                    {
                        tables[name] = loaded;
                    }
                    else if (await service.FindAsync(name, cancellationToken) is { } table
                        && (Parse(table) ?? held.Tables.GetValueOrDefault(name)) is { } parsed)
                    {
                        tables[name] = parsed;
                    }
                }
            }

            foreach (var name in tables.Keys)
            {
                _warned.TryRemove(name, out _);
            }

            // Changed here meanwhile: what was read may be older than the change, so it is compared again next time.
            _tables = new Snapshot(tables, Volatile.Read(ref _generation) == generation ? at : DateTimeOffset.MinValue);
            Volatile.Write(ref _failing, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The store is unavailable: the tables held are used, and compared again after the interval.
            _tables = _tables with { CheckedAt = time.GetUtcNow() };
            if (Interlocked.Exchange(ref _failing, 1) == 0)
            {
                LogRefreshFailed(ex);
            }
        }
        finally
        {
            _reload.Release();
        }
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
