using Microsoft.Extensions.Options;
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

    private static async Task<IResult> GetStatus(IServiceProvider services, IOptions<SnapshotOptions> options, TimeProvider time, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var schedule = new ScheduleDto(
            settings.Enabled, (int)settings.Interval.TotalSeconds, settings.Retain, (int)settings.MaxAge.TotalSeconds);
        if (services.GetService<EventSnapshotService>() is not { } snapshots)
        {
            return TypedResults.Ok(new SnapshotStatusDto(false, null, schedule, false, null, null, null, [], [], null));
        }

        IReadOnlyList<SnapshotDto> list = [];
        IReadOnlyList<string> unreadable = [];
        string? error = null;
        try
        {
            var listing = await snapshots.ListAsync(cancellationToken);
            list = [.. listing.Snapshots.Select(SnapshotDto.From)];
            unreadable = listing.Unreadable;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = ex.Message;
        }

        DateTimeOffset? next = settings.Enabled ? (list.Count > 0 ? list[0].CreatedAt + settings.Interval : time.GetUtcNow()) : null;
        return TypedResults.Ok(new SnapshotStatusDto(
            true, snapshots.Location, schedule, snapshots.Running, snapshots.LastRun, snapshots.LastSuccess?.At, next, list, unreadable, error));
    }

    private static async Task<IResult> Create(IServiceProvider services, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (services.GetService<EventSnapshotService>() is not { } snapshots)
        {
            await audit.RecordAsync(AuditActions.SnapshotCreate, Target, "Refused: the server doesn't run on the embedded store", AuditOutcome.Failure, cancellationToken: cancellationToken);
            return Conflict("not_embedded", "Snapshots are for the embedded store; on ClickHouse, use ClickHouse's own backups.");
        }

        if (!snapshots.TryStart())
        {
            await audit.RecordAsync(AuditActions.SnapshotCreate, Target, "Refused: a snapshot is already being taken", AuditOutcome.Failure, cancellationToken: cancellationToken);
            return Conflict("busy", "A snapshot is already being taken. Try again once it has finished.");
        }

        // Who asked; the run records its result (as the system) when it ends.
        await audit.RecordAsync(AuditActions.SnapshotCreate, Target, $"Started, to {snapshots.Location}", cancellationToken: cancellationToken);
        return TypedResults.Accepted("/api/admin/snapshots", new StartedDto(true, snapshots.Location));
    }

    private static IResult Conflict(string code, string title) => TypedResults.Problem(
        statusCode: StatusCodes.Status409Conflict, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });

    /// <param name="MaxAgeSeconds">0: kept by count only.</param>
    public sealed record ScheduleDto(bool Enabled, int IntervalSeconds, int Retain, int MaxAgeSeconds);

    /// <param name="Supported">False on ClickHouse, which has its own backups (nothing else is set then).</param>
    /// <param name="Destination">Where snapshots go (a folder, or <c>s3://bucket/prefix</c>).</param>
    /// <param name="Running">A snapshot is being taken on this node now.</param>
    /// <param name="LastRun">This node's last run since it started (in scaled mode the leader takes scheduled ones).</param>
    /// <param name="NextRunAt">When the next scheduled snapshot is due (null when off).</param>
    /// <param name="Snapshots">Complete snapshots in the destination, newest first.</param>
    /// <param name="Unreadable">Manifests in the destination that couldn't be read.</param>
    /// <param name="SnapshotsError">Why the destination couldn't be listed.</param>
    public sealed record SnapshotStatusDto(
        bool Supported,
        string? Destination,
        ScheduleDto Schedule,
        bool Running,
        SnapshotRun? LastRun,
        DateTimeOffset? LastSuccessAt,
        DateTimeOffset? NextRunAt,
        IReadOnlyList<SnapshotDto> Snapshots,
        IReadOnlyList<string> Unreadable,
        string? SnapshotsError);

    /// <param name="Bytes">What a restore downloads: every file and table it needs.</param>
    /// <param name="CopiedFiles">Files it copied; the rest it shares with earlier snapshots.</param>
    /// <param name="MissingFiles">Sidecar files the catalog named but the data folder didn't have.</param>
    public sealed record SnapshotDto(
        string Id, DateTimeOffset CreatedAt, string? ServerVersion, long Segments, long HotRows, int Files, long Bytes, int CopiedFiles, long CopiedBytes,
        IReadOnlyList<string> MissingFiles)
    {
        public static SnapshotDto From(SnapshotManifest m) =>
            new(m.Id, m.CreatedAt, m.ServerVersion, m.Segments, m.HotRows, m.Files.Count, m.Bytes, m.CopiedFiles, m.CopiedBytes, m.MissingFiles);
    }

    public sealed record StartedDto(bool Running, string Destination);
}
