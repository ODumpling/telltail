using Microsoft.EntityFrameworkCore;

namespace TellTail.Data.Retention;

/// <summary>Reads and saves the default retention policy (one seeded row; everything is kept until it is set).</summary>
public sealed class RetentionSettingsService(MetadataDbContext db)
{
    public async Task<RetentionSettings> GetAsync(CancellationToken cancellationToken = default) =>
        await db.RetentionSettings.AsNoTracking().SingleAsync(cancellationToken);

    /// <summary>
    /// Replaces every limit (and the event rules, unless <paramref name="eventRules"/> is <c>null</c>) in one statement,
    /// so concurrent saves can't mix their values. With <paramref name="replaced"/> (the settings read before, as of
    /// <paramref name="now"/>), how far they may have deleted events is kept (<see cref="RetentionSettings.DeletedBefore"/>).
    /// </summary>
    public async Task<RetentionSettings> SaveAsync(
        int? eventsDays, int? spansDays, int? metricsDays, int? auditDays, IReadOnlyList<EventRetentionRule>? eventRules = null,
        int? profilesDays = null, CancellationToken cancellationToken = default, RetentionSettings? replaced = null, DateTimeOffset? now = null)
    {
        if (replaced is not null)
        {
            // First: the new limits never apply before what the old ones may have deleted is kept.
            var deletedBefore = RetentionSettings.DeletedBeforeAfter(replaced, now ?? DateTimeOffset.UtcNow);
            await db.RetentionSettings.ExecuteUpdateAsync(set => set.SetProperty(r => r.DeletedBefore, deletedBefore), cancellationToken);
        }

        if (eventRules is null)
        {
            await db.RetentionSettings.ExecuteUpdateAsync(
                set => set.SetProperty(r => r.EventsDays, eventsDays).SetProperty(r => r.SpansDays, spansDays).SetProperty(r => r.MetricsDays, metricsDays).SetProperty(r => r.ProfilesDays, profilesDays).SetProperty(r => r.AuditDays, auditDays),
                cancellationToken);
            return await GetAsync(cancellationToken);
        }

        List<EventRetentionRule> rules = [.. eventRules];
        await db.RetentionSettings.ExecuteUpdateAsync(
            set => set.SetProperty(r => r.EventsDays, eventsDays).SetProperty(r => r.SpansDays, spansDays).SetProperty(r => r.MetricsDays, metricsDays).SetProperty(r => r.ProfilesDays, profilesDays).SetProperty(r => r.AuditDays, auditDays)
                .SetProperty(r => r.EventRules, rules),
            cancellationToken);
        return new RetentionSettings { EventsDays = eventsDays, SpansDays = spansDays, MetricsDays = metricsDays, ProfilesDays = profilesDays, AuditDays = auditDays, EventRules = rules };
    }
}
