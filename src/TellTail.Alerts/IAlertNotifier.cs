using Microsoft.Extensions.Options;
using TellTail.Data.Alerts;

namespace TellTail.Alerts;

/// <summary>What a notification is about.</summary>
public enum AlertNotificationKind
{
    Firing,
    Resolved,
    Test,
}

/// <summary>One notification for a rule; it goes to every channel in <c>Rule.Channels</c>.</summary>
/// <param name="Value">The evaluated value (null for a test, or an aggregate without a value).</param>
/// <param name="Reminder">A repeat notification for a rule that is still firing.</param>
public sealed record AlertNotification(
    AlertNotificationKind Kind, AlertRule Rule, double? Value, DateTimeOffset At, DateTimeOffset? FiringSince, bool Reminder = false);

/// <summary>The outcome of one delivery.</summary>
/// <param name="Error">Why it failed; null when delivered.</param>
public sealed record DeliveryResult(int Attempts, string? Error)
{
    public bool Delivered => Error is null;
}

/// <summary>Delivers to one kind of channel (webhook, email, ...). Registered as a singleton; one call per channel and notification.</summary>
public interface IAlertNotifier
{
    ChannelKind Kind { get; }

    /// <summary>Delivers (retrying as it sees fit); failures are returned, not thrown.</summary>
    Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, CancellationToken cancellationToken);
}

/// <summary>Sends a notification to every channel of its rule.</summary>
public sealed class AlertNotifications(IEnumerable<IAlertNotifier> notifiers, IOptions<AlertOptions> options)
{
    private readonly Dictionary<ChannelKind, IAlertNotifier> _notifiers = notifiers.ToDictionary(n => n.Kind);

    public static bool AnyConfigured(AlertRule rule) => rule.Channels.Count > 0;

    /// <summary>
    /// <see cref="AlertDelivery.None"/> if the rule has no channels, <see cref="AlertDelivery.Sent"/> if at least one
    /// channel got it, else <see cref="AlertDelivery.Failed"/>; <c>Error</c> joins the failures (<c>channel: error</c>).
    /// </summary>
    public async Task<(AlertDelivery Delivery, string? Error)> SendAsync(AlertNotification notification, CancellationToken cancellationToken)
    {
        var channels = notification.Rule.Channels.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id).ToArray();
        if (channels.Length == 0)
        {
            return (AlertDelivery.None, null);
        }

        var message = AlertMessage.From(notification, options.Value.PublicUrl);
        var results = await Task.WhenAll(channels.Select(async c => (Channel: c, Result: await SendAsync(message, c, cancellationToken))));
        var errors = results.Where(r => !r.Result.Delivered).Select(r => $"{r.Channel.Name}: {r.Result.Error}").ToArray();
        var error = errors.Length == 0 ? null : string.Join("; ", errors);
        return (results.Any(r => r.Result.Delivered) ? AlertDelivery.Sent : AlertDelivery.Failed, error);
    }

    private Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, CancellationToken cancellationToken) =>
        _notifiers.TryGetValue(channel.Kind, out var notifier)
            ? notifier.SendAsync(message, channel, cancellationToken)
            : Task.FromResult(new DeliveryResult(0, $"No notifier for {channel.Kind} channels."));
}
