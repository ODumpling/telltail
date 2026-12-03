using Microsoft.EntityFrameworkCore;

namespace TellTail.Data.Audit;

/// <summary>Writes, searches and prunes audit entries. There is deliberately no update.</summary>
public sealed class AuditLogStore(MetadataDbContext db)
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 500;

    /// <summary>Saves <paramref name="entry"/> (in the caller's transaction, if one is open), truncating long fields.</summary>
    public async Task AppendAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        entry.Timestamp = entry.Timestamp.ToUniversalTime();
        entry.ActorId = Truncate(entry.ActorId, AuditEntry.MaxNameLength);
        entry.ActorName = Truncate(entry.ActorName, AuditEntry.MaxNameLength);
        entry.TargetId = Truncate(entry.TargetId, AuditEntry.MaxNameLength);
        entry.TargetName = Truncate(entry.TargetName, AuditEntry.MaxNameLength);
        entry.Details = Truncate(entry.Details, AuditEntry.MaxDetailsLength);
        entry.IpAddress = Truncate(entry.IpAddress, AuditEntry.MaxIpLength);
        entry.UserAgent = Truncate(entry.UserAgent, AuditEntry.MaxUserAgentLength);
        db.AuditEntries.Add(entry);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Newest first; <paramref name="before"/> is the id of the last entry already seen (keyset paging).</summary>
    public async Task<IReadOnlyList<AuditEntry>> SearchAsync(AuditSearch search, CancellationToken cancellationToken = default)
    {
        var query = db.AuditEntries.AsNoTracking();
        if (search.Action is { Length: > 0 } action)
        {
            var area = action + ".";
            query = query.Where(e => e.Action == action || e.Action.StartsWith(area));
        }

        if (search.Actor is { Length: > 0 } actor)
        {
            var lower = actor.ToLowerInvariant();
            query = query.Where(e => e.ActorName != null && e.ActorName.ToLower().Contains(lower));
        }

        if (search.Target is { Length: > 0 } target)
        {
            var lower = target.ToLowerInvariant();
            query = query.Where(e => e.TargetId == target || (e.TargetName != null && e.TargetName.ToLower().Contains(lower)));
        }

        if (search.Outcome is { } outcome)
        {
            query = query.Where(e => e.Outcome == outcome);
        }

        // Times are stored and compared in UTC (a provider may store them as sortable integers).
        if (search.From?.ToUniversalTime() is { } from)
        {
            query = query.Where(e => e.Timestamp >= from);
        }

        if (search.To?.ToUniversalTime() is { } to)
        {
            query = query.Where(e => e.Timestamp < to);
        }

        if (search.Before is { } before)
        {
            query = query.Where(e => e.Id < before);
        }

        return await query.OrderByDescending(e => e.Id).Take(Math.Max(search.Limit, 1)).ToListAsync(cancellationToken);
    }

    /// <summary>Deletes entries older than <paramref name="cutoff"/>; returns how many.</summary>
    public Task<int> PruneAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        var utc = cutoff.ToUniversalTime();
        return db.AuditEntries.Where(e => e.Timestamp < utc).ExecuteDeleteAsync(cancellationToken);
    }

    private static string? Truncate(string? value, int max) => value is { } v && v.Length > max ? v[..max] : value;
}

/// <summary>Filters for <see cref="AuditLogStore.SearchAsync"/>; null means any.</summary>
public sealed record AuditSearch(
    string? Action = null,
    string? Actor = null,
    string? Target = null,
    AuditOutcome? Outcome = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    long? Before = null,
    int Limit = AuditLogStore.DefaultLimit);
