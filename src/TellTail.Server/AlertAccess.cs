using System.Linq.Expressions;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using TellTail.Alerts;
using TellTail.Core.Access;
using TellTail.Data;
using TellTail.Data.Access;
using TellTail.Data.Alerts;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// Alert rules under access policies (#181). A rule's values, groups and history come from what it reads, as the user who
/// last saved it (<see cref="AlertRule.RunAsUserId"/>, <see cref="AlertReads"/>). A caller a policy restricts sees (and
/// changes) only rules that read no more than they may: run as a user under at least every policy that applies to the
/// caller, with results read through the scope that user has now (<see cref="AlertRule.RunScopeKey"/>, so none from
/// before that user's access changed). Others see every rule. A save runs the rule as the caller (<see cref="RunAsAsync"/>),
/// and a restricted caller changes a notification channel, a signal or a computed field only if they see every rule that
/// notifies it or reads through it (<see cref="MayChangeChannelAsync"/>, <see cref="MayChangeSignalAsync"/>,
/// <see cref="MayChangeComputedFieldAsync"/>), or they could change what such a rule reads or where it sends that.
/// </summary>
public sealed class AlertAccess(RequestAccessScope access, AccessPolicyService policies, MetadataDbContext db, IHttpContextAccessor http)
{
    /// <summary>What refusing a change to a channel says.</summary>
    public const string ChannelDenied =
        "This channel notifies alert rules an access policy keeps from you, so you can't change or delete it: ask someone who can see them.";

    /// <summary>What refusing a change to a signal or computed field says.</summary>
    public const string DefinitionDenied =
        "Alert rules an access policy keeps from you read through this, so you can't change or delete it: ask someone who can see them.";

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

        var runners = await RunnersAsync(rules.Select(r => r.RunAsUserId), cancellationToken);
        return [.. rules.Where(r => Sees(caller, runners, r.RunAsUserId, r.RunScopeKey))];
    }

    /// <summary>Whether the caller may see <paramref name="rule"/> (null: no such rule).</summary>
    public async Task<bool> CanSeeAsync(AlertRule? rule, CancellationToken cancellationToken) =>
        rule is not null && (await VisibleAsync([rule], cancellationToken)).Count == 1;

    /// <summary>The ids of the rules the caller may see; null when they see every rule.</summary>
    public async Task<IReadOnlySet<int>?> VisibleIdsAsync(CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(cancellationToken);
        if (!caller.IsRestricted)
        {
            return null;
        }

        var rules = await db.AlertRules.AsNoTracking().Where(r => r.RunAsUserId != null)
            .Select(r => new { r.Id, r.RunAsUserId, r.RunScopeKey }).ToListAsync(cancellationToken);
        var runners = await RunnersAsync(rules.Select(r => r.RunAsUserId), cancellationToken);
        return rules.Where(r => Sees(caller, runners, r.RunAsUserId, r.RunScopeKey)).Select(r => r.Id).ToHashSet();
    }

    /// <summary>
    /// Whether the caller may change or delete the channel <paramref name="channelId"/>: a restricted caller only when they
    /// see every rule that notifies it, as otherwise they could send what those rules read somewhere else.
    /// </summary>
    public Task<bool> MayChangeChannelAsync(int channelId, CancellationToken cancellationToken) =>
        SeesEveryRuleAsync(r => r.Channels.Any(c => c.Id == channelId), cancellationToken);

    /// <summary>
    /// Whether the caller may change or delete the signal <paramref name="signalId"/>: a restricted caller only when they
    /// see every rule narrowed by it, as otherwise they could change what those rules read (and so what they notify).
    /// </summary>
    public Task<bool> MayChangeSignalAsync(int signalId, CancellationToken cancellationToken) =>
        SeesEveryRuleAsync(r => r.Signals.Any(s => s.Id == signalId), cancellationToken);

    /// <summary>
    /// Whether the caller may change or delete the computed field <paramref name="fieldId"/> (none: they may, it is then not
    /// found): a restricted caller only when they see every rule whose query, or a signal of which, names it, as otherwise
    /// they could change what those rules read (and so what they notify).
    /// </summary>
    public async Task<bool> MayChangeComputedFieldAsync(int fieldId, CancellationToken cancellationToken)
    {
        if (await VisibleIdsAsync(cancellationToken) is not { } visible)
        {
            return true;
        }

        var name = await db.ComputedFields.AsNoTracking().Where(f => f.Id == fieldId).Select(f => f.Name).FirstOrDefaultAsync(cancellationToken);
        if (name is null)
        {
            return true;
        }

        bool Names(string text) => TqlParser.ComputedFieldReferences(text).Contains(name, StringComparer.OrdinalIgnoreCase);
        var seen = visible.ToArray();
        var hidden = await db.AlertRules.AsNoTracking().Where(r => !seen.Contains(r.Id))
            .Select(r => new { r.Query, Filters = r.Signals.Select(s => s.Filter).ToList() }).ToListAsync(cancellationToken);
        return !hidden.Any(r => Names(r.Query) || r.Filters.Any(Names));
    }

    /// <summary>
    /// Who a rule the caller saves runs as: the signed-in user, with their scope as it is now; null with sign-in off (it
    /// reads everything, as everyone does then).
    /// </summary>
    public async Task<AlertRunAs?> RunAsAsync(CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(cancellationToken);
        if (http.HttpContext?.User is not { } user || user.GetRole() is null || user.FindFirstValue(ClaimTypes.NameIdentifier) is not { } id)
        {
            return caller.IsRestricted ? throw new AccessDeniedException("Sign in again: your session doesn't say who you are.") : null;
        }

        return new AlertRunAs(id, caller);
    }

    // Whether the caller sees every rule that matches (always, unrestricted).
    private async Task<bool> SeesEveryRuleAsync(Expression<Func<AlertRule, bool>> uses, CancellationToken cancellationToken)
    {
        if (await VisibleIdsAsync(cancellationToken) is not { } visible)
        {
            return true;
        }

        var users = await db.AlertRules.AsNoTracking().Where(uses).Select(r => r.Id).ToListAsync(cancellationToken);
        return users.All(visible.Contains);
    }

    // The current scopes of the rules' users (those gone or disabled are missing).
    private Task<IReadOnlyDictionary<string, AccessScope>> RunnersAsync(IEnumerable<string?> users, CancellationToken cancellationToken) =>
        policies.ScopesForStoredUsersAsync([.. users.OfType<string>().Distinct()], cancellationToken);

    // Whether a restricted caller sees a rule run as user whose results were read through key: run as a user under at least
    // every policy that applies to the caller, through the scope that user has now.
    private static bool Sees(AccessScope caller, IReadOnlyDictionary<string, AccessScope> runners, string? user, string? key) =>
        user is not null && runners.TryGetValue(user, out var runner) && AccessPolicyService.Covers(caller, runner) && AlertScopes.KeyOf(runner) == key;
}
