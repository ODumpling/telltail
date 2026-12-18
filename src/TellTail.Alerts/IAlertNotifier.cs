using Microsoft.Extensions.Options;
using TellTail.Data.Alerts;
using TellTail.Query;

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
    /// A resolve's check once <see cref="Gate"/> stopped it because the rule reads through another scope now
    /// (<see cref="AlertDeliveryGate.ScopeChanged"/>): it is then sent as <see cref="Bare"/>, so the receiver can still
    /// close what it was told. Null: not sent.
    /// </summary>
    public Func<NotificationChannel, DeliveryGate>? BareGate { get; init; }

    /// <summary>This notification without anything the rule read: the rule, the group and since when it fired, as told before.</summary>
    public AlertNotification Bare => this with { Value = null, Band = null, Reason = null, Gate = BareGate, BareGate = null };

    /// <summary>
    /// Channels (by id) this notification is tried once for, without retries: ones that already failed for another group
    /// in the same evaluation, so a resolve to them costs at most one attempt.
    /// </summary>
    public IReadOnlySet<int>? SingleAttempt { get; init; }

    /// <summary>Attempts already made to the channel it goes to, as a notification this one replaces (<see cref="Bare"/>): they count towards its own.</summary>
    public int AttemptsMade { get; init; }

    /// <summary>Channels (by id) it isn't sent to: each fails with <see cref="AlertReads.ChannelWithheld"/> (<see cref="AlertReads.WithheldAsync"/>).</summary>
    public IReadOnlySet<int>? Withheld { get; init; }

    /// <summary>
    /// Channels (by id) told another firing start than <see cref="FiringSince"/>: ones that still show an earlier firing
    /// of the group (kept across a re-fire within their suppression), or whose resolve of one is still due.
    /// </summary>
    public IReadOnlyDictionary<int, DateTimeOffset>? ChannelFiringSince { get; init; }

    /// <summary>The computed fields the rule's query and signals may use, for the message's value name and link (none if null).</summary>
    public ComputedFields? Computed { get; init; }

    /// <summary>
    /// An anomaly rule's expected value and band for the series at <see cref="At"/>; null for a threshold rule, a test, or a
    /// series still learning.
    /// </summary>
    public Anomaly.AnomalyBand? Band { get; init; }

    /// <summary>
    /// A resolve that isn't a recovery: why the series resolved (an anomaly series left without a baseline to judge it
    /// by, or whose baseline learned the level it fired on as normal; a rule that reads something else now), as its history
    /// entry says. Null otherwise.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// An error-group rule's firing: the groups it found new or regressed (at most <see cref="ErrorGroupAlerts.MaxListed"/>;
    /// <see cref="Value"/> counts them all). Null for every other notification.
    /// </summary>
    public IReadOnlyList<AlertErrorGroup>? ErrorGroups { get; init; }

    /// <summary>
    /// The attempts to make for <paramref name="channel"/>: what is left of <paramref name="configured"/>
    /// (<see cref="AttemptsMade"/>), or 1 (<see cref="SingleAttempt"/>); at least 1.
    /// </summary>
    public int AttemptsFor(NotificationChannel channel, int configured) =>
        SingleAttempt?.Contains(channel.Id) == true ? 1 : Math.Max(1, configured - AttemptsMade);
}

/// <summary>The outcome of one delivery.</summary>
/// <param name="Error">Why it failed; null when delivered.</param>
/// <param name="Stopped">
/// Not (or no longer) attempted because it isn't wanted any more (see <see cref="AlertNotification.Gate"/>) or the
/// server is stopping: says nothing about the channel.
/// </param>
/// <param name="Rejected">
/// The receiver refused this notification itself (HTTP 400, 413 or 422, only 413 for the paging and issue kinds; a
/// plugin error saying it is too large): a failure of this payload, not of the channel, so a grouped rule's other groups
/// still try the channel. Every other failure (any other status, a network error or timeout, every SMTP failure, any
/// other plugin error) is the channel's.
/// </param>
/// <param name="NothingSent">
/// Delivered without sending anything: the channel doesn't take this notification (an issue channel's reminder or
/// resolve). Counts neither as sent nor as failed in the history.
/// </param>
/// <param name="Unanswered">
/// Failed, but it may have arrived all the same: it had been written to the connection in full when the answer failed to come
/// (<see cref="Email.EmailNotifier.SendMessageAsync"/> only, which then doesn't send it again).
/// </param>
public sealed record DeliveryResult(
    int Attempts, string? Error, bool Stopped = false, bool Rejected = false, bool NothingSent = false, bool Unanswered = false)
{
    public bool Delivered => Error is null;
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

        var url = options.Value.PublicUrl;
        var message = AlertMessage.From(notification, url);
        var shown = notification.ChannelFiringSince?.Values.Distinct()
            .ToDictionary(s => s, s => AlertMessage.From(notification with { FiringSince = s }, url));
        return await Task.WhenAll(ordered.Select(async c => (c, notification.Withheld?.Contains(c.Id) == true
            ? new DeliveryResult(0, AlertReads.ChannelWithheld)
            : await SendToAsync(c))));

        async Task<DeliveryResult> SendToAsync(NotificationChannel channel)
        {
            var rescoped = false;
            var gate = notification.Gate?.Invoke(channel);
            var result = await SendAsync(MessageFor(channel), channel, gate is null ? null : CheckAsync, cancellationToken);
            if (!rescoped || notification.BareGate is null || cancellationToken.IsCancellationRequested)
            {
                return result;
            }

            var bare = notification.Bare with { FiringSince = ShownSince(channel) ?? notification.FiringSince, AttemptsMade = result.Attempts };
            var closed = await SendAsync(AlertMessage.From(bare, url), channel, bare.Gate?.Invoke(channel), cancellationToken);
            return closed with { Attempts = result.Attempts + closed.Attempts };

            async Task<string?> CheckAsync(CancellationToken ct)
            {
                var stop = await gate(ct);
                rescoped = stop == AlertDeliveryGate.ScopeChanged;
                return stop;
            }
        }

        AlertMessage MessageFor(NotificationChannel channel) => ShownSince(channel) is { } since ? shown![since] : message;

        DateTimeOffset? ShownSince(NotificationChannel channel) =>
            notification.ChannelFiringSince is { } starts && starts.TryGetValue(channel.Id, out var since) ? since : null;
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

        if (NotificationChannelService.MissingSecret(channel) is { } missing)
        {
            // Imported from a template, which never carries secrets: nothing to send to until an Editor enters it.
            return new DeliveryResult(0, $"Not sent: the channel has no {(missing == "url" ? "URL" : missing)} yet. An Editor enters it under Alerts → Channels.");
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
