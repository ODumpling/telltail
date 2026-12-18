using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using TellTail.Core;
using TellTail.Data.Audit;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>
/// Event data snapshots (Admins; embedded store): <c>GET /api/admin/snapshots</c> shows the schedule, the last run and
/// the snapshots in the destination; <c>POST /api/admin/snapshots</c> takes one now, in the background. Restoring is a
/// command run with the server stopped (<see cref="SnapshotCommand"/>).
/// </summary>
public static class SnapshotEndpoints
{
    internal static readonly AuditTarget Target = new(AuditTargets.Storage, null, "Event data");

    public static RouteGroupBuilder MapSnapshotEndpoints(this RouteGroupBuilder api)
    {
        var snapshots = api.MapGroup("/admin/snapshots").RequireAuthorization(UserAuthentication.AdminPolicy);
        snapshots.MapGet("", GetStatus).WithName("GetSnapshotStatus");
        snapshots.MapPost("", Create).WithName("CreateSnapshot");
        return api;
    }

    private static async Task<IResult> GetStatus(
        IServiceProvider services, IOptions<SnapshotOptions> options, FailureText failures, [FromServices] TenantContext? tenant, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var schedule = new ScheduleDto(
            settings.Enabled, (int)settings.Interval.TotalSeconds, settings.Retain, (int)settings.MaxAge.TotalSeconds);
        if (services.GetService<EventSnapshotService>() is not { } snapshots)
        {
            return TypedResults.Ok(new SnapshotStatusDto(false, false, null, schedule, false, null, null, null, null, [], [], null, []));
        }

        if (!snapshots.Configured)
        {
            return TypedResults.Ok(new SnapshotStatusDto(true, false, null, schedule, false, null, snapshots.LastRun, null, null, [], [], null, snapshots.RecentRuns));
        }

        IReadOnlyList<SnapshotDto> list = [];
        IReadOnlyList<string> unreadable = [];
        string? error = null;
        DateTimeOffset? next = null;
        try
        {
            // The last listing when recent: runs refresh it, and the page asks every few seconds while one runs.
            var listing = await snapshots.ListAsync(refresh: false, cancellationToken);
            list = [.. listing.Snapshots.Select(s => SnapshotDto.From(s, snapshots.StoreId))];
            unreadable = listing.Unreadable;
            next = settings.Enabled ? snapshots.NextDue(listing) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = failures.Of(ex);
        }

        return TypedResults.Ok(new SnapshotStatusDto(
            true, true, tenant.Shown(snapshots.Location), schedule, snapshots.Running, snapshots.CurrentId, snapshots.LastRun, snapshots.LastSuccess?.At, next, list, unreadable, error, snapshots.RecentRuns));
    }

    private static async Task<IResult> Create(IServiceProvider services, IAuditLog audit, [FromServices] TenantContext? tenant)
    {
        // Audited whatever the request's fate: never with its token.
        if (services.GetService<EventSnapshotService>() is not { } snapshots)
        {
            await audit.RecordAsync(AuditActions.SnapshotCreate, Target, "Refused: the server doesn't run on the embedded store", AuditOutcome.Failure, cancellationToken: CancellationToken.None);
            return Conflict("not_embedded", "Snapshots are for the embedded store; on ClickHouse, use ClickHouse's own backups.");
        }

        if (!snapshots.Configured)
        {
            await audit.RecordAsync(AuditActions.SnapshotCreate, Target, "Refused: no destination is set (Snapshots:Destination)", AuditOutcome.Failure, cancellationToken: CancellationToken.None);
            return Conflict(
                "not_configured",
                "No destination is set: set Snapshots:Destination in the server's configuration (an absolute folder path, best on another volume than the data folder, or s3://bucket/prefix), then restart it.");
        }

        using var reservation = snapshots.TryReserve();
        if (reservation is null)
        {
            await audit.RecordAsync(AuditActions.SnapshotCreate, Target, "Refused: a snapshot is already being taken", AuditOutcome.Failure, cancellationToken: CancellationToken.None);
            return Conflict("busy", "A snapshot is already being taken. Try again once it has finished.");
        }

        // Who asked, before the run starts (the run records its result, as the system, when it ends).
        await audit.RecordAsync(AuditActions.SnapshotCreate, Target, tenant.Shown(snapshots.Location) is { } to ? $"Started snapshot {reservation.Id}, to {to}" : $"Started snapshot {reservation.Id}", cancellationToken: CancellationToken.None);
        reservation.Start();
        return TypedResults.Accepted("/api/admin/snapshots", new StartedDto(true, tenant.Shown(snapshots.Location), reservation.Id));
    }

