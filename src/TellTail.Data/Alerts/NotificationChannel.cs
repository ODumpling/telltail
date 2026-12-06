namespace TellTail.Data.Alerts;

/// <summary>How a channel delivers.</summary>
public enum ChannelKind
{
    /// <summary>JSON POST to any http(s) URL, optionally HMAC-signed.</summary>
    Webhook,

    /// <summary>Email through the server's SMTP settings (<c>Alerts:Email:*</c>).</summary>
    Email,

    /// <summary>Slack incoming webhook.</summary>
    Slack,

    /// <summary>Microsoft Teams incoming webhook (or workflow webhook).</summary>
    Teams,

    /// <summary>A plugin instance with the <c>notifier</c> capability (<see cref="NotificationChannel.PluginInstanceId"/>).</summary>
    Plugin,
}

/// <summary>
/// A notification destination, set up once and shared by any number of rules. Which settings apply depends on
/// <see cref="Kind"/>: <see cref="Url"/> (webhook, Slack, Teams), <see cref="Secret"/> (webhook),
/// <see cref="Recipients"/> (email), <see cref="PluginInstanceId"/> (plugin). The URL and secret often carry credentials: only Editors see them.
/// </summary>
public sealed class NotificationChannel
{
    public const int MaxNameLength = 200;
    public const int MaxUrlLength = 2000;
    public const int MaxSecretLength = 200;
    public const int MaxRecipientsLength = 2000;

    public int Id { get; set; }

    public required string Name { get; set; }

    public ChannelKind Kind { get; set; }

    public string? Url { get; set; }

    /// <summary>Webhook only: deliveries carry an HMAC-SHA256 signature made with it.</summary>
    public string? Secret { get; set; }

    /// <summary>Email only: addresses, comma-separated.</summary>
    public string? Recipients { get; set; }

    /// <summary>Plugin only: the plugin instance that delivers (a notifier); an instance in use can't be deleted.</summary>
    public int? PluginInstanceId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Rules that notify this channel (a channel in use can't be deleted).</summary>
    public List<AlertRule> Rules { get; set; } = [];
}
