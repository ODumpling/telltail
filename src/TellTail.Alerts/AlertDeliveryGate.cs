using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data;
using TellTail.Data.Alerts;

namespace TellTail.Alerts;

/// <summary>
/// Checks, before each delivery attempt of a rule's notification, that it is still wanted: the rule still exists and
/// isn't muted (nor the group, for a group's notification), and the channel is still on the rule with the receiver the
/// delivery started with (same <see cref="AlertRuleChannel.Revision"/>, kind, URL and recipients). So a delivery waiting
/// to retry stops once the rule or group is muted or the rule deleted, or the channel is pointed somewhere else or removed.
/// </summary>
public sealed class AlertDeliveryGate(IServiceScopeFactory scopes)
{
    /// <summary>
    /// The gate for one channel of <paramref name="rule"/>, as loaded (with its <see cref="AlertRule.ChannelStates"/>),
    /// for its group <paramref name="groupId"/> (null: the rule as a whole).
    /// </summary>
    public Func<NotificationChannel, DeliveryGate> For(AlertRule rule, string? groupId = null)
    {
        var revisions = rule.ChannelStates.ToDictionary(l => l.ChannelId, l => l.Revision);
        return channel => ct => CheckAsync(rule.Id, groupId, channel, revisions.GetValueOrDefault(channel.Id), ct);
    }

    /// <summary>Why a delivery for the rule (its group <paramref name="groupId"/>, if any) to <paramref name="channel"/> (as it started) should stop, or null to go ahead.</summary>
    public async Task<string?> CheckAsync(
        int ruleId, string? groupId, NotificationChannel channel, int revision, CancellationToken cancellationToken)
    {
        var channelId = channel.Id;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var state = await db.AlertRules.AsNoTracking().Where(r => r.Id == ruleId)
            .Select(r => new
            {
                r.Muted,
                GroupMuted = groupId != null && r.Groups.Any(g => g.Id == groupId && g.Muted),
                Revision = r.ChannelStates.Where(l => l.ChannelId == channelId).Select(l => (int?)l.Revision).FirstOrDefault(),
                Receiver = r.Channels.Where(c => c.Id == channelId).Select(c => new { c.Kind, c.Url, c.Recipients }).FirstOrDefault(),
            })
            .SingleOrDefaultAsync(cancellationToken);
        return state switch
        {
            null => "the rule was deleted",
            { Muted: true } => "the rule was muted",
            { GroupMuted: true } => "the group was muted",
            { Revision: null } => "the channel was removed from the rule",
            _ when state.Revision != revision || state.Receiver is not { } receiver
                || receiver.Kind != channel.Kind || receiver.Url != channel.Url || receiver.Recipients != channel.Recipients => "the channel was changed",
            _ => null,
        };
    }
}
