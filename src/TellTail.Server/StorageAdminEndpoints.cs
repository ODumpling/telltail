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

    // Exactly one store is registered (Storage:Provider). ClickHouse reports its events and spans tables as totals.
    private static async Task<IResult> GetStorage(
        [FromServices] DuckDbEventStore? embedded, [FromServices] ClickHouseEventStore? clickHouse, RetentionRunner retention,
        CancellationToken cancellationToken)
    {
        if (embedded is null)
        {
            var (rows, bytes) = await clickHouse!.GetUsageAsync(cancellationToken);
            var (spanRows, spanBytes) = await clickHouse.GetSpanUsageAsync(cancellationToken);
            return TypedResults.Ok(new StorageDto(rows, bytes + spanBytes, 0, 0, 0, 0, 0, [], retention.LastRun)
            {
                Spans = new SpanStorageDto(spanRows, spanBytes, 0, 0, 0, 0, []),
            });
        }

        var usage = await embedded.GetUsageAsync(cancellationToken);
        var spanSegments = usage.SpanSegments ?? [];
        return TypedResults.Ok(new StorageDto(
            usage.TotalRows,
            usage.TotalBytes,
            usage.HotRows,
            usage.HotBytes,
            usage.Segments.Count,
            usage.SegmentRows,
            usage.SegmentBytes,
            usage.Segments,
            retention.LastRun)
        {
            Spans = new SpanStorageDto(
                usage.TotalSpanRows, usage.SpanSegmentBytes, usage.SpanHotRows, spanSegments.Count, usage.SpanSegmentRows, usage.SpanSegmentBytes,
                spanSegments),
        });
    }

    /// <param name="TotalRows">Events, hot and sealed.</param>
    /// <param name="TotalBytes">Everything on disk: the hot database (events, spans, catalog) and every segment file.</param>
    public sealed record StorageDto(
        long TotalRows,
        long TotalBytes,
        long HotRows,
        long HotBytes,
        int SegmentCount,
        long SegmentRows,
        long SegmentBytes,
        IReadOnlyList<SegmentInfo> Segments,
        RetentionRun? LastRetentionRun)
    {
        public SpanStorageDto Spans { get; init; } = new(0, 0, 0, 0, 0, 0, []);
    }

    /// <summary>Spans: hot rows (embedded; their bytes are in the hot database) and span segments.</summary>
    /// <param name="TotalBytes">Span segment files (embedded) or the spans table (ClickHouse).</param>
    public sealed record SpanStorageDto(
        long TotalRows,
        long TotalBytes,
        long HotRows,
        int SegmentCount,
        long SegmentRows,
        long SegmentBytes,
        IReadOnlyList<SegmentInfo> Segments);
}
