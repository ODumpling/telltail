using Microsoft.EntityFrameworkCore;

namespace TellTail.Data.Retention;

/// <summary>Reads and saves the default retention policy (one seeded row; everything is kept until it is set).</summary>
public sealed class RetentionSettingsService(MetadataDbContext db)
{
    public async Task<RetentionSettings> GetAsync(CancellationToken cancellationToken = default) =>
        await db.RetentionSettings.AsNoTracking().SingleAsync(cancellationToken);

    /// <summary>Replaces both limits in one statement, so concurrent saves can't mix their values.</summary>
    public async Task<RetentionSettings> SaveAsync(int? eventsDays, int? spansDays, CancellationToken cancellationToken = default)
    {
        await db.RetentionSettings.ExecuteUpdateAsync(
            set => set.SetProperty(r => r.EventsDays, eventsDays).SetProperty(r => r.SpansDays, spansDays), cancellationToken);
        return new RetentionSettings { EventsDays = eventsDays, SpansDays = spansDays };
    }
}
