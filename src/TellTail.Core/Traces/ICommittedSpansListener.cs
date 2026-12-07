namespace TellTail.Core.Traces;

/// <summary>
/// Notified by the ingest batch writer after each batch of spans is durably committed (e.g. error grouping).
/// Called on the writer's loop: must return quickly and not block; exceptions are logged and ignored.
/// </summary>
public interface ICommittedSpansListener
{
    void OnCommitted(IReadOnlyList<Span> spans);
}
