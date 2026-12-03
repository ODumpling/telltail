namespace TellTail.Core.Storage;

/// <summary>
/// Time-based retention: how long each signal is kept, measured from the event's own timestamp.
/// <c>null</c> keeps that signal forever. Backend-neutral: the embedded store deletes whole expired
/// segments, a column store would map it to a TTL.
/// </summary>
public sealed record RetentionPolicy(TimeSpan? Events, TimeSpan? Spans)
{
    public static readonly RetentionPolicy KeepForever = new(null, null);
}

/// <summary>What one retention pass removed (event and span segments together).</summary>
/// <param name="EventsCutoff">Events older than this were eligible; <c>null</c> when events are kept forever.</param>
/// <param name="SpansCutoff">Spans older than this were eligible; <c>null</c> when spans are kept forever.</param>
public sealed record RetentionResult(
    DateTimeOffset? EventsCutoff, int SegmentsDeleted, long RowsDeleted, long BytesDeleted, DateTimeOffset? SpansCutoff = null)
{
    public static readonly RetentionResult Nothing = new(null, 0, 0, 0);
}
