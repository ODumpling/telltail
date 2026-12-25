namespace TellTail.Storage.Embedded;

/// <summary>What the embedded store holds and how much disk it uses.</summary>
/// <param name="HotRows">Events in the hot table, not yet sealed.</param>
/// <param name="HotBytes">Size of the hot database files (<c>hot.duckdb</c> and its WAL), which also hold the spans, metric points and profile samples tables and the catalog.</param>
/// <param name="Segments">Cataloged event segments, newest data first.</param>
/// <param name="SpanHotRows">Spans in the hot table, not yet sealed.</param>
/// <param name="SpanSegments">Cataloged span segments, newest data first.</param>
public sealed record StorageUsage(
    long HotRows, long HotBytes, IReadOnlyList<SegmentInfo> Segments, long SpanHotRows = 0, IReadOnlyList<SegmentInfo>? SpanSegments = null)
{
    /// <summary>
    /// How much of <see cref="HotBytes"/> is free to be written again: the database file keeps its size when rows are sealed
    /// or deleted, and fills that space before it grows.
    /// </summary>
    public long HotFreeBytes { get; init; }

    /// <summary>Metric data points in the hot table, not yet sealed.</summary>
    public long MetricHotRows { get; init; }

    /// <summary>Cataloged metric segments, newest data first.</summary>
    public IReadOnlyList<SegmentInfo> MetricSegments { get; init; } = [];

    /// <summary>Profile samples in the hot table, not yet sealed.</summary>
    public long ProfileHotRows { get; init; }

    /// <summary>Cataloged profile segments, newest data first.</summary>
    public IReadOnlyList<SegmentInfo> ProfileSegments { get; init; } = [];

    /// <summary>
    /// The frames files (relative paths, as cataloged) of profile segments that are missing: deleted by hand (one is
    /// deleted only after its segment file), so those segments' frame names are lost until each is restored.
    /// </summary>
    public IReadOnlyList<string> ProfileFramesMissing { get; init; } = [];

    /// <summary>
    /// The event segments' sidecar files (token filters) on disk, in bytes: beside <see cref="SegmentBytes"/>, which counts the
    /// segment files alone.
    /// </summary>
    public long SidecarBytes { get; init; }

    /// <summary>The span segments' sidecar files (trace id filters of archived ones), like <see cref="SidecarBytes"/>.</summary>
    public long SpanSidecarBytes { get; init; }

    /// <summary>The metric segments' sidecar files, like <see cref="SidecarBytes"/>.</summary>
    public long MetricSidecarBytes { get; init; }

    /// <summary>The profile segments' frames files (and any sidecar), like <see cref="SidecarBytes"/>.</summary>
    public long ProfileSidecarBytes { get; init; }

    /// <summary>Rollup segment files (rollup buckets sealed out of the hot database), in bytes as cataloged.</summary>
    public long RollupSegmentBytes { get; init; }

    public long SegmentRows => Segments.Sum(s => s.Rows);

    public long SegmentBytes => Segments.Sum(s => s.Bytes);

    /// <summary>Events, hot and sealed.</summary>
    public long TotalRows => HotRows + SegmentRows;

    public long SpanSegmentRows => (SpanSegments ?? []).Sum(s => s.Rows);

    public long SpanSegmentBytes => (SpanSegments ?? []).Sum(s => s.Bytes);

    /// <summary>Spans, hot and sealed.</summary>
    public long TotalSpanRows => SpanHotRows + SpanSegmentRows;

    public long MetricSegmentRows => MetricSegments.Sum(s => s.Rows);

    public long MetricSegmentBytes => MetricSegments.Sum(s => s.Bytes);

    /// <summary>Metric data points, hot and sealed.</summary>
    public long TotalMetricRows => MetricHotRows + MetricSegmentRows;

    public long ProfileSegmentRows => ProfileSegments.Sum(s => s.Rows);

    public long ProfileSegmentBytes => ProfileSegments.Sum(s => s.Bytes);

    /// <summary>
    /// Profile segments written in row groups cut below DuckDB's default for their deep stacks (<see cref="SegmentInfo.RowGroupRows"/>):
    /// such a file can be larger than one in default row groups. Segments cataloged before this was recorded don't count.
    /// </summary>
    public int CutProfileSegmentCount => ProfileSegments.Count(s => s.RowGroupRows is not null);

    /// <summary>The files of <see cref="CutProfileSegmentCount"/>'s segments, without their frames files.</summary>
    public long CutProfileSegmentBytes => ProfileSegments.Where(s => s.RowGroupRows is not null).Sum(s => s.Bytes);

    /// <summary>Profile samples, hot and sealed.</summary>
    public long TotalProfileRows => ProfileHotRows + ProfileSegmentRows;

    /// <summary>
    /// The hot database and every segment file with its sidecar files: events, spans, metric data points and profile samples.
    /// </summary>
    public long TotalBytes =>
        HotBytes + SegmentBytes + SpanSegmentBytes + MetricSegmentBytes + ProfileSegmentBytes
        + SidecarBytes + SpanSidecarBytes + MetricSidecarBytes + ProfileSidecarBytes + RollupSegmentBytes;
}
