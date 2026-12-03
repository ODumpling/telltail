namespace TellTail.Core.Events;

/// <summary>Write side of an event storage backend.</summary>
public interface IEventStore
{
    /// <summary>Durably appends a batch of events; returns once they are committed.</summary>
    Task AppendAsync(IReadOnlyList<LogEvent> events, CancellationToken cancellationToken = default);
}
