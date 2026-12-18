using TellTail.Core.Access;
using TellTail.Data.Access;
using TellTail.Data.Alerts;

namespace TellTail.Alerts;

/// <summary>
/// What an alert rule reads, and as whom (#181): a rule saved by a user an access policy restricts runs as them
/// (<see cref="AlertRule.RunAsUserId"/>), through their scope as it is when it runs, so its values, groups and
/// notifications never hold what they couldn't read themselves; one whose user is gone or disabled reads nothing.
/// Other rules read everything.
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
