namespace TellTail.Core.Events;

/// <summary>Limits on read queries, bound from the <c>Query</c> configuration section.</summary>
public sealed class QueryLimitOptions
{
    public const string SectionName = "Query";

    /// <summary>
    /// Longest a search, aggregate, trace or autocomplete query may run before it is stopped. Zero or less: no limit.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Longest an alert rule's query may run; a rule that times out records an error. Zero or less: no limit.</summary>
    public TimeSpan AlertTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Widest <c>from</c>/<c>to</c> range a search, aggregate or trace list may cover (a missing <c>to</c> is now, a
    /// missing <c>from</c> all time). Null (default): any range. Lookups by id and autocomplete aren't limited.
    /// </summary>
    public TimeSpan? MaxRange { get; set; }

    /// <summary>
    /// Most rows one query returns; lowers the built-in caps (<see cref="EventSearch.MaxLimit"/> events per page,
    /// <see cref="EventAggregation.MaxLimit"/> aggregate rows, <see cref="Traces.TraceSearch.MaxLimit"/> traces).
    /// </summary>
    public int MaxRows { get; set; } = EventAggregation.MaxLimit;

    /// <summary>"7 days", "30 seconds", "250 ms": the largest whole unit, for messages.</summary>
    public static string Describe(TimeSpan span) => span switch
    {
        { Ticks: var t } when t % TimeSpan.TicksPerDay == 0 => Plural((int)span.TotalDays, "day"),
        { Ticks: var t } when t % TimeSpan.TicksPerHour == 0 => Plural((int)span.TotalHours, "hour"),
        { Ticks: var t } when t % TimeSpan.TicksPerMinute == 0 => Plural((int)span.TotalMinutes, "minute"),
        { Ticks: var t } when t % TimeSpan.TicksPerSecond == 0 => Plural((int)span.TotalSeconds, "second"),
        _ => $"{Math.Max(1, (long)span.TotalMilliseconds)} ms",
    };

    private static string Plural(int n, string unit) => n == 1 ? $"1 {unit}" : $"{n} {unit}s";
}

/// <summary>A query ran longer than its timeout and was stopped.</summary>
public sealed class QueryTimeoutException(TimeSpan timeout, Exception? inner = null)
    : TimeoutException($"The query ran longer than {QueryLimitOptions.Describe(timeout)} and was stopped.", inner)
{
    public TimeSpan Timeout { get; } = timeout;
}

/// <summary>Runs queries under a timeout.</summary>
public static class QueryTimeout
{
    /// <summary>
    /// Runs <paramref name="query"/> with a token that also cancels after <paramref name="timeout"/> (none if zero or
    /// less); the store stops the query on cancel. A timeout surfaces as <see cref="QueryTimeoutException"/>, whatever
    /// the store threw; cancelling <paramref name="cancellationToken"/> stays a plain cancellation.
    /// </summary>
    public static async Task<T> RunAsync<T>(TimeSpan timeout, Func<CancellationToken, Task<T>> query, CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero)
        {
            return await query(cancellationToken);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            return await query(cts.Token);
        }
        catch (Exception ex) when (cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new QueryTimeoutException(timeout, ex);
        }
    }
}
