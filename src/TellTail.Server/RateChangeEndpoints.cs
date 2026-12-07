using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Data.Signals;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// Rate change analysis (<c>GET /api/events/rate-change</c>): when the volume of matching events changes, which property
/// values' share of them changed most between a spike window and a baseline window.
/// </summary>
/// <remarks>
/// Built from TQL aggregates, so every store runs it the same way: one query for the events in each window, a sample of
/// each window's newest events to pick the properties worth looking at (<see cref="BuiltIns"/>, then the attributes and
/// resource keys most events have, leaving out ones whose every sampled value is different, such as request ids), then
/// one query per property that counts each value in both windows in one pass and keeps the
/// <see cref="ValuesPerProperty"/> whose share changed most. A value's share is its events over the window's events.
/// </remarks>
public static class RateChangeEndpoints
{
    /// <summary>Default number of values returned.</summary>
    public const int DefaultLimit = 25;

    /// <summary>Most values returned.</summary>
    public const int MaxLimit = 100;

    /// <summary>Values compared per property: the ones whose share changed most.</summary>
    public const int ValuesPerProperty = 10;

    /// <summary>Most attributes compared, besides the built-ins and resource keys.</summary>
    public const int MaxAttributes = 12;

    /// <summary>Most resource keys compared.</summary>
    public const int MaxResourceKeys = 4;

    /// <summary>Newest events sampled from each window to pick the attributes and resource keys.</summary>
    public const int SampleSize = 500;

    // Properties sampled fewer times than this are kept even when every value differs (too few to tell).
    private const int MinUniqueSample = 10;

    // Property queries run at once.
    private const int Parallelism = 4;

    /// <summary>Built-ins always compared, in this order.</summary>
    public static readonly IReadOnlyList<BuiltIn> BuiltIns = [BuiltIn.Level, BuiltIn.Service, BuiltIn.Environment, BuiltIn.EventType];

    // Resource keys that @Service and @Environment already hold.
    private static readonly HashSet<string> BuiltInResourceKeys = new(StringComparer.Ordinal)
    {
        "service.name", "deployment.environment", "deployment.environment.name",
    };

