using TellTail.Core.Access;
using TellTail.Data.Access;
using TellTail.Data.Alerts;

namespace TellTail.Alerts;

/// <summary>
/// What an alert rule reads, and as whom (#181): a rule runs as the user who last saved it
/// (<see cref="AlertRule.RunAsUserId"/>), through their scope as it is when it runs, so its values, groups and
/// notifications never hold what they couldn't read themselves; one whose user is gone or disabled reads nothing. A rule
/// saved with sign-in off (or before access policies) reads everything.
/// </summary>
public sealed class AlertReads(StoreReads store, AccessPolicyService policies)
{
    /// <summary>The error of a rule whose user no longer exists or is disabled.</summary>
    public const string RunnerGone = "This rule runs as a user who no longer exists or is disabled: save it again to run it as you.";

    /// <summary>The store's read services (read through a scope: <see cref="StoreReads.EventsFor"/>, ...).</summary>
    public StoreReads Store => store;

    /// <summary>The scope <paramref name="rule"/> reads through now; throws <see cref="AccessDeniedException"/> (<see cref="RunnerGone"/>) when its user is gone.</summary>
    public async Task<AccessScope> ScopeAsync(AlertRule rule, CancellationToken cancellationToken) =>
        rule.RunAsUserId is not { } userId
            ? AccessScope.Unrestricted
            : await policies.ScopeForStoredUserAsync(userId, cancellationToken) ?? throw new AccessDeniedException(RunnerGone);
}

/// <summary>
/// The scope an alert rule's results were read through (#181, <see cref="AlertRule.RunScopeKey"/>): its state, groups,
/// history entries and baselines hold only what that scope reads, so when the scope it reads through changes (its user's
/// policies, or another user saves it), they start over, and a user an access policy restricts is shown only those of
/// the scope it reads through now.
/// </summary>
public static class AlertScopes
{
    /// <summary>What <see cref="AlertRule.RunScopeKey"/> records for <paramref name="scope"/>: null for everything.</summary>
    public static string? KeyOf(AccessScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.IsRestricted ? scope.Key : null;
    }

    /// <summary>
    /// Records that <paramref name="rule"/> (tracked, with its <see cref="AlertRule.Groups"/> and
    /// <see cref="AlertRule.ChannelStates"/>) reads through the scope <paramref name="key"/> (<see cref="KeyOf"/>). When it
    /// read through another, its results start over: its groups go and it is OK again, without a resolve (what fired was
    /// read through the other scope); its history stays, its entries marked with the scope they were read through
    /// (<see cref="AlertHistoryEntry.ScopeKey"/>), and baselines learned through the other aren't used (their basis names
    /// the scope). Returns whether it changed.
    /// </summary>
    public static bool Pin(AlertRule rule, string? key)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.RunScopeKey == key)
        {
            return false;
        }

        rule.RunScopeKey = key;
        rule.Groups.Clear();
        rule.GroupsCapped = false;
        rule.Status = AlertStatus.Ok;
        (rule.LastValue, rule.LastExpected, rule.BandlessSince) = (null, null, null);
        (rule.FiringSince, rule.FiringNotified, rule.LastNotifiedAt) = (null, false, null);
        foreach (var link in rule.ChannelStates)
        {
            (link.FiringNotified, link.LastNotifiedAt) = (false, null);
        }

        return true;
    }
}
