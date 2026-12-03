namespace TellTail.Data.Signals;

/// <summary>A named, shared TQL filter. Selected signals narrow event searches, aggregates and live tail (AND).</summary>
public sealed class Signal
{
    public const int MaxTitleLength = 200;
    public const int MaxFilterLength = 4000;

    public int Id { get; set; }

    public required string Title { get; set; }

    /// <summary>A TQL filter (never a <c>select</c>).</summary>
    public required string Filter { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
