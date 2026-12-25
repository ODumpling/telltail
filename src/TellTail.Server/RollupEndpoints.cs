using System.Globalization;
using Microsoft.Extensions.Options;
using TellTail.Alerts;
using TellTail.Core.Rollups;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Rollups;

namespace TellTail.Server;

/// <summary>
/// Rollups: <c>/api/rollups</c>. Viewers read them (and how far each is built); Editors create, edit, rebuild and delete
/// them, as they do dashboards, whose long-range panels they speed up.
/// </summary>
public static class RollupEndpoints
{
    public static RouteGroupBuilder MapRollupEndpoints(this RouteGroupBuilder api)
    {
        var rollups = api.MapGroup("/rollups").RequireAuthorization(UserAuthentication.ViewerPolicy).WithDataAccess(DataAccess.None);
        rollups.MapGet("", List).WithName("ListRollups");
        rollups.MapGet("/{id:int}", Get).WithName("GetRollup");

        var manage = rollups.MapGroup("").RequireAuthorization(UserAuthentication.EditorPolicy);
        manage.MapPost("", Create).WithName("CreateRollup");
        manage.MapPut("/{id:int}", Update).WithName("UpdateRollup");
        manage.MapPost("/{id:int}/rebuild", Rebuild).WithName("RebuildRollup");
        manage.MapDelete("/{id:int}", Delete).WithName("DeleteRollup");
        return api;
    }

    private static async Task<IResult> List(
        RollupService rollups, IRollupStore store, IOptions<RollupOptions> options, TimeProvider time, CancellationToken cancellationToken)
    {
        var all = await rollups.ListAsync(cancellationToken);
        var progress = await store.ListRollupsAsync(cancellationToken);
        var sizes = await store.RollupSizesAsync(cancellationToken);
        return TypedResults.Ok(all.Select(r => ToDto(r, progress, options.Value, time.GetUtcNow(), sizes)));
    }

    private static async Task<IResult> Get(
        int id, RollupService rollups, IRollupStore store, IOptions<RollupOptions> options, TimeProvider time, CancellationToken cancellationToken) =>
        await rollups.GetAsync(id, cancellationToken) is { } rollup
            ? TypedResults.Ok(ToDto(rollup, await store.ListRollupsAsync(cancellationToken), options.Value, time.GetUtcNow(), await store.RollupSizesAsync(cancellationToken)))
            : TypedResults.NotFound();

    private static async Task<IResult> Create(
        RollupInput request, RollupService rollups, RollupCatalog catalog, IAuditLog audit, MetadataDbContext db, IOptions<RollupOptions> options,
        TimeProvider time, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var change = await rollups.CreateAsync(request, cancellationToken: cancellationToken);
        if (Refused(change) is { } refused)
        {
            return refused;
        }

        var rollup = change.Rollup!;
        await audit.RecordAsync(AuditActions.RollupCreate, Target(rollup), Describe(rollup), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        catalog.Invalidate();
        return TypedResults.Created($"/api/rollups/{rollup.Id}", ToDto(rollup, null, options.Value, time.GetUtcNow()));
    }

    private static async Task<IResult> Update(
        int id, RollupInput request, RollupService rollups, RollupCatalog catalog, IRollupStore store, IAuditLog audit, MetadataDbContext db,
        IOptions<RollupOptions> options, TimeProvider time, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var change = await rollups.UpdateAsync(id, request, cancellationToken: cancellationToken);
        if (Refused(change) is { } refused)
        {
            return refused;
        }

        if (change.Rollup is not { } rollup || change.Before is not { } before)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.RollupUpdate, Target(rollup), Changes(before, rollup), cancellationToken: cancellationToken);

        // Read before the commit: a store that can't answer fails the request with nothing changed, not after it changed.
        var states = await store.ListRollupsAsync(cancellationToken);
        var sizes = await store.RollupSizesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        catalog.Invalidate();
        return TypedResults.Ok(ToDto(rollup, states, options.Value, time.GetUtcNow(), sizes));
    }

    private static async Task<IResult> Rebuild(
        int id, RollupService rollups, RollupCatalog catalog, IAuditLog audit, MetadataDbContext db, IOptions<RollupOptions> options, TimeProvider time,
        CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var change = await rollups.RebuildAsync(id, cancellationToken);
        if (change.Rollup is not { } rollup)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.RollupRebuild, Target(rollup), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        catalog.Invalidate();
        return TypedResults.Ok(ToDto(rollup, null, options.Value, time.GetUtcNow()));
    }

    private static async Task<IResult> Delete(
        int id, RollupService rollups, RollupCatalog catalog, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var change = await rollups.DeleteAsync(id, cancellationToken);
        if (change.Rollup is not { } rollup)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.RollupDelete, Target(rollup), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        catalog.Invalidate();
        return TypedResults.NoContent();
    }

