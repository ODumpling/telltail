namespace TellTail.Storage.Embedded;

/// <summary>What the embedded store holds and how much disk it uses.</summary>
/// <param name="HotRows">Events in the hot table, not yet sealed.</param>
/// <param name="HotBytes">Size of the hot database files (<c>hot.duckdb</c> and its WAL), which also hold the catalog.</param>
/// <param name="Segments">Cataloged segments, newest data first.</param>
public sealed record StorageUsage(long HotRows, long HotBytes, IReadOnlyList<SegmentInfo> Segments)
{
    public long SegmentRows => Segments.Sum(s => s.Rows);

    public long SegmentBytes => Segments.Sum(s => s.Bytes);

    public long TotalRows => HotRows + SegmentRows;

    public long TotalBytes => HotBytes + SegmentBytes;
}
