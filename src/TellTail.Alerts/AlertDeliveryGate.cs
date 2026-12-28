using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Access;
using TellTail.Data;
using TellTail.Data.Alerts;

namespace TellTail.Alerts;

/// <summary>
/// Checks, before each delivery attempt of a rule's notification, that it is still wanted: the rule still exists and
/// isn't muted (nor the group, for a group's notification, nor removed), the channel is still on the rule with the
/// receiver the delivery started with (same <see cref="AlertRuleChannel.Revision"/>, kind, URL and recipients), what it
/// tells was read through the scope the rule reads through now, and the rule may still send that to the channel
/// (<see cref="AlertReads.WithheldAsync(AlertRule, AccessScope, CancellationToken)"/>, #181). So a delivery waiting to retry stops
/// once the rule or group is muted, the rule deleted or the group removed, the channel is pointed somewhere else or
/// removed, or an access policy changed what the rule's user may read (the next evaluation sends what it reads then).
/// </summary>
public sealed class AlertDeliveryGate(IServiceScopeFactory scopes)
{
    /// <summary>
    /// The gate for one channel of <paramref name="rule"/>, as loaded (with its <see cref="AlertRule.ChannelStates"/>),
    /// for its group <paramref name="groupId"/> (null: the rule as a whole). <paramref name="stored"/>: the group was
    /// stored before this evaluation (one it created isn't yet, so its absence says nothing). <paramref name="bare"/>: for
    /// a notification that tells nothing the rule read (<see cref="AlertNotification.Bare"/>), so whatever it reads now.
    /// </summary>
    public Func<NotificationChannel, DeliveryGate> For(AlertRule rule, string? groupId = null, bool stored = true, bool bare = false)
    {
        var revisions = rule.ChannelStates.ToDictionary(l => l.ChannelId, l => l.Revision);
        var scopeKey = rule.RunScopeKey;
        return channel => async ct =>
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var (stop, runAs, link) = await CheckAsync(db, rule.Id, groupId, channel, revisions.GetValueOrDefault(channel.Id), stored, ct);
            return stop ?? await CheckReadsAsync(scope.ServiceProvider.GetRequiredService<AlertReads>(), link!, runAs, scopeKey, bare, ct);
        };
    }

    /// <summary>Why a delivery stops when the rule no longer reads through the scope its notification was read through.</summary>
    public const string ScopeChanged = "what the rule's user may read changed";

    // Why what the rule (run as runAs now) read through the scope of key may not go to the channel now, or null. link:
    // the channel's, as read together with the receiver this delivery goes to: one read later could be of a channel moved
    // meanwhile, and so let through what may not go to where it still points here.
    private static async Task<string?> CheckReadsAsync(
        AlertReads reads, AlertRuleChannel link, string? runAs, string? key, bool bare, CancellationToken cancellationToken)
    {
        AccessScope scope;
        try
        {
            scope = await reads.ScopeAsync(runAs, cancellationToken);
        }
        catch (AccessDeniedException)
        {
            return bare ? null : ScopeChanged;
        }

        if (!bare)
        {
            string? now;
            try
            {
                now = await reads.KeyAsync(scope, key, cancellationToken);
            }
            catch (InvalidOperationException)
            {
                // The store can't say how it changes case, so nor whether the rule still reads what this tells: it stops
                // (the next evaluation sends what it reads then).
                return ScopeChanged;
            }

            if (now != key)
            {
                return ScopeChanged;
            }
        }

        // Who moved the channel may have come under other policies since the evaluation began.
        return (await reads.WithheldAsync(runAs, [link], scope, cancellationToken)).Count > 0
            ? "the channel was last pointed somewhere else by a user whose access policies don't let them see what this rule reads now"
            : null;
    }

    // Why a delivery for the rule (its group, if any) to the channel (as it started) should stop, or null to go ahead;
    // who the rule runs as now and its link to the channel (there when it may go ahead). stored: the group must still be
    // stored.
    private static async Task<(string? Stop, string? RunAs, AlertRuleChannel? Link)> CheckAsync(
        MetadataDbContext db, int ruleId, string? groupId, NotificationChannel channel, int revision, bool stored, CancellationToken cancellationToken)
    {
        var channelId = channel.Id;
        var mustExist = groupId != null && stored;
        var state = await db.AlertRules.AsNoTracking().Where(r => r.Id == ruleId)
            .Select(r => new
            {
                r.Muted,
                r.RunAsUserId,
                GroupMuted = groupId != null && r.Groups.Any(g => g.Id == groupId && g.Muted),
                GroupGone = mustExist && !r.Groups.Any(g => g.Id == groupId),
                Link = r.ChannelStates.FirstOrDefault(l => l.ChannelId == channelId),
                Receiver = r.Channels.Where(c => c.Id == channelId).Select(c => new { c.Kind, c.Url, c.Recipients }).FirstOrDefault(),
            })
            .SingleOrDefaultAsync(cancellationToken);
        var stop = state switch
        {
            null => "the rule was deleted",
            { Muted: true } => "the rule was muted",
            { GroupMuted: true } => "the group was muted",
            { GroupGone: true } => "the group was removed",
            { Link: null } => "the channel was removed from the rule",
            _ when state.Link.Revision != revision || state.Receiver is not { } receiver
                || receiver.Kind != channel.Kind || receiver.Url != channel.Url || receiver.Recipients != channel.Recipients => "the channel was changed",
            _ => null,
        };
        return (stop, state?.RunAsUserId, state?.Link);
    }
}
