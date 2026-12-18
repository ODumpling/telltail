using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.QueryHistory;
using TellTail.Data.Workspaces;

namespace TellTail.Server;

/// <summary>
/// Workspaces: <c>/api/workspaces</c>. Everyone (Viewer and up) sees the shared workspaces and their own personal ones,
/// and manages their own; Editors manage shared ones. Another user's personal workspace answers 404. While sign-in is
/// off there are only shared workspaces and no per-user default.
/// </summary>
public static class WorkspaceEndpoints
{
    public static RouteGroupBuilder MapWorkspaceEndpoints(this RouteGroupBuilder api)
    {
        var workspaces = api.MapGroup("/workspaces").RequireAuthorization(UserAuthentication.ViewerPolicy).WithDataAccess(DataAccess.None);
        workspaces.MapGet("", List).WithName("ListWorkspaces");
        workspaces.MapGet("/{id:int}", Get).WithName("GetWorkspace");
        workspaces.MapPost("", Create).WithName("CreateWorkspace");
        workspaces.MapPut("/{id:int}", Update).WithName("UpdateWorkspace");
        workspaces.MapDelete("/{id:int}", Delete).WithName("DeleteWorkspace");
        workspaces.MapPost("/{id:int}/items", Add).WithName("AddToWorkspace");
        workspaces.MapPut("/default", SetDefault).WithName("SetDefaultWorkspace");
        return api;
    }

    private static async Task<IResult> List(
        ClaimsPrincipal user, IOptions<AuthOptions> auth, IAuthorizationService authorization, WorkspaceService workspaces, CancellationToken cancellationToken)
    {
        var userId = QueryHistoryEndpoints.UserId(user, auth);
        var editor = await IsEditor(authorization, user);
        var defaultId = await workspaces.DefaultIdAsync(userId, cancellationToken);
        return TypedResults.Ok((await workspaces.ListAsync(userId, cancellationToken)).Select(w => ToDto(w, userId, editor, defaultId)));
    }

    private static async Task<IResult> Get(
        int id, ClaimsPrincipal user, IOptions<AuthOptions> auth, IAuthorizationService authorization, WorkspaceService workspaces, CancellationToken cancellationToken)
    {
        var userId = QueryHistoryEndpoints.UserId(user, auth);
        return await workspaces.GetAsync(id, userId, cancellationToken) is { } workspace
            ? TypedResults.Ok(ToDto(workspace, userId, await IsEditor(authorization, user), await workspaces.DefaultIdAsync(userId, cancellationToken)))
            : TypedResults.NotFound();
    }

    private static async Task<IResult> Create(
        WorkspaceInput request,
        ClaimsPrincipal user,
        IOptions<AuthOptions> auth,
        IAuthorizationService authorization,
        WorkspaceService workspaces,
        IAuditLog audit,
        MetadataDbContext db,
        CancellationToken cancellationToken)
    {
        var userId = QueryHistoryEndpoints.UserId(user, auth);
        var editor = await IsEditor(authorization, user);
        var shared = request.Shared ?? userId is null;
        if (shared && !editor)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Only Editors and Admins manage shared workspaces.");
        }

        if (!shared && userId is null)
        {
            return Invalid(new() { ["shared"] = ["Personal workspaces need sign-in; with sign-in off, workspaces are shared."] });
        }

        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var change = await workspaces.CreateAsync(request, shared ? null : userId, cancellationToken);
        if (Refused(change, CreateConflict) is { } refused)
        {
            return refused;
        }

        var workspace = change.After!;
        await audit.RecordAsync(AuditActions.WorkspaceCreate, Target(workspace.Workspace), Summary(workspace), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Created(
            $"/api/workspaces/{workspace.Workspace.Id}",
            ToDto(workspace, userId, editor, await workspaces.DefaultIdAsync(userId, cancellationToken)));
    }

