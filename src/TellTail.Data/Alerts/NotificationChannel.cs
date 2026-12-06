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

    /// <summary>PagerDuty Events API v2: triggers on firing, resolves on resolve, one dedup key per rule (and group).</summary>
    PagerDuty,

    /// <summary>Opsgenie Alert API: creates on firing, closes on resolve, one alias per rule (and group).</summary>
    Opsgenie,

    /// <summary>GitHub (or GitHub Enterprise Server) issues: one issue per firing.</summary>
    GitHub,

    /// <summary>Jira (Cloud or Data Center) issues: one issue per firing.</summary>
    Jira,
}

/// <summary>
/// A notification destination, set up once and shared by any number of rules. Which settings apply depends on
/// <see cref="Kind"/>: <see cref="Url"/> (webhook, Slack, Teams; the API address of the paging and issue kinds),
/// <see cref="Secret"/> (webhook), <see cref="Recipients"/> (email), <see cref="PluginInstanceId"/> (plugin),
/// <see cref="Token"/> and the rest (paging and issue kinds). The URL and secret often carry credentials: only Editors
/// see them; the token is never returned.
/// </summary>
public sealed class NotificationChannel
{
    public const int MaxNameLength = 200;
    public const int MaxUrlLength = 2000;
    public const int MaxSecretLength = 200;
    public const int MaxRecipientsLength = 2000;
    public const int MaxTokenLength = 1000;
    public const int MaxSeverityLength = 16;
    public const int MaxProjectLength = 200;
    public const int MaxIssueTypeLength = 100;
    public const int MaxLabelsLength = 1000;
    public const int MaxUsernameLength = 200;
    public const int MaxTitleTemplateLength = 500;
    public const int MaxBodyTemplateLength = 4000;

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

    /// <summary>
    /// Paging and issue kinds: the credential (PagerDuty routing key, Opsgenie API key, GitHub token, Jira API token or
    /// personal access token). Write-only: never returned by the API.
    /// </summary>
    public string? Token { get; set; }

    /// <summary>PagerDuty severity (<c>critical</c>, <c>error</c>, <c>warning</c>, <c>info</c>) or Opsgenie priority (<c>P1</c>–<c>P5</c>).</summary>
    public string? Severity { get; set; }

    /// <summary>GitHub: the repository (<c>owner/repo</c>); Jira: the project key.</summary>
    public string? Project { get; set; }

    /// <summary>Jira only: the issue type's name.</summary>
    public string? IssueType { get; set; }

    /// <summary>GitHub and Jira: labels for new issues, comma-separated.</summary>
    public string? Labels { get; set; }

    /// <summary>Jira only: the account's email for basic authentication with an API token; null for a bearer token.</summary>
    public string? Username { get; set; }

    /// <summary>Paging and issue kinds: the title template (see <c>AlertTemplate</c>); null for the default.</summary>
    public string? TitleTemplate { get; set; }

    /// <summary>Paging and issue kinds: the body template (see <c>AlertTemplate</c>); null for the default.</summary>
    public string? BodyTemplate { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Rules that notify this channel (a channel in use can't be deleted).</summary>
    public List<AlertRule> Rules { get; set; } = [];
}
