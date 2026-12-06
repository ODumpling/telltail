using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TellTail.Alerts.Webhooks;
using TellTail.Data.Alerts;

namespace TellTail.Alerts.Paging;

/// <summary>
/// PagerDuty channels: Events API v2 (<see cref="DefaultUrl"/>, or the channel's URL for another region or a compatible
/// receiver) with the channel's routing key. Firing (reminders too) sends <c>trigger</c> and resolving sends
/// <c>resolve</c>, both with the rule's (or group's) <see cref="AlertDedupKey"/>, so PagerDuty keeps one alert open per
/// rule or group and a reminder updates it rather than opening another. A test triggers an alert and resolves it at once.
/// </summary>
public sealed class PagerDutyNotifier(AlertHttpSender http) : IAlertNotifier
{
    public const string DefaultUrl = "https://events.pagerduty.com/v2/enqueue";

    /// <summary>Severities PagerDuty takes; the first is the default.</summary>
    public static readonly string[] Severities = ["error", "critical", "warning", "info"];

    /// <summary>PagerDuty's limit on <c>payload.summary</c>.</summary>
    public const int MaxSummaryLength = 1024;

    public ChannelKind Kind => ChannelKind.PagerDuty;

    public async Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, DeliveryGate? gate, CancellationToken cancellationToken)
    {
        var dedupKey = AlertDedupKey.For(message.Notification);
        var attempts = message.Notification.AttemptsFor(channel, http.MaxAttempts);
        var url = string.IsNullOrEmpty(channel.Url) ? DefaultUrl : channel.Url;
        var action = message.Kind == AlertNotificationKind.Resolved ? "resolve" : "trigger";
        var result = await http.PostJsonAsync(
            channel.Name, url, JsonSerializer.SerializeToUtf8Bytes(Payload(message, channel, dedupKey, action)), null, gate, cancellationToken, attempts, AlertHttpSender.PayloadTooLarge);
        if (message.Kind != AlertNotificationKind.Test || !result.Delivered)
        {
            return result;
        }

        // A test closes the alert it opened.
        var resolved = await http.PostJsonAsync(
            channel.Name, url, JsonSerializer.SerializeToUtf8Bytes(Payload(message, channel, dedupKey, "resolve")), null, gate, cancellationToken, attempts, AlertHttpSender.PayloadTooLarge);
        return resolved with { Attempts = result.Attempts + resolved.Attempts };
    }

    /// <summary>The event: a <c>resolve</c> carries only the key; a <c>trigger</c> the rendered title and body and the details.</summary>
    public static JsonObject Payload(AlertMessage m, NotificationChannel channel, string dedupKey, string action)
    {
        var body = new JsonObject
        {
            ["routing_key"] = channel.Token ?? "",
            ["event_action"] = action,
            ["dedup_key"] = dedupKey,
        };
        if (action == "resolve")
        {
            return body;
        }

        var n = m.Notification;
        var details = new JsonObject
        {
            ["body"] = AlertTemplate.Render(channel.BodyTemplate ?? AlertTemplate.DefaultBody, m),
            ["status"] = m.Status,
            ["rule"] = n.Rule.Title,
            ["ruleId"] = n.Rule.Id,
            ["condition"] = m.Condition,
            ["query"] = m.Query,
        };
        if (m.Value is { } value)
        {
            details["value"] = value;
        }

        if (n.Group is { } group)
        {
            details["group"] = group.Name;
            details["groupId"] = group.Id;
        }

        if (m.FiringSince is { } since && m.Kind != AlertNotificationKind.Test)
        {
            details["firingSince"] = since;
        }

        if (m.Signals is { } signals)
        {
            details["signals"] = signals;
        }

        var payload = new JsonObject
        {
            ["summary"] = AlertTemplate.Truncate(Title(m, channel), MaxSummaryLength),
            ["source"] = "TellTail",
            ["severity"] = string.IsNullOrEmpty(channel.Severity) ? Severities[0] : channel.Severity,
            ["timestamp"] = n.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            ["class"] = n.Rule.Title,
            ["custom_details"] = details,
        };
        if (n.Group is { } g)
        {
            payload["group"] = g.Name;
        }

        body["payload"] = payload;
        body["client"] = "TellTail";
        if (m.Link is { } link)
        {
            body["client_url"] = link;
            body["links"] = new JsonArray { new JsonObject { ["href"] = link, ["text"] = "Open events" } };
        }

        return body;
    }

    private static string Title(AlertMessage m, NotificationChannel channel) =>
        AlertTemplate.Render(channel.TitleTemplate ?? AlertTemplate.DefaultPagingTitle, m) is { Length: > 0 } title ? title : m.Summary;
}
