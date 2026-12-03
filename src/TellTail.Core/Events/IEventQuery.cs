using TellTail.Query;

namespace TellTail.Core.Events;

/// <summary>Read side of an event storage backend.</summary>
public interface IEventQuery
{
    /// <summary>Returns matching events, newest first: <c>(timestamp DESC, id DESC)</c>.</summary>
    Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default);
}

/// <summary>Parameters for <see cref="IEventQuery.SearchAsync"/>.</summary>
public sealed record EventSearch
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 1000;

    /// <summary>Maximum number of events to return, clamped to [1, <see cref="MaxLimit"/>].</summary>
    public int Limit
    {
        get;
        init => field = Math.Clamp(value, 1, MaxLimit);
    } = DefaultLimit;

    /// <summary>Only events at or after this time.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Only events before this time.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>Only events after this keyset position (strictly older, or same time with a smaller id).</summary>
    public EventCursor? After { get; init; }

    /// <summary>Only events matching this parsed TQL filter.</summary>
    public Predicate? Filter { get; init; }
}