    private static IResult Conflict(string code, string title) => TypedResults.Problem(
        statusCode: StatusCodes.Status409Conflict, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });

    /// <param name="MaxAgeSeconds">0: kept by count only.</param>
    public sealed record ScheduleDto(bool Enabled, int IntervalSeconds, int Retain, int MaxAgeSeconds);

    /// <param name="Supported">False on ClickHouse, which has its own backups (nothing else is set then).</param>
    /// <param name="Configured">A destination is set (<c>Snapshots:Destination</c>): without one no snapshot is taken.</param>
    /// <param name="Destination">Where snapshots go (a folder, or <c>s3://bucket/prefix</c>); null in a tenant.</param>
    /// <param name="Running">A snapshot is being taken now.</param>
    /// <param name="CurrentId">The id of the snapshot being taken now.</param>
    /// <param name="LastRun">This server's last run since it started.</param>
    /// <param name="NextRunAt">When the next scheduled snapshot is due (null when off).</param>
    /// <param name="Snapshots">Complete snapshots in the destination, newest first (listed at most a minute ago).</param>
    /// <param name="Unreadable">Manifests in the destination that couldn't be read.</param>
    /// <param name="SnapshotsError">Why the destination couldn't be listed.</param>
    /// <param name="RecentRuns">This server's last runs since it started, newest first (<see cref="EventSnapshotService.RecentRunCount"/>).</param>
    public sealed record SnapshotStatusDto(
        bool Supported,
        bool Configured,
        string? Destination,
        ScheduleDto Schedule,
        bool Running,
        string? CurrentId,
        SnapshotRun? LastRun,
        DateTimeOffset? LastSuccessAt,
        DateTimeOffset? NextRunAt,
        IReadOnlyList<SnapshotDto> Snapshots,
        IReadOnlyList<string> Unreadable,
        string? SnapshotsError,
        IReadOnlyList<SnapshotRun> RecentRuns);

    /// <param name="Scheduled">Taken by the schedule (retention keeps scheduled and on-request ones apart).</param>
    /// <param name="Own">Taken by this server's store (others were taken by the store it took the destination over from).</param>
    /// <param name="Bytes">What a restore downloads: every file and table it needs.</param>
    /// <param name="CopiedFiles">Files it copied; the rest it shares with earlier snapshots.</param>
    /// <param name="MissingFiles">Sidecar files the catalog named but the data folder didn't have.</param>
    public sealed record SnapshotDto(
        string Id, DateTimeOffset CreatedAt, string? ServerVersion, bool Scheduled, bool Own, long Segments, long HotRows, int Files, long Bytes, int CopiedFiles,
        long CopiedBytes, IReadOnlyList<string> MissingFiles)
    {
        public static SnapshotDto From(SnapshotManifest m, string storeId) =>
            new(m.Id, m.CreatedAt, m.ServerVersion, m.Scheduled, m.StoreId == storeId, m.Segments, m.HotRows, m.Files.Count, m.Bytes, m.CopiedFiles, m.CopiedBytes, m.MissingFiles);
    }

    /// <param name="Id">The snapshot's id: follow it in <see cref="SnapshotStatusDto.CurrentId"/>, then in <see cref="SnapshotStatusDto.RecentRuns"/>.</param>
    public sealed record StartedDto(bool Running, string? Destination, string Id);
}
