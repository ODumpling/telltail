using TellTail.Data.Signals;

namespace TellTail.Data.Alerts;

/// <summary>How a rule's value is compared with its threshold.</summary>
public enum AlertOperator
{
    GreaterThan,
    GreaterThanOrEqual,
    LessThan,
    LessThanOrEqual,
}

/// <summary>What a rule watches.</summary>
public enum AlertRuleKind
{
    /// <summary>A TQL query's value, compared with a threshold.</summary>
    Query,

    /// <summary>
    /// Error groups that are new or regressed since the last evaluation (optionally of one service or environment): each
    /// such group fires once, in the notification of the evaluation that finds it.
    /// </summary>
    ErrorGroups,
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
/// <see cref="Threshold"/> every <see cref="Interval"/>, plus the channels to notify; or, of <see cref="AlertRuleKind.ErrorGroups"/>,
/// the error groups that became new or regressed since the last evaluation. Also holds the rule's evaluation state
/// (written only by the scheduler), so state survives restarts.
/// </summary>
public sealed class AlertRule : IAlertSeriesState
{
    public const int MaxTitleLength = 200;
    public const int MaxErrorLength = 1000;

    /// <summary>Longest <see cref="ErrorGroupService"/> and <see cref="ErrorGroupEnvironment"/>.</summary>
    public const int MaxErrorGroupFilterLength = 200;

    public int Id { get; set; }

    public required string Title { get; set; }

    /// <summary>
    /// What the rule watches. Of <see cref="AlertRuleKind.ErrorGroups"/>, <see cref="Query"/> is empty and it has no
    /// signals, operator, threshold, window, suppression or groups: it fires when an evaluation finds error groups that
    /// became new or regressed (<see cref="ErrorGroupsCheckedUntil"/>), and never resolves.
    /// </summary>
    public AlertRuleKind Kind { get; set; }

    /// <summary>Of <see cref="AlertRuleKind.ErrorGroups"/>: only groups with occurrences from this service; null for any.</summary>
    public string? ErrorGroupService { get; set; }

    /// <summary>Of <see cref="AlertRuleKind.ErrorGroups"/>: only groups with occurrences from this environment; null for any.</summary>
    public string? ErrorGroupEnvironment { get; set; }

    /// <summary>
    /// Of <see cref="AlertRuleKind.ErrorGroups"/>: the end of the span of metadata times (group made, regressed) the last
    /// evaluation read; the next reads from there, so every group is found once. Set when the rule becomes one.
    /// </summary>
    public DateTimeOffset? ErrorGroupsCheckedUntil { get; set; }

    /// <summary>
    /// A TQL filter (events matching it are counted) or a <c>select</c> with one aggregate, optionally grouped by
    /// properties (then each group is evaluated on its own: <see cref="Groups"/>).
    /// </summary>
    public required string Query { get; set; }

    /// <summary>
    /// Signals that narrow <see cref="Query"/>, combined as everywhere else (<see cref="SignalFilter.Combine"/>). Editing
    /// one changes the rule; a signal a rule uses can't be deleted (the rule would silently broaden).
    /// </summary>
    public List<Signal> Signals { get; set; } = [];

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

    /// <summary>Where fire and resolve notifications go; none: the rule only tracks state.</summary>
    public List<NotificationChannel> Channels { get; set; } = [];

    /// <summary>The links to <see cref="Channels"/>, with each channel's delivery state.</summary>
    public List<AlertRuleChannel> ChannelStates { get; set; } = [];

    /// <summary>A grouped rule's groups, each with its own state; none for an ungrouped rule.</summary>
    public List<AlertGroupState> Groups { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    // Evaluation state, written by the scheduler. For a grouped rule, a summary of its groups: firing while any group is
    // (since the earliest), and the value of the group furthest past the threshold.

    public AlertStatus Status { get; set; }

    public DateTimeOffset? LastEvaluatedAt { get; set; }

    /// <summary>The last evaluated value; null if the aggregate had no value (e.g. avg over no events).</summary>
    public double? LastValue { get; set; }

    /// <summary>Why the last evaluation failed; null if it succeeded.</summary>
    public string? LastError { get; set; }

    /// <summary>When the current firing started; null when not firing.</summary>
    public DateTimeOffset? FiringSince { get; set; }

    /// <summary>Whether any channel got a firing notification for the current firing (per channel: <see cref="ChannelStates"/>).</summary>
    public bool FiringNotified { get; set; }

    /// <summary>When a firing notification was last delivered to any channel.</summary>
    public DateTimeOffset? LastNotifiedAt { get; set; }

    /// <summary>
    /// A grouped rule's last evaluation returned more groups than <c>Alerts:MaxGroupsPerRule</c> (only the ones furthest
    /// past the threshold were evaluated), or more new groups than it can keep (twice that; the rest weren't tracked).
    /// </summary>
    public bool GroupsCapped { get; set; }

    /// <summary>The channels whose last notification failed and why (<c>name: error; …</c>); null if none did.</summary>
    public string? NotificationError { get; set; }
}
