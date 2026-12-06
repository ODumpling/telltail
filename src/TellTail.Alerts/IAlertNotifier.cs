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

/// <summary>Asked before a delivery attempt: why to stop (e.g. <c>the rule was muted</c>), or null to go ahead.</summary>
public delegate Task<string?> DeliveryGate(CancellationToken cancellationToken);

/// <summary>One notification for a rule; it goes to the rule's channels (or the ones the sender picks).</summary>
/// <param name="Value">The evaluated value (null for a test, or an aggregate without a value).</param>
/// <param name="Reminder">A repeat notification for a rule that is still firing.</param>
/// <param name="Group">The group of a grouped rule this is about; null for an ungrouped rule (and tests).</param>
public sealed record AlertNotification(
    AlertNotificationKind Kind, AlertRule Rule, double? Value, DateTimeOffset At, DateTimeOffset? FiringSince, bool Reminder = false, AlertGroupKey? Group = null)
{
    /// <summary>Checked before each attempt to each channel (none for tests): stops deliveries that are no longer wanted.</summary>
    public Func<NotificationChannel, DeliveryGate>? Gate { get; init; }

    /// <summary>
    /// Channels (by id) this notification is tried once for, without retries: ones that already failed slowly for another
    /// group in the same evaluation, so a resolve to them costs at most one attempt.
    /// </summary>
    public IReadOnlySet<int>? SingleAttempt { get; init; }

    /// <summary>The attempts to make for <paramref name="channel"/>: <paramref name="configured"/>, or 1 (<see cref="SingleAttempt"/>).</summary>
    public int AttemptsFor(NotificationChannel channel, int configured) => SingleAttempt?.Contains(channel.Id) == true ? 1 : configured;
}

/// <summary>The outcome of one delivery.</summary>
/// <param name="Error">Why it failed; null when delivered.</param>
/// <param name="Stopped">
/// Not (or no longer) attempted because it isn't wanted any more (see <see cref="AlertNotification.Gate"/>) or the
/// server is stopping: says nothing about the channel.
/// </param>
/// <param name="Retryable">
/// The last attempt failed in a way that is retried (a network error, a timeout, HTTP 5xx, 408 or 429, an SMTP 4xx, a
/// plugin asking for it): a failure that may have taken up to a timeout, unlike a rejection answered at once.
/// </param>
public sealed record DeliveryResult(int Attempts, string? Error, bool Stopped = false, bool Retryable = false)
{
    public bool Delivered => Error is null;

    /// <summary>A failure that took time (retried, or of a kind that is): the channel may be down or hanging.</summary>
    public bool Slow => !Delivered && !Stopped && (Attempts > 1 || Retryable);
}

/// <summary>Delivers to one kind of channel (webhook, email, ...). Registered as a singleton; one call per channel and notification.</summary>
public interface IAlertNotifier
{
    ChannelKind Kind { get; }

    /// <summary>
    /// Delivers (retrying as it sees fit, asking <paramref name="gate"/> before each attempt); failures are returned,
    /// not thrown.
    /// </summary>
    Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, DeliveryGate? gate, CancellationToken cancellationToken);
}

/// <summary>Sends notifications to channels, each on its own.</summary>
public sealed class AlertNotifications(IEnumerable<IAlertNotifier> notifiers, IOptions<AlertOptions> options)
{
    /// <summary>What a stopping scheduler reports for a delivery it didn't finish.</summary>
    public const string StoppingError = "Not sent: the alert scheduler stopped.";

    private readonly Dictionary<ChannelKind, IAlertNotifier> _notifiers = notifiers.ToDictionary(n => n.Kind);

    public static bool AnyConfigured(AlertRule rule) => rule.Channels.Count > 0;

    /// <summary>Sends to every channel of the rule; see <see cref="Summarize"/>.</summary>
    public async Task<(AlertDelivery Delivery, string? Error)> SendAsync(AlertNotification notification, CancellationToken cancellationToken) =>
        Summarize(await SendAsync(notification, notification.Rule.Channels, cancellationToken));

    /// <summary>
    /// Sends to each of <paramref name="channels"/> at once; by channel name. Cancellation doesn't throw: a delivery
    /// cut short comes back <see cref="DeliveryResult.Stopped"/>, so the ones that got through are still known.
    /// </summary>
    public async Task<IReadOnlyList<(NotificationChannel Channel, DeliveryResult Result)>> SendAsync(
        AlertNotification notification, IEnumerable<NotificationChannel> channels, CancellationToken cancellationToken)
    {
        var ordered = channels.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id).ToArray();
        if (ordered.Length == 0)
        {
            return [];
        }

        var message = AlertMessage.From(notification, options.Value.PublicUrl);
        return await Task.WhenAll(ordered.Select(async c => (c, await SendAsync(message, c, notification.Gate?.Invoke(c), cancellationToken))));
    }

    /// <summary>
    /// <see cref="AlertDelivery.None"/> if there were no channels, <see cref="AlertDelivery.Sent"/> if at least one
    /// channel got it, else <see cref="AlertDelivery.Failed"/>; <c>Error</c> joins the failures (<c>channel: error</c>).
    /// </summary>
    public static (AlertDelivery Delivery, string? Error) Summarize(IReadOnlyList<(NotificationChannel Channel, DeliveryResult Result)> results)
    {
        if (results.Count == 0)
        {
            return (AlertDelivery.None, null);
        }

        var errors = results.Where(r => !r.Result.Delivered).Select(r => $"{r.Channel.Name}: {r.Result.Error}").ToArray();
        var error = errors.Length == 0 ? null : string.Join("; ", errors);
        return (results.Any(r => r.Result.Delivered) ? AlertDelivery.Sent : AlertDelivery.Failed, error);
    }

    private async Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, DeliveryGate? gate, CancellationToken cancellationToken)
    {
        if (!_notifiers.TryGetValue(channel.Kind, out var notifier))
        {
            return new DeliveryResult(0, $"No notifier for {channel.Kind} channels.");
        }

        try
        {
            return await notifier.SendAsync(message, channel, gate, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new DeliveryResult(0, StoppingError, Stopped: true);
        }
    }
}
