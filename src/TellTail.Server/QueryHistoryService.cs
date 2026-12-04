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
        var entry = new QueryHistoryEntry { UserId = userId, Kind = kind, Query = query, RanAt = time.GetUtcNow() };
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await Of(userId, [kind]).Where(q => q.Query == query).ExecuteDeleteAsync(cancellationToken);
        db.QueryHistory.Add(entry);
        await db.SaveChangesAsync(cancellationToken);

        var dropped = await Of(userId, [kind])
            .OrderByDescending(q => q.Id)
            .Skip(QueryHistoryEntry.MaxPerKind)
            .Select(q => q.Id)
            .ToListAsync(cancellationToken);
        if (dropped.Count > 0)
        {
            await db.QueryHistory.Where(q => dropped.Contains(q.Id)).ExecuteDeleteAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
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
