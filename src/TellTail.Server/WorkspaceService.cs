using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TellTail.Data;
using TellTail.Data.QueryHistory;
using TellTail.Data.Workspaces;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>A workspace as submitted for create or update. Omitted lists are empty.</summary>
/// <param name="Shared">Shared (seen by everyone, managed by Editors) or personal (the caller's own). Create only: false by default.</param>
public sealed record WorkspaceInput(string? Title, bool? Shared, int[]? SignalIds, int[]? DashboardIds, SavedQueryInput[]? Queries);

/// <param name="Kind"><c>events</c>, <c>aggregates</c> or <c>traces</c>.</param>
public sealed record SavedQueryInput(string? Title, string? Kind, string? Query);

/// <summary>A workspace with the ids of its signals and dashboards (as read, without the signals themselves).</summary>
public sealed record WorkspaceView(Workspace Workspace, int[] SignalIds, int[] DashboardIds);

/// <summary>
/// Validates and stores workspaces and each user's default one. <paramref name="db"/> is the request's context, so
/// callers can wrap a change and its audit entry in one transaction.
/// </summary>
public sealed class WorkspaceService(MetadataDbContext db, TimeProvider time)
{
    /// <summary>
    /// The workspaces <paramref name="userId"/> sees: every shared one and their own (null = sign-in is off: shared
    /// only), by title.
    /// </summary>
    public async Task<IReadOnlyList<WorkspaceView>> ListAsync(string? userId, CancellationToken cancellationToken = default) =>
        (await Project(Visible(userId)).ToListAsync(cancellationToken))
            .OrderBy(v => v.Workspace.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(v => v.Workspace.Id).ToList();

    /// <summary>Null if it doesn't exist or <paramref name="userId"/> can't see it.</summary>
    public Task<WorkspaceView?> GetAsync(int id, string? userId, CancellationToken cancellationToken = default) =>
        Project(Visible(userId).Where(w => w.Id == id)).SingleOrDefaultAsync(cancellationToken);

    /// <summary>The id of the workspace <paramref name="userId"/> starts in, if they chose one.</summary>
    public async Task<int?> DefaultIdAsync(string? userId, CancellationToken cancellationToken = default) =>
        userId is null
            ? null
            : await db.WorkspaceDefaults.AsNoTracking().Where(d => d.UserId == userId).Select(d => (int?)d.WorkspaceId).SingleOrDefaultAsync(cancellationToken);

    /// <summary>Sets (or with null clears) the workspace <paramref name="userId"/> starts in; it must be one they see.</summary>
    public async Task SetDefaultAsync(string userId, int? workspaceId, CancellationToken cancellationToken = default)
    {
        var current = await db.WorkspaceDefaults.SingleOrDefaultAsync(d => d.UserId == userId, cancellationToken);
        if (workspaceId is not { } id)
        {
            if (current is not null)
            {
                db.WorkspaceDefaults.Remove(current);
            }
        }
        else if (current is null)
        {
            db.WorkspaceDefaults.Add(new WorkspaceDefault { UserId = userId, WorkspaceId = id });
        }
        else
        {
            current.WorkspaceId = id;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>The new workspace (owned by <paramref name="ownerId"/>; null = shared), or the field errors.</summary>
    public async Task<(WorkspaceView? Workspace, Dictionary<string, string[]>? Errors)> CreateAsync(
        WorkspaceInput input, string? ownerId, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var workspace = new Workspace { Title = "", OwnerId = ownerId, CreatedAt = now };
        if (await ApplyAsync(input, workspace, cancellationToken) is { } errors)
        {
            return (null, errors);
        }

        workspace.UpdatedAt = now;
        db.Workspaces.Add(workspace);
        await db.SaveChangesAsync(cancellationToken);
        return (View(workspace), null);
    }

    /// <summary>
    /// The workspace before and after the update, or the field errors. Its owner never changes; the caller has checked
    /// it may edit <paramref name="id"/>. All null if it no longer exists.
    /// </summary>
    public async Task<(WorkspaceView? Before, WorkspaceView? Workspace, Dictionary<string, string[]>? Errors)> UpdateAsync(
        int id, WorkspaceInput input, CancellationToken cancellationToken = default)
    {
        var workspace = await db.Workspaces.Include(w => w.Signals).Include(w => w.Dashboards).SingleOrDefaultAsync(w => w.Id == id, cancellationToken);
        if (workspace is null)
        {
            return (null, null, null);
        }

        var before = View(workspace) with
        {
            Workspace = new Workspace
            {
                Id = workspace.Id,
                Title = workspace.Title,
                OwnerId = workspace.OwnerId,
                Queries = [.. workspace.Queries.Select(q => new SavedQuery { Title = q.Title, Kind = q.Kind, Query = q.Query })],
                CreatedAt = workspace.CreatedAt,
                UpdatedAt = workspace.UpdatedAt,
            },
        };
        if (await ApplyAsync(input, workspace, cancellationToken) is { } errors)
        {
            return (null, null, errors);
        }

        workspace.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return (before, View(workspace), null);
    }

    /// <summary>False if it doesn't exist. Its links and any defaults pointing at it go with it.</summary>
    public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default) =>
        await db.Workspaces.Where(w => w.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;

    /// <summary><c>events</c>, <c>aggregates</c> or <c>traces</c>.</summary>
    public static string KindName(QueryKind kind) => kind switch
    {
        QueryKind.Aggregates => "aggregates",
        QueryKind.Traces => "traces",
        _ => "events",
    };

    private IQueryable<Workspace> Visible(string? userId) =>
        db.Workspaces.AsNoTracking().Where(w => w.OwnerId == null || (userId != null && w.OwnerId == userId));

    private static IQueryable<WorkspaceView> Project(IQueryable<Workspace> workspaces) =>
        workspaces.Select(w => new WorkspaceView(
                w,
                w.Signals.OrderBy(s => s.Id).Select(s => s.Id).ToArray(),
                w.Dashboards.OrderBy(d => d.Id).Select(d => d.Id).ToArray()));

    private static WorkspaceView View(Workspace workspace) =>
        new(workspace, [.. workspace.Signals.Select(s => s.Id).Order()], [.. workspace.Dashboards.Select(d => d.Id).Order()]);

    /// <summary>Copies valid input onto <paramref name="workspace"/>; returns the errors instead if any field is invalid.</summary>
    private async Task<Dictionary<string, string[]>?> ApplyAsync(WorkspaceInput input, Workspace workspace, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();

        var title = input.Title?.Trim() ?? "";
        if (title.Length == 0 || title.Length > Workspace.MaxTitleLength || title.Contains('\0'))
        {
            errors["title"] = [$"Enter a title of 1–{Workspace.MaxTitleLength} characters."];
        }

        var signalIds = (input.SignalIds ?? []).Distinct().ToArray();
        var signals = signalIds.Length > Workspace.MaxItems
            ? null
            : await db.Signals.Where(s => signalIds.Contains(s.Id)).ToListAsync(cancellationToken);
        if (signals is null)
        {
            errors["signalIds"] = [$"Choose at most {Workspace.MaxItems} signals."];
        }
        else if (Missing(signalIds, signals.Select(s => s.Id)) is { } missing)
        {
            errors["signalIds"] = [$"No signal has the id {missing}; it may have been deleted."];
        }

        var dashboardIds = (input.DashboardIds ?? []).Distinct().ToArray();
        var dashboards = dashboardIds.Length > Workspace.MaxItems
            ? null
            : await db.Dashboards.Where(d => dashboardIds.Contains(d.Id)).ToListAsync(cancellationToken);
        if (dashboards is null)
        {
            errors["dashboardIds"] = [$"Choose at most {Workspace.MaxItems} dashboards."];
        }
        else if (Missing(dashboardIds, dashboards.Select(d => d.Id)) is { } missing)
        {
            errors["dashboardIds"] = [$"No dashboard has the id {missing}; it may have been deleted."];
        }

        var queries = new List<SavedQuery>();
        var inputs = input.Queries ?? [];
        if (inputs.Length > Workspace.MaxQueries)
        {
            errors["queries"] = [$"Save at most {Workspace.MaxQueries} queries in one workspace."];
        }
        else
        {
            for (var i = 0; i < inputs.Length; i++)
            {
                if (ValidateQuery(inputs[i], $"queries[{i}]", errors) is { } query)
                {
                    queries.Add(query);
                }
            }
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        workspace.Title = title;
        workspace.Signals = signals!;
        workspace.Dashboards = dashboards!;
        workspace.Queries = queries;
        return null;
    }

    private static string? Missing(int[] wanted, IEnumerable<int> found)
    {
        var have = found.ToHashSet();
        return wanted.Where(id => !have.Contains(id)).Order().Select(id => (int?)id).FirstOrDefault()?.ToString(CultureInfo.InvariantCulture);
    }

    private static SavedQuery? ValidateQuery(SavedQueryInput? input, string key, Dictionary<string, string[]> errors)
    {
        var before = errors.Count;
        var title = input?.Title?.Trim() ?? "";
        if (title.Length == 0 || title.Length > SavedQuery.MaxTitleLength || title.Contains('\0'))
        {
            errors[$"{key}.title"] = [$"Enter a title of 1–{SavedQuery.MaxTitleLength} characters."];
        }

        QueryKind? kind = input?.Kind switch
        {
            "events" => QueryKind.Events,
            "aggregates" => QueryKind.Aggregates,
            "traces" => QueryKind.Traces,
            _ => null,
        };
        if (kind is null)
        {
            errors[$"{key}.kind"] = ["A kind is events, aggregates or traces."];
        }

        var text = input?.Query?.Trim() ?? "";
        if (text.Length == 0)
        {
            errors[$"{key}.query"] = ["Enter a query."];
        }
        else if (text.Length > QueryHistoryEntry.MaxQueryLength)
        {
            errors[$"{key}.query"] = [$"Use at most {QueryHistoryEntry.MaxQueryLength} characters."];
        }
        else if (kind is { } k)
        {
            try
            {
                _ = k switch
                {
                    QueryKind.Aggregates => (object)TqlParser.ParseAggregate(text),
                    QueryKind.Traces => TqlParser.Parse(text, TqlTarget.Spans),
                    _ => TqlParser.Parse(text),
                };
            }
            catch (TqlException ex)
            {
                errors[$"{key}.query"] = [ex.Message];
            }
        }

        return errors.Count > before ? null : new SavedQuery { Title = title, Kind = kind!.Value, Query = text };
    }
}
