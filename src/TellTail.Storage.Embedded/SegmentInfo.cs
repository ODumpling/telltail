namespace TellTail.Storage.Embedded;

/// <summary>A sealed Parquet segment as recorded in the catalog.</summary>
/// <param name="Path">File path relative to the data folder, with forward slashes (also for an archived segment, which has no file there).</param>
/// <param name="Shredded">Attribute paths the file also stores as typed columns, in column order (<c>__shred0</c>, ...).</param>
/// <param name="Bloom">Its token bloom sidecar, relative like <paramref name="Path"/>; <c>null</c> when it has none.</param>
/// <param name="Format">
/// Which columns the file holds: <see cref="CurrentFormat"/>, or an older format, whose missing columns read NULL
/// (0: written before error grouping, without <c>error_group</c> or <c>pattern</c>; 1: written before log patterns, an
/// event segment without <c>pattern</c>; 2 and older: a profile segment's stacks are lists of frame names, with no
/// <see cref="Frames"/> file). Metric segments have the same columns in every format.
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
    /// <summary>
    /// The format segment files are written in: 3, with <c>error_group</c>, the event's <c>pattern</c> and profile stacks
    /// as frame ids (<see cref="FrameIdsFormat"/>).
    /// </summary>
    public const int CurrentFormat = 3;

    /// <summary>
    /// The first format whose profile segments store each stack as a list of frame ids
    /// (<see cref="Core.Profiles.ProfileSample.FrameId"/>), their names in the segment's <see cref="Frames"/> file.
    /// </summary>
    public const int FrameIdsFormat = 3;

    /// <summary>
    /// Profile segments of <see cref="FrameIdsFormat"/> or later: their frame names file (<c>seg-&lt;id&gt;.frames</c>, a
    /// Parquet file of <c>frame_id</c> and <c>name</c>, one row for each frame the segment's stacks hold), relative like
    /// <see cref="Path"/>. It stays local when the segment is archived and goes with it. <c>null</c> for other signals and
    /// older profile segments.
    /// </summary>
    public string? Frames { get; init; }

    /// <summary>
    /// Profile segments: their stacks' sizes summed (<c>stack_size</c>: frame names' UTF-8 bytes plus 32 a frame), which
    /// bounds what compacting them sorts. <c>null</c> for other signals, and for a profile segment cataloged before the
    /// column existed until a compaction pass reads it from its file.
    /// </summary>
    internal long? StackBytes { get; init; }

    /// <summary>
    /// Profile segments: the rows per row group its file was written with when the writer cut them below DuckDB's default
    /// (122,880) to bound the frame ids a row group holds, which deep stacks anywhere in the segment set for the whole file
    /// (<c>DuckDbEventStore.MaxRowGroupIdBytes</c>); <c>null</c> (left out of JSON) when it wasn't cut, for other signals,
    /// and for a profile segment written before the catalog recorded it. Such a segment can be larger than one written in
    /// default row groups.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? RowGroupRows { get; init; }

    /// <summary>Archived event segments: when per-filter retention last found no expired event in it.</summary>
    internal DateTimeOffset? ExpiryCheckedAt { get; init; }

    /// <summary>... under which rules (DuckDbEventStore.ExpiryFingerprint).</summary>
    internal string? ExpiryPolicy { get; init; }
}
