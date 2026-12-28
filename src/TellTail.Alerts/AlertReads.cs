using Microsoft.Extensions.Options;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Data.Access;
using TellTail.Data.Alerts;

namespace TellTail.Alerts;

/// <summary>Whether alert rules read as the users who saved them: not with sign-in off, when everyone reads everything.</summary>
public sealed class AlertRunAsOptions
{
    public bool Enforced { get; set; } = true;
}

/// <summary>
/// What an alert rule reads, and as whom (#181): a rule runs as the user who last saved it
/// (<see cref="AlertRule.RunAsUserId"/>), through their scope as it is when it runs, so its values, groups and
/// notifications never hold what they couldn't read themselves. It goes on when they are disabled, reading what they
/// could; once they are deleted it reads nothing (but deleting a user no access policy applies to leaves their rules
/// reading everything, as they did: <see cref="AlertRule.RunAsUserId"/> is then null). A rule saved with sign-in off (or
/// before access policies) reads everything, as every rule does while sign-in is off (<see cref="AlertRunAsOptions"/>).
/// </summary>
public sealed class AlertReads(
    StoreReads store, CaseMappingSource caseMapping, AccessPolicyService policies, IOptions<AlertRunAsOptions> options, IOptions<QueryLimitOptions> limits)
{
    /// <summary>The error of a rule whose user no longer exists.</summary>
    public const string RunnerGone = "This rule runs as a user who no longer exists: save it again to run it as you.";

    /// <summary>The delivery error of a channel a rule doesn't send to (<see cref="WithheldAsync"/>).</summary>
    public const string ChannelWithheld =
        "Not sent: the channel was last pointed somewhere else by a user whose access policies don't let them see what this rule reads now. Check where it sends, then save the rule again.";

    /// <summary>The store's read services (read through a scope: <see cref="StoreReads.EventsFor"/>, ...).</summary>
    public StoreReads Store => store;

    /// <summary>The key a rule's state read through <paramref name="scope"/> on this store is kept under (<see cref="AlertScopes.KeyOfAsync(CaseMappingSource, AccessScope, CancellationToken)"/>).</summary>
    public Task<string?> KeyAsync(AccessScope scope, CancellationToken cancellationToken) => AlertScopes.KeyOfAsync(caseMapping, scope, cancellationToken);

    /// <summary>
    /// <see cref="KeyAsync(AccessScope, CancellationToken)"/> for state kept under <paramref name="kept"/>, as an evaluation or
    /// a delivery reads it: another key, the store's doing, is checked against how it changes case now
    /// (<see cref="AlertScopes.KeyOfAsync(CaseMappingSource, AccessScope, string?, CancellationToken)"/>); in the alert
    /// timeout. Fails with an <see cref="InvalidOperationException"/> when the store can't say how it changes case, or
    /// doesn't in time (not the rule's query running long).
    /// </summary>
    public async Task<string?> KeyAsync(AccessScope scope, string? kept, CancellationToken cancellationToken)
    {
        try
        {
            return await QueryTimeout.RunAsync(limits.Value.AlertTimeout, ct => AlertScopes.KeyOfAsync(caseMapping, scope, kept, ct), cancellationToken);
        }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException(
                $"The store didn't say within {limits.Value.AlertTimeout.TotalSeconds:0.#} s how it changes case, which the access policies of the user the rule runs as depend on.",
                ex);
        }
    }

    /// <summary>The scope <paramref name="rule"/> reads through now; throws <see cref="AccessDeniedException"/> (<see cref="RunnerGone"/>) when its user is gone.</summary>
    public Task<AccessScope> ScopeAsync(AlertRule rule, CancellationToken cancellationToken) => ScopeAsync(rule.RunAsUserId, cancellationToken);

    /// <summary>The scope a rule run as <paramref name="runAsUserId"/> reads through now (<see cref="ScopeAsync(AlertRule, CancellationToken)"/>).</summary>
    public async Task<AccessScope> ScopeAsync(string? runAsUserId, CancellationToken cancellationToken) =>
        runAsUserId is null || !options.Value.Enforced
            ? AccessScope.Unrestricted
            : await policies.ScopeForStoredUserAsync(runAsUserId, includeDisabled: true, cancellationToken) ?? throw new AccessDeniedException(RunnerGone);

    /// <summary>
    /// The channels <paramref name="rule"/> (with its <see cref="AlertRule.ChannelStates"/>), reading through
    /// <paramref name="scope"/>, sends nothing to: those a restricted user pointed somewhere else since the rule was saved
    /// (<see cref="AlertRuleChannel.ChangedByUserId"/>; they could see everything the rule read then), now that it reads
    /// more than they may, say because the rule's user is no longer under their policy. It may send there while it reads
    /// through every policy they were under then, each saying what it said then (so no more than they could read when they
    /// moved it, whatever became of them or the policies), or through every one they are under now. Saving the rule accepts
    /// its channels as they are.
    /// </summary>
    public Task<IReadOnlySet<int>> WithheldAsync(AlertRule rule, AccessScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return WithheldAsync(rule.RunAsUserId, rule.ChannelStates, scope, cancellationToken);
    }

    /// <summary>
    /// <see cref="WithheldAsync(AlertRule, AccessScope, CancellationToken)"/> of <paramref name="links"/>, a rule's that
    /// runs as <paramref name="runAsUserId"/>.
    /// </summary>
    public async Task<IReadOnlySet<int>> WithheldAsync(
        string? runAsUserId, IEnumerable<AlertRuleChannel> links, AccessScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var changed = links.Where(l => l.ChangedByUserId is not null && l.ChangedByUserId != runAsUserId).ToList();
        if (changed.Count == 0 || !options.Value.Enforced)
        {
            return new HashSet<int>();
        }

        var keys = scope.PolicyKeys.ToHashSet(StringComparer.Ordinal);
        var users = await policies.ScopesForStoredUsersAsync([.. changed.Select(l => l.ChangedByUserId!).Distinct()], includeDisabled: true, cancellationToken);
        return changed
            .Where(l => !(l.ChangedUnderPolicies is { Count: > 0 } then && then.All(keys.Contains))
                && !(users.TryGetValue(l.ChangedByUserId!, out var user) && AccessPolicyService.Covers(user, scope)))
            .Select(l => l.ChannelId).ToHashSet();
    }
}

