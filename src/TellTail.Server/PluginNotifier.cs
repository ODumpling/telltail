using Microsoft.Extensions.Options;
using TellTail.Alerts;
using TellTail.Alerts.Webhooks;
using TellTail.Data.Alerts;

namespace TellTail.Server;

/// <summary>
/// Plugin channels: a <c>notify</c> request to the channel's plugin instance (on this node) with the built-in webhook's
/// JSON body as <c>message</c>, byte for byte. Attempts are retried like webhooks (<c>Alerts:Webhook:MaxAttempts</c>,
/// <c>RetryDelay</c>; each bounded by <c>Plugins:RequestTimeout</c>): a plugin that isn't running, doesn't answer or
/// errs with <c>retry</c> true (the default) is tried again.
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
        return await DeliveryRetry.RunAsync(
            message.Notification.AttemptsFor(channel, webhook.MaxAttempts),
            webhook.RetryDelay,
            time,
            ct => plugins.NotifyAsync(
                instanceId,
                writer =>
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
                },
                ct),
            (attempt, error) => LogAttemptFailed(channel.Name, attempt, error),
            gate,
            cancellationToken);
    }

    [LoggerMessage(LogLevel.Warning, "Alert notification to plugin channel {Channel}, attempt {Attempt} failed: {Error}")]
    private partial void LogAttemptFailed(string channel, int attempt, string error);
}
