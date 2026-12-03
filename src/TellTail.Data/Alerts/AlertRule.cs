namespace TellTail.Data.Alerts;

/// <summary>How a rule's value is compared with its threshold.</summary>
public enum AlertOperator
{
    GreaterThan,
    GreaterThanOrEqual,
    LessThan,
    LessThanOrEqual,
}

/// <summary>A rule's last evaluated condition.</summary>
public enum AlertStatus
{
    /// <summary>Not evaluated yet, or the condition is not met.</summary>
    Ok,

    /// <summary>The condition is met.</summary>
    Firing,
}

/// <summary>
/// An alert rule: a TQL query reduced to one number over the last <see cref="Window"/>, compared with
/// <see cref="Threshold"/> every <see cref="Interval"/>, plus where to notify. Also holds the rule's evaluation state
/// (written only by the scheduler), so state survives restarts.
/// </summary>
public sealed class AlertRule
{
    public const int MaxTitleLength = 200;
    public const int MaxUrlLength = 2000;
    public const int MaxSecretLength = 200;
    public const int MaxErrorLength = 1000;

    public int Id { get; set; }

    public required string Title { get; set; }

    /// <summary>A TQL filter (events matching it are counted) or a <c>select</c> with one aggregate and no group by.</summary>
    public required string Query { get; set; }

    public AlertOperator Operator { get; set; }

    public double Threshold { get; set; }

    /// <summary>How far back each evaluation looks.</summary>
    public TimeSpan Window { get; set; }

    /// <summary>How often the rule is evaluated.</summary>
    public TimeSpan Interval { get; set; }

    /// <summary>
    /// Least time between firing notifications: a rule that fires again (or is still firing) within it after a
    /// firing notification is not notified again until it passes (measured from the evaluation that sent it).
    /// Zero: one notification per firing, no reminders.
    /// </summary>
    public TimeSpan SuppressFor { get; set; }

    /// <summary>Still evaluated, but sends nothing.</summary>
    public bool Muted { get; set; }

    /// <summary>http(s) URL that receives a JSON POST on fire and resolve; null: no webhook.</summary>
    public string? WebhookUrl { get; set; }

    /// <summary>When set, deliveries carry an HMAC-SHA256 signature made with it.</summary>
    public string? WebhookSecret { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    // Evaluation state, written by the scheduler.

    public AlertStatus Status { get; set; }

    public DateTimeOffset? LastEvaluatedAt { get; set; }

    /// <summary>The last evaluated value; null if the aggregate had no value (e.g. avg over no events).</summary>
    public double? LastValue { get; set; }

    /// <summary>Why the last evaluation failed; null if it succeeded.</summary>
    public string? LastError { get; set; }

    /// <summary>When the current firing started; null when not firing.</summary>
    public DateTimeOffset? FiringSince { get; set; }

    /// <summary>Whether a firing notification was delivered for the current firing (so a resolve is sent).</summary>
    public bool FiringNotified { get; set; }

    /// <summary>When the last firing notification was delivered (suppression starts here).</summary>
    public DateTimeOffset? LastNotifiedAt { get; set; }

    /// <summary>Why the last notification failed; null if it was delivered.</summary>
    public string? NotificationError { get; set; }
}
