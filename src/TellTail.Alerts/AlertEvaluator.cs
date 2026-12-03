using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Data.Alerts;
using TellTail.Query;

namespace TellTail.Alerts;

/// <summary>
/// Evaluates one rule at a given time and sends what that calls for, updating the rule's state in place and
/// returning the history entries to record. Notification rules:
/// <list type="bullet">
/// <item>OK → firing: a firing notification, unless muted or within <see cref="AlertRule.SuppressFor"/> of the last
/// one (then it waits until the window passes, if still firing).</item>
/// <item>Still firing: a firing notification that failed, was muted or suppressed is sent once it can be; one
/// that was delivered is repeated as a reminder each time <see cref="AlertRule.SuppressFor"/> passes (never if zero).</item>
/// <item>Firing → OK: a resolve notification, only if the firing was notified (and not muted).</item>
/// </list>
/// A failed evaluation (including a query that runs past <c>Query:AlertTimeout</c>) keeps the status and records an
/// error once until it succeeds again.
/// </summary>
public sealed class AlertEvaluator(IEventQuery events, AlertNotifications notifications, IOptions<QueryLimitOptions> limits)
{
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
        var met = value is { } v && AlertCondition.IsMet(rule.Operator, v, rule.Threshold);
        if (met && rule.Status != AlertStatus.Firing)
        {
            rule.Status = AlertStatus.Firing;
            rule.FiringSince = now;
            rule.FiringNotified = false;
            var blocked = rule.Muted ? AlertDelivery.Muted : Suppressed(rule, now) ? AlertDelivery.Suppressed : (AlertDelivery?)null;
            entries.Add(blocked is { } reason
                ? Entry(rule, now, AlertHistoryKind.Fired, value, reason, null)
                : await NotifyFiringAsync(rule, now, value, reminder: false, cancellationToken));
        }
        else if (met)
        {
            if (rule.Muted || !AlertNotifications.AnyConfigured(rule))
            {
                return entries;
            }

            if (!rule.FiringNotified && !Suppressed(rule, now))
            {
                entries.Add(await NotifyFiringAsync(rule, now, value, reminder: false, cancellationToken));
            }
            else if (rule.FiringNotified && rule.SuppressFor > TimeSpan.Zero && !Suppressed(rule, now))
            {
                entries.Add(await NotifyFiringAsync(rule, now, value, reminder: true, cancellationToken));
            }
        }
        else if (rule.Status == AlertStatus.Firing)
        {
            var notified = rule.FiringNotified;
            var firingSince = rule.FiringSince;
            rule.Status = AlertStatus.Ok;
            rule.FiringSince = null;
            rule.FiringNotified = false;
            if (!notified)
            {
                entries.Add(Entry(rule, now, AlertHistoryKind.Resolved, value, AlertDelivery.None, null));
            }
            else if (rule.Muted)
            {
                entries.Add(Entry(rule, now, AlertHistoryKind.Resolved, value, AlertDelivery.Muted, null));
            }
            else
            {
                var (delivery, error) = await notifications.SendAsync(
                    new AlertNotification(AlertNotificationKind.Resolved, rule, value, now, firingSince), cancellationToken);
                rule.NotificationError = Truncate(error);
                entries.Add(Entry(rule, now, AlertHistoryKind.Resolved, value, delivery, error));
            }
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

    private async Task<double?> ValueAsync(AlertRule rule, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var query = AlertQuery.Parse(rule.Query);
        var result = await QueryTimeout.RunAsync(
            limits.Value.AlertTimeout,
            ct => events.AggregateAsync(new EventAggregation { Query = query, From = now - rule.Window, To = now, Limit = 1 }, ct),
            cancellationToken);
        return result.Rows.Count == 0 || result.Rows[0][^1] is not { } cell ? null : Convert.ToDouble(cell, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool Suppressed(AlertRule rule, DateTimeOffset now) =>
        rule.LastNotifiedAt is { } last && rule.SuppressFor > TimeSpan.Zero && now - last < rule.SuppressFor;

    private async Task<AlertHistoryEntry> NotifyFiringAsync(
        AlertRule rule, DateTimeOffset now, double? value, bool reminder, CancellationToken cancellationToken)
    {
        var (delivery, error) = await notifications.SendAsync(
            new AlertNotification(AlertNotificationKind.Firing, rule, value, now, rule.FiringSince, reminder), cancellationToken);
        if (delivery == AlertDelivery.Sent)
        {
            rule.FiringNotified = true;
            rule.LastNotifiedAt = now;
        }

        rule.NotificationError = Truncate(error);
        return Entry(rule, now, reminder ? AlertHistoryKind.Reminder : AlertHistoryKind.Fired, value, delivery, error);
    }

    private static AlertHistoryEntry Entry(
        AlertRule rule, DateTimeOffset at, AlertHistoryKind kind, double? value, AlertDelivery delivery, string? detail) =>
        new() { RuleId = rule.Id, At = at, Kind = kind, Value = value, Delivery = delivery, Detail = Truncate(detail) };

    private static string? Truncate(string? text) =>
        text is { Length: > AlertRule.MaxErrorLength } ? text[..AlertRule.MaxErrorLength] : text;
}
