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

    /// <summary>
    /// Most queries the read endpoints (and the changes that read events first: a pin, an error group's status, an alert
    /// preview) run at once on this node; 0 (default) for no limit. One more waits for a turn, and
    /// the wait counts against <see cref="Timeout"/>: one not let in by then is refused (503, code <c>busy</c>). An export
    /// holds its turn until it is sent. Live tail, alerts, reports and rollups don't take turns.
    /// </summary>
    public int MaxConcurrent { get; set; }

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

/// <summary>
/// A query would read more than the store lets one query read (the message says what, and what to change); refused
/// before it read that much. The query endpoints answer it as a 400 like a time range that is too wide.
/// </summary>
public class QueryTooLargeException(string message) : Exception(message)
{
    /// <summary>"512 bytes", "3.2 MiB", "10 GiB": for messages.</summary>
    public static string DescribeBytes(long bytes)
    {
        string[] units = ["bytes", "KiB", "MiB", "GiB", "TiB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes} bytes")
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{value:0.#} {units[unit]}");
    }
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
