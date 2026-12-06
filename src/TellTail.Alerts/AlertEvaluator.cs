using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Data.Alerts;
using TellTail.Data.Signals;
using TellTail.Query;

namespace TellTail.Alerts;

/// <summary>A grouped rule's query result: each group's value, furthest past the threshold first.</summary>
/// <param name="Capped">More groups matched than were returned (<see cref="AlertOptions.MaxGroupsPerRule"/>).</param>
public sealed record AlertGroupResult(IReadOnlyList<(AlertGroupKey Key, double? Value)> Groups, bool Capped);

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
/// A grouped rule (<c>… group by @Service</c>) runs these per group (<see cref="AlertRule.Groups"/>): each group has its
/// own state, per-channel delivery and mute, and its notifications name it. A group missing from the results has the
/// value of no events (0 for counts, else none), so <c>count(*) &gt; 10</c> resolves; one missing for
/// <see cref="GroupExpiry"/> is dropped (resolved first if firing). At most <see cref="AlertOptions.MaxGroupsPerRule"/>
/// groups are evaluated, furthest past the threshold first; with more, the rule is marked capped, and the groups left
/// out keep their state unless the last group returned is below the threshold (then so are they).
/// A failed evaluation (including a query that runs past <c>Query:AlertTimeout</c>) keeps the status and records an
/// error once until it succeeds again. Cancelled after a notification got through, it still returns the state (so the
/// caller saves it and the notification isn't sent again); cancelled before, it throws.
/// </summary>
public sealed partial class AlertEvaluator(
    IEventQuery events,
    AlertNotifications notifications,
    AlertDeliveryGate gate,
    IOptions<QueryLimitOptions> limits,
    IOptions<AlertOptions> options,
    ILogger<AlertEvaluator> logger)
{
    /// <summary>How long a group may be missing from a grouped rule's results before it is dropped.</summary>
    public static readonly TimeSpan GroupExpiry = TimeSpan.FromDays(1);

    /// <param name="rule">
    /// Tracked, with its <see cref="AlertRule.Channels"/>, <see cref="AlertRule.ChannelStates"/>,
    /// <see cref="AlertRule.Groups"/> and <see cref="AlertRule.Signals"/> (which narrow its query).
    /// </param>
    public async Task<IReadOnlyList<AlertHistoryEntry>> EvaluateAsync(AlertRule rule, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var entries = new List<AlertHistoryEntry>();
        rule.LastEvaluatedAt = now;
        AggregateQuery query;
        double? value = null;
        AlertGroupResult? groups = null;
        try
        {
            query = QueryOf(rule);
            if (query.GroupBy.Count > 0)
            {
                groups = await QueryTimeout.RunAsync(
                    limits.Value.AlertTimeout,
                    ct => GroupsAsync(events, query, rule.Operator, options.Value.GroupCap, now - rule.Window, now, now, ct),
                    cancellationToken);
            }
            else
            {
                value = await QueryTimeout.RunAsync(
                    limits.Value.AlertTimeout,
                    ct => events.AggregateAsync(new EventAggregation { Query = query, From = now - rule.Window, To = now, Now = now, Limit = 1 }, ct),
                    cancellationToken) is { } result && result.Rows.Count > 0 && result.Rows[0][^1] is { } cell
                    ? Convert.ToDouble(cell, CultureInfo.InvariantCulture)
                    : null;
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var message = Truncate(ex is TqlException ? $"Invalid query: {ex.Message}" : ex.Message);
            if (rule.LastError != message)
            {
                entries.Add(Entry(rule, null, now, AlertHistoryKind.Error, null, AlertDelivery.None, message));
            }

            rule.LastError = message;
            return entries;
        }

        rule.LastError = null;
        var delivered = groups is null
            ? await EvaluateRuleAsync(rule, value, now, entries, cancellationToken)
            : await EvaluateGroupsAsync(rule, query, groups, now, entries, cancellationToken);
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
        return Entry(rule, null, now, AlertHistoryKind.Test, null, delivery, error);
    }

    /// <summary>
    /// Runs a grouped rule's query (<see cref="AlertQuery.ForGroups"/>) over <paramref name="from"/> to
    /// <paramref name="to"/>: at most <paramref name="cap"/> groups, furthest past the threshold first.
    /// </summary>
    public static async Task<AlertGroupResult> GroupsAsync(
        IEventQuery events, AggregateQuery query, AlertOperator op, int cap, DateTimeOffset from, DateTimeOffset to, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var result = await events.AggregateAsync(
            new EventAggregation { Query = AlertQuery.ForGroups(query, op), From = from, To = to, Now = now, Limit = cap }, cancellationToken);
        var groups = new List<(AlertGroupKey, double?)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in result.Rows)
        {
            var key = AlertGroupKey.From(result.Columns, row);
            if (seen.Add(key.Id))
            {
                groups.Add((key, row[^1] is { } cell ? Convert.ToDouble(cell, CultureInfo.InvariantCulture) : null));
            }
        }

        return new AlertGroupResult(groups, result.Truncated);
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

    private static AggregateQuery QueryOf(AlertRule rule)
    {
        var query = AlertQuery.Parse(rule.Query);
        if (rule.Signals.Count > 0)
        {
            // Narrowed by the rule's signals as they are now, combined as on every other read path.
            var (where, error) = SignalFilter.Combine(rule.Signals, query.Where);
            query = error is null ? query with { Where = where } : throw new InvalidOperationException(error);
        }

        return query;
    }

    /// <summary>An ungrouped rule: one value, the rule's own state.</summary>
    private async Task<bool> EvaluateRuleAsync(AlertRule rule, double? value, DateTimeOffset now, List<AlertHistoryEntry> entries, CancellationToken cancellationToken)
    {
        var delivered = false;
        if (rule.Groups.Count > 0)
        {
            // It was grouped: its groups resolve (they are no longer evaluated), and the rule's state starts afresh.
            foreach (var group in rule.Groups.OrderBy(g => g.Name, StringComparer.Ordinal).ThenBy(g => g.Id, StringComparer.Ordinal).ToList())
            {
                var (sent, cutShort) = await StepGroupAsync(rule, group, null, met: false, now, entries, cancellationToken);
                delivered |= sent;
                if (cutShort)
                {
                    return delivered;
                }

                rule.Groups.Remove(group);
            }

            rule.Status = AlertStatus.Ok;
            rule.FiringSince = null;
            rule.FiringNotified = false;
            rule.GroupsCapped = false;
        }

        rule.LastValue = value;
        var met = value is { } v && AlertCondition.IsMet(rule.Operator, v, rule.Threshold);
        return await StepAsync(rule, Series.Of(rule), value, met, now, entries, cancellationToken) | delivered;
    }

    /// <summary>A grouped rule: each group on its own, then the rule's state as their summary.</summary>
    private async Task<bool> EvaluateGroupsAsync(
        AlertRule rule, AggregateQuery query, AlertGroupResult result, DateTimeOffset now, List<AlertHistoryEntry> entries, CancellationToken cancellationToken)
    {
        var delivered = false;

        // It was ungrouped and fired: the channels that got that firing get its resolve (the groups take over).
        if (rule.ChannelStates.Where(l => l.FiringNotified).ToList<IChannelDelivery>() is { Count: > 0 } notified)
        {
            var firingSince = rule.FiringSince;
            foreach (var link in rule.ChannelStates)
            {
                link.FiringNotified = false;
            }

            if (rule.Muted)
            {
                entries.Add(Entry(rule, null, now, AlertHistoryKind.Resolved, null, AlertDelivery.Muted, null));
            }
            else
            {
                delivered |= await NotifyAsync(
                    rule, Series.Of(rule), notified, AlertNotificationKind.Resolved, now, null, reminder: false, entries, cancellationToken, firingSince);
            }
        }

        var noEvents = AlertQuery.NoEventsValue(query);
        var columns = query.GroupBy.Select(k => k.ToString()!).ToList();
        var known = rule.Groups.ToDictionary(g => g.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var stopped = false;
        foreach (var (key, value) in result.Groups)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                stopped = true;
                break;
            }

            seen.Add(key.Id);
            if (!known.TryGetValue(key.Id, out var group))
            {
                group = new AlertGroupState { RuleId = rule.Id, Id = key.Id, Name = key.Name, Values = key.Values, Status = AlertStatus.Ok };
                rule.Groups.Add(group);
            }

            group.LastSeenAt = now;
            group.LastValue = value;
            var (sent, cutShort) = await StepGroupAsync(rule, group, value, Met(rule, value), now, entries, cancellationToken);
            delivered |= sent;
            if (cutShort)
            {
                stopped = true;
                break;
            }
        }

        // Groups missing from the results: no events, unless the result was capped. Then they may be past the cap
        // instead, and are known to be below the threshold only if the last group returned is (and so is no events).
        var missingKnown = !result.Capped || (result.Groups.Count > 0 && !Met(rule, result.Groups[^1].Value) && !Met(rule, noEvents));
        var missingValue = result.Capped ? null : noEvents;
        foreach (var group in known.Values.Where(g => !seen.Contains(g.Id)).OrderBy(g => g.Name, StringComparer.Ordinal).ThenBy(g => g.Id, StringComparer.Ordinal))
        {
            if (stopped || cancellationToken.IsCancellationRequested)
            {
                break;
            }

            // Missing for long, or grouped by other keys than now (the query changed): dropped.
            var expired = now - group.LastSeenAt >= GroupExpiry || !SameKeys(group, columns);
            if (missingKnown || expired)
            {
                group.LastValue = missingValue;
                var (sent, cutShort) = await StepGroupAsync(rule, group, missingValue, !expired && Met(rule, missingValue), now, entries, cancellationToken);
                delivered |= sent;
                if (cutShort)
                {
                    break;
                }
            }

            if (expired)
            {
                rule.Groups.Remove(group);
            }
        }

        var firing = rule.Groups.Where(g => g.Status == AlertStatus.Firing).ToList();
        rule.Status = firing.Count > 0 ? AlertStatus.Firing : AlertStatus.Ok;
        rule.FiringSince = firing.Min(g => g.FiringSince);
        rule.FiringNotified = firing.Any(g => g.FiringNotified);
        rule.LastValue = result.Groups.Count > 0 ? result.Groups[0].Value : null;
        var cap = options.Value.GroupCap;
        if (result.Capped && !rule.GroupsCapped)
        {
            LogCapped(rule.Id, cap);
            entries.Add(Entry(
                rule, null, now, AlertHistoryKind.Capped, null, AlertDelivery.None,
                $"More than {cap} groups: only the {cap} furthest past the threshold are evaluated (Alerts:MaxGroupsPerRule)."));
        }

        rule.GroupsCapped = result.Capped;
        return delivered;
    }

    private static bool SameKeys(AlertGroupState group, List<string> columns)
    {
        try
        {
            using var values = System.Text.Json.JsonDocument.Parse(group.Values);
            return values.RootElement.EnumerateObject().Select(p => p.Name).SequenceEqual(columns, StringComparer.Ordinal);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static bool Met(AlertRule rule, double? value) => value is { } v && AlertCondition.IsMet(rule.Operator, v, rule.Threshold);

    /// <summary>
    /// <see cref="StepAsync"/> for one group. A resolve cut short by a stop puts the group back as it was (so the next
    /// evaluation sends the resolve again) and says so, rather than dropping the other groups' deliveries.
    /// </summary>
    private async Task<(bool Delivered, bool CutShort)> StepGroupAsync(
        AlertRule rule, AlertGroupState group, double? value, bool met, DateTimeOffset now, List<AlertHistoryEntry> entries, CancellationToken cancellationToken)
    {
        var series = Series.Of(rule, group);
        var (status, since, notified, notifiedAt) = (group.Status, group.FiringSince, group.FiringNotified, group.LastNotifiedAt);
        var channels = group.Channels.Select(c => c with { }).ToList();
        try
        {
            return (await StepAsync(rule, series, value, met, now, entries, cancellationToken), false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            (group.Status, group.FiringSince, group.FiringNotified, group.LastNotifiedAt) = (status, since, notified, notifiedAt);
            group.Channels = channels;
            return (false, true);
        }
    }

    /// <summary>One series' transition for <paramref name="value"/>, and the notifications it calls for; true if any got out.</summary>
    private async Task<bool> StepAsync(
        AlertRule rule, Series series, double? value, bool met, DateTimeOffset now, List<AlertHistoryEntry> entries, CancellationToken cancellationToken)
    {
        var state = series.State;
        var muted = rule.Muted || series.Group?.Muted == true;
        var delivered = false;
        if (met && state.Status != AlertStatus.Firing)
        {
            state.Status = AlertStatus.Firing;
            state.FiringSince = now;
            state.FiringNotified = false;
            foreach (var delivery in series.Deliveries)
            {
                delivery.FiringNotified = false;
            }

            var due = Pending(rule, series, now);
            if (muted || !AlertNotifications.AnyConfigured(rule) || due.Count == 0)
            {
                var reason = muted ? AlertDelivery.Muted : !AlertNotifications.AnyConfigured(rule) ? AlertDelivery.None : AlertDelivery.Suppressed;
                entries.Add(Entry(rule, series.Group, now, AlertHistoryKind.Fired, value, reason, null));
            }
            else
            {
                delivered |= await NotifyAsync(rule, series, due, AlertNotificationKind.Firing, now, value, reminder: false, entries, cancellationToken);
            }
        }
        else if (met)
        {
            if (muted || !AlertNotifications.AnyConfigured(rule))
            {
                return false;
            }

            var reminders = rule.SuppressFor > TimeSpan.Zero
                ? [.. series.Deliveries.Where(l => l.FiringNotified && !Suppressed(rule, l, now))]
                : new List<IChannelDelivery>();
            if (Pending(rule, series, now) is { Count: > 0 } pending)
            {
                delivered |= await NotifyAsync(rule, series, pending, AlertNotificationKind.Firing, now, value, reminder: false, entries, cancellationToken);
            }

            if (reminders.Count > 0 && !cancellationToken.IsCancellationRequested)
            {
                delivered |= await NotifyAsync(rule, series, reminders, AlertNotificationKind.Firing, now, value, reminder: true, entries, cancellationToken);
            }
        }
        else if (state.Status == AlertStatus.Firing)
        {
            var notified = series.Deliveries.Where(l => l.FiringNotified).ToList();
            var firingSince = state.FiringSince;
            state.Status = AlertStatus.Ok;
            state.FiringSince = null;
            state.FiringNotified = false;
            foreach (var delivery in series.Deliveries)
            {
                delivery.FiringNotified = false;
            }

            if (notified.Count == 0 || muted)
            {
                entries.Add(Entry(rule, series.Group, now, AlertHistoryKind.Resolved, value, notified.Count == 0 ? AlertDelivery.None : AlertDelivery.Muted, null));
            }
            else
            {
                delivered |= await NotifyAsync(rule, series, notified, AlertNotificationKind.Resolved, now, value, reminder: false, entries, cancellationToken, firingSince);
            }
        }

        return delivered;
    }

    /// <summary>The channels that haven't got the current firing and may get it now.</summary>
    private static List<IChannelDelivery> Pending(AlertRule rule, Series series, DateTimeOffset now) =>
        [.. series.Deliveries.Where(l => !l.FiringNotified && !Suppressed(rule, l, now))];

    private static bool Suppressed(AlertRule rule, IChannelDelivery delivery, DateTimeOffset now) =>
        delivery.LastNotifiedAt is { } last && rule.SuppressFor > TimeSpan.Zero && now - last < rule.SuppressFor;

    /// <summary>
    /// Sends to the channels of <paramref name="deliveries"/>, records each outcome (delivery state on the series, the
    /// error on the rule's link) and adds the history entry; true if any got it.
    /// </summary>
    private async Task<bool> NotifyAsync(
        AlertRule rule,
        Series series,
        List<IChannelDelivery> deliveries,
        AlertNotificationKind kind,
        DateTimeOffset now,
        double? value,
        bool reminder,
        List<AlertHistoryEntry> entries,
        CancellationToken cancellationToken,
        DateTimeOffset? firingSince = null)
    {
        var ids = deliveries.Select(l => l.ChannelId).ToHashSet();
        var group = series.Group is { } g ? AlertGroupKey.Of(g) : null;
        var notification = new AlertNotification(kind, rule, value, now, firingSince ?? series.State.FiringSince, reminder, group)
        {
            Gate = gate.For(rule, series.Group?.Id),
        };
        var results = await notifications.SendAsync(notification, rule.Channels.Where(c => ids.Contains(c.Id)), cancellationToken);
        foreach (var (channel, result) in results)
        {
            var delivery = deliveries.First(l => l.ChannelId == channel.Id);
            var link = rule.ChannelStates.FirstOrDefault(l => l.ChannelId == channel.Id);
            if (result.Delivered)
            {
                link?.NotificationError = null;
                if (kind == AlertNotificationKind.Firing)
                {
                    delivery.FiringNotified = true;
                    delivery.LastNotifiedAt = now;
                    series.State.FiringNotified = true;
                    series.State.LastNotifiedAt = now;
                    rule.LastNotifiedAt = now;
                }
            }
            else if (!result.Stopped)
            {
                // A stopped delivery says nothing about the channel: it keeps its state and is tried again later.
                link?.NotificationError = Truncate(result.Error);
            }
        }

        if (kind == AlertNotificationKind.Resolved && cancellationToken.IsCancellationRequested && results.Any(r => r.Result.Stopped))
        {
            // A resolve the stop cut short can't be resumed once the series is saved as OK: drop it, so the next leader
            // sends the resolve again (a repeat for the channels that got it, not a miss for the others).
            cancellationToken.ThrowIfCancellationRequested();
        }

        rule.NotificationError = DescribeErrors(rule);
        var (outcome, error) = AlertNotifications.Summarize(results);
        var historyKind = kind == AlertNotificationKind.Resolved ? AlertHistoryKind.Resolved
            : reminder ? AlertHistoryKind.Reminder : AlertHistoryKind.Fired;
        entries.Add(Entry(rule, series.Group, now, historyKind, value, outcome, error));
        return outcome == AlertDelivery.Sent;
    }

    private static AlertHistoryEntry Entry(
        AlertRule rule, AlertGroupState? group, DateTimeOffset at, AlertHistoryKind kind, double? value, AlertDelivery delivery, string? detail) =>
        new()
        {
            RuleId = rule.Id,
            At = at,
            Kind = kind,
            Value = value,
            Delivery = delivery,
            Detail = Truncate(detail),
            GroupId = group?.Id,
            GroupName = group?.Name,
        };

    private static string? Truncate(string? text) =>
        text is { Length: > AlertRule.MaxErrorLength } ? text[..AlertRule.MaxErrorLength] : text;

    [LoggerMessage(LogLevel.Warning, "Alert rule {RuleId} returned more than {Cap} groups; only the first {Cap} are evaluated (Alerts:MaxGroupsPerRule)")]
    private partial void LogCapped(int ruleId, int cap);

    /// <summary>
    /// What one series is: the rule itself (its links hold the per-channel delivery) or one of its groups (per-channel
    /// delivery kept with the group, matched to the rule's links by revision, so a channel added again or pointed
    /// somewhere new starts afresh for every group).
    /// </summary>
    private sealed record Series(IAlertSeriesState State, IReadOnlyList<IChannelDelivery> Deliveries, AlertGroupState? Group)
    {
        public static Series Of(AlertRule rule) => new(rule, rule.ChannelStates, null);

        public static Series Of(AlertRule rule, AlertGroupState group)
        {
            group.Channels =
            [
                .. rule.ChannelStates.OrderBy(l => l.ChannelId).Select(l =>
                    group.Channels.FirstOrDefault(c => c.ChannelId == l.ChannelId && c.Revision == l.Revision)
                    ?? new AlertGroupChannel { ChannelId = l.ChannelId, Revision = l.Revision }),
            ];
            return new(group, group.Channels, group);
        }
    }
}
