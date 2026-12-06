using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TellTail.Alerts.Webhooks;
using TellTail.Data.Alerts;

namespace TellTail.Alerts.Paging;

/// <summary>
/// Opsgenie channels: the Alert API (<see cref="DefaultUrl"/>, <see cref="EuUrl"/> or another base URL) with the
/// channel's API key (<c>Authorization: GenieKey …</c>). Firing (reminders too) creates an alert with the rule's (or
/// group's) <see cref="AlertDedupKey"/> as its alias, which Opsgenie deduplicates into the open alert; resolving closes the
/// alert by that alias. A test creates an alert and closes it at once.
/// </summary>
public sealed class OpsgenieNotifier(AlertHttpSender http) : IAlertNotifier
{
    public const string DefaultUrl = "https://api.opsgenie.com";
    public const string EuUrl = "https://api.eu.opsgenie.com";

    /// <summary>Priorities Opsgenie takes; P3 (Opsgenie's own default) is the default.</summary>
    public static readonly string[] Priorities = ["P3", "P1", "P2", "P4", "P5"];

    // Opsgenie's limits.
    public const int MaxMessageLength = 130;
    public const int MaxDescriptionLength = 15000;
    public const int MaxDetailsLength = 8000;

    public ChannelKind Kind => ChannelKind.Opsgenie;

    public async Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, DeliveryGate? gate, CancellationToken cancellationToken)
    {
        var alias = AlertDedupKey.For(message.Notification);
        var attempts = message.Notification.AttemptsFor(channel, http.MaxAttempts);
        var root = (string.IsNullOrEmpty(channel.Url) ? DefaultUrl : channel.Url).TrimEnd('/');
        void Authorize(HttpRequestMessage request) => request.Headers.TryAddWithoutValidation("Authorization", $"GenieKey {channel.Token}");

        if (message.Kind == AlertNotificationKind.Resolved)
        {
            return await http.PostJsonAsync(channel.Name, CloseUrl(root, alias), Close(message), Authorize, gate, cancellationToken, attempts, AlertHttpSender.PayloadTooLarge);
        }

        var result = await http.PostJsonAsync(
            channel.Name, $"{root}/v2/alerts", JsonSerializer.SerializeToUtf8Bytes(Payload(message, channel, alias)), Authorize, gate, cancellationToken, attempts, AlertHttpSender.PayloadTooLarge);
        if (message.Kind != AlertNotificationKind.Test || !result.Delivered)
        {
            return result;
        }

        // A test closes the alert it opened.
        var closed = await http.PostJsonAsync(channel.Name, CloseUrl(root, alias), Close(message), Authorize, gate, cancellationToken, attempts, AlertHttpSender.PayloadTooLarge);
        return closed with { Attempts = result.Attempts + closed.Attempts };
    }

    public static string CloseUrl(string root, string alias) => $"{root}/v2/alerts/{Uri.EscapeDataString(alias)}/close?identifierType=alias";

    /// <summary>The create request: the rendered title (<c>message</c>) and body (<c>description</c>), the details as text.</summary>
    public static JsonObject Payload(AlertMessage m, NotificationChannel channel, string alias)
    {
        var n = m.Notification;
        var details = new List<(string Key, string Value)>
        {
            ("status", m.Status),
            ("rule", n.Rule.Title),
            ("ruleId", n.Rule.Id.ToString(CultureInfo.InvariantCulture)),
            ("condition", m.Condition),
        };
        if (m.Value is { } value)
        {
            details.Add(("value", value));
        }

        if (n.Group is { } group)
        {
            details.Add(("group", group.Name));
            details.Add(("groupId", group.Id));
        }

        if (m.FiringSince is { } since && m.Kind != AlertNotificationKind.Test)
        {
            details.Add(("firingSince", since));
        }

        if (m.Link is { } link)
        {
            details.Add(("link", link));
        }

        var title = AlertTemplate.Render(channel.TitleTemplate ?? AlertTemplate.DefaultPagingTitle, m);
        return new JsonObject
        {
            ["message"] = AlertTemplate.Truncate(title.Length > 0 ? title : m.Summary, MaxMessageLength),
            ["alias"] = alias,
            ["description"] = AlertTemplate.Truncate(AlertTemplate.Render(channel.BodyTemplate ?? AlertTemplate.DefaultBody, m), MaxDescriptionLength),
            ["priority"] = string.IsNullOrEmpty(channel.Severity) ? Priorities[0] : channel.Severity,
            ["source"] = "TellTail",
            ["entity"] = AlertTemplate.Truncate(m.Title, 512),
            ["details"] = Details(details),
        };
    }

    /// <summary>
    /// The details within Opsgenie's limit on all of them together (keys and values, <see cref="MaxDetailsLength"/>):
    /// the longest value is cut until they fit.
    /// </summary>
    public static JsonObject Details(List<(string Key, string Value)> details)
    {
        var excess = details.Sum(d => d.Key.Length + d.Value.Length) - MaxDetailsLength;
        while (excess > 0)
        {
            var longest = details.Select((d, i) => (d.Value.Length, i)).Max().i;
            var (key, text) = details[longest];
            var cut = AlertTemplate.Truncate(text, Math.Max(1, text.Length - excess));
            excess -= text.Length - cut.Length;
            details[longest] = (key, cut);
            if (cut.Length <= 1)
            {
                break;
            }
        }

        var json = new JsonObject();
        foreach (var (key, text) in details)
        {
            json[key] = text;
        }

        return json;
    }

    private static byte[] Close(AlertMessage m) => JsonSerializer.SerializeToUtf8Bytes(new JsonObject
    {
        ["source"] = "TellTail",
        ["note"] = AlertTemplate.Truncate(m.Summary, 1000),
    });
}
