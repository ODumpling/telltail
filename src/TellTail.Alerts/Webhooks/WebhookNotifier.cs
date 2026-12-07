using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TellTail.Data.Alerts;

namespace TellTail.Alerts.Webhooks;

/// <summary>
/// Webhook channels: a JSON POST (see <see cref="Payload"/>) through <see cref="AlertHttpSender"/>. With a secret,
/// signs <c>{timestamp}.{body}</c> with HMAC-SHA256: headers <see cref="TimestampHeader"/> and
/// <see cref="SignatureHeader"/> (<c>sha256=&lt;hex&gt;</c>).
/// </summary>
public sealed class WebhookNotifier(AlertHttpSender http, TimeProvider time) : IAlertNotifier
{
    public const string SignatureHeader = "X-TellTail-Signature";
    public const string TimestampHeader = "X-TellTail-Timestamp";
    public const string EventHeader = "X-TellTail-Event";
    public const string DeliveryHeader = "X-TellTail-Delivery";

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public ChannelKind Kind => ChannelKind.Webhook;

    public Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, DeliveryGate? gate, CancellationToken cancellationToken)
    {
        var body = Body(message);
        var delivery = Guid.CreateVersion7().ToString();
        var kind = message.Kind.ToString().ToLowerInvariant();
        return http.PostJsonAsync(channel.Name, channel.Url ?? "", body, request =>
        {
            request.Headers.Add(EventHeader, kind);
            request.Headers.Add(DeliveryHeader, delivery);
            if (!string.IsNullOrEmpty(channel.Secret))
            {
                var timestamp = time.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
                request.Headers.Add(TimestampHeader, timestamp);
                request.Headers.Add(SignatureHeader, Sign(channel.Secret, timestamp, body));
            }
        }, gate, cancellationToken, message.Notification.AttemptsFor(channel, http.MaxAttempts));
    }

    /// <summary>The request body: <see cref="Payload"/> as UTF-8 JSON (plugin notifiers get exactly these bytes).</summary>
    public static byte[] Body(AlertMessage message) => JsonSerializer.SerializeToUtf8Bytes(Payload(message), Json);

    /// <summary><c>sha256=</c> + lowercase hex HMAC-SHA256 of <c>{timestamp}.{body}</c>.</summary>
    public static string Sign(string secret, string timestamp, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.UTF8.GetBytes(timestamp + ".");
        var message = new byte[prefix.Length + body.Length];
        prefix.CopyTo(message, 0);
        body.CopyTo(message.AsSpan(prefix.Length));
        return "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), message));
    }

    /// <summary>
    /// The JSON body: generic fields plus a one-line <c>text</c> summary for chat-style receivers. <c>group</c> is the
    /// group of a grouped rule (<c>id</c>: stable for its key, so <c>rule.id</c> + <c>group.id</c> identifies what fired;
    /// <c>name</c>; <c>values</c>: key column → value; <c>shortened</c>: the key columns whose value in <c>values</c> was
    /// shortened, as very long values are), null otherwise. <c>rule.anomaly</c> is an anomaly rule's settings (null for a
    /// threshold rule, whose <c>operator</c> and <c>threshold</c> apply); <c>expected</c> what its baseline expected of
    /// the series (<c>value</c>, and the band <c>lower</c> to <c>upper</c>), null for a threshold rule, a test or a series still learning.
    /// For an error-group rule (<c>rule.kind</c> <c>errorGroups</c>, with its <c>service</c> and <c>environment</c>):
    /// <c>errorGroups</c> lists the groups found (<c>fingerprint</c>, <c>title</c>, <c>status</c> <c>new</c> or
    /// <c>regressed</c>, <c>url</c>), at most 50, and <c>errorGroupsFound</c> counts them all; both null otherwise.
    /// </summary>
    public static object Payload(AlertMessage m)
    {
        var n = m.Notification;
        var rule = n.Rule;
        return new
        {
            status = n.Kind.ToString().ToLowerInvariant(),
            reminder = n.Reminder,
            text = m.Summary,
            rule = new
            {
                id = rule.Id,
                title = rule.Title,
                kind = rule.Kind == AlertRuleKind.ErrorGroups ? "errorGroups" : "query",
                query = rule.Query,
                condition = m.Condition,
                signals = rule.Signals.OrderBy(s => s.Id).Select(s => new { id = s.Id, title = s.Title, group = s.Group, filter = s.Filter }),
                service = rule.ErrorGroupService,
                environment = rule.ErrorGroupEnvironment,
                anomaly = rule.Condition == AlertConditionKind.Anomaly
                    ? new
                    {
                        sensitivity = rule.AnomalySensitivity,
                        direction = AlertCondition.Name(rule.AnomalyDirection),
                        minHistory = AlertDuration.Format(rule.AnomalyMinHistory),
                        minDeviation = rule.AnomalyMinDeviation,
                    }
                    : null,
            },
            group = n.Group is { } group ? new { id = group.Id, name = group.Name, values = GroupValues(group), shortened = group.Shortened } : null,
            value = n.Value,
            reason = m.Reason,
            expected = n.Kind != AlertNotificationKind.Test && n.Band is { } band ? new { value = band.Expected, lower = band.Lower, upper = band.Upper } : null,
            @operator = AlertCondition.Symbol(rule.Operator),
            threshold = rule.Threshold,
            window = m.Window,
            firingSince = n.FiringSince,
            at = n.At,
            url = m.Link,
            errorGroups = m.ErrorGroups?.Select(g => new { fingerprint = g.Fingerprint, title = g.Title, status = g.Status, url = g.Link }),
            errorGroupsFound = m.ErrorGroups is null ? (long?)null : m.ErrorGroupsFound,
        };
    }

    private static JsonElement GroupValues(AlertGroupKey group)
    {
        try
        {
            return JsonElement.Parse(group.Values);
        }
        catch (JsonException)
        {
            return JsonElement.Parse("{}");
        }
    }
}
