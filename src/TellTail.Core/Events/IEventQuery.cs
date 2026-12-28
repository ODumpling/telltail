using System.Text.Json;
using TellTail.Query;

namespace TellTail.Core.Events;

/// <summary>Read side of an event storage backend.</summary>
public interface IEventQuery
{
    /// <summary>
    /// Returns matching events in <see cref="EventSearch.Order"/>: newest first <c>(timestamp DESC, id DESC)</c> by default,
    /// or oldest first <c>(timestamp ASC, id ASC)</c>.
    /// </summary>
    Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default);

    /// <summary>Runs a TQL aggregate query (<c>select ... group by ...</c>) over the events in a time range.</summary>
    Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default);

    /// <summary>Property names and common values of the newest <paramref name="sampleSize"/> events (at most <see cref="EventSearch.MaxLimit"/>).</summary>
    Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default);

    /// <summary>
    /// How this store changes the case of text for <c>ci_contains</c>, <c>lower()</c> and <c>upper()</c>, so live tail
    /// (<see cref="EventPredicate"/>) matches what it matches. The embedded store's unless the store says otherwise. A store that can't say fails with an
    /// <see cref="InvalidOperationException"/> whose message is for the server log (it may name the store's server).
    /// </summary>
    Task<CaseMapping> CaseMappingAsync(CancellationToken cancellationToken = default) => Task.FromResult(CaseMapping.Embedded);

    /// <summary>
    /// <see cref="CaseMappingAsync"/> as the store says it now: a store that reads its mapping once and keeps it reads it
    /// again first (unless it just did), so what is about to start afresh because the store changed case otherwise
    /// (<see cref="Access.AccessScope.KeyOn"/>) isn't decided on a mapping it no longer has. Fails as
    /// <see cref="CaseMappingAsync"/> does, and when reading it again fails.
    /// </summary>
    Task<CaseMapping> CaseMappingNowAsync(CancellationToken cancellationToken = default) => CaseMappingAsync(cancellationToken);

    /// <summary>
    /// Events and their estimated stored bytes (<see cref="Query.Sql.SqlTranslator.EventBytes"/>) over a time range,
    /// grouped by <see cref="EventUsageQuery.By"/>, in one scan. A store that can't break usage down throws
    /// <see cref="NotSupportedException"/>.
    /// </summary>
    Task<EventUsage> UsageAsync(EventUsageQuery query, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This store doesn't break down storage usage.");
}

/// <summary>Parameters for <see cref="IEventQuery.AggregateAsync"/>.</summary>
public sealed record EventAggregation
{
    public const int DefaultLimit = 1000;
    public const int MaxLimit = TqlParser.MaxLimit;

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

    /// <summary>
    /// Only events in one of these time ranges (they may overlap; none matches nothing), as well as from
    /// <see cref="From"/> to <see cref="To"/>; null for every time between those. Ranges far apart cost what they hold,
    /// not the time between them: the embedded store doesn't open the segments in the gap.
    /// </summary>
    public IReadOnlyList<TimeWindow>? Ranges { get; init; }

    /// <summary>The time <c>now()</c> in the filter stands for; the current time when null.</summary>
    public DateTimeOffset? Now { get; init; }

    /// <summary>
    /// Rows for a store to read: one past <see cref="Limit"/>, to tell whether more matched, but no more than the
    /// query's own <c>limit</c> (a result cut by that isn't truncated).
    /// </summary>
    public int RowsToRead => Math.Min(Query.Limit ?? int.MaxValue, Limit + 1);
}

/// <summary>A time range: from <paramref name="From"/>, before <paramref name="To"/>.</summary>
public readonly record struct TimeWindow(DateTimeOffset From, DateTimeOffset To);

/// <summary>
/// An aggregate query's result: <see cref="AggregateQuery.Columns"/> and one row of values per group, in column order.
/// Values by <see cref="ColumnType"/>: <see cref="DateTimeOffset"/> (Time), <see cref="string"/>, <see cref="double"/>
/// (Number), <see cref="System.Text.Json.JsonElement"/> (Json), or null.
/// </summary>
/// <param name="Truncated">More rows matched than the limit (not the query's own <c>limit</c>); only the first ones (in the query's order) are here.</param>
public sealed record AggregateResult(IReadOnlyList<ResultColumn> Columns, IReadOnlyList<object?[]> Rows, bool Truncated)
{
    /// <summary>
    /// The query as run, printed back as TQL, when dashboard variables or ad-hoc filters were bound into it (their values
    /// as quoted literals), so it can be opened elsewhere; else null (and left out of the JSON).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Query { get; init; }

    /// <summary>
    /// How each row opens what it counts (<see cref="Drilldown"/>), for <c>POST /api/query</c>; null (and
    /// left out of the JSON) when its rows can't be opened.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Drilldown? Drilldown { get; init; }

    /// <summary>
    /// The rollup the result was read from, for the part of the range its rows cover (the rest from the events), for
    /// <c>POST /api/query</c>; null (and left out of the JSON) when it was read from the events alone.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Rollups.RollupUse? Rollup { get; init; }

    /// <summary>
    /// A Json column's value from the store's text: a number that isn't an integer is written as .NET writes its double
    /// (<c>1.5E+300</c>), so every backend returns the same text; anything else as the store wrote it.
    /// </summary>
    public static JsonElement JsonValue(string text)
    {
        var value = JsonElement.Parse(text);
        return value.ValueKind == JsonValueKind.Number && !value.TryGetInt64(out _) && !value.TryGetUInt64(out _)
            && value.TryGetDouble(out var number) && double.IsFinite(number)
            ? JsonSerializer.SerializeToElement(number)
            : value;
    }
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

    /// <summary>
    /// Only events after this keyset position in <see cref="Order"/>: newest first, strictly older (or the same time with a
    /// smaller id); oldest first, strictly newer (or the same time with a larger id).
    /// </summary>
    public EventCursor? After { get; init; }

    /// <summary>The order of the results, and the direction <see cref="After"/> pages in.</summary>
    public EventOrder Order { get; init; } = EventOrder.NewestFirst;

    /// <summary>Only events matching this parsed TQL filter.</summary>
    public Predicate? Filter { get; init; }

    /// <summary>The time <c>now()</c> in the filter stands for; the current time when null.</summary>
    public DateTimeOffset? Now { get; init; }
}

/// <summary>The order <see cref="IEventQuery.SearchAsync"/> returns events in; ties on timestamp break by id.</summary>
public enum EventOrder
{
    /// <summary><c>(timestamp DESC, id DESC)</c>.</summary>
    NewestFirst,

    /// <summary><c>(timestamp ASC, id ASC)</c>.</summary>
    OldestFirst,
}
