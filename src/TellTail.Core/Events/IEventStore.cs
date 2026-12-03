using TellTail.Core.Storage;

namespace TellTail.Core.Events;

/// <summary>Write side of an event storage backend.</summary>
public interface IEventStore
{
    /// <summary>Durably appends a batch of events; returns once they are committed.</summary>
    Task AppendAsync(IReadOnlyList<LogEvent> events, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes stored events older than <paramref name="policy"/> allows as of <paramref name="now"/>.
    /// Never deletes an event newer than the cutoff; may keep older ones until a later pass.
    /// </summary>
    Task<RetentionResult> ApplyRetentionAsync(RetentionPolicy policy, DateTimeOffset now, CancellationToken cancellationToken = default);
}