    private static async Task<IResult> Update(
        int id,
        WorkspaceInput request,
        ClaimsPrincipal user,
        IOptions<AuthOptions> auth,
        IAuthorizationService authorization,
        WorkspaceService workspaces,
        IAuditLog audit,
        MetadataDbContext db,
        CancellationToken cancellationToken)
    {
        var userId = QueryHistoryEndpoints.UserId(user, auth);
        var editor = await IsEditor(authorization, user);

        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (refused, current) = await CheckAsync(id, userId, editor, workspaces, cancellationToken);
        if (refused is not null)
        {
            return refused;
        }

        if (request.Shared is { } shared && shared != current!.Workspace.OwnerId is null)
        {
            return Invalid(new() { ["shared"] = ["A workspace stays shared or personal; create a new one instead."] });
        }

        var change = await workspaces.UpdateAsync(id, request, cancellationToken);
        if (Refused(change) is { } failed)
        {
            return failed;
        }

        await audit.RecordAsync(AuditActions.WorkspaceUpdate, Target(change.After!.Workspace), Changes(change.Before!, change.After), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(ToDto(change.After, userId, editor, await workspaces.DefaultIdAsync(userId, cancellationToken)));
    }

    /// <summary>Adds signals, dashboards and saved queries to what the workspace holds, without replacing it.</summary>
    private static async Task<IResult> Add(
        int id,
        WorkspaceAdditions request,
        ClaimsPrincipal user,
        IOptions<AuthOptions> auth,
        IAuthorizationService authorization,
        WorkspaceService workspaces,
        IAuditLog audit,
        MetadataDbContext db,
        CancellationToken cancellationToken)
    {
        var userId = QueryHistoryEndpoints.UserId(user, auth);
        var editor = await IsEditor(authorization, user);

        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if ((await CheckAsync(id, userId, editor, workspaces, cancellationToken)).Refused is { } refused)
        {
            return refused;
        }

        var change = await workspaces.AddAsync(id, request, cancellationToken);
        if (Refused(change, AddConflict) is { } failed)
        {
            return failed;
        }

        if (change.Before is null)
        {
            // It held all of it already: nothing saved, nothing to record.
            return TypedResults.Ok(ToDto(change.After!, userId, editor, await workspaces.DefaultIdAsync(userId, cancellationToken)));
        }

        await audit.RecordAsync(AuditActions.WorkspaceUpdate, Target(change.After!.Workspace), Changes(change.Before!, change.After), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(ToDto(change.After, userId, editor, await workspaces.DefaultIdAsync(userId, cancellationToken)));
    }

    private static async Task<IResult> Delete(
        int id,
        ClaimsPrincipal user,
        IOptions<AuthOptions> auth,
        IAuthorizationService authorization,
        WorkspaceService workspaces,
        IAuditLog audit,
        MetadataDbContext db,
        CancellationToken cancellationToken)
    {
        var userId = QueryHistoryEndpoints.UserId(user, auth);

        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (refused, workspace) = await CheckAsync(id, userId, await IsEditor(authorization, user), workspaces, cancellationToken);
        if (refused is not null)
        {
            return refused;
        }

        if (!await workspaces.DeleteAsync(id, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.WorkspaceDelete, Target(workspace!.Workspace), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>The caller's default workspace: <c>{ workspaceId }</c>, null to start in none.</summary>
    private static async Task<IResult> SetDefault(
        DefaultInput request,
        ClaimsPrincipal user,
        IOptions<AuthOptions> auth,
        WorkspaceService workspaces,
        IAuditLog audit,
        MetadataDbContext db,
        CancellationToken cancellationToken)
    {
        if (QueryHistoryEndpoints.UserId(user, auth) is not { } userId)
        {
            return Invalid(new() { ["workspaceId"] = ["A default workspace needs sign-in; with sign-in off, each browser keeps its own."] });
        }

        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        WorkspaceView? workspace = null;
        if (request.WorkspaceId is { } id && (workspace = await workspaces.GetAsync(id, userId, cancellationToken)) is null)
        {
            return Invalid(new() { ["workspaceId"] = [$"No workspace you can see has the id {id}; it may have been deleted."] });
        }

        if (!await workspaces.SetDefaultAsync(userId, request.WorkspaceId, cancellationToken))
        {
            return Invalid(new() { ["workspaceId"] = [$"No workspace you can see has the id {request.WorkspaceId}; it may have been deleted."] });
        }

        await audit.RecordAsync(
            AuditActions.WorkspaceSetDefault,
            workspace is null ? new AuditTarget(AuditTargets.User, userId, user.Identity?.Name) : Target(workspace.Workspace),
            workspace is null ? "Cleared" : null,
            cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// The workspace, or 404 for one the caller can't see and 403 for one they see but can't manage.
    /// </summary>
    private static async Task<(IResult? Refused, WorkspaceView? Workspace)> CheckAsync(
        int id, string? userId, bool editor, WorkspaceService workspaces, CancellationToken cancellationToken) =>
        await workspaces.GetAsync(id, userId, cancellationToken) is not { } workspace
            ? (TypedResults.NotFound(), null)
            : CanEdit(workspace.Workspace, userId, editor)
                ? (null, workspace)
                : (TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Only Editors and Admins manage shared workspaces."), workspace);

    private const string EditConflict =
        "This workspace, or a signal or dashboard in it, changed since this edit started. Load the current version, then try again.";

    private const string CreateConflict = "A chosen signal or dashboard was deleted meanwhile. Try again.";

    private const string AddConflict = "The workspace kept changing while this was saved. Try again.";

    /// <summary>The response for a change that didn't happen (<paramref name="conflict"/>: a 409's title); null if it did.</summary>
    private static IResult? Refused(WorkspaceChange change, string conflict = EditConflict) =>
        change.Conflict
            ? TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: conflict)
            : change.Errors is { } errors
                ? errors.TryGetValue("", out var limit)
                    ? TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: limit[0])
                    : Invalid(errors)
                : change.After is null
                    ? TypedResults.NotFound()
                    : null;

    private static bool CanEdit(Workspace workspace, string? userId, bool editor) =>
        workspace.OwnerId is null ? editor : workspace.OwnerId == userId;

    private static async Task<bool> IsEditor(IAuthorizationService authorization, ClaimsPrincipal user) =>
        (await authorization.AuthorizeAsync(user, UserAuthentication.EditorPolicy)).Succeeded;

    private static IResult Invalid(Dictionary<string, string[]> errors) => TypedResults.ValidationProblem(errors, title: "Invalid workspace");

    private static AuditTarget Target(Workspace workspace) =>
        new(AuditTargets.Workspace, workspace.Id.ToString(CultureInfo.InvariantCulture), workspace.Title);

    // Counts only: saved queries can hold sensitive search terms.
    private static string Summary(WorkspaceView workspace) =>
        $"{(workspace.Workspace.OwnerId is null ? "Shared" : "Personal")}; {Contents(workspace)}";

    private static string Contents(WorkspaceView workspace) =>
        $"{Count(workspace.SignalIds.Length, "signal")}, {Count(workspace.DashboardIds.Length, "dashboard")}, "
        + Count(workspace.Workspace.Queries.Count, "query", "queries");

    private static string Changes(WorkspaceView before, WorkspaceView after)
    {
        var changed = new (string Name, bool Changed)[]
        {
            ("title", before.Workspace.Title != after.Workspace.Title),
            ("signals", !before.SignalIds.SequenceEqual(after.SignalIds)),
            ("dashboards", !before.DashboardIds.SequenceEqual(after.DashboardIds)),
            ("queries", !before.Workspace.Queries.Select(Key).SequenceEqual(after.Workspace.Queries.Select(Key))),
        }.Where(c => c.Changed).Select(c => c.Name).ToList();
        return changed.Count == 0 ? $"No change; {Contents(after)}" : $"Changed {string.Join(", ", changed)}; {Contents(after)}";
    }

    private static (string, QueryKind, string, string) Key(SavedQuery query) =>
        (query.Title, query.Kind, query.Query, string.Join(',', query.SignalIds));

    private static string Count(int count, string one, string? many = null) =>
        $"{count} {(count == 1 ? one : many ?? one + "s")}";

    private static WorkspaceDto ToDto(WorkspaceView view, string? userId, bool editor, int? defaultId) => new(
        view.Workspace.Id,
        view.Workspace.Title,
        view.Workspace.OwnerId is null,
        CanEdit(view.Workspace, userId, editor),
        view.Workspace.Id == defaultId,
        view.SignalIds,
        view.DashboardIds,
        [.. view.Workspace.Queries.Select(q => new SavedQueryDto(q.Title, WorkspaceService.KindName(q.Kind), q.Query, [.. q.SignalIds]))],
        view.Workspace.CreatedAt,
        view.Workspace.UpdatedAt,
        view.Workspace.Version);

    public sealed record DefaultInput(int? WorkspaceId);

    /// <param name="Shared">Seen by everyone (managed by Editors), else the caller's own.</param>
    /// <param name="CanEdit">Whether the caller may change or delete it.</param>
    /// <param name="IsDefault">Whether the caller starts in it.</param>
    public sealed record WorkspaceDto(
        int Id,
        string Title,
        bool Shared,
        bool CanEdit,
        bool IsDefault,
        int[] SignalIds,
        int[] DashboardIds,
        SavedQueryDto[] Queries,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        int Version);

    /// <param name="Kind"><c>events</c>, <c>aggregates</c> or <c>traces</c>.</param>
    /// <param name="SignalIds">Signals selected with it, for the Events page.</param>
    public sealed record SavedQueryDto(string Title, string Kind, string Query, int[] SignalIds);
}
