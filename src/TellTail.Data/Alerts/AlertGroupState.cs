using System.Text.Json.Serialization;

namespace TellTail.Data.Alerts;

/// <summary>
/// What one alert series tracks: the rule itself (an ungrouped rule, <see cref="AlertRule"/>) or one group of a grouped
/// rule (<see cref="AlertGroupState"/>). Written by the scheduler.
/// </summary>
public interface IAlertSeriesState
{
    AlertStatus Status { get; set; }

    /// <summary>The last evaluated value; null if there was none.</summary>
    double? LastValue { get; set; }

    /// <summary>When the current firing started; null when not firing.</summary>
    DateTimeOffset? FiringSince { get; set; }

    /// <summary>Whether any channel got a firing notification for the current firing.</summary>
    bool FiringNotified { get; set; }

    /// <summary>When a firing notification was last delivered to any channel.</summary>
    DateTimeOffset? LastNotifiedAt { get; set; }

    /// <summary>
    /// An anomaly rule: since when the series has had no band to judge it by (no ready baseline of the rule's current
    /// basis, or nothing expected in its hour), while it has none; null while it has one.
    /// </summary>
    DateTimeOffset? BandlessSince { get; set; }
}

/// <summary>What one channel got of a series' current firing (<see cref="AlertRuleChannel"/>, <see cref="AlertGroupChannel"/>).</summary>
public interface IChannelDelivery
{
    int ChannelId { get; }

    /// <summary>
    /// Whether this channel got a firing notification for the current firing (so it gets the resolve). For a group that
    /// is OK: the channel still has the resolve of its last firing due (it failed, or was skipped), sent again on the
    /// next evaluation.
    /// </summary>
    bool FiringNotified { get; set; }

    /// <summary>When this channel last got a firing notification (its suppression starts here).</summary>
    DateTimeOffset? LastNotifiedAt { get; set; }
}

/// <summary>
/// One group of a grouped rule (<c>select count(*) where … group by @Service</c>): its own state, mute and per-channel
/// delivery, like an ungrouped rule's. Keyed by <see cref="Id"/>, a hash of the group's key columns and values. Written
/// by the scheduler, except <see cref="Muted"/>; dropped once it is missing from the results and has nothing left to
/// keep (see <c>AlertEvaluator</c>), or removed by an Editor.
/// </summary>
public sealed class AlertGroupState : IAlertSeriesState
{
    /// <summary>Length of <see cref="Id"/>: 32 lowercase hex digits.</summary>
    public const int IdLength = 32;
    public const int MaxNameLength = 1000;
    public const int MaxValuesLength = 4000;

    public int RuleId { get; set; }

    /// <summary>
    /// The first 128 bits of the SHA-256 of the canonical key (column names and full values, in column-name order), in hex.
    /// </summary>
    public required string Id { get; set; }

    /// <summary>
    /// The group in words: <c>@Service = checkout, Status = 500</c> (missing values read <c>(none)</c>; control characters
    /// are written out, <c>\n</c> or <c>\u0000</c>).
    /// </summary>
    public required string Name { get; set; }

    /// <summary>The key as a JSON object, column name → value (null when missing; very long values shortened to text).</summary>
    public required string Values { get; set; }

    /// <summary>
    /// The key columns whose value in <see cref="Values"/> was shortened (so stands in for a longer one, which events
    /// can't be matched against).
    /// </summary>
    public List<string> Shortened { get; set; } = [];

    public AlertStatus Status { get; set; }

    public double? LastValue { get; set; }

    /// <summary>An anomaly rule: the value the group's baseline expected at the last evaluation; null while learning.</summary>
    public double? LastExpected { get; set; }

    /// <inheritdoc/>
    public DateTimeOffset? BandlessSince { get; set; }

    /// <summary>The last evaluation that returned this group.</summary>
    public DateTimeOffset LastSeenAt { get; set; }

    public DateTimeOffset? FiringSince { get; set; }

    public bool FiringNotified { get; set; }

    public DateTimeOffset? LastNotifiedAt { get; set; }

    /// <summary>Still evaluated, but this group sends nothing (the rule's own mute silences every group).</summary>
    public bool Muted { get; set; }

    /// <summary>
    /// The access scope the rule read through when its results last had this group (as <see cref="AlertRule.RunScopeKey"/>):
    /// a user an access policy restricts is shown only the groups of the scope the rule reads through now.
    /// </summary>
    public string? ScopeKey { get; set; }

    /// <summary>
    /// Each channel's delivery state for this group, matched to the rule's links by <see cref="AlertGroupChannel.Revision"/>:
    /// a channel added again or pointed somewhere new starts afresh.
    /// </summary>
    public List<AlertGroupChannel> Channels { get; set; } = [];
}

/// <summary>A channel's delivery state for one group (stored as JSON with the group).</summary>
public sealed record AlertGroupChannel : IChannelDelivery
{
    public int ChannelId { get; set; }

    /// <summary>The rule's link revision (<see cref="AlertRuleChannel.Revision"/>) this state is for.</summary>
    public int Revision { get; set; }

    public bool FiringNotified { get; set; }

    public DateTimeOffset? LastNotifiedAt { get; set; }

    /// <summary>
    /// When the firing this channel was told about started, where that isn't the group's current firing: while the group
    /// is OK and this channel still has a resolve due (<see cref="FiringNotified"/>), the firing it is for, so the resolve
    /// sent again says so; while the group is firing again and this channel still shows the earlier firing (it was within
    /// its suppression when the group fired again), that firing, so its reminders and resolve say so. Null otherwise.
    /// </summary>
    public DateTimeOffset? FiringSince { get; set; }

    /// <summary>
    /// While the group is OK and this channel still has its resolve due (<see cref="FiringNotified"/>): when it became
    /// due (the group resolved), kept while it is sent again; the resolve is given up once the group expiry has passed
    /// since then. Null otherwise; a resolve due in a state stored before this was kept is taken as due from the next
    /// evaluation.
    /// </summary>
    public DateTimeOffset? ResolveDueSince { get; set; }

    /// <summary>
    /// While this channel still has its resolve due (<see cref="FiringNotified"/> on an OK group): why the group resolved,
    /// when the resolve said (an anomaly rule's series resolved without a baseline, or by its baseline learning a level
    /// shift, or what the rule reads changed), so the resolve sent again says so too. Null otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResolveReason { get; set; }
}
