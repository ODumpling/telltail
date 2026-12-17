using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TellTail.Data;
using TellTail.Data.Computed;
using TellTail.Data.LookupTables;
using TellTail.Data.QueryHistory;
using TellTail.Data.Workspaces;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>A workspace as submitted for create or update. Omitted lists are empty.</summary>
/// <param name="Shared">Shared (seen by everyone, managed by Editors) or personal (the caller's own). Create only: false by default.</param>
/// <param name="Version">On update, the version the edit started from: a save over a newer one is refused (409). Null skips the check.</param>
public sealed record WorkspaceInput(
    string? Title, bool? Shared, int[]? SignalIds, int[]? DashboardIds, SavedQueryInput[]? Queries, int? Version = null);

/// <summary>Items to add to a workspace, keeping what it holds (ids it has already are skipped).</summary>
public sealed record WorkspaceAdditions(int[]? SignalIds, int[]? DashboardIds, SavedQueryInput[]? Queries);

/// <param name="Kind"><c>events</c>, <c>aggregates</c> or <c>traces</c>.</param>
/// <param name="SignalIds">Signals selected with it (events and aggregates only).</param>
public sealed record SavedQueryInput(string? Title, string? Kind, string? Query, int[]? SignalIds = null);

/// <summary>A workspace with the ids of its signals and dashboards (as read, without the signals themselves).</summary>
public sealed record WorkspaceView(Workspace Workspace, int[] SignalIds, int[] DashboardIds);

/// <summary>
/// The outcome of a change: the workspace before and after, or field errors, or <see cref="Conflict"/> (changed
/// meanwhile); all null and false if it doesn't exist. Only <see cref="After"/> if nothing changed (an addition of
/// what it holds already).
/// </summary>
public sealed record WorkspaceChange(WorkspaceView? Before, WorkspaceView? After, Dictionary<string, string[]>? Errors, bool Conflict);

