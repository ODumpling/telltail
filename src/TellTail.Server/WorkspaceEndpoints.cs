using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.Audit;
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
        var workspaces = api.MapGroup("/workspaces").RequireAuthorization(UserAuthentication.ViewerPolicy);
        workspaces.MapGet("", List).WithName("ListWorkspaces");
        workspaces.MapGet("/{id:int}", Get).WithName("GetWorkspace");
        workspaces.MapPost("", Create).WithName("CreateWorkspace");
        workspaces.MapPut("/{id:int}", Update).WithName("UpdateWorkspace");
        workspaces.MapDelete("/{id:int}", Delete).WithName("DeleteWorkspace");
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
        var (workspace, errors) = await workspaces.CreateAsync(request, shared ? null : userId, cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        await audit.RecordAsync(AuditActions.WorkspaceCreate, Target(workspace!.Workspace), Summary(workspace), cancellationToken: cancellationToken);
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
        if (await Check(id, userId, editor, workspaces, cancellationToken) is { } refused)
        {
            return refused;
        }

        if (request.Shared is { } shared && shared != (await workspaces.GetAsync(id, userId, cancellationToken))!.Workspace.OwnerId is null)
        {
            return Invalid(new() { ["shared"] = ["A workspace stays shared or personal; create a new one instead."] });
        }

        var (before, workspace, errors) = await workspaces.UpdateAsync(id, request, cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        if (workspace is null || before is null)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.WorkspaceUpdate, Target(workspace.Workspace), Changes(before, workspace), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(ToDto(workspace, userId, editor, await workspaces.DefaultIdAsync(userId, cancellationToken)));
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
        if (await Check(id, userId, await IsEditor(authorization, user), workspaces, cancellationToken) is { } refused)
        {
            return refused;
        }

        var workspace = (await workspaces.GetAsync(id, userId, cancellationToken))!;
        if (!await workspaces.DeleteAsync(id, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.WorkspaceDelete, Target(workspace.Workspace), cancellationToken: cancellationToken);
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

        await workspaces.SetDefaultAsync(userId, request.WorkspaceId, cancellationToken);
        await audit.RecordAsync(
            AuditActions.WorkspaceSetDefault,
            workspace is null ? new AuditTarget(AuditTargets.User, userId, user.Identity?.Name) : Target(workspace.Workspace),
            workspace is null ? "Cleared" : null,
            cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>404 for a workspace the caller can't see, 403 for one they see but can't manage; null if they can.</summary>
    private static async Task<IResult?> Check(int id, string? userId, bool editor, WorkspaceService workspaces, CancellationToken cancellationToken) =>
        await workspaces.GetAsync(id, userId, cancellationToken) is not { } workspace
            ? TypedResults.NotFound()
            : CanEdit(workspace.Workspace, userId, editor)
                ? null
                : TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Only Editors and Admins manage shared workspaces.");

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
            ("queries", !before.Workspace.Queries.Select(q => (q.Title, q.Kind, q.Query)).SequenceEqual(after.Workspace.Queries.Select(q => (q.Title, q.Kind, q.Query)))),
        }.Where(c => c.Changed).Select(c => c.Name).ToList();
        return changed.Count == 0 ? $"No change; {Contents(after)}" : $"Changed {string.Join(", ", changed)}; {Contents(after)}";
    }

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
        [.. view.Workspace.Queries.Select(q => new SavedQueryDto(q.Title, WorkspaceService.KindName(q.Kind), q.Query))],
        view.Workspace.CreatedAt,
        view.Workspace.UpdatedAt);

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
        DateTimeOffset UpdatedAt);

    /// <param name="Kind"><c>events</c>, <c>aggregates</c> or <c>traces</c>.</param>
    public sealed record SavedQueryDto(string Title, string Kind, string Query);
}