    public static RouteGroupBuilder MapRateChangeEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/events/rate-change", Analyze).WithName("AnalyzeRateChange").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits();
        return api;
    }

    /// <summary>
    /// The property values whose share of the events matching <c>filter</c> and <c>signals</c> (as
    /// <c>GET /api/events</c> takes them) changed most from the baseline window (<c>baselineFrom</c> to
    /// <c>baselineTo</c>; default the window as long just before <c>from</c>) to the spike window (<c>from</c> to
    /// <c>to</c>, both required), the largest change first: at most <c>limit</c> (default <see cref="DefaultLimit"/>, max
    /// <see cref="MaxLimit"/> and <c>Query:MaxRows</c>), <c>truncated</c> when more changed. Windows include their start
    /// and exclude their end; they may overlap. <c>Query:MaxRange</c> applies to the span from the earlier start to the
    /// later end.
    /// </summary>
    private static async Task<IResult> Analyze(
        IEventQuery events, DateTimeOffset? from, DateTimeOffset? to, DateTimeOffset? baselineFrom, DateTimeOffset? baselineTo,
        string? filter, string? signals, int? limit, SignalService signalService, IOptions<QueryLimitOptions> limits, TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (from is not { } spikeFrom || to is not { } spikeTo)
        {
            return Invalid("from", "Give the spike window's from and to.");
        }

        if (spikeFrom >= spikeTo)
        {
            return Invalid("from", "From must be before to.");
        }

        if (baselineFrom.HasValue != baselineTo.HasValue)
        {
            return Invalid("baselineFrom", "Give both baselineFrom and baselineTo, or neither for the window just before from.");
        }

        var length = spikeTo - spikeFrom;
        if (baselineFrom is null && spikeFrom - DateTimeOffset.MinValue < length)
        {
            return Invalid("baselineFrom", "There is no window as long before from; give baselineFrom and baselineTo.");
        }

        var baseFrom = baselineFrom ?? spikeFrom - length;
        var baseTo = baselineTo ?? spikeFrom;
        if (baseFrom >= baseTo)
        {
            return Invalid("baselineFrom", "BaselineFrom must be before baselineTo.");
        }

        if (limit is < 1 or > MaxLimit)
        {
            return Invalid("limit", $"The limit must be from 1 to {MaxLimit}.");
        }

        var start = Min(spikeFrom, baseFrom);
        var end = Max(spikeTo, baseTo);
        var (combined, invalid) = await EventEndpoints.ResolveFilterAsync(filter, signals, start, end, signalService, limits.Value, time, cancellationToken);
        if (invalid is not null)
        {
            return invalid;
        }

        var windows = new Windows(spikeFrom, spikeTo, baseFrom, baseTo);
        var now = time.GetUtcNow();
        var sample = limits.Value.CapRows(SampleSize);
        var totalsTask = events.AggregateAsync(
            new EventAggregation { Query = windows.Totals() with { Where = And(combined, windows.Where) }, From = start, To = end, Now = now },
            cancellationToken);
        var spikeSample = events.SearchAsync(new EventSearch { Filter = combined, From = spikeFrom, To = spikeTo, Limit = sample, Now = now }, cancellationToken);
        var baseSample = events.SearchAsync(new EventSearch { Filter = combined, From = baseFrom, To = baseTo, Limit = sample, Now = now }, cancellationToken);
        await Task.WhenAll(totalsTask, spikeSample, baseSample);

        var totals = (await totalsTask).Rows is [var row, ..] ? (Count(row[0]), Count(row[1])) : (0, 0);
        var count = limits.Value.CapRows(limit ?? DefaultLimit);
        if (totals.Item1 == 0 && totals.Item2 == 0)
        {
            return TypedResults.Ok(new RateChangeDto(spikeFrom, spikeTo, baseFrom, baseTo, 0, 0, 0, [], false));
        }

        var candidates = Candidates([.. await spikeSample, .. await baseSample]);
        var perProperty = limits.Value.CapRows(ValuesPerProperty);
        var found = new List<RateChangeRowDto>[candidates.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, candidates.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
            async (i, token) =>
            {
                var property = candidates[i];
                var labelled = property is BuiltInProperty { Field: BuiltIn.EventType };
                var query = windows.PerValue(totals.Item1, totals.Item2, perProperty, labelled);
                var result = await events.AggregateAsync(
                    new EventAggregation
                    {
                        Query = query with
                        {
                            GroupBy = [new PropertyGroup(property, default)],
                            Where = And(combined, new AndPredicate(windows.Where, new HasPredicate(property, default), default)),
                        },
                        From = start,
                        To = end,
                        Now = now,
                        Limit = perProperty,
                    },
                    token);
                found[i] = [.. result.Rows.Select(r => Row(property, r, totals.Item1, totals.Item2, labelled)).OfType<RateChangeRowDto>()];
            });

        var ranked = found.SelectMany(rows => rows)
            // Rounded, so changes equal but for floating-point error (1 - 1/3 and 2/3) tie.
            .OrderByDescending(r => Math.Round(Math.Abs(r.Change), 9))
            .ThenByDescending(r => r.Events)
            .ThenBy(r => r.Property.Name, StringComparer.Ordinal)
            .ThenBy(r => JsonSerializer.Serialize(r.Value), StringComparer.Ordinal)
            .ToList();
        return TypedResults.Ok(new RateChangeDto(
            spikeFrom, spikeTo, baseFrom, baseTo, totals.Item1, totals.Item2, candidates.Count, [.. ranked.Take(count)], ranked.Count > count));
    }

    /// <summary>
    /// The properties to compare: <see cref="BuiltIns"/>, then up to <see cref="MaxAttributes"/> attribute paths with a
    /// scalar value and <see cref="MaxResourceKeys"/> resource keys, the ones most of <paramref name="sample"/> have
    /// first, leaving out those whose every sampled value differs (in at least <see cref="MinUniqueSample"/> events).
    /// </summary>
    internal static IReadOnlyList<Property> Candidates(IReadOnlyCollection<LogEvent> sample)
    {
        var attributes = new Dictionary<string, Tally>(StringComparer.Ordinal);
        var resource = new Dictionary<string, Tally>(StringComparer.Ordinal);
        foreach (var e in sample)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, value) in e.Attributes)
            {
                Walk([key], value, attributes, seen);
            }

            foreach (var (key, value) in e.Resource)
            {
                if (!BuiltInResourceKeys.Contains(key))
                {
                    Get(resource, key, [key]).Add(value);
                }
            }
        }

        return
        [
            .. BuiltIns.Select(b => new BuiltInProperty(b, default)),
            .. Top(attributes.Values, MaxAttributes).Select(t => new AttributeProperty(t.Path, default)),
            .. Top(resource.Values, MaxResourceKeys).Select(t => new ResourceProperty(t.Path[0], default)),
        ];
    }

    private static void Walk(string[] path, JsonElement value, Dictionary<string, Tally> attributes, HashSet<string> seen)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object when path.Length < PropertyCatalog.MaxDepth:
                foreach (var property in value.EnumerateObject())
                {
                    Walk([.. path, property.Name], property.Value, attributes, seen);
                }

                break;
            case JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False:
                var id = string.Join('\0', path); // keys can't hold NUL
                if (seen.Add(id))
                {
                    Get(attributes, id, path).Add(value.ValueKind == JsonValueKind.String ? "s" + value.GetString() : "j" + value.GetRawText());
                }

                break;
        }
    }

    private static Tally Get(Dictionary<string, Tally> tallies, string id, string[] path)
    {
        if (!tallies.TryGetValue(id, out var tally))
        {
            tallies[id] = tally = new Tally(path);
        }

        return tally;
    }

    private static IEnumerable<Tally> Top(IEnumerable<Tally> tallies, int count) =>
        tallies.Where(t => !(t.AllDifferent && t.Events >= MinUniqueSample))
            .OrderByDescending(t => t.Events)
            .ThenBy(t => string.Join('.', t.Path), StringComparer.Ordinal)
            .Take(count);

    // How many sampled events have a property, and whether each had a value no other one did.
    private sealed class Tally(string[] path)
    {
        private HashSet<string>? _values = new(StringComparer.Ordinal);

        public string[] Path { get; } = path;

        public int Events { get; private set; }

        public bool AllDifferent => _values is not null;

        public void Add(string value)
        {
            Events++;
            if (_values is not null && !_values.Add(value))
            {
                _values = null; // a repeat: no need to remember the rest
            }
        }
    }

    // One row of a property's counts as a result, or null for a value that a filter can't name (an object or array).
    private static RateChangeRowDto? Row(Property property, object?[] row, long events, long baselineEvents, bool labelled)
    {
        var value = row[0] switch
        {
            JsonElement { ValueKind: JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Null or JsonValueKind.Undefined } => null,
            var key => key,
        };
        if (value is null)
        {
            return null;
        }

        var count = Count(row[1]);
        var baseline = Count(row[2]);
        var share = events > 0 ? (double)count / events : 0;
        var baselineShare = baselineEvents > 0 ? (double)baseline / baselineEvents : 0;
        return new RateChangeRowDto(
            PropertyDto(property), value, labelled ? row[3] as string : null, count, baseline, share, baselineShare, share - baselineShare,
            baselineShare > 0 ? share / baselineShare : null);
    }

    private static RateChangePropertyDto PropertyDto(Property property) => property switch
    {
        BuiltInProperty b => new(property.ToString()!, b.Field.ToString(), null, null),
        AttributeProperty a => new(property.ToString()!, null, a.Path, null),
        ResourceProperty r => new(property.ToString()!, null, null, r.Key),
        _ => throw new ArgumentOutOfRangeException(nameof(property), property, null),
    };

    private static long Count(object? value) => value is double number && double.IsFinite(number) ? (long)number : 0;

    private static Predicate? And(Predicate? left, Predicate right) => left is null ? right : new AndPredicate(left, right, default);

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static IResult Invalid(string key, string message) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [key] = [message] });

    /// <summary>The two windows as TQL: conditions on <c>@Timestamp</c> (written by the server, so always valid).</summary>
    private sealed class Windows(DateTimeOffset spikeFrom, DateTimeOffset spikeTo, DateTimeOffset baseFrom, DateTimeOffset baseTo)
    {
        private readonly string _inSpike = $"@Timestamp >= '{Text(spikeFrom)}' and @Timestamp < '{Text(spikeTo)}'";
        private readonly string _inBaseline = $"@Timestamp >= '{Text(baseFrom)}' and @Timestamp < '{Text(baseTo)}'";

        /// <summary>Events in either window.</summary>
        public Predicate Where => field ??= TqlParser.Parse($"({_inSpike}) or ({_inBaseline})");

        /// <summary><c>select</c> the events in the spike window, then in the baseline window.</summary>
        public AggregateQuery Totals() => TqlParser.ParseAggregate($"select {Counts}");

        /// <summary>
        /// As <see cref="Totals"/> (and <c>first(@MessageTemplate)</c> when <paramref name="labelled"/>), the
        /// <paramref name="limit"/> groups whose share changed most first: by the square of the change, which orders
        /// as its size does.
        /// </summary>
        public AggregateQuery PerValue(long events, long baselineEvents, int limit, bool labelled)
        {
            var change = $"({SpikeCount} / {Number(events)} - {BaselineCount} / {Number(baselineEvents)})";
            return TqlParser.ParseAggregate(
                $"select {Counts}{(labelled ? ", first(@MessageTemplate)" : "")} order by {change} * {change} desc limit {limit.ToString(CultureInfo.InvariantCulture)}");
        }

        private string SpikeCount => $"sum(if {_inSpike} then 1 else 0)";

        private string BaselineCount => $"sum(if {_inBaseline} then 1 else 0)";

        private string Counts => $"{SpikeCount}, {BaselineCount}";

        // A window with no events has no shares: dividing by 1 keeps its counts (all 0) at 0.
        private static string Number(long count) => Math.Max(count, 1).ToString(CultureInfo.InvariantCulture);

        private static string Text(DateTimeOffset time) =>
            time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The windows compared, their events (<paramref name="Events"/> in the spike window), how many properties were
    /// compared, and the values whose share changed most, the largest change first.
    /// </summary>
    public sealed record RateChangeDto(
        DateTimeOffset From, DateTimeOffset To, DateTimeOffset BaselineFrom, DateTimeOffset BaselineTo, long Events, long BaselineEvents,
        int Properties, IReadOnlyList<RateChangeRowDto> Changes, bool Truncated);

    /// <summary>
    /// A property value: its events and share in each window, <paramref name="Change"/> (share minus baseline share) and
    /// <paramref name="Ratio"/> (share over baseline share; null when it had no baseline events). <paramref name="Value"/>
    /// is text for a text built-in or resource key, a number for <c>@EventType</c>, and the JSON value for an attribute;
    /// <paramref name="Label"/> is an <c>@EventType</c>'s message template.
    /// </summary>
    public sealed record RateChangeRowDto(
        RateChangePropertyDto Property, object Value, string? Label, long Events, long BaselineEvents, double Share, double BaselineShare,
        double Change, double? Ratio);

    /// <summary>
    /// A property: <paramref name="Name"/> as TQL, and one of <paramref name="BuiltIn"/> (without the <c>@</c>),
    /// <paramref name="Path"/> (an attribute's key path) or <paramref name="Resource"/> (a resource key).
    /// </summary>
    public sealed record RateChangePropertyDto(string Name, string? BuiltIn, IReadOnlyList<string>? Path, string? Resource);
}