/// <summary>
/// Validates and stores workspaces and each user's default one. <paramref name="db"/> is the request's context, so
/// callers can wrap a change and its audit entry in one transaction. Signal and dashboard ids that no longer exist
/// (deleted after the caller read them) are left out rather than refused.
/// </summary>
public sealed partial class WorkspaceService(MetadataDbContext db, TimeProvider time)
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

    /// <summary>
    /// Sets (or with null clears) the workspace <paramref name="userId"/> starts in; the caller has checked they see
    /// it. False if it was deleted meanwhile.
    /// </summary>
    public async Task<bool> SetDefaultAsync(string userId, int? workspaceId, CancellationToken cancellationToken = default)
    {
        await db.WorkspaceDefaults.Where(d => d.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        if (workspaceId is not { } id)
        {
            return true;
        }

        // Two requests at once: the second replaces the first's row. A workspace deleted meanwhile: a foreign key error.
        try
        {
            db.WorkspaceDefaults.Add(new WorkspaceDefault { UserId = userId, WorkspaceId = id });
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (IsConflict(ex))
        {
            db.ChangeTracker.Clear();
            if (!await db.Workspaces.AnyAsync(w => w.Id == id, cancellationToken))
            {
                return false;
            }

            await db.WorkspaceDefaults.Where(d => d.UserId == userId).ExecuteUpdateAsync(s => s.SetProperty(d => d.WorkspaceId, id), cancellationToken);
            return true;
        }
    }

    /// <summary>
    /// The new workspace (owned by <paramref name="ownerId"/>; null = shared), or the field errors (<c>""</c>: the
    /// owner, or everyone, has the most workspaces kept).
    /// </summary>
    public async Task<WorkspaceChange> CreateAsync(WorkspaceInput input, string? ownerId, CancellationToken cancellationToken = default)
    {
        var count = await db.Workspaces.CountAsync(w => w.OwnerId == ownerId, cancellationToken);
        if (count >= (ownerId is null ? Workspace.MaxShared : Workspace.MaxPersonal))
        {
            return new(null, null, new()
            {
                [""] = [ownerId is null
                    ? $"There are {Workspace.MaxShared} shared workspaces, the most kept; delete one first."
                    : $"You have {Workspace.MaxPersonal} personal workspaces, the most one user keeps; delete one first."],
            }, false);
        }

        var now = time.GetUtcNow();
        var workspace = new Workspace { Title = "", OwnerId = ownerId, CreatedAt = now, Version = 1 };
        if (await ApplyAsync(input, workspace, cancellationToken) is { } errors)
        {
            return new(null, null, errors, false);
        }

        workspace.UpdatedAt = now;
        db.Workspaces.Add(workspace);
        return await SaveAsync(null, workspace, cancellationToken);
    }

    /// <summary>
    /// Replaces the title and lists (its owner never changes); the caller has checked it may edit <paramref name="id"/>.
    /// </summary>
    public async Task<WorkspaceChange> UpdateAsync(int id, WorkspaceInput input, CancellationToken cancellationToken = default)
    {
        if (await LoadAsync(id, cancellationToken) is not { } workspace)
        {
            return new(null, null, null, false);
        }

        if (input.Version is { } version && version != workspace.Version)
        {
            return new(null, null, null, true);
        }

        var before = Snapshot(workspace);
        if (await ApplyAsync(input, workspace, cancellationToken) is { } errors)
        {
            return new(null, null, errors, false);
        }

        return await SaveAsync(before, workspace, cancellationToken);
    }

    /// <summary>
    /// Adds signals, dashboards and saved queries to what the workspace holds, read and saved here, so nothing anyone
    /// else changed meanwhile is lost (a concurrent change makes it try again). Adding only what it holds already saves
    /// nothing. Errors in added queries are keyed by their index in <paramref name="additions"/>.
    /// </summary>
    public async Task<WorkspaceChange> AddAsync(int id, WorkspaceAdditions additions, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (await LoadAsync(id, cancellationToken) is not { } workspace)
            {
                return new(null, null, null, false);
            }

            var before = Snapshot(workspace);
            var input = new WorkspaceInput(
                workspace.Title,
                null,
                [.. workspace.Signals.Select(s => s.Id), .. additions.SignalIds ?? []],
                [.. workspace.Dashboards.Select(d => d.Id), .. additions.DashboardIds ?? []],
                [.. workspace.Queries.Select(q => new SavedQueryInput(q.Title, KindName(q.Kind), q.Query, [.. q.SignalIds])), .. additions.Queries ?? []]);
            var saved = workspace.Queries.Count;
            if (await ApplyAsync(input, workspace, cancellationToken, firstNewQuery: saved) is { } errors)
            {
                return new(null, null, Rekey(errors, saved), false);
            }

            if (workspace.Queries.Count == saved
                && before.SignalIds.SequenceEqual(workspace.Signals.Select(s => s.Id).Order())
                && before.DashboardIds.SequenceEqual(workspace.Dashboards.Select(d => d.Id).Order()))
            {
                db.ChangeTracker.Clear();
                return new(null, before, null, false);
            }

            var change = await SaveAsync(before, workspace, cancellationToken);
            if (!change.Conflict || attempt == 2)
            {
                return change;
            }
        }
    }

    /// <summary><c>queries[i]</c> keys counted from the first added query (<paramref name="saved"/> came before).</summary>
    private static Dictionary<string, string[]> Rekey(Dictionary<string, string[]> errors, int saved) =>
        errors.ToDictionary(
            e => QueryIndex().Replace(e.Key, m => $"queries[{int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - saved}]"),
            e => e.Value);

    [GeneratedRegex(@"^queries\[(\d+)\]")]
    private static partial Regex QueryIndex();

    /// <summary>
    /// A save that lost a race: a newer version, the same link added twice, or a signal, dashboard or workspace deleted
    /// meanwhile. Anything else (a locked database, say) is an error, not a conflict.
    /// </summary>
    private static bool IsConflict(DbUpdateException exception) =>
        exception is DbUpdateConcurrencyException
        || exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation }
        // SQLITE_CONSTRAINT_UNIQUE, _PRIMARYKEY, _FOREIGNKEY (not NOT NULL or CHECK: those are bugs).
        || exception.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 or 1555 or 787 };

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

    private Task<Workspace?> LoadAsync(int id, CancellationToken cancellationToken) =>
        db.Workspaces.Include(w => w.Signals).Include(w => w.Dashboards).SingleOrDefaultAsync(w => w.Id == id, cancellationToken);

    private static WorkspaceView View(Workspace workspace) =>
        new(workspace, [.. workspace.Signals.Select(s => s.Id).Order()], [.. workspace.Dashboards.Select(d => d.Id).Order()]);

    /// <summary>A copy of the workspace as read, for the audit entry (the change replaces its lists).</summary>
    private static WorkspaceView Snapshot(Workspace workspace) => View(workspace) with
    {
        Workspace = new Workspace
        {
            Id = workspace.Id,
            Title = workspace.Title,
            OwnerId = workspace.OwnerId,
            Queries = [.. workspace.Queries.Select(q => new SavedQuery { Title = q.Title, Kind = q.Kind, Query = q.Query, SignalIds = [.. q.SignalIds] })],
            CreatedAt = workspace.CreatedAt,
            UpdatedAt = workspace.UpdatedAt,
            Version = workspace.Version,
        },
    };

    /// <summary>
    /// Saves where the version is still the one read (an update) and every linked signal and dashboard still exists;
    /// otherwise a conflict.
    /// </summary>
    private async Task<WorkspaceChange> SaveAsync(WorkspaceView? before, Workspace workspace, CancellationToken cancellationToken)
    {
        if (before is not null)
        {
            workspace.UpdatedAt = time.GetUtcNow();
            workspace.Version++;
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsConflict(ex))
        {
            db.ChangeTracker.Clear();
            return new(null, null, null, true);
        }

        return new(before, View(workspace), null, false);
    }

    /// <summary>
    /// Copies valid input onto <paramref name="workspace"/>; returns the errors instead if any field is invalid. Saved
    /// queries from <paramref name="firstNewQuery"/> on are checked (earlier ones were checked when saved).
    /// </summary>
    private async Task<Dictionary<string, string[]>?> ApplyAsync(
        WorkspaceInput input, Workspace workspace, CancellationToken cancellationToken, int firstNewQuery = 0)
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

        var dashboardIds = (input.DashboardIds ?? []).Distinct().ToArray();
        var dashboards = dashboardIds.Length > Workspace.MaxItems
            ? null
            : await db.Dashboards.Where(d => dashboardIds.Contains(d.Id)).ToListAsync(cancellationToken);
        if (dashboards is null)
        {
            errors["dashboardIds"] = [$"Choose at most {Workspace.MaxItems} dashboards."];
        }

        var queries = new List<SavedQuery>();
        var inputs = input.Queries ?? [];
        if (inputs.Length > Workspace.MaxQueries)
        {
            errors["queries"] = [$"Save at most {Workspace.MaxQueries} queries in one workspace."];
        }
        else
        {
            // New queries parse with the computed fields as they are now (read once, only if there are any).
            var computed = inputs.Length > firstNewQuery ? await db.LoadComputedFieldsAsync(cancellationToken) : null;
            var lookups = inputs.Length > firstNewQuery
                ? await db.LoadLookupColumnsAsync(inputs.Skip(firstNewQuery).Select(q => q?.Query), cancellationToken)
                : QueryLookups.ForChecking();
            for (var i = 0; i < inputs.Length; i++)
            {
                if (ValidateQuery(inputs[i], $"queries[{i}]", errors, i >= firstNewQuery ? computed : null, lookups) is { } query)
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

    private static SavedQuery? ValidateQuery(
        SavedQueryInput? input, string key, Dictionary<string, string[]> errors, ComputedFields? computed, QueryLookups lookups)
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
        else if (computed is not null && kind is { } k)
        {
            try
            {
                _ = k switch
                {
                    QueryKind.Aggregates when TqlParser.IsMetric(text) => TqlParser.ParseMetric(text),
                    QueryKind.Aggregates => (object)TqlParser.ParseAggregate(text, computed, lookups: lookups),
                    QueryKind.Traces => TqlParser.Parse(text, TqlTarget.Spans),
                    _ => TqlParser.Parse(text, computed: computed),
                };
            }
            catch (TqlException ex)
            {
                errors[$"{key}.query"] = [ex.Message];
            }
        }

        // Signals narrow event searches only; ids are kept as given (unknown ones are ignored when it runs, like ?signals=).
        var signalIds = (input?.SignalIds ?? []).Where(id => id > 0).Distinct().Order().ToList();
        if (signalIds.Count > SignalService.MaxSelected)
        {
            errors[$"{key}.signalIds"] = [SignalService.InvalidIdsMessage];
        }
        else if (signalIds.Count > 0 && kind == QueryKind.Traces)
        {
            errors[$"{key}.signalIds"] = ["Signals narrow event searches; a traces query takes none."];
        }

        return errors.Count > before
            ? null
            : new SavedQuery { Title = title, Kind = kind!.Value, Query = text, SignalIds = signalIds };
    }
}
