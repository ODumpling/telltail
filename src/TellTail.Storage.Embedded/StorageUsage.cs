namespace TellTail.Storage.Embedded;

/// <summary>What the embedded store holds and how much disk it uses.</summary>
/// <param name="HotRows">Events in the hot table, not yet sealed.</param>
/// <param name="HotBytes">Size of the hot database files (<c>hot.duckdb</c> and its WAL), which also hold the spans table and the catalog.</param>
/// <param name="Segments">Cataloged event segments, newest data first.</param>
/// <param name="SpanHotRows">Spans in the hot table, not yet sealed.</param>
/// <param name="SpanSegments">Cataloged span segments, newest data first.</param>
public sealed record StorageUsage(
    long HotRows, long HotBytes, IReadOnlyList<SegmentInfo> Segments, long SpanHotRows = 0, IReadOnlyList<SegmentInfo>? SpanSegments = null)
{
    public long SegmentRows => Segments.Sum(s => s.Rows);

    public long SegmentBytes => Segments.Sum(s => s.Bytes);

    /// <summary>Events, hot and sealed.</summary>
    public long TotalRows => HotRows + SegmentRows;

    public long SpanSegmentRows => (SpanSegments ?? []).Sum(s => s.Rows);

    public long SpanSegmentBytes => (SpanSegments ?? []).Sum(s => s.Bytes);

    /// <summary>Spans, hot and sealed.</summary>
    public long TotalSpanRows => SpanHotRows + SpanSegmentRows;

    /// <summary>The hot database and every segment file, events and spans.</summary>
    public long TotalBytes => HotBytes + SegmentBytes + SpanSegmentBytes;
}
