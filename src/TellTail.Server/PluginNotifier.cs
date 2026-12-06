using System.Text.Json;
using Microsoft.Extensions.Options;
using TellTail.Alerts;
using TellTail.Alerts.Webhooks;
using TellTail.Data.Alerts;

namespace TellTail.Server;

/// <summary>
/// Plugin channels: a <c>notify</c> request to the channel's plugin instance (on this node) with the built-in webhook's
/// JSON body as <c>message</c>, byte for byte. Attempts are retried like webhooks (<c>Alerts:Webhook:MaxAttempts</c>,
/// <c>RetryDelay</c>; each bounded by <c>Plugins:RequestTimeout</c>): a plugin that isn't running, doesn't answer or
/// errs with <c>retry</c> true (the default) is tried again, whatever its <c>tooLarge</c>. A failure whose last error has
/// <c>tooLarge</c> true refuses this notification (<see cref="DeliveryResult.Rejected"/>: a grouped rule's other groups
/// still try the channel); any other failure, <c>retry</c> false included, is taken as the channel's (it may be the
/// plugin's configuration, such as an expired token, which every notification would hit).
/// </summary>
public sealed partial class PluginNotifier(
    PluginSupervisor plugins, IOptions<AlertOptions> options, TimeProvider time, ILogger<PluginNotifier> logger) : IAlertNotifier
{
    public ChannelKind Kind => ChannelKind.Plugin;

    public async Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, DeliveryGate? gate, CancellationToken cancellationToken)
    {
        if (channel.PluginInstanceId is not { } instanceId)
        {
            return new DeliveryResult(0, "The channel has no plugin instance.");
        }

        var body = WebhookNotifier.Body(message);
        var delivery = Guid.CreateVersion7().ToString();
        var kind = message.Kind.ToString().ToLowerInvariant();
        var webhook = options.Value.Webhook;

        // Whether the last attempt's error said the notification is too large.
        var tooLarge = false;
        var result = await DeliveryRetry.RunAsync(
            message.Notification.AttemptsFor(channel, webhook.MaxAttempts),
            webhook.RetryDelay,
            time,
            async ct =>
            {
                (var error, var retry, tooLarge) = await plugins.NotifyAsync(instanceId, writer => Write(writer, kind, delivery, channel, body), ct);
                return (error, retry);
            },
            (attempt, error) => LogAttemptFailed(channel.Name, attempt, error),
            gate,
            cancellationToken);
        return tooLarge && result is { Delivered: false, Stopped: false } ? result with { Rejected = true } : result;
    }

    private void Write(Utf8JsonWriter writer, string kind, string delivery, NotificationChannel channel, byte[] body)
    {
        writer.WriteStartObject();
        writer.WriteString("kind", kind);
        writer.WriteString("delivery", delivery);
        writer.WriteNumber("timestamp", time.GetUtcNow().ToUnixTimeSeconds());
        writer.WriteStartObject("channel");
        writer.WriteNumber("id", channel.Id);
        writer.WriteString("name", channel.Name);
        writer.WriteEndObject();
        writer.WritePropertyName("message");
        writer.WriteRawValue(body, skipInputValidation: true);
        writer.WriteEndObject();
    }

    [LoggerMessage(LogLevel.Warning, "Alert notification to plugin channel {Channel}, attempt {Attempt} failed: {Error}")]
    private partial void LogAttemptFailed(string channel, int attempt, string error);
}
