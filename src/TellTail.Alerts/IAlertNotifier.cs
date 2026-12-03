using TellTail.Data.Alerts;

namespace TellTail.Alerts;

/// <summary>What a notification is about.</summary>
public enum AlertNotificationKind
{
    Firing,
    Resolved,
    Test,
}

/// <summary>One notification for a rule.</summary>
/// <param name="Value">The evaluated value (null for a test, or an aggregate without a value).</param>
/// <param name="Reminder">A repeat notification for a rule that is still firing.</param>
public sealed record AlertNotification(
    AlertNotificationKind Kind, AlertRule Rule, double? Value, DateTimeOffset At, DateTimeOffset? FiringSince, bool Reminder = false);

/// <summary>The outcome of one notifier's delivery.</summary>
/// <param name="Error">Why it failed; null when delivered.</param>
public sealed record NotifierResult(string Notifier, int Attempts, string? Error)
{
    public bool Delivered => Error is null;
}

/// <summary>A way to deliver alert notifications (webhook, ...). Registered as a singleton; one call per notification.</summary>
public interface IAlertNotifier
{
    /// <summary>Short name for history and errors, e.g. <c>Webhook</c>.</summary>
    string Name { get; }

    /// <summary>Whether the rule has this notifier set up.</summary>
    bool IsConfigured(AlertRule rule);

    /// <summary>Delivers (retrying as it sees fit); failures are returned, not thrown.</summary>
    Task<NotifierResult> SendAsync(AlertNotification notification, CancellationToken cancellationToken);
}

/// <summary>Sends a notification through every notifier the rule has set up.</summary>
public sealed class AlertNotifications(IEnumerable<IAlertNotifier> notifiers)
{
    private readonly IAlertNotifier[] _notifiers = [.. notifiers];

    public bool AnyConfigured(AlertRule rule) => _notifiers.Any(n => n.IsConfigured(rule));

    /// <summary>
    /// <see cref="AlertDelivery.None"/> if nothing is set up, <see cref="AlertDelivery.Sent"/> if at least one notifier
    /// delivered, else <see cref="AlertDelivery.Failed"/>; <c>Error</c> joins the failures.
    /// </summary>
    public async Task<(AlertDelivery Delivery, string? Error)> SendAsync(AlertNotification notification, CancellationToken cancellationToken)
    {
        var configured = _notifiers.Where(n => n.IsConfigured(notification.Rule)).ToArray();
        if (configured.Length == 0)
        {
            return (AlertDelivery.None, null);
        }

        var results = await Task.WhenAll(configured.Select(n => n.SendAsync(notification, cancellationToken)));
        var errors = results.Where(r => !r.Delivered).Select(r => $"{r.Notifier}: {r.Error}").ToArray();
        var error = errors.Length == 0 ? null : string.Join("; ", errors);
        return (results.Any(r => r.Delivered) ? AlertDelivery.Sent : AlertDelivery.Failed, error);
    }
}
