using Microsoft.EntityFrameworkCore;
using TellTail.Data;
using TellTail.Data.QueryHistory;

namespace TellTail.Server;

/// <summary>
/// Each user's recently run queries (<see cref="QueryHistoryEntry"/>), newest first, at most
/// <see cref="QueryHistoryEntry.MaxPerKind"/> per kind. A null user id is the history shared while sign-in is off.
/// </summary>
public sealed class QueryHistoryService(MetadataDbContext db, TimeProvider time)
{
    /// <summary>The user's queries of the given kinds (all kinds when empty), most recently run first.</summary>
    public async Task<IReadOnlyList<QueryHistoryEntry>> ListAsync(
        string? userId, IReadOnlyCollection<QueryKind> kinds, CancellationToken cancellationToken = default)
    {
        var entries = await Of(userId, kinds).OrderByDescending(q => q.Id).AsNoTracking().ToListAsync(cancellationToken);

        // Concurrent runs can leave a query twice, or a few past the cap until the next run trims them: list each once,
        // and at most the cap of each kind.
        var listed = new Dictionary<QueryKind, int>();
        return entries
            .DistinctBy(q => (q.Kind, q.Query))
            .Where(q => (listed[q.Kind] = listed.GetValueOrDefault(q.Kind) + 1) <= QueryHistoryEntry.MaxPerKind)
            .ToList();
    }

    /// <summary>Records a run of <paramref name="query"/> (trimmed, non-empty), moving it to the top and dropping the oldest past the cap.</summary>
    public async Task<QueryHistoryEntry> RecordAsync(string? userId, QueryKind kind, string query, CancellationToken cancellationToken = default)
    {
        // Inserted first, so a failure never loses the query, then trimmed: separate short statements rather than one
        // transaction, so concurrent runs never hold row locks across statements (no deadlocks). At worst they leave a
        // duplicate or an extra row, which listing hides and the next run trims.
        var entry = new QueryHistoryEntry { UserId = userId, Kind = kind, Query = query, RanAt = time.GetUtcNow() };
        db.QueryHistory.Add(entry);
        await db.SaveChangesAsync(cancellationToken);

        // Once the run is stored, trimming runs to the end even if the client has left, so storage stays within the cap.
        // Keeps the newest row of the newest distinct queries: the earlier run of this query, and duplicates left by
        // concurrent runs, are dropped rather than counted, so they never push out a distinct query.
        var rows = await Of(userId, [kind])
            .OrderByDescending(q => q.Id)
            .Select(q => new { q.Id, q.Query })
            .ToListAsync(CancellationToken.None);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        var dropped = new List<long>();
        foreach (var row in rows)
        {
            if (kept.Count == QueryHistoryEntry.MaxPerKind || !kept.Add(row.Query))
            {
                dropped.Add(row.Id);
            }
        }

        if (dropped.Count > 0)
        {
            await db.QueryHistory.Where(q => dropped.Contains(q.Id)).ExecuteDeleteAsync(CancellationToken.None);
        }

        db.Entry(entry).State = EntityState.Detached;
        return entry;
    }

    /// <summary>Deletes the user's queries of the given kinds (all kinds when empty); returns how many.</summary>
    public Task<int> ClearAsync(string? userId, IReadOnlyCollection<QueryKind> kinds, CancellationToken cancellationToken = default) =>
        Of(userId, kinds).ExecuteDeleteAsync(cancellationToken);

    private IQueryable<QueryHistoryEntry> Of(string? userId, IReadOnlyCollection<QueryKind> kinds)
    {
        var entries = userId is null ? db.QueryHistory.Where(q => q.UserId == null) : db.QueryHistory.Where(q => q.UserId == userId);
        return kinds.Count == 0 ? entries : entries.Where(q => kinds.Contains(q.Kind));
    }
}
