using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using TellTail.Data;
using TellTail.Data.Access;
using TellTail.Data.Reports;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// Scheduled reports under access policies (#181). A report reads as its owner, the user who last saved it
/// (<see cref="ReportReader"/>), and anyone may save one over: it then reads as them. But it also reads through a
/// dashboard, signals and computed fields, and goes to channels, that any Editor can change without saving the report. So
/// a caller a policy restricts changes the former only where every report using it reads no more than they may, and a
/// channel only where every report it gets is their own: otherwise they could have what they can't read sent to them.
/// </summary>
/// <remarks>
/// A channel is stricter than an alert rule's, whose link keeps who moved it: nothing else tells that a report's channel
/// was pointed somewhere else by someone who could read what its owner did then, but not what the owner reads now.
/// </remarks>
public sealed class ReportAccess(RequestAccessScope access, AccessPolicyService policies, MetadataDbContext db, IHttpContextAccessor http)
{
    /// <summary>What refusing a change to a dashboard says.</summary>
    public const string DashboardDenied =
        "Reports that read what an access policy keeps from you show this dashboard, so you can't change it: ask someone who can read that, or save a copy.";

    /// <summary>Whether the caller may change the dashboard <paramref name="dashboardId"/>.</summary>
    public Task<bool> MayChangeDashboardAsync(int dashboardId, CancellationToken cancellationToken) =>
        ReadsNoMoreAsync(r => r.DashboardId == dashboardId, cancellationToken);

    /// <summary>
    /// Whether the caller may update the report <paramref name="reportId"/> by importing a template (which makes them its
    /// owner): only one whose owner reads no more than they may, as alert rules they can't see aren't updated.
    /// </summary>
    public Task<bool> MayChangeReportAsync(int reportId, CancellationToken cancellationToken) =>
        ReadsNoMoreAsync(r => r.Id == reportId, cancellationToken);

    /// <summary>
    /// The ids of the reports the caller may update by importing a template (<see cref="MayChangeReportAsync"/>), as of
    /// now; null when they may update every one.
    /// </summary>
    public async Task<IReadOnlySet<int>?> ChangeableIdsAsync(CancellationToken cancellationToken)
    {
        var caller = await access.GetAsync(cancellationToken);
        if (!caller.IsRestricted)
        {
            return null;
        }

        var reports = await db.Reports.AsNoTracking().Select(r => new { r.Id, r.OwnerId }).ToListAsync(cancellationToken);
        var scopes = await policies.ScopesForStoredUsersAsync([.. reports.Select(r => r.OwnerId).OfType<string>().Distinct()], includeDisabled: true, cancellationToken);
        return reports
            .Where(r => r.OwnerId is null || !scopes.TryGetValue(r.OwnerId, out var owner) || AccessPolicyService.Covers(caller, owner))
            .Select(r => r.Id)
            .ToHashSet();
    }

    /// <summary>Whether the caller may change the signal <paramref name="signalId"/>.</summary>
    public Task<bool> MayChangeSignalAsync(int signalId, CancellationToken cancellationToken) =>
        ReadsNoMoreAsync(r => r.Signals.Any(s => s.Id == signalId), cancellationToken);

    /// <summary>
    /// Whether the caller may change the computed field <paramref name="name"/>: one the query of a report, a signal of it
    /// or a query of its dashboard names.
    /// </summary>
    public async Task<bool> MayChangeComputedFieldAsync(string name, CancellationToken cancellationToken)
    {
        if (!(await access.GetAsync(cancellationToken)).IsRestricted)
        {
            return true;
        }

        bool Names(string? text) => text is not null && TqlParser.ComputedFieldReferences(text).Contains(name, StringComparer.OrdinalIgnoreCase);
        var reports = await db.Reports.AsNoTracking().Include(r => r.Dashboard).Include(r => r.Signals).AsSplitQuery().ToListAsync(cancellationToken);
        var users = reports
            .Where(r => Names(r.Query) || r.Signals.Any(s => Names(s.Filter))
                || (r.Dashboard is { } d && (d.Panels.Any(p => Names(p.Query)) || d.Variables.Any(v => Names(v.Query)))))
            .Select(r => r.Id).ToArray();
        return await ReadsNoMoreAsync(r => users.Contains(r.Id), cancellationToken);
    }

    /// <summary>Whether the caller may change the channel <paramref name="channelId"/>.</summary>
    public async Task<bool> MayChangeChannelAsync(int channelId, CancellationToken cancellationToken)
    {
        if (!(await access.GetAsync(cancellationToken)).IsRestricted)
        {
            return true;
        }

        var caller = http.HttpContext?.User.GetUserId();
        return caller is not null
            && !await db.Reports.AnyAsync(r => r.OwnerId != null && r.OwnerId != caller && r.Channels.Any(c => c.Id == channelId), cancellationToken);
    }

    // Whether every report that matches is owned by someone under at least the caller's policies (disabled or not: they may
    // be enabled again). One without an owner, or whose owner is gone, doesn't run until someone saves it as theirs.
    private async Task<bool> ReadsNoMoreAsync(Expression<Func<Report, bool>> uses, CancellationToken cancellationToken)
    {
        var caller = await access.GetAsync(cancellationToken);
        if (!caller.IsRestricted)
        {
            return true;
        }

        var owners = await db.Reports.AsNoTracking().Where(uses).Where(r => r.OwnerId != null).Select(r => r.OwnerId!).Distinct().ToListAsync(cancellationToken);
        var scopes = await policies.ScopesForStoredUsersAsync(owners, includeDisabled: true, cancellationToken);
        return scopes.Values.All(owner => AccessPolicyService.Covers(caller, owner));
    }
}
