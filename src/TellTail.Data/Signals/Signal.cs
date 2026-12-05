namespace TellTail.Data.Signals;

/// <summary>
/// A named, shared TQL filter. Selected signals narrow event searches, aggregates, live tail, dashboards and alerts;
/// how several combine is <see cref="SignalFilter.Combine"/> (OR within a <see cref="Group"/>, AND across groups).
/// </summary>
public sealed class Signal
{
    public const int MaxTitleLength = 200;
    public const int MaxFilterLength = 4000;
    public const int MaxGroupLength = 100;

    /// <summary>Most signals one search, query, live tail or alert rule combines.</summary>
    public const int MaxSelected = 50;

    public int Id { get; set; }

    public required string Title { get; set; }

    /// <summary>A TQL filter (never a <c>select</c>).</summary>
    public required string Filter { get; set; }

    /// <summary>
    /// Selected signals in the same group (compared case-insensitively) are ORed together; null: the signal stands on
    /// its own (ANDed).
    /// </summary>
    public string? Group { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
