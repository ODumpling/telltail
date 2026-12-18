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
            EventsDays = eventsDays, SpansDays = spansDays, MetricsDays = metricsDays, ProfilesDays = profilesDays, AuditDays = auditDays, EventRules = rules,
            DeletedBefore = deletedBefore,
        });
    }
}
