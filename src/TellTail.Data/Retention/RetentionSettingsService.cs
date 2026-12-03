using Microsoft.EntityFrameworkCore;

namespace TellTail.Data.Retention;

/// <summary>Reads and saves the default retention policy. Until it is first saved, everything is kept.</summary>
public sealed class RetentionSettingsService(MetadataDbContext db)
{
    public async Task<RetentionSettings> GetAsync(CancellationToken cancellationToken = default) =>
        await db.RetentionSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken) ?? new RetentionSettings();

    public async Task<RetentionSettings> SaveAsync(int? eventsDays, int? spansDays, CancellationToken cancellationToken = default)
    {
        var settings = await db.RetentionSettings.SingleOrDefaultAsync(cancellationToken);
        if (settings is null)
        {
            settings = new RetentionSettings();
            db.RetentionSettings.Add(settings);
        }

        settings.EventsDays = eventsDays;
        settings.SpansDays = spansDays;
        await db.SaveChangesAsync(cancellationToken);
        return settings;
    }
}
