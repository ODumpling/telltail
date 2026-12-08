using System.Text.Json.Serialization;

namespace TellTail.Data.Alerts;

/// <summary>
/// What an anomaly rule (<see cref="AlertConditionKind.Anomaly"/>) learned about one series from its history: the
/// expected value and usual spread for each hour of the week (<see cref="BaselineSlots"/>). One per rule for an
/// ungrouped rule (<see cref="SeriesId"/> empty), one per group for a grouped one. Written only by the baseline job
/// (<c>AnomalyBaselineJob</c>, on the leader), which replaces a rule's baselines whole on each refresh; deleted with the rule.
/// </summary>
public sealed class AlertBaseline
{
    /// <summary>Longest <see cref="Basis"/>: 32 lowercase hex digits.</summary>
    public const int BasisLength = 32;

    public int RuleId { get; set; }

    /// <summary>Empty for an ungrouped rule; else the group's id (<see cref="AlertGroupState.Id"/>).</summary>
    public required string SeriesId { get; set; }

    /// <summary>The group in words (<see cref="AlertGroupState.Name"/>); null for an ungrouped rule.</summary>
    public string? Name { get; set; }

    /// <summary>The group's key as JSON (<see cref="AlertGroupState.Values"/>); null for an ungrouped rule.</summary>
    public string? Values { get; set; }

    /// <summary>The rule's basis (<see cref="AlertRule.BaselineBasis"/>) this was learned for; one that differs is not used.</summary>
    public required string Basis { get; set; }

    /// <summary>The end of the history it was learned from.</summary>
    public DateTimeOffset ComputedAt { get; set; }

    /// <summary>
    /// The start of the series' history, as readiness counts it: its first value, or the store's first event for an
    /// ungrouped count. Where older history was left out (<see cref="Shortened"/>) and the series reaches back to the
    /// start of what was read, the lookback's start if at least two weeks were read (every hour of the week learned from
    /// two), else the start of what was read.
    /// </summary>
    public DateTimeOffset HistoryFrom { get; set; }

    /// <summary>
    /// The start of what it was learned from: <see cref="HistoryFrom"/>, or later where the refresh read less history
    /// (<see cref="Shortened"/>).
    /// </summary>
    public DateTimeOffset LearnedFrom { get; set; }

    /// <summary>
    /// The refresh left out older history (<c>Alerts:Anomaly:MaxRows</c>): learned only from <see cref="LearnedFrom"/>.
    /// </summary>
    public bool Shortened { get; set; }

    /// <summary>Values (one per window-wide bucket) it was learned from.</summary>
    public int Samples { get; set; }

    public required BaselineSlots Slots { get; set; }
}

/// <summary>
/// A baseline's hour-of-week slots (<see cref="Count"/>: hour 0 is Sunday 00:00–01:00 UTC): each one's expected value
/// (median) and usual spread (scaled median absolute deviation, at least its floor), null where too little history was
/// seen, and where they were learned from (<see cref="Sources"/>: <c>w</c> the same hour of the week, <c>d</c> the same hour of
/// other days, <c>a</c> all hours, <c>-</c> none). <see cref="ShiftedAt"/>: where the series' level shifted, when they were
/// learned only from there (the new level is normal). <see cref="StoppedAt"/>: where a count stopped, when it has been stopped
/// for long enough that its outage is learned as normal (it is expected to stay at 0). <see cref="OutageSince"/>: where a
/// count stopped, when it is still stopped but its outage isn't learned as normal yet (it fires in the hours that usually
/// have traffic).
/// </summary>
public sealed record BaselineSlots(
    double?[] Expected,
    double?[] Spread,
    string Sources,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ShiftedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? StoppedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? OutageSince = null)
{
    public const int Count = 168;
}
