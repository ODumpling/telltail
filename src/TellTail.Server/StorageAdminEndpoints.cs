using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>Storage administration: <c>/api/admin/storage</c>. Unauthenticated until UI login lands.</summary>
public static class StorageAdminEndpoints
{
    public static RouteGroupBuilder MapStorageAdminEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/admin/storage", GetStorage).WithName("GetStorage");
        return api;
    }

    private static async Task<IResult> GetStorage(DuckDbEventStore store, CancellationToken cancellationToken)
    {
        var usage = await store.GetUsageAsync(cancellationToken);
        return TypedResults.Ok(new StorageDto(
            usage.TotalRows,
            usage.TotalBytes,
            usage.HotRows,
            usage.HotBytes,
            usage.Segments.Count,
            usage.SegmentRows,
            usage.SegmentBytes,
            usage.Segments));
    }

    public sealed record StorageDto(
        long TotalRows,
        long TotalBytes,
        long HotRows,
        long HotBytes,
        int SegmentCount,
        long SegmentRows,
        long SegmentBytes,
        IReadOnlyList<SegmentInfo> Segments);
}
