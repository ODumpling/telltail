namespace TellTail.Storage.Embedded;

/// <summary>A sealed Parquet segment as recorded in the catalog.</summary>
/// <param name="Path">File path relative to the data folder, with forward slashes.</param>
/// <param name="Shredded">Top-level attributes the file also stores as typed columns, by name.</param>
/// <param name="Bloom">Its token bloom sidecar, relative like <paramref name="Path"/>; <c>null</c> when it has none.</param>
/// <param name="Format">
/// Which columns the file holds: <see cref="CurrentFormat"/>, or an older format, whose missing columns read NULL
/// (0: written before error grouping, without <c>error_group</c>).
/// </param>
public sealed record SegmentInfo(
    Guid Id,
    string Path,
    DateTimeOffset MinTimestamp,
    DateTimeOffset MaxTimestamp,
    long Rows,
    long Bytes,
    IReadOnlyList<string> Services,
    IReadOnlyList<string> Levels,
    DateTimeOffset SealedAt,
    IReadOnlyList<ShreddedProperty> Shredded,
    string? Bloom = null,
    int Format = SegmentInfo.CurrentFormat)
{
    /// <summary>The format segment files are written in: 1, with <c>error_group</c>.</summary>
    public const int CurrentFormat = 1;
}
