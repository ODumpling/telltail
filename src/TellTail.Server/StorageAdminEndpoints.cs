using Microsoft.AspNetCore.Mvc;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>Storage administration: <c>/api/admin/storage</c>, with the last retention pass. Readable by every role.</summary>
public static class StorageAdminEndpoints
{
    public static RouteGroupBuilder MapStorageAdminEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/admin/storage", GetStorage).WithName("GetStorage").RequireAuthorization(UserAuthentication.ViewerPolicy);
        return api;
    }

    // Exactly one store is registered (Storage:Provider). ClickHouse reports its events table as one total.
    private static async Task<IResult> GetStorage(
        [FromServices] DuckDbEventStore? embedded, [FromServices] ClickHouseEventStore? clickHouse, RetentionRunner retention,
        CancellationToken cancellationToken)
    {
        if (embedded is null)
        {
            var (rows, bytes) = await clickHouse!.GetUsageAsync(cancellationToken);
            return TypedResults.Ok(new StorageDto(rows, bytes, 0, 0, 0, 0, 0, [], retention.LastRun));
        }

        var usage = await embedded.GetUsageAsync(cancellationToken);
        return TypedResults.Ok(new StorageDto(
            usage.TotalRows,
            usage.TotalBytes,
            usage.HotRows,
            usage.HotBytes,
            usage.Segments.Count,
            usage.SegmentRows,
            usage.SegmentBytes,
            usage.Segments,
            retention.LastRun));
    }

    public sealed record StorageDto(
        long TotalRows,
        long TotalBytes,
        long HotRows,
        long HotBytes,
        int SegmentCount,
        long SegmentRows,
        long SegmentBytes,
        IReadOnlyList<SegmentInfo> Segments,
        RetentionRun? LastRetentionRun);
}
