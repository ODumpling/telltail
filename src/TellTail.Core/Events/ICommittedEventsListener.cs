namespace TellTail.Core.Events;

/// <summary>
/// Notified by the ingest batch writer after each batch is durably committed (e.g. live tail).
/// Called on the writer's loop: must return quickly and not block; exceptions are logged and ignored.
/// </summary>
public interface ICommittedEventsListener
{
    void OnCommitted(IReadOnlyList<LogEvent> events);
}
