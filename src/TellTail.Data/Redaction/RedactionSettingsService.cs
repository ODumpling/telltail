using Microsoft.EntityFrameworkCore;
using TellTail.Core.Redaction;
using TellTail.Data.ApiKeys;

namespace TellTail.Data.Redaction;

/// <summary>Reads and saves the default redaction rules and each API key's own rules.</summary>
public sealed class RedactionSettingsService(MetadataDbContext db)
{
    public async Task<IReadOnlyList<RedactionRule>> GetDefaultsAsync(CancellationToken cancellationToken = default) =>
        (await db.RedactionSettings.AsNoTracking().SingleAsync(cancellationToken)).Rules;

    /// <summary>Replaces the default rules; returns the previous ones.</summary>
    public async Task<IReadOnlyList<RedactionRule>> SaveDefaultsAsync(IReadOnlyList<RedactionRule> rules, CancellationToken cancellationToken = default)
    {
        var settings = await db.RedactionSettings.SingleAsync(cancellationToken);
        var before = settings.Rules;
        settings.Rules = [.. rules];
        await db.SaveChangesAsync(cancellationToken);
        return before;
    }

    /// <summary>Replaces a key's rules; returns the key and its previous rules, or null if there is no such key.</summary>
    public async Task<(ApiKey Key, IReadOnlyList<RedactionRule> Before)?> SaveKeyRulesAsync(
        int keyId, IReadOnlyList<RedactionRule> rules, CancellationToken cancellationToken = default)
    {
        if (await db.ApiKeys.FindAsync([keyId], cancellationToken) is not { } key)
        {
            return null;
        }

        var before = key.RedactionRules;
        key.RedactionRules = [.. rules];
        await db.SaveChangesAsync(cancellationToken);
        return (key, before);
    }
}
