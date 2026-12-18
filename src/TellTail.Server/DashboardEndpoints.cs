using System.Globalization;
using System.Text.Json;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Dashboards;

namespace TellTail.Server;

/// <summary>
/// Dashboards: <c>/api/dashboards</c>. Viewers read; Editors create, edit and delete. One that a report shows which reads
/// more than a restricted Editor may can't be changed by them (403, <see cref="ReportAccess"/>).
/// </summary>
public static class DashboardEndpoints
{
    public static RouteGroupBuilder MapDashboardEndpoints(this RouteGroupBuilder api)
    {
        var dashboards = api.MapGroup("/dashboards").RequireAuthorization(UserAuthentication.ViewerPolicy).WithDataAccess(DataAccess.None);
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
        int id, DashboardInput request, DashboardService dashboards, ReportAccess access, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await access.MayChangeDashboardAsync(id, cancellationToken))
        {
            return AccessControl.Denied(ReportAccess.DashboardDenied);
        }

        var (before, dashboard, errors, conflict) = await dashboards.UpdateAsync(id, request, cancellationToken);
        if (conflict)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Someone else saved this dashboard since this edit started. Load their version, then edit again.");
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
        if (dashboard is null)
        {
            return TypedResults.NotFound();
        }

        var (deleted, inUse) = await ReportService.DeleteUnusedAsync(
            db, transaction, "dashboard", r => r.DashboardId == id, () => dashboards.DeleteAsync(id, cancellationToken), cancellationToken);
        if (inUse is not null)
        {
            return inUse;
        }

        if (!deleted)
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
            // By value: options hold lists, which records compare by reference.
            ("variables", Json(before.Variables) != Json(after.Variables)),
            ("panels", Json(before.Panels) != Json(after.Panels)),
        }.Where(c => c.Changed).Select(c => c.Name).ToList();
        return $"{(changed.Count == 0 ? "No change" : $"Changed {string.Join(", ", changed)}")}; {Summary(after)}";
    }

    private static string Json(List<DashboardPanel> panels) => JsonSerializer.Serialize(panels.Select(PanelDto.From), JsonSerializerOptions.Web);

    private static string Json(List<DashboardVariable> variables) => JsonSerializer.Serialize(variables.Select(VariableDto.From), JsonSerializerOptions.Web);

    private static string Summary(Dashboard dashboard) =>
        dashboard.Panels.Count == 1 ? "1 panel" : $"{dashboard.Panels.Count.ToString(CultureInfo.InvariantCulture)} panels";

    private static DashboardDto ToDto(Dashboard dashboard) => new(
        dashboard.Id,
        dashboard.Title,
        dashboard.TimeRange,
        dashboard.RefreshInterval,
        dashboard.Variables.Select(VariableDto.From).ToList(),
        dashboard.Panels.Select(PanelDto.From).ToList(),
        dashboard.CreatedAt,
        dashboard.UpdatedAt,
        dashboard.Version);

    /// <param name="TimeRange">Default relative range (<c>1h</c>); null = all time.</param>
    /// <param name="RefreshInterval">Auto-refresh (<c>30s</c>); null = off.</param>
    /// <param name="Version">Goes up on every save; send it back with an update to refuse overwriting a newer save.</param>
    /// <param name="Variables">Variables panel queries name as <c>{{name}}</c>, in order (none: empty).</param>
    public sealed record DashboardDto(
        int Id,
        string Title,
        string? TimeRange,
        string? RefreshInterval,
        IReadOnlyList<VariableDto> Variables,
        IReadOnlyList<PanelDto> Panels,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        int Version);

    /// <param name="Visualization">One of <see cref="DashboardService.Visualizations"/>.</param>
    /// <param name="Options">How the result is drawn; null: the defaults.</param>
    public sealed record PanelDto(string Title, string Query, string Visualization, int Width, int Height, PanelOptionsDto? Options = null)
    {
        public static PanelDto From(DashboardPanel panel) =>
            new(panel.Title, panel.Query, DashboardService.Name(panel.Visualization), panel.Width, panel.Height, PanelOptionsDto.From(panel.Options));
    }

    /// <summary>A panel's drawing options (see <see cref="PanelOptions"/>); settings that aren't set are null.</summary>
    /// <param name="Orientation"><c>horizontal</c> or <c>vertical</c>.</param>
    /// <param name="Colors">Palette names or <c>#rrggbb</c>; null when none is chosen.</param>
    /// <param name="Thresholds">Ascending; null when there are none.</param>
    public sealed record PanelOptionsDto(
        bool? Donut,
        string? Orientation,
        int? Limit,
        double? Min,
        double? Max,
        string? Unit,
        IReadOnlyList<string>? Colors,
        IReadOnlyList<ThresholdDto>? Thresholds)
    {
        public static PanelOptionsDto? From(PanelOptions? options) => options is null
            ? null
            : new(
                options.Donut,
                options.Orientation is { } orientation ? DashboardService.Name(orientation) : null,
                options.Limit,
                options.Min,
                options.Max,
                options.Unit,
                options.Colors.Count == 0 ? null : [.. options.Colors],
                options.Thresholds.Count == 0 ? null : [.. options.Thresholds.Select(t => new ThresholdDto(t.Value, t.Color))]);
    }

    public sealed record ThresholdDto(double Value, string Color);

    /// <summary>A dashboard variable (see <see cref="DashboardVariable"/>).</summary>
    /// <param name="Label">What the control is labelled; null: the name.</param>
    /// <param name="Kind"><c>text</c>, <c>list</c> or <c>query</c>.</param>
    /// <param name="Options">A list's values (empty for the other kinds).</param>
    /// <param name="Query">A query variable's TQL (null for the other kinds).</param>
    /// <param name="Default">The value(s) chosen when the URL has none; empty: All, or a list's (or query's) first value when it has no All.</param>
    public sealed record VariableDto(
        string Name, string? Label, string Kind, IReadOnlyList<string> Options, string? Query, bool Multi, bool IncludeAll, IReadOnlyList<string> Default)
    {
        public static VariableDto From(DashboardVariable variable) => new(
            variable.Name,
            variable.Label,
            DashboardService.Name(variable.Kind),
            [.. variable.Options],
            variable.Query,
            variable.Multi,
            variable.IncludeAll,
            [.. variable.Default]);
    }
}
