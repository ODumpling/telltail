namespace TellTail.Data.QueryHistory;

/// <summary>What a recorded query searched: event filters, aggregate (<c>select</c>) queries, or trace (span) filters.</summary>
public enum QueryKind
{
    Events,
    Aggregates,
    Traces,
}

/// <summary>
/// A query a user ran, so they can run it again from the query editor. One row per user, kind and query text: running
/// it again replaces the row, so the newest rows (highest <see cref="Id"/>) are the most recently run. At most
/// <see cref="MaxPerKind"/> rows are kept per user and kind.
/// </summary>
public sealed class QueryHistoryEntry
{
    /// <summary>How many queries each user keeps per kind; older ones are dropped.</summary>
    public const int MaxPerKind = 50;

    /// <summary>The longest query kept: the longest TQL query the parser accepts.</summary>
    public const int MaxQueryLength = 4096;

    public long Id { get; set; }

    /// <summary>Whose query it is; null when sign-in is off (one history shared by everyone).</summary>
    public string? UserId { get; set; }

    public QueryKind Kind { get; set; }

    /// <summary>The query text, trimmed.</summary>
    public required string Query { get; set; }

    /// <summary>When it was last run.</summary>
    public DateTimeOffset RanAt { get; set; }
}
