using System.Linq.Expressions;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using TellTail.Alerts;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Data;
using TellTail.Data.Access;
using TellTail.Data.Alerts;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// Alert rules under access policies (#181). A rule's values, groups and history come from what it reads, as the user who
/// last saved it (<see cref="AlertRule.RunAsUserId"/>, <see cref="AlertReads"/>). A caller a policy restricts sees (and
/// changes) only rules that read no more than they may: run as a user under at least every policy that applies to the
/// caller; and of what those hold, only what was read through the scope that user has now (<see cref="AlertView"/>), so
/// nothing from before that user's access changed. Others see every rule, whole. A save runs the rule as the caller (<see cref="RunAsAsync"/>),
/// and a restricted caller changes a notification channel, a signal or a computed field only if they see every rule that
/// notifies it or reads through it (<see cref="MayChangeChannelAsync"/>, <see cref="MayChangeSignalAsync"/>,
/// <see cref="MayChangeComputedFieldAsync"/>), or they could change what such a rule reads or where it sends that. The same
/// goes for the reports that use one (<see cref="ReportAccess"/>), which these ask too.
/// </summary>
public sealed class AlertAccess(
    RequestAccessScope access,
    AccessPolicyService policies,
    MetadataDbContext db,
    IHttpContextAccessor http,
    ReportAccess reports,
    CaseMappingSource caseMapping,
    ILogger<AlertAccess> logger)
{
    /// <summary>What refusing a change to a channel says.</summary>
    public const string ChannelDenied =
        "This channel notifies alert rules an access policy keeps from you, or gets other users' reports, so you can't change or delete it: ask someone no policy restricts.";

    /// <summary>What refusing a change to a signal or computed field says.</summary>
    public const string DefinitionDenied =
        "Alert rules or reports that read what an access policy keeps from you read through this, so you can't change or delete it: ask someone no policy restricts.";

    /// <summary>The same for scheduled reports.</summary>
    public ReportAccess Reports => reports;

    /// <summary>The caller's scope (refused, 403, when a policy of theirs is broken).</summary>
    public async Task<AccessScope> CallerAsync(CancellationToken cancellationToken)
    {
        var scope = await access.GetAsync(cancellationToken);
        scope.Demand(AccessNeed.Scoped);
        return scope;
    }

    /// <summary>
    /// What the caller may see of <paramref name="rules"/> (not tracked), in order; the state of each is cut to it for a
    /// restricted caller (<see cref="AlertScopes.ShowOnly(AlertRule, string)"/>).
    /// </summary>
    public async Task<IReadOnlyList<AlertView>> VisibleAsync(IReadOnlyList<AlertRule> rules, CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(cancellationToken);
        if (!caller.IsRestricted)
        {
            return [.. rules.Select(r => new AlertView(r, null, null))];
        }

        var runners = await RunnersAsync(rules.Select(r => r.RunAsUserId), cancellationToken);
        var views = new List<AlertView>();
        foreach (var rule in rules)
        {
            if (ScopeSeen(caller, runners, rule.RunAsUserId) is { } scope)
            {
                // Kept under the scope's key on this store.
                var key = await KeyAsync(scope, cancellationToken);
                AlertScopes.ShowOnly(rule, key);
                views.Add(new AlertView(rule, scope, key));
            }
        }

        return views;
    }

    /// <summary>How long a caller waits for the store to say how it changes case before a rule is shown without its state.</summary>
    private static readonly TimeSpan CaseMappingWait = TimeSpan.FromSeconds(5);

    // How the store changes case, read at most once per request (AlertAccess is the request's), and only when a scope shown
    // needs it; null when the store couldn't say (soon enough). Not waited for in a metadata transaction (ReadyAsync).
    private Task<CaseMapping?>? _caseMapping;

    /// <summary>
    /// The key of what <paramref name="scope"/> reads on this store (<see cref="AlertScopes.KeyOfAsync(CaseMappingSource, AccessScope, CancellationToken)"/>),
    /// as views show what was kept under it. When the store can't say how it changes case in 5 s (in a metadata
    /// transaction, which may hold the database's write lock, at once: see <see cref="ReadyAsync"/>), one no data is kept
    /// under (<see cref="AlertScopes.UnknownKey"/>), so the rule is shown, muted, edited or deleted as ever, without its
    /// state, rather than refused, as these read no telemetry.
    /// </summary>
    public async Task<string?> KeyAsync(AccessScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!scope.IsRestricted || !scope.ChangesCase)
        {
            return scope.IsRestricted ? scope.KeyOn(null) : null;
        }

        return await CaseMappingAsync(cancellationToken) is { } mapping ? scope.KeyOn(mapping) : AlertScopes.UnknownKey;
    }

    private Task<CaseMapping?> CaseMappingAsync(CancellationToken cancellationToken)
    {
        if (_caseMapping is { } read)
        {
            return read;
        }

        if (db.Database.CurrentTransaction is not null && caseMapping.GetAsync(CancellationToken.None) is { IsCompleted: false } pending)
        {
            // Not waited for (nor reported: nothing failed yet), and asked again later in the request.
            _ = pending.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return Task.FromResult<CaseMapping?>(null);
        }

        return _caseMapping = ReadCaseMappingAsync(cancellationToken);
    }

    /// <summary>
    /// Reads how the store changes case for rule <paramref name="ruleId"/> (in 5 s), when a restricted caller is shown it
    /// through a scope whose filters change case: for a change that shows it in a metadata transaction, which doesn't
    /// wait for it (<see cref="KeyAsync"/>), so a store that hasn't said yet doesn't make the rule's group look gone.
    /// </summary>
    public async Task ReadyAsync(int ruleId, CancellationToken cancellationToken)
    {
        if (!(await CallerAsync(cancellationToken)).IsRestricted)
        {
            return;
        }

        var runAs = await db.AlertRules.AsNoTracking().Where(r => r.Id == ruleId).Select(r => r.RunAsUserId).FirstOrDefaultAsync(cancellationToken);
        if (runAs is not null && (await RunnersAsync([runAs], cancellationToken)).TryGetValue(runAs, out var scope) && scope.IsRestricted && scope.ChangesCase)
        {
            await CaseMappingAsync(cancellationToken);
        }
    }

    private async Task<CaseMapping?> ReadCaseMappingAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await caseMapping.GetAsync(cancellationToken).WaitAsync(CaseMappingWait, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            // The store's message may name its server: logged (once a request, without the stack), never shown.
            logger.LogWarning("Couldn't read how the event store changes case; alert rules are shown without their state: {Reason}", ex.Message);
            return null;
        }
    }

    /// <summary>What the caller may see of <paramref name="rule"/> (not tracked); null when nothing (or there is no such rule).</summary>
    public async Task<AlertView?> ViewAsync(AlertRule? rule, CancellationToken cancellationToken) =>
        rule is null ? null : (await VisibleAsync([rule], cancellationToken)).SingleOrDefault();

    /// <summary>The ids of the rules the caller may see; null when they see every rule.</summary>
    public async Task<IReadOnlySet<int>?> VisibleIdsAsync(CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(cancellationToken);
        if (!caller.IsRestricted)
        {
            return null;
        }

        var rules = await db.AlertRules.AsNoTracking().Where(r => r.RunAsUserId != null)
            .Select(r => new { r.Id, r.RunAsUserId }).ToListAsync(cancellationToken);
        var runners = await RunnersAsync(rules.Select(r => r.RunAsUserId), cancellationToken);
        return rules.Where(r => ScopeSeen(caller, runners, r.RunAsUserId) is not null).Select(r => r.Id).ToHashSet();
    }

    /// <summary>
    /// Whether the caller may change or delete the channel <paramref name="channelId"/>: a restricted caller only when they
    /// see every rule that notifies it, as otherwise they could send what those rules read somewhere else.
    /// </summary>
    public async Task<bool> MayChangeChannelAsync(int channelId, CancellationToken cancellationToken) =>
        await SeesEveryRuleAsync(r => r.Channels.Any(c => c.Id == channelId), cancellationToken)
        && await reports.MayChangeChannelAsync(channelId, cancellationToken);

    /// <summary>
    /// Whether the caller may change or delete the signal <paramref name="signalId"/>: a restricted caller only when they
    /// see every rule narrowed by it, as otherwise they could change what those rules read (and so what they notify).
    /// </summary>
    public async Task<bool> MayChangeSignalAsync(int signalId, CancellationToken cancellationToken) =>
        await SeesEveryRuleAsync(r => r.Signals.Any(s => s.Id == signalId), cancellationToken)
        && await reports.MayChangeSignalAsync(signalId, cancellationToken);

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
        return !hidden.Any(r => Names(r.Query) || r.Filters.Any(Names)) && await reports.MayChangeComputedFieldAsync(name, cancellationToken);
    }

    /// <summary>
    /// Who a rule the caller saves runs as: the signed-in user, with their scope as it is now; null with sign-in off (it
    /// reads everything, as everyone does then).
    /// </summary>
    public async Task<AlertRunAs?> RunAsAsync(CancellationToken cancellationToken)
    {
        var caller = await CallerAsync(cancellationToken);
        if (http.HttpContext?.User is not { } user || user.GetRole() is null || user.GetUserId() is not { } id)
        {
            return caller.IsRestricted ? throw new AccessDeniedException("Sign in again: your session doesn't say who you are.") : null;
        }

        return new AlertRunAs(id, caller);
    }

    /// <summary>
    /// Who points a channel somewhere else, for the rules it notifies (<see cref="AlertRuleChannel.ChangedByUserId"/>): the
    /// caller when an access policy restricts them, else null.
    /// </summary>
    public async Task<AlertRunAs?> ChangedByAsync(CancellationToken cancellationToken) =>
        await RunAsAsync(cancellationToken) is { Scope.IsRestricted: true } caller ? caller : null;

    /// <summary>
    /// Before the user <paramref name="userId"/> is deleted (in the caller's transaction): the rules they saved go on
    /// reading everything if no access policy applies to them. Otherwise those stop (<see cref="AlertReads.RunnerGone"/>),
    /// as nothing says any more what they may read: returns their titles.
    /// </summary>
    public async Task<IReadOnlyList<string>> UserDeletingAsync(string userId, CancellationToken cancellationToken)
    {
        var titles = await db.AlertRules.AsNoTracking().Where(r => r.RunAsUserId == userId).Select(r => r.Title).ToListAsync(cancellationToken);
        if (titles.Count == 0 || await policies.ScopeForStoredUserAsync(userId, includeDisabled: true, cancellationToken) is not { IsRestricted: false })
        {
            return [.. titles.Order(StringComparer.OrdinalIgnoreCase)];
        }

        await db.AlertRules.Where(r => r.RunAsUserId == userId).ExecuteUpdateAsync(set => set.SetProperty(r => r.RunAsUserId, (string?)null), cancellationToken);
        return [];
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

    // The current scopes of the rules' users (those gone are missing), as the rules read (AlertReads).
    private Task<IReadOnlyDictionary<string, AccessScope>> RunnersAsync(IEnumerable<string?> users, CancellationToken cancellationToken) =>
        policies.ScopesForStoredUsersAsync([.. users.OfType<string>().Distinct()], includeDisabled: true, cancellationToken);

    // The scope a rule run as user reads through now, if a restricted caller sees the rule: run as a user under at least
    // every policy that applies to the caller.
    private static AccessScope? ScopeSeen(AccessScope caller, IReadOnlyDictionary<string, AccessScope> runners, string? user) =>
        user is not null && runners.TryGetValue(user, out var runner) && AccessPolicyService.Covers(caller, runner) ? runner : null;
}

/// <summary>What a caller may see of an alert rule.</summary>
/// <param name="Rule">The rule, its state cut to what was read through <paramref name="Scope"/>.</param>
/// <param name="Scope">
/// For a caller an access policy restricts: the scope the rule reads through now, as it was when the caller was let see it.
/// Its groups, history and chart are read by this one, not worked out again, so a policy changed meanwhile shows no more.
/// Null for everyone else: they see all of it.
/// </param>
/// <param name="ScopeKey">
/// The key of <paramref name="Scope"/> on this store (<see cref="AlertAccess.KeyAsync"/>): what the rule's groups and
/// history entries must have been read through. Null: any.
/// </param>
public sealed record AlertView(AlertRule Rule, AccessScope? Scope, string? ScopeKey);
