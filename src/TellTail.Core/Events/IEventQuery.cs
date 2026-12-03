using TellTail.Query;

namespace TellTail.Core.Events;

/// <summary>Read side of an event storage backend.</summary>
public interface IEventQuery
{
    /// <summary>Returns matching events, newest first: <c>(timestamp DESC, id DESC)</c>.</summary>
    Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default);

    /// <summary>Runs a TQL aggregate query (<c>select ... group by ...</c>) over the events in a time range.</summary>
    Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default);

    /// <summary>Property names and common values of the newest <paramref name="sampleSize"/> events (at most <see cref="EventSearch.MaxLimit"/>).</summary>
    Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default);
}

/// <summary>Parameters for <see cref="IEventQuery.AggregateAsync"/>.</summary>
public sealed record EventAggregation
{
    public const int DefaultLimit = 1000;
    public const int MaxLimit = 10_000;

    public required AggregateQuery Query { get; init; }

    /// <summary>Most rows to return, clamped to [1, <see cref="MaxLimit"/>]; more set <see cref="AggregateResult.Truncated"/>.</summary>
    public int Limit
    {
        get;
        init => field = Math.Clamp(value, 1, MaxLimit);
    } = DefaultLimit;

    /// <summary>Only events at or after this time.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Only events before this time.</summary>
    public DateTimeOffset? To { get; init; }
}

/// <summary>
/// An aggregate query's result: <see cref="AggregateQuery.Columns"/> and one row of values per group, in column order.
/// Values by <see cref="ColumnType"/>: <see cref="DateTimeOffset"/> (Time), <see cref="string"/>, <see cref="double"/>
/// (Number), <see cref="System.Text.Json.JsonElement"/> (Json), or null.
/// </summary>
/// <param name="Truncated">More rows matched than the limit; only the first ones (in the query's order) are here.</param>
public sealed record AggregateResult(IReadOnlyList<ResultColumn> Columns, IReadOnlyList<object?[]> Rows, bool Truncated);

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
