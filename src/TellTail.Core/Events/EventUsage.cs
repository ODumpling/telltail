using System.Data.Common;
using System.Globalization;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Core.Events;

/// <summary>Parameters for <see cref="IEventQuery.UsageAsync"/>: what fills the store over a time range.</summary>
public sealed record EventUsageQuery
{
    public const int DefaultTop = 10;
    public const int MaxTop = 100;

    /// <summary>Most rows a <see cref="UsageGroup.Time"/> breakdown returns (the caller picks a bucket width that fits).</summary>
    public const int MaxBuckets = 1000;

    /// <summary>Most filters one <see cref="UsageGroup.Filter"/> breakdown reads.</summary>
    public const int MaxFilters = 50;

    /// <summary>
    /// Most characters of TQL the filters of one <see cref="UsageGroup.Filter"/> breakdown add up to (besides
    /// <see cref="MaxFilters"/>): their SQL fits the query size a store takes even for filters that translate longest.
    /// </summary>
    public const int MaxFilterText = 32_000;

    public required UsageGroup By { get; init; }

    /// <summary>Only events at or after this time.</summary>
    public required DateTimeOffset From { get; init; }

    /// <summary>Only events before this time.</summary>
    public required DateTimeOffset To { get; init; }

    /// <summary>Most groups to return (the largest), clamped to [1, <see cref="MaxTop"/>]; not for time or filters.</summary>
    public int Top
    {
        get;
        init => field = Math.Clamp(value, 1, MaxTop);
    } = DefaultTop;

    /// <summary>Rank groups by events instead of estimated bytes.</summary>
    public bool ByEvents { get; init; }

    /// <summary>
    /// Estimate bytes (<see cref="SqlTranslator.EventBytes"/>). When false every byte count is 0 and the scan reads only
    /// what the groups or filters need, not the events' text.
    /// </summary>
    public bool IncludeBytes { get; init; } = true;

    /// <summary>For <see cref="UsageGroup.Time"/>: the bucket width (whole milliseconds).</summary>
    public TimeSpan? Bucket { get; init; }

    /// <summary>For <see cref="UsageGroup.Filter"/>: the filters, at most <see cref="MaxFilters"/>.</summary>
    public IReadOnlyList<Predicate> Filters { get; init; } = [];

    /// <summary>The time <c>now()</c> in the filters stands for; the current time when null.</summary>
    public DateTimeOffset? Now { get; init; }
}

/// <summary>Events and their estimated stored bytes (<see cref="SqlTranslator.EventBytes"/>).</summary>
public sealed record UsageAmount(long Events, long Bytes);

/// <summary>
/// One group of a usage breakdown. <see cref="Key"/>: the service or level (string; null for events without a service),
/// the event type (long), the bucket start (<see cref="DateTimeOffset"/>, UTC) or the filter's index (int).
/// <see cref="Label"/>: a message template of an event type.
/// </summary>
public sealed record UsageRow(object? Key, string? Label, long Events, long Bytes);

/// <summary>
/// A usage breakdown. <see cref="Total"/>: every event in the range. <see cref="Rows"/>: the largest groups (time:
/// every bucket with events, oldest first; filters: one per filter, in order). <see cref="Groups"/>: how many groups had
/// events, those left out too (filters: the number of filters).
/// </summary>
public sealed record EventUsage(UsageAmount Total, IReadOnlyList<UsageRow> Rows, int Groups)
{
    /// <summary>
    /// Reads the result of <see cref="SqlTranslator.TranslateUsage"/> or (for <see cref="UsageGroup.Filter"/>)
    /// <see cref="SqlTranslator.TranslateUsageFilters"/>; <paramref name="time"/> reads a time key.
    /// </summary>
    public static async Task<EventUsage> ReadAsync(
        DbDataReader reader, EventUsageQuery query, Func<DbDataReader, int, DateTimeOffset> time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(time);
        long Long(int i) => reader.IsDBNull(i) ? 0 : Convert.ToInt64(reader.GetValue(i), CultureInfo.InvariantCulture);

        if (query.By == UsageGroup.Filter)
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return new EventUsage(new UsageAmount(0, 0), [], query.Filters.Count);
            }

            var matches = new UsageRow[query.Filters.Count];
            for (var i = 0; i < matches.Length; i++)
            {
                matches[i] = new UsageRow(i, null, Long(2 + (2 * i)), Long(3 + (2 * i)));
            }

            return new EventUsage(new UsageAmount(Long(0), Long(1)), matches, matches.Length);
        }

        var rows = new List<UsageRow>();
        UsageAmount total = new(0, 0);
        var groups = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            object? key = reader.IsDBNull(0) ? null : query.By switch
            {
                UsageGroup.Time => time(reader, 0),
                UsageGroup.EventType => Long(0),
                _ => reader.GetString(0),
            };
            var label = query.By == UsageGroup.EventType && !reader.IsDBNull(6) ? reader.GetString(6) : null;
            rows.Add(new UsageRow(key, label, Long(1), Long(2)));
            total = new UsageAmount(Long(3), Long(4));
            groups = (int)Long(5);
        }

        return new EventUsage(total, rows, groups);
    }
}
