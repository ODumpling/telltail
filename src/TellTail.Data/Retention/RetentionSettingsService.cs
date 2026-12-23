using Microsoft.EntityFrameworkCore;

namespace TellTail.Data.Retention;

/// <summary>Reads and saves the default retention policy (one seeded row; everything is kept until it is set).</summary>
public sealed class RetentionSettingsService(MetadataDbContext db)
{
    public async Task<RetentionSettings> GetAsync(CancellationToken cancellationToken = default) =>
        await db.RetentionSettings.AsNoTracking().SingleAsync(cancellationToken);

    /// <summary>
    /// Replaces every limit (and the event rules, unless <paramref name="eventRules"/> is <c>null</c>) in one transaction,
    /// under a lock (Postgres; SQLite writes one at a time), so concurrent saves apply one after the other, each keeping
    /// how far the settings it replaces may have deleted events as of <paramref name="now"/>
    /// (<see cref="RetentionSettings.DeletedBefore"/>).
    /// </summary>
    /// <returns>The settings replaced, and those saved.</returns>
    public async Task<(RetentionSettings Replaced, RetentionSettings Saved)> SaveAsync(
        int? eventsDays, int? spansDays, int? metricsDays, int? auditDays, IReadOnlyList<EventRetentionRule>? eventRules, int? profilesDays,
        DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.WaitForTransactionLockAsync(RetentionSettings.SaveLockKey, cancellationToken);
        var replaced = await GetAsync(cancellationToken);
        List<EventRetentionRule> rules = eventRules is null ? replaced.EventRules : [.. eventRules];
        var deletedBefore = RetentionSettings.DeletedBeforeAfter(replaced, now);
        await db.RetentionSettings.ExecuteUpdateAsync(
            set => set.SetProperty(r => r.EventsDays, eventsDays).SetProperty(r => r.SpansDays, spansDays).SetProperty(r => r.MetricsDays, metricsDays).SetProperty(r => r.ProfilesDays, profilesDays).SetProperty(r => r.AuditDays, auditDays)
                .SetProperty(r => r.EventRules, rules).SetProperty(r => r.DeletedBefore, deletedBefore),
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (replaced, new RetentionSettings
        {
            EventsDays = eventsDays,
            SpansDays = spansDays,
            MetricsDays = metricsDays,
            ProfilesDays = profilesDays,
            AuditDays = auditDays,
            EventRules = rules,
            DeletedBefore = deletedBefore,
        });
    }

    /// <summary>
    /// Adds <paramref name="boundaries"/> (how far another server's retention may have deleted the events restored here
    /// from its snapshot) to <see cref="RetentionSettings.DeletedBefore"/>, merged as a save keeps what it replaces
    /// (<see cref="RetentionSettings.Merge"/>), under the save lock.
    /// </summary>
    public async Task AddDeletedBeforeAsync(IEnumerable<RetentionBoundary> boundaries, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(boundaries);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.WaitForTransactionLockAsync(RetentionSettings.SaveLockKey, cancellationToken);
        var current = await GetAsync(cancellationToken);
        var merged = RetentionSettings.Merge(current.DeletedBefore.Concat(boundaries));
        await db.RetentionSettings.ExecuteUpdateAsync(set => set.SetProperty(r => r.DeletedBefore, merged), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Once a retention pass has applied <paramref name="applied"/> (as read for it) in full: if that is still the event
    /// policy, settles every boundary not yet settled at <paramref name="now"/> (<see cref="RetentionBoundary.Settle"/>).
    /// Retention passes run one at a time, so none deletes by a policy replaced before it any more (ClickHouse's TTL is
    /// the applied one's now; one saved meanwhile and replaced again was never applied), and the policy itself is the
    /// events' retention. Under the save lock, so a save can't come between.
    /// </summary>
    /// <returns>Whether any boundary was settled.</returns>
    public async Task<bool> SettleAsync(RetentionSettings applied, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(applied);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.WaitForTransactionLockAsync(RetentionSettings.SaveLockKey, cancellationToken);
        var current = await GetAsync(cancellationToken);
        if (current.EventsDays != applied.EventsDays || !current.EventRules.SequenceEqual(applied.EventRules)
            || current.DeletedBefore.TrueForAll(b => b.Settled is not null))
        {
            return false;
        }

        var settled = RetentionSettings.Merge(current.DeletedBefore.Select(b => b.Settle(now)));
        await db.RetentionSettings.ExecuteUpdateAsync(set => set.SetProperty(r => r.DeletedBefore, settled), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
