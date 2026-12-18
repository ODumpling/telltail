using System.Security.Claims;
using TellTail.Alerts;
using TellTail.Core.Access;
using TellTail.Data.Access;
using TellTail.Data.Alerts;

namespace TellTail.Server;

/// <summary>
/// Alert rules under access policies (#181). A rule's values, groups and history come from what it reads, as the user who
/// last saved it if a policy restricted them (<see cref="AlertRule.RunAsUserId"/>), else unrestricted. A caller a policy
/// restricts sees (and changes) only rules that read no more than they may: run as a user under at least every policy
/// that applies to the caller. Others see every rule. A restricted user's save runs the rule as them
/// (<see cref="RunAsAsync"/>).
/// </summary>
public sealed class AlertAccess(RequestAccessScope access, AccessPolicyService policies, IHttpContextAccessor http)
{
    /// <summary>The caller's scope (refused, 403, when a policy of theirs is broken).</summary>
    public async Task<AccessScope> CallerAsync(CancellationToken cancellationToken)
    {
        var scope = await access.GetAsync(cancellationToken);
        scope.Demand(AccessNeed.Scoped);
        return scope;
    }

    /// <summary>The rules of <paramref name="rules"/> the caller may see, in order.</summary>
    public async Task<IReadOnlyList<AlertRule>> VisibleAsync(IReadOnlyList<AlertRule> rules, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(cancellationToken);
        if (!caller.IsRestricted)
        {
            return rules;
        }

        var runners = await policies.ScopesForStoredUsersAsync([.. rules.Select(r => r.RunAsUserId).OfType<string>().Distinct()], cancellationToken);
        return [.. rules.Where(r => r.RunAsUserId is { } user && runners.TryGetValue(user, out var runner) && AccessPolicyService.Covers(caller, runner))];
    }

    /// <summary>Whether the caller may see <paramref name="rule"/> (null: no such rule).</summary>
    public async Task<bool> CanSeeAsync(AlertRule? rule, CancellationToken cancellationToken) =>
        rule is not null && (await VisibleAsync([rule], cancellationToken)).Count == 1;

    /// <summary>Who a rule the caller saves runs as: them, when a policy restricts them; else null (it reads everything).</summary>
    public async Task<AlertRunAs?> RunAsAsync(CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(cancellationToken);
        if (!caller.IsRestricted)
        {
            return null;
        }

        var user = http.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? throw new AccessDeniedException("Sign in again: your session doesn't say who you are.");
        return new AlertRunAs(user, caller);
    }
}
