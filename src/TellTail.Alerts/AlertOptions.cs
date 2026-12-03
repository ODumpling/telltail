namespace TellTail.Alerts;

/// <summary>Alert scheduler and notifier settings (<c>Alerts:*</c>).</summary>
public sealed class AlertOptions
{
    public const string SectionName = "Alerts";

    /// <summary>Runs the scheduler. Off: rules are kept but never evaluated (tests evaluate them explicitly).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the scheduler looks for rules that are due.</summary>
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Most rules evaluated at once.</summary>
    public int MaxConcurrency { get; set; } = 4;

    public WebhookOptions Webhook { get; set; } = new();
}

/// <summary>
/// Webhook delivery and which addresses webhooks may reach (<c>Alerts:Webhook:*</c>). The server makes these requests,
/// so by default they can't reach link-local addresses (cloud metadata services), loopback or other special ranges;
/// private networks are allowed, since a self-hosted server usually notifies something on its own network.
/// </summary>
public sealed class WebhookOptions
{
    /// <summary>Per attempt, connect to last byte.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Attempts per notification (network errors, timeouts, 5xx and 429 are retried).</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>Wait before the 2nd attempt; doubles for each later one.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Allow 127.0.0.0/8 and ::1 (e.g. a receiver on the same host).</summary>
    public bool AllowLoopback { get; set; }

    /// <summary>Allow private ranges: 10/8, 172.16/12, 192.168/16, 100.64/10 (CGNAT), fc00::/7.</summary>
    public bool AllowPrivateNetworks { get; set; } = true;

    /// <summary>CIDRs always allowed, even in otherwise blocked ranges (e.g. <c>169.254.10.0/24</c>).</summary>
    public string[]? AllowedNetworks { get; set; }

    /// <summary>CIDRs always blocked, unless also in <see cref="AllowedNetworks"/>.</summary>
    public string[]? DeniedNetworks { get; set; }
}
