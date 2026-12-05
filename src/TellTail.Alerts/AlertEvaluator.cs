using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Data.Alerts;
using TellTail.Data.Signals;
using TellTail.Query;

namespace TellTail.Alerts;

/// <summary>
/// Evaluates one rule at a given time and sends what that calls for, updating the rule's state in place and
/// returning the history entries to record. Each channel's delivery is tracked on its own
/// (<see cref="AlertRule.ChannelStates"/>), so one channel failing, or being added or pointed somewhere new, never
/// re-sends to the others. Notification rules, per channel:
/// <list type="bullet">
/// <item>OK → firing: a firing notification, unless muted or within <see cref="AlertRule.SuppressFor"/> of the last
/// one the channel got (then it waits until the window passes, if still firing).</item>
/// <item>Still firing: a channel that hasn't got this firing (failed, muted, suppressed, new or changed) gets it once
/// it can; one that has is reminded each time <see cref="AlertRule.SuppressFor"/> passes (never if zero).</item>
/// <item>Firing → OK: a resolve notification, to the channels that got the firing (none if muted).</item>
/// </list>
/// A failed evaluation (including a query that runs past <c>Query:AlertTimeout</c>) keeps the status and records an
/// error once until it succeeds again. Cancelled after a notification got through, it still returns the state (so the
/// caller saves it and the notification isn't sent again); cancelled before, it throws.
/// </summary>
public sealed class AlertEvaluator(IEventQuery events, AlertNotifications notifications, AlertDeliveryGate gate, IOptions<QueryLimitOptions> limits)
{
    /// <param name="rule">
    /// Tracked, with its <see cref="AlertRule.Channels"/>, <see cref="AlertRule.ChannelStates"/> and
    /// <see cref="AlertRule.Signals"/> (which narrow its query).
    /// </param>
    public async Task<IReadOnlyList<AlertHistoryEntry>> EvaluateAsync(AlertRule rule, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var entries = new List<AlertHistoryEntry>();
        rule.LastEvaluatedAt = now;
        double? value;
        try
        {
            value = await ValueAsync(rule, now, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var message = Truncate(ex is TqlException ? $"Invalid query: {ex.Message}" : ex.Message);
            if (rule.LastError != message)
            {
                entries.Add(Entry(rule, now, AlertHistoryKind.Error, null, AlertDelivery.None, message));
            }

            rule.LastError = message;
            return entries;
        }

        rule.LastError = null;
        rule.LastValue = value;
        var delivered = false;
        var met = value is { } v && AlertCondition.IsMet(rule.Operator, v, rule.Threshold);
        if (met && rule.Status != AlertStatus.Firing)
        {
            rule.Status = AlertStatus.Firing;
            rule.FiringSince = now;
            rule.FiringNotified = false;
            rule.ChannelStates.ForEach(l => l.FiringNotified = false);
            var due = Pending(rule, now);
            if (rule.Muted || !AlertNotifications.AnyConfigured(rule) || due.Count == 0)
            {
                var reason = rule.Muted ? AlertDelivery.Muted : !AlertNotifications.AnyConfigured(rule) ? AlertDelivery.None : AlertDelivery.Suppressed;
                entries.Add(Entry(rule, now, AlertHistoryKind.Fired, value, reason, null));
            }
            else
            {
                delivered |= await NotifyAsync(rule, due, AlertNotificationKind.Firing, now, value, reminder: false, entries, cancellationToken);
            }
        }
        else if (met)
        {
            if (rule.Muted || !AlertNotifications.AnyConfigured(rule))
            {
                return entries;
            }

            var reminders = rule.SuppressFor > TimeSpan.Zero
                ? [.. rule.ChannelStates.Where(l => l.FiringNotified && !Suppressed(rule, l, now))]
                : new List<AlertRuleChannel>();
            if (Pending(rule, now) is { Count: > 0 } pending)
            {
                delivered |= await NotifyAsync(rule, pending, AlertNotificationKind.Firing, now, value, reminder: false, entries, cancellationToken);
            }

            if (reminders.Count > 0 && !cancellationToken.IsCancellationRequested)
            {
                delivered |= await NotifyAsync(rule, reminders, AlertNotificationKind.Firing, now, value, reminder: true, entries, cancellationToken);
            }
        }
        else if (rule.Status == AlertStatus.Firing)
        {
            var notified = rule.ChannelStates.Where(l => l.FiringNotified).ToList();
            var firingSince = rule.FiringSince;
            rule.Status = AlertStatus.Ok;
            rule.FiringSince = null;
            rule.FiringNotified = false;
            rule.ChannelStates.ForEach(l => l.FiringNotified = false);
            if (notified.Count == 0 || rule.Muted)
            {
                entries.Add(Entry(rule, now, AlertHistoryKind.Resolved, value, notified.Count == 0 ? AlertDelivery.None : AlertDelivery.Muted, null));
            }
            else
            {
                delivered |= await NotifyAsync(rule, notified, AlertNotificationKind.Resolved, now, value, reminder: false, entries, cancellationToken, firingSince);
            }
        }

        if (!delivered)
        {
            // Nothing got out: drop the evaluation rather than record deliveries the stop cut short.
            cancellationToken.ThrowIfCancellationRequested();
        }

        return entries;
    }

    /// <summary>Sends a test notification for the rule (its saved settings) and returns the history entry.</summary>
    public async Task<AlertHistoryEntry> TestAsync(AlertRule rule, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (delivery, error) = await notifications.SendAsync(
            new AlertNotification(AlertNotificationKind.Test, rule, null, now, null), cancellationToken);
        return Entry(rule, now, AlertHistoryKind.Test, null, delivery, error);
    }

    /// <summary>
    /// The channels' failures, by channel name: <c>name: error; …</c>, or null if none failed. What
    /// <see cref="AlertRule.NotificationError"/> holds.
    /// </summary>
    public static string? DescribeErrors(AlertRule rule)
    {
        var errors = rule.Channels
            .Select(c => (Channel: c, Link: rule.ChannelStates.FirstOrDefault(l => l.ChannelId == c.Id)))
            .Where(x => x.Link?.NotificationError is not null)
            .OrderBy(x => x.Channel.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Channel.Id)
            .Select(x => $"{x.Channel.Name}: {x.Link!.NotificationError}")
            .ToArray();
        return errors.Length == 0 ? null : Truncate(string.Join("; ", errors));
    }

    private async Task<double?> ValueAsync(AlertRule rule, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var query = AlertQuery.Parse(rule.Query);
        if (rule.Signals.Count > 0)
        {
            // Narrowed by the rule's signals as they are now, combined as on every other read path.
            var (where, error) = SignalFilter.Combine(rule.Signals, query.Where);
            query = error is null ? query with { Where = where } : throw new InvalidOperationException(error);
        }

        var result = await QueryTimeout.RunAsync(
            limits.Value.AlertTimeout,
            ct => events.AggregateAsync(new EventAggregation { Query = query, From = now - rule.Window, To = now, Now = now, Limit = 1 }, ct),
            cancellationToken);
        return result.Rows.Count == 0 || result.Rows[0][^1] is not { } cell ? null : Convert.ToDouble(cell, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The channels that haven't got the current firing and may get it now.</summary>
    private static List<AlertRuleChannel> Pending(AlertRule rule, DateTimeOffset now) =>
        [.. rule.ChannelStates.Where(l => !l.FiringNotified && !Suppressed(rule, l, now))];

    private static bool Suppressed(AlertRule rule, AlertRuleChannel link, DateTimeOffset now) =>
        link.LastNotifiedAt is { } last && rule.SuppressFor > TimeSpan.Zero && now - last < rule.SuppressFor;

    /// <summary>Sends to the channels of <paramref name="links"/>, records each outcome on its link and adds the history entry; true if any got it.</summary>
    private async Task<bool> NotifyAsync(
        AlertRule rule,
        List<AlertRuleChannel> links,
        AlertNotificationKind kind,
        DateTimeOffset now,
        double? value,
        bool reminder,
        List<AlertHistoryEntry> entries,
        CancellationToken cancellationToken,
        DateTimeOffset? firingSince = null)
    {
        var ids = links.Select(l => l.ChannelId).ToHashSet();
        var notification = new AlertNotification(kind, rule, value, now, firingSince ?? rule.FiringSince, reminder) { Gate = gate.For(rule) };
        var results = await notifications.SendAsync(notification, rule.Channels.Where(c => ids.Contains(c.Id)), cancellationToken);
        foreach (var (channel, result) in results)
        {
            var link = links.First(l => l.ChannelId == channel.Id);
            if (result.Delivered)
            {
                link.NotificationError = null;
                if (kind == AlertNotificationKind.Firing)
                {
                    link.FiringNotified = true;
                    link.LastNotifiedAt = now;
                    rule.FiringNotified = true;
                    rule.LastNotifiedAt = now;
                }
            }
            else if (!result.Stopped)
            {
                // A stopped delivery says nothing about the channel: it keeps its state and is tried again later.
                link.NotificationError = Truncate(result.Error);
            }
        }

        if (kind == AlertNotificationKind.Resolved && cancellationToken.IsCancellationRequested && results.Any(r => r.Result.Stopped))
        {
            // A resolve the stop cut short can't be resumed once the rule is saved as OK: drop the evaluation, so the
            // next leader sends the resolve again (a repeat for the channels that got it, not a miss for the others).
            cancellationToken.ThrowIfCancellationRequested();
        }

        rule.NotificationError = DescribeErrors(rule);
        var (delivery, error) = AlertNotifications.Summarize(results);
        var historyKind = kind == AlertNotificationKind.Resolved ? AlertHistoryKind.Resolved
            : reminder ? AlertHistoryKind.Reminder : AlertHistoryKind.Fired;
        entries.Add(Entry(rule, now, historyKind, value, delivery, error));
        return delivery == AlertDelivery.Sent;
    }

    private static AlertHistoryEntry Entry(
        AlertRule rule, DateTimeOffset at, AlertHistoryKind kind, double? value, AlertDelivery delivery, string? detail) =>
        new() { RuleId = rule.Id, At = at, Kind = kind, Value = value, Delivery = delivery, Detail = Truncate(detail) };

    private static string? Truncate(string? text) =>
        text is { Length: > AlertRule.MaxErrorLength } ? text[..AlertRule.MaxErrorLength] : text;
}
