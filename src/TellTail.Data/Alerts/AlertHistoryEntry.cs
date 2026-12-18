namespace TellTail.Data.Alerts;

/// <summary>What happened to a rule.</summary>
public enum AlertHistoryKind
{
    /// <summary>The condition became true (or a firing notification was retried or unsuppressed).</summary>
    Fired,

    /// <summary>Still firing after the suppression window: notified again.</summary>
    Reminder,

    /// <summary>The condition became false.</summary>
    Resolved,

    /// <summary>The evaluation failed (e.g. the query no longer runs).</summary>
    Error,

    /// <summary>A test notification was sent from the UI.</summary>
    Test,

    /// <summary>
    /// A grouped rule returned more groups than <c>Alerts:MaxGroupsPerRule</c>, or more new ones than it can keep (recorded
    /// when that starts).
    /// </summary>
    Capped,

    /// <summary>
    /// A group was removed: by an Editor, or because it was muted and missing from the results for long (see
    /// <c>AlertEvaluator.GroupExpiry</c>). No resolve is sent.
    /// </summary>
    Removed,
}

/// <summary>What became of the notification for a history entry.</summary>
public enum AlertDelivery
{
    /// <summary>Nothing to send (no notifier configured, or nothing is sent for this kind).</summary>
    None,

    Sent,

    /// <summary>Every attempt failed; <see cref="AlertHistoryEntry.Detail"/> says why.</summary>
    Failed,

    /// <summary>Not sent: the rule is muted.</summary>
    Muted,

    /// <summary>Not sent: within the suppression window after the last firing notification.</summary>
    Suppressed,
}

/// <summary>One entry of a rule's history (newest kept, see <c>AlertRuleService.MaxHistory</c>).</summary>
public sealed class AlertHistoryEntry
{
    public long Id { get; set; }

    public int RuleId { get; set; }

    public DateTimeOffset At { get; set; }

    public AlertHistoryKind Kind { get; set; }

    public double? Value { get; set; }

    public AlertDelivery Delivery { get; set; }

    public string? Detail { get; set; }

    /// <summary>The group (<see cref="AlertGroupState.Id"/>) of a grouped rule this entry is about; null for the rule as a whole.</summary>
    public string? GroupId { get; set; }

    /// <summary>The group in words (<see cref="AlertGroupState.Name"/>), kept with the entry.</summary>
    public string? GroupName { get; set; }

    /// <summary>
    /// The access scope what this entry says was read through (as <see cref="AlertRule.RunScopeKey"/>; a group's entry: its
    /// <see cref="AlertGroupState.ScopeKey"/>): a user an access policy restricts is shown only the entries of the scope the
    /// rule reads through now.
    /// </summary>
    public string? ScopeKey { get; set; }
}
