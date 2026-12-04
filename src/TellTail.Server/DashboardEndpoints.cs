using System.Globalization;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Dashboards;

namespace TellTail.Server;

/// <summary>Dashboards: <c>/api/dashboards</c>. Viewers read; Editors create, edit and delete.</summary>
public static class DashboardEndpoints
{
    public static RouteGroupBuilder MapDashboardEndpoints(this RouteGroupBuilder api)
    {
        var dashboards = api.MapGroup("/dashboards").RequireAuthorization(UserAuthentication.ViewerPolicy);
        dashboards.MapGet("", List).WithName("ListDashboards");
        dashboards.MapGet("/{id:int}", Get).WithName("GetDashboard");

        var manage = dashboards.MapGroup("").RequireAuthorization(UserAuthentication.EditorPolicy);
        manage.MapPost("", Create).WithName("CreateDashboard");
        manage.MapPut("/{id:int}", Update).WithName("UpdateDashboard");
        manage.MapDelete("/{id:int}", Delete).WithName("DeleteDashboard");
        return api;
    }

    private static async Task<IResult> List(DashboardService dashboards, CancellationToken cancellationToken) =>
        TypedResults.Ok((await dashboards.ListAsync(cancellationToken)).Select(ToDto));

    private static async Task<IResult> Get(int id, DashboardService dashboards, CancellationToken cancellationToken) =>
        await dashboards.GetAsync(id, cancellationToken) is { } dashboard ? TypedResults.Ok(ToDto(dashboard)) : TypedResults.NotFound();

    private static async Task<IResult> Create(
        DashboardInput request, DashboardService dashboards, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (dashboard, errors) = await dashboards.CreateAsync(request, cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        await audit.RecordAsync(AuditActions.DashboardCreate, Target(dashboard!), Summary(dashboard!), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Created($"/api/dashboards/{dashboard!.Id}", ToDto(dashboard));
    }

    private static async Task<IResult> Update(
        int id, DashboardInput request, DashboardService dashboards, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var before = await dashboards.GetAsync(id, cancellationToken);
        var (dashboard, errors, conflict) = await dashboards.UpdateAsync(id, request, cancellationToken);
        if (conflict)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Someone else saved this dashboard meanwhile. Reload it to see their changes, then edit again.");
        }

        if (errors is not null)
        {
            return Invalid(errors);
        }

        if (dashboard is null || before is null)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.DashboardUpdate, Target(dashboard), Changes(before, dashboard), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(ToDto(dashboard));
    }

    private static async Task<IResult> Delete(int id, DashboardService dashboards, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var dashboard = await dashboards.GetAsync(id, cancellationToken);
        if (dashboard is null || !await dashboards.DeleteAsync(id, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.DashboardDelete, Target(dashboard), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    private static IResult Invalid(Dictionary<string, string[]> errors) => TypedResults.ValidationProblem(errors, title: "Invalid dashboard");

    private static AuditTarget Target(Dashboard dashboard) =>
        new(AuditTargets.Dashboard, dashboard.Id.ToString(CultureInfo.InvariantCulture), dashboard.Title);

    /// <summary>Names of the changed settings, then the panel count.</summary>
    private static string Changes(Dashboard before, Dashboard after)
    {
        var changed = new (string Name, bool Changed)[]
        {
            ("title", before.Title != after.Title),
            ("time range", before.TimeRange != after.TimeRange),
            ("auto-refresh", before.RefreshInterval != after.RefreshInterval),
            ("panels", !before.Panels.Select(PanelDto.From).SequenceEqual(after.Panels.Select(PanelDto.From))),
        }.Where(c => c.Changed).Select(c => c.Name).ToList();
        return $"{(changed.Count == 0 ? "No change" : $"Changed {string.Join(", ", changed)}")}; {Summary(after)}";
    }

    private static string Summary(Dashboard dashboard) =>
        dashboard.Panels.Count == 1 ? "1 panel" : $"{dashboard.Panels.Count.ToString(CultureInfo.InvariantCulture)} panels";

    private static DashboardDto ToDto(Dashboard dashboard) => new(
        dashboard.Id,
        dashboard.Title,
        dashboard.TimeRange,
        dashboard.RefreshInterval,
        dashboard.Panels.Select(PanelDto.From).ToList(),
        dashboard.CreatedAt,
        dashboard.UpdatedAt,
        dashboard.Version);

    /// <param name="TimeRange">Default relative range (<c>1h</c>); null = all time.</param>
    /// <param name="RefreshInterval">Auto-refresh (<c>30s</c>); null = off.</param>
    /// <param name="Version">Goes up on every save; send it back with an update to refuse overwriting a newer save.</param>
    public sealed record DashboardDto(
        int Id,
        string Title,
        string? TimeRange,
        string? RefreshInterval,
        IReadOnlyList<PanelDto> Panels,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        int Version);

    /// <param name="Visualization"><c>chart</c>, <c>table</c> or <c>value</c>.</param>
    public sealed record PanelDto(string Title, string Query, string Visualization, int Width, int Height)
    {
        public static PanelDto From(DashboardPanel panel) =>
            new(panel.Title, panel.Query, panel.Visualization.ToString().ToLowerInvariant(), panel.Width, panel.Height);
    }
}
