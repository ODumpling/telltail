using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data;
using TellTail.Data.Alerts;

namespace TellTail.Alerts;

/// <summary>
/// Checks, before each delivery attempt of a rule's notification, that it is still wanted: the rule still exists and
/// isn't muted, and the channel is still on the rule with the receiver the delivery started with (same
/// <see cref="AlertRuleChannel.Revision"/>). So a delivery waiting to retry stops once the rule is muted or deleted, or
/// the channel is pointed somewhere else or removed.
/// </summary>
public sealed class AlertDeliveryGate(IServiceScopeFactory scopes)
{
    /// <summary>The gate for one channel of <paramref name="rule"/>, as loaded (with its <see cref="AlertRule.ChannelStates"/>).</summary>
    public Func<NotificationChannel, DeliveryGate> For(AlertRule rule)
    {
        var revisions = rule.ChannelStates.ToDictionary(l => l.ChannelId, l => l.Revision);
        return channel => ct => CheckAsync(rule.Id, channel.Id, revisions.GetValueOrDefault(channel.Id), ct);
    }

    /// <summary>Why a delivery for the rule to the channel should stop, or null to go ahead.</summary>
    public async Task<string?> CheckAsync(int ruleId, int channelId, int revision, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var state = await db.AlertRules.AsNoTracking().Where(r => r.Id == ruleId)
            .Select(r => new
            {
                r.Muted,
                Revision = r.ChannelStates.Where(l => l.ChannelId == channelId).Select(l => (int?)l.Revision).FirstOrDefault(),
            })
            .SingleOrDefaultAsync(cancellationToken);
        return state switch
        {
            null => "the rule was deleted",
            { Muted: true } => "the rule was muted",
            { Revision: null } => "the channel was removed from the rule",
            _ when state.Revision != revision => "the channel was changed",
            _ => null,
        };
    }
}
