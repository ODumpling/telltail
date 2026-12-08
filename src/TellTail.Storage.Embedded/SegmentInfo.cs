namespace TellTail.Storage.Embedded;

/// <summary>A sealed Parquet segment as recorded in the catalog.</summary>
/// <param name="Path">File path relative to the data folder, with forward slashes (also for an archived segment, which has no file there).</param>
/// <param name="Shredded">Attribute paths the file also stores as typed columns, in column order (<c>__shred0</c>, ...).</param>
/// <param name="Bloom">Its token bloom sidecar, relative like <paramref name="Path"/>; <c>null</c> when it has none.</param>
/// <param name="Format">
/// Which columns the file holds: <see cref="CurrentFormat"/>, or an older format, whose missing columns read NULL
/// (0: written before error grouping, without <c>error_group</c> or <c>pattern</c>; 1: written before log patterns, an
/// event segment without <c>pattern</c>). Metric segments have the same columns in every format.
/// </param>
/// <param name="ArchiveKey">Its object's key when the segment is archived in object storage; <c>null</c> when it is local.</param>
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
    int Format = SegmentInfo.CurrentFormat,
    string? ArchiveKey = null)
{
    /// <summary>The format segment files are written in: 2, with <c>error_group</c> and the event's <c>pattern</c>.</summary>
    public const int CurrentFormat = 2;

    /// <summary>
    /// Profile segments: their stacks' sizes summed (<c>stack_size</c>: frame names' UTF-8 bytes plus 32 a frame), which
    /// bounds what compacting them sorts. <c>null</c> for other signals, and for a profile segment cataloged before the
    /// column existed until a compaction pass reads it from its file.
    /// </summary>
    internal long? StackBytes { get; init; }

    /// <summary>Archived event segments: when per-filter retention last found no expired event in it.</summary>
    internal DateTimeOffset? ExpiryCheckedAt { get; init; }

    /// <summary>... under which rules (DuckDbEventStore.ExpiryFingerprint).</summary>
    internal string? ExpiryPolicy { get; init; }
}
