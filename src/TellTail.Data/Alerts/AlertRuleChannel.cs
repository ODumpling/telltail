using System.ComponentModel.DataAnnotations;

namespace TellTail.Data.Alerts;

/// <summary>
/// A rule's link to one of its channels, with what that channel got of the rule's current firing: each channel is
/// tracked on its own, so one that failed (or was added, or pointed somewhere new) is caught up without re-sending to
/// the others. Written by the scheduler; reset by channel changes (see <see cref="Revision"/>).
/// </summary>
public sealed class AlertRuleChannel : IChannelDelivery
{
    public int RuleId { get; set; }

    public int ChannelId { get; set; }

    /// <summary>
    /// Whether this channel got a firing notification for the rule's current firing (so it gets the resolve). Grouped
    /// rules track this per group (<see cref="AlertGroupState.Channels"/>).
    /// </summary>
    public bool FiringNotified { get; set; }

    /// <summary>When this channel last got a firing notification (its suppression starts here).</summary>
    public DateTimeOffset? LastNotifiedAt { get; set; }

    /// <summary>Why the last notification to this channel failed; null if it was delivered.</summary>
    public string? NotificationError { get; set; }

    /// <summary>
    /// The scope (<see cref="AlertRule.RunScopeKey"/>) that what the failed notification told was read through, as the
    /// receiver's answer may repeat it: the error is shown only to who sees that scope's results. Null: everything.
    /// </summary>
    public string? NotificationErrorScopeKey { get; set; }

    /// <summary>
    /// Bumped when the channel's receiver changes, and random for a new link (so a link removed and added back doesn't
    /// reuse it): a delivery that started before stops retrying, and its outcome is not saved over the change
    /// (concurrency token).
    /// </summary>
    [ConcurrencyCheck]
    public int Revision { get; set; }

    /// <summary>
    /// The user an access policy restricted who last pointed the channel somewhere else while the rule notified it (#181);
    /// null when nobody has since the rule was saved (saving it accepts its channels as they are), or someone unrestricted
    /// did. The rule sends there only while it reads no more than that user may (<c>AlertReads.WithheldAsync</c>).
    /// </summary>
    public string? ChangedByUserId { get; set; }

    /// <summary>
    /// What the access policies <see cref="ChangedByUserId"/> was under then said (<c>AccessScope.PolicyKeys</c>, not ids:
    /// a policy can be edited or deleted since); null when that is.
    /// </summary>
    public List<string>? ChangedUnderPolicies { get; set; }
}
