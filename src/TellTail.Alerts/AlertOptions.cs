using TellTail.Core.Net;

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

    /// <summary>Upper bound of <see cref="MaxGroupsPerRule"/>.</summary>
    public const int GroupsPerRuleLimit = 1000;

    /// <summary>
    /// Most groups a grouped rule evaluates (1 to <see cref="GroupsPerRuleLimit"/>): with more, only the ones furthest past
    /// the threshold are, and the rule shows (and records once) that it was capped.
    /// </summary>
    public int MaxGroupsPerRule { get; set; } = 100;

    /// <summary><see cref="MaxGroupsPerRule"/> within its bounds.</summary>
    public int GroupCap => Math.Clamp(MaxGroupsPerRule, 1, GroupsPerRuleLimit);

    /// <summary>
    /// Most groups a grouped rule keeps (state, mute) between evaluations: twice <see cref="GroupCap"/>, so groups that
    /// went quiet can still resolve or stay firing while new ones come in.
    /// </summary>
    public int GroupStoreLimit => GroupCap * 2;

    /// <summary>
    /// The address users reach this server at (e.g. <c>https://logs.example.com</c>); notifications then link to the
    /// Events page filtered by the rule's query. Unset: no link.
    /// </summary>
    public string? PublicUrl { get; set; }

    /// <summary>Outgoing HTTP for webhook, Slack and Teams channels.</summary>
    public WebhookOptions Webhook { get; set; } = new();

    /// <summary>How anomaly rules learn their baselines (<c>Alerts:Anomaly:*</c>).</summary>
    public AnomalyOptions Anomaly { get; set; } = new();

    /// <summary>SMTP for email channels.</summary>
    public EmailOptions Email { get; set; } = new();
}

/// <summary>
/// HTTP delivery (webhook, Slack, Teams) and which addresses it may reach (<c>Alerts:Webhook:*</c>, see
/// <see cref="OutboundAddressPolicy"/>). The server makes these requests, so by default they can't reach link-local
/// addresses (cloud metadata services), loopback or other special ranges; private networks are allowed, since a
/// self-hosted server usually notifies something on its own network.
/// </summary>
public sealed class WebhookOptions : OutboundNetworkOptions
{
    /// <summary>Per attempt, connect to last byte.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Attempts per notification (network errors, timeouts, 5xx and 429 are retried).</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>Wait before the 2nd attempt; doubles for each later one.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// The baseline job (<c>Alerts:Anomaly:*</c>): on the leader, it learns each anomaly rule's baselines from the last
/// <see cref="Lookback"/> of its query's history (no wider than <c>Query:MaxRange</c>), again every
/// <see cref="RefreshInterval"/> and soon after the rule's query, window or signals change.
/// </summary>
public sealed class AnomalyOptions
{
    /// <summary>Most history a baseline learns from (at least 2 days, at most 8 weeks).</summary>
    public TimeSpan Lookback { get; set; } = TimeSpan.FromDays(28);

    /// <summary>How often a rule's baselines are learned again (at least a minute).</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Most rows (one per window-wide bucket) one refresh or preview reads per series: a grouped rule's read may hold
    /// this many for each group it learns (up to <see cref="AlertOptions.MaxGroupsPerRule"/>). Past it, the oldest history
    /// is left out (at least 1000). The default covers 28 days of a 1m window.
    /// </summary>
    public int MaxRows { get; set; } = 50_000;

    /// <summary>
    /// Most rows one refresh reads in all, whatever its groups (at least <see cref="MaxRows"/>); a preview reads a fifth
    /// of it. The default covers 100 groups of a 1m window over 28 days. A read also keeps at most twice
    /// <see cref="AlertOptions.MaxGroupsPerRule"/> series.
    /// </summary>
    public int MaxReadRows { get; set; } = 5_000_000;

    /// <summary>
    /// Most time one rule's refresh takes (at least a second): past it, the rule keeps the baselines it had and the error
    /// is recorded.
    /// </summary>
    public TimeSpan RefreshTimeout { get; set; } = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan MinLookback = TimeSpan.FromDays(2);
    public static readonly TimeSpan MaxLookback = TimeSpan.FromDays(56);

    /// <summary><see cref="Lookback"/> within its bounds.</summary>
    public TimeSpan LookbackLimit => Lookback < MinLookback ? MinLookback : Lookback > MaxLookback ? MaxLookback : Lookback;

    /// <summary><see cref="RefreshInterval"/>, at least a minute.</summary>
    public TimeSpan Refresh => RefreshInterval < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : RefreshInterval;

    /// <summary><see cref="MaxRows"/>, at least 1000.</summary>
    public int RowLimit => Math.Max(1000, MaxRows);

    /// <summary><see cref="MaxReadRows"/>, at least <see cref="RowLimit"/>.</summary>
    public long ReadRowLimit => Math.Max(RowLimit, MaxReadRows);

    /// <summary>Most rows a preview reads: a fifth of <see cref="ReadRowLimit"/>, at least <see cref="RowLimit"/>.</summary>
    public long PreviewRowLimit => Math.Max(RowLimit, ReadRowLimit / 5);

    /// <summary><see cref="RefreshTimeout"/>, at least a second.</summary>
    public TimeSpan RefreshLimit => RefreshTimeout < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : RefreshTimeout;
}

/// <summary>SMTP server for email channels (<c>Alerts:Email:*</c>); email channels need <see cref="Host"/> and <see cref="From"/>.</summary>
public sealed class EmailOptions
{
    public string? Host { get; set; }

    /// <summary>0: the default for <see cref="Security"/> (25, or 465 for <c>SslOnConnect</c>).</summary>
    public int Port { get; set; }

    /// <summary>
    /// <c>Auto</c> (default: TLS on 465, else STARTTLS if offered), <c>None</c>, <c>StartTls</c> (required),
    /// <c>StartTlsWhenAvailable</c> or <c>SslOnConnect</c>.
    /// </summary>
    public MailKit.Security.SecureSocketOptions Security { get; set; } = MailKit.Security.SecureSocketOptions.Auto;

    /// <summary>Signs in when set (set the password through the environment: <c>Alerts__Email__Password</c>).</summary>
    public string? UserName { get; set; }

    public string? Password { get; set; }

    /// <summary>Sender, e.g. <c>TellTail &lt;alerts@example.com&gt;</c>.</summary>
    public string? From { get; set; }

    /// <summary>Per attempt, connect to sent.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Attempts per notification (connection errors, timeouts and 4xx replies are retried).</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>Wait before the 2nd attempt; doubles for each later one.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(From);

    /// <summary>Signs in with <see cref="Security"/> <c>None</c>: the user name and password cross the network unencrypted.</summary>
    public bool SignsInWithoutTls =>
        IsConfigured && !string.IsNullOrEmpty(UserName) && Security == MailKit.Security.SecureSocketOptions.None;
}