    // 400 with the field errors (and where in the query: position/length), or 409.
    private static IResult? Refused(RollupChange change)
    {
        if (change.Errors is { } errors)
        {
            return TypedResults.ValidationProblem(
                errors,
                title: "Invalid rollup",
                extensions: change.QuerySpan is { } span
                    ? new Dictionary<string, object?> { ["position"] = span.Start, ["length"] = span.Length }
                    : null);
        }

        return change.Conflict is { } conflict ? TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: conflict) : null;
    }

    private static AuditTarget Target(RollupDefinition rollup) =>
        new(AuditTargets.Rollup, rollup.Id.ToString(CultureInfo.InvariantCulture), rollup.Name);

    private static string Describe(RollupDefinition rollup) =>
        $"Query: {rollup.Query}. Interval: {AlertDuration.Format(rollup.Interval)}. Kept: {Kept(rollup.RetainDays)}";

    private static string Kept(int? days) => days is { } d ? $"{d} days" : "for good";

    private static string Changes(RollupDefinition before, RollupDefinition after)
    {
        var parts = new List<string>();
        if (before.Name != after.Name)
        {
            parts.Add($"Name: {before.Name} → {after.Name}");
        }

        if (before.Description != after.Description)
        {
            parts.Add("Changed description");
        }

        if (before.Query != after.Query)
        {
            parts.Add($"Query: {before.Query} → {after.Query}");
        }

        if (before.Interval != after.Interval)
        {
            parts.Add($"Interval: {AlertDuration.Format(before.Interval)} → {AlertDuration.Format(after.Interval)}");
        }

        if (before.RetainDays != after.RetainDays)
        {
            parts.Add($"Kept: {Kept(before.RetainDays)} → {Kept(after.RetainDays)}");
        }

        if (before.DataKey != after.DataKey)
        {
            parts.Add("Buckets built again");
        }

        return parts.Count == 0 ? "No change" : string.Join(". ", parts);
    }

    private static RollupDto ToDto(
        RollupDefinition rollup, IReadOnlyDictionary<Guid, RollupProgress>? progress, RollupOptions options, DateTimeOffset now,
        IReadOnlyDictionary<Guid, RollupSize>? sizes = null)
    {
        var (shape, error) = RollupService.Parse(rollup);
        var size = sizes?.GetValueOrDefault(rollup.DataKey);
        DateTimeOffset? builtTo = null;
        var status = "pending";
        if (shape is not null && progress is not null && progress.TryGetValue(rollup.DataKey, out var built) && built.Signature == shape.Signature)
        {
            builtTo = built.Watermark;

            // Ready once within two intervals (or passes) of the newest buckets it builds.
            var newest = RollupPlanner.AlignDown(now - options.Lag, rollup.Interval);
            var slack = rollup.Interval * 2 > options.Interval * 2 ? rollup.Interval * 2 : options.Interval * 2;
            status = newest - built.Watermark <= slack ? "ready" : "building";
        }

        return new RollupDto(
            rollup.Id,
            rollup.Name,
            rollup.Description,
            rollup.Query,
            AlertDuration.Format(rollup.Interval),
            rollup.RetainDays,
            shape is null ? "error" : rollup.BuildError is null ? status : "failing",
            builtTo,
            error ?? rollup.BuildError,
            rollup.ManagedBy is not null,
            rollup.CreatedAt,
            rollup.UpdatedAt,
            size?.Rows,
            size?.Bytes,
            size?.Large == true);
    }

    /// <param name="Interval">The bucket width as a duration (<c>5m</c>, <c>1h</c>).</param>
    /// <param name="Status">
    /// <c>pending</c> (not started yet), <c>building</c> (catching up with the events), <c>ready</c> (up to the newest
    /// closed buckets), <c>failing</c> (the leader's last pass couldn't build it: see <c>Error</c>; each pass tries
    /// again), or <c>error</c> (its query no longer parses: see <c>Error</c>).
    /// </param>
    /// <param name="BuiltTo">Every bucket before this time is built; null until it starts.</param>
    /// <param name="Managed">
    /// Declared by a template directory applied at startup (<c>RollupDefinition.ManagedBy</c>): it can still be edited,
    /// rebuilt or deleted here, but a start that applies the directory sets it back to what it declares (or deletes it,
    /// once it no longer does). The mark stays until the rollup is deleted.
    /// </param>
    /// <param name="Rows">The rows it stores (a row per bucket and group); null until it starts.</param>
    /// <param name="Bytes">About how many bytes its rows take on disk; null until it starts.</param>
    /// <param name="Large">
    /// Whether it stores at least <see cref="RollupSize.LargeBytes"/> or <see cref="RollupSize.LargeRows"/> rows: fewer
    /// group keys, a longer interval or a shorter retention would make it smaller.
    /// </param>
    public sealed record RollupDto(
        int Id,
        string Name,
        string? Description,
        string Query,
        string Interval,
        int? RetainDays,
        string Status,
        DateTimeOffset? BuiltTo,
        string? Error,
        bool Managed,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        long? Rows = null,
        long? Bytes = null,
        bool Large = false);
}