/// <summary>
/// The scope an alert rule's state was read through (#181, <see cref="AlertRule.RunScopeKey"/>): its values, groups and
/// history entries hold only what that scope reads. When the scope it reads through changes (its user's policies, or
/// another user saves it), what it fired on is still resolved and its mutes stay, but a user an access policy restricts is
/// shown only what was read through the scope it reads through now; baselines learned through another aren't used (their
/// basis names the scope).
/// </summary>
public static class AlertScopes
{
    /// <summary>
    /// Why a firing resolves at the first evaluation through another scope, when it isn't met in what the rule reads now:
    /// not a recovery, as far as it can tell.
    /// </summary>
    public const string ScopeChangedReason =
        "Not necessarily a recovery: what this rule reads changed (the access policies of the user it runs as, that user, or how the store changes case), and it isn't met in what it reads now.";

    /// <summary>
    /// What <see cref="AlertRule.RunScopeKey"/> records for <paramref name="scope"/> on the store whose case mapping
    /// <paramref name="caseMapping"/> reads: null for everything; else what its policies say and, when their filters change
    /// case, how the store does (#432, <see cref="CaseMappingSource.ScopeKeyAsync(AccessScope, CancellationToken)"/>). So a store that may let other rows
    /// through the same policies (one migrated to, or whose Unicode data changed) starts the rule's state, groups, history
    /// and baselines afresh, as other policies do; a restart, another node or an upgrade that changes neither keeps them.
    /// Fails as <see cref="Core.Events.IEventQuery.CaseMappingAsync"/> does.
    /// </summary>
    public static async Task<string?> KeyOfAsync(CaseMappingSource caseMapping, AccessScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caseMapping);
        ArgumentNullException.ThrowIfNull(scope);
        return scope.IsRestricted ? await caseMapping.ScopeKeyAsync(scope, cancellationToken) : null;
    }

    /// <summary>
    /// <see cref="KeyOfAsync(CaseMappingSource, AccessScope, CancellationToken)"/> for state kept under <paramref name="kept"/>:
    /// another key the store would start afresh is checked against how it changes case now
    /// (<see cref="CaseMappingSource.ScopeKeyAsync(AccessScope, string?, CancellationToken)"/>).
    /// </summary>
    public static async Task<string?> KeyOfAsync(CaseMappingSource caseMapping, AccessScope scope, string? kept, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caseMapping);
        ArgumentNullException.ThrowIfNull(scope);
        return scope.IsRestricted ? await caseMapping.ScopeKeyAsync(scope, kept, cancellationToken) : null;
    }

    /// <summary>
    /// The key of a scope whose key on the store couldn't be read (the store couldn't say how it changes case): no data is
    /// ever kept under it (it isn't 32 hex digits), so whoever is shown a rule through it sees none of its state.
    /// </summary>
    public const string UnknownKey = "?";

    /// <summary>
    /// Records that <paramref name="rule"/>'s state is read through the scope <paramref name="key"/> (<see cref="KeyOfAsync(CaseMappingSource, AccessScope, CancellationToken)"/>)
    /// from <paramref name="now"/> on. Returns whether it was read through another before.
    /// </summary>
    public static bool Enter(AlertRule rule, string? key, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.RunScopeKey == key)
        {
            return false;
        }

        (rule.RunScopeKey, rule.RunScopeSince) = (key, now);
        return true;
    }

    /// <summary>
    /// Leaves in <paramref name="rule"/> (not tracked, or never saved again) only the state read through the scope
    /// <paramref name="key"/>, which it reads through now: for a user an access policy restricts. State of another scope
    /// is as if it was never evaluated; of a firing or notification from before it read through this one, only what this
    /// one shows.
    /// </summary>
    public static void ShowOnly(AlertRule rule, string? key)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.RunScopeKey != key)
        {
            (rule.RunScopeKey, rule.RunScopeSince) = (key, null);
            (rule.Status, rule.FiringSince, rule.FiringNotified, rule.LastNotifiedAt) = (AlertStatus.Ok, null, false, null);
            (rule.LastEvaluatedAt, rule.LastValue, rule.LastExpected, rule.BandlessSince) = (null, null, null, null);
            rule.GroupsCapped = false;
            rule.LastError = rule.LastError is null ? null : OtherScopeError;
        }

        // A delivery error stays until the channel's next notification, so it can outlast the scope of what was sent.
        foreach (var link in rule.ChannelStates.Where(l => l.NotificationErrorScopeKey != key))
        {
            link.NotificationError = null;
        }

        if (rule.RunScopeSince is { } since)
        {
            (rule.FiringSince, rule.LastNotifiedAt) = (Since(since, rule.FiringSince), rule.LastNotifiedAt < since ? null : rule.LastNotifiedAt);
        }
    }

    /// <summary><see cref="ShowOnly(AlertRule, string)"/> for a group of the scope a rule reads through since <paramref name="since"/>.</summary>
    public static void ShowOnly(AlertGroupState group, DateTimeOffset? since)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (since is { } at)
        {
            (group.FiringSince, group.LastNotifiedAt) = (Since(at, group.FiringSince), group.LastNotifiedAt < at ? null : group.LastNotifiedAt);
        }
    }

    /// <summary>What a restricted user is told of an error from before the rule was read through the scope they see.</summary>
    public const string OtherScopeError = "Its last evaluation failed. An Admin sees why.";

    /// <summary>
    /// The start a firing is shown and told with, read through one scope since <paramref name="since"/> (null: always):
    /// not from before, which what that scope doesn't read may have set.
    /// </summary>
    public static DateTimeOffset? Since(DateTimeOffset? since, DateTimeOffset? firing) => firing < since ? since : firing;
}
