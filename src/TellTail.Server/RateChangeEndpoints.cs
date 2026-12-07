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
/// Built from TQL aggregates, so every store runs it the same way: a count of the events in each window (each read over
/// its own window), a sample spread across each window (the newest <see cref="SlicePerSample"/> events of each of its
/// <see cref="SampleSlices"/> equal slices) to pick the properties worth comparing, then one query per property that
/// counts each value in both windows in one pass (reading only the two windows, <see cref="EventAggregation.Ranges"/>)
/// and keeps the <see cref="ValuesPerProperty"/> whose share changed most. A value's share is its events over the
/// window's events. The properties compared are <see cref="BuiltIns"/>, then the attributes and resource keys whose
/// sampled values shifted most between the windows (by the largest two-proportion z-score of any value, or of the
/// property being there at all), leaving out the ones whose sampled values didn't shift by <see cref="MinChange"/> and
/// the ones whose every sampled value differs (request ids). Store queries run at most <see cref="RateChangeGate.Size"/>
/// at once across requests.
/// </remarks>
public static class RateChangeEndpoints
{
    /// <summary>Default number of values returned.</summary>
    public const int DefaultLimit = 25;

    /// <summary>Most values returned.</summary>
    public const int MaxLimit = 100;

    /// <summary>Values compared per property: the ones whose share changed most.</summary>
    public const int ValuesPerProperty = 10;

    /// <summary>Values returned per property, unless fewer than the limit are returned otherwise.</summary>
    public const int ValuesShown = 3;

    /// <summary>Most attributes compared, besides the built-ins and resource keys.</summary>
    public const int MaxAttributes = 12;

    /// <summary>Most resource keys compared.</summary>
    public const int MaxResourceKeys = 4;

    /// <summary>Equal slices of each window sampled to pick the attributes and resource keys.</summary>
    public const int SampleSlices = 5;

    /// <summary>Newest events sampled from each slice.</summary>
    public const int SlicePerSample = 100;

    /// <summary>
    /// The smallest change in share reported (half a percentage point): values that changed less are left out, as are
    /// properties none of whose sampled values (or presence) changed this much.
    /// </summary>
    public const double MinChange = 0.005;

    /// <summary>A change whose z-score is at least this large (95% two-sided) is ranked before the ones that aren't.</summary>
    public const double Significant = 1.96;

    // Properties sampled fewer times than this are kept even when every value differs (too few to tell).
    private const int MinUniqueSample = 10;

    /// <summary>Built-ins compared (unless their sampled values didn't shift), in this order.</summary>
    public static readonly IReadOnlyList<BuiltIn> BuiltIns = [BuiltIn.Level, BuiltIn.Service, BuiltIn.Environment, BuiltIn.EventType];

    // Resource keys that @Service and @Environment already hold.
    private static readonly HashSet<string> BuiltInResourceKeys = new(StringComparer.Ordinal)
    {
        "service.name", "deployment.environment", "deployment.environment.name",
    };

    private static readonly AggregateQuery CountQuery = TqlParser.ParseAggregate("select count(*)");

    public static RouteGroupBuilder MapRateChangeEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/events/rate-change", Analyze).WithName("AnalyzeRateChange").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits();
        return api;
    }

    /// <summary>
    /// The property values whose share of the events matching <c>filter</c> and <c>signals</c> (as
    /// <c>GET /api/events</c> takes them) changed most from the baseline window (<c>baselineFrom</c> to
    /// <c>baselineTo</c>; default the window as long just before <c>from</c>) to the spike window (<c>from</c> to
    /// <c>to</c>, both required): at most <c>limit</c> (default <see cref="DefaultLimit"/>, max <see cref="MaxLimit"/>
    /// and <c>Query:MaxRows</c>), <c>truncated</c> when more changed. Changes under <see cref="MinChange"/> are left
    /// out; significant ones (<see cref="Significant"/>) come first, then the largest change; at most
    /// <see cref="ValuesShown"/> per property unless the limit leaves room. Windows include their start and exclude their
    /// end; they may overlap but not be the same. <c>Query:MaxRange</c> applies to the span from the earlier start to the
    /// later end.
    /// </summary>
    private static async Task<IResult> Analyze(
        IEventQuery events, DateTimeOffset? from, DateTimeOffset? to, DateTimeOffset? baselineFrom, DateTimeOffset? baselineTo,
        string? filter, string? signals, int? limit, SignalService signalService, RateChangeGate gate, IOptions<QueryLimitOptions> limits,
        TimeProvider time, CancellationToken cancellationToken)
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

        if (baseFrom == spikeFrom && baseTo == spikeTo)
        {
            return Invalid("baselineFrom", "The baseline is the spike window itself; compare it with another window.");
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

        try
        {
            return await AnalyzeAsync(
                events, new TimeWindow(spikeFrom, spikeTo), new TimeWindow(baseFrom, baseTo), combined, limits.Value.CapRows(limit ?? DefaultLimit),
                limits.Value, gate, time.GetUtcNow(), cancellationToken);
        }
        catch (TqlException ex)
        {
            // The queries are the server's own, so only the filter as a store reads it can get here.
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["filter"] = [ex.Message] }, title: "Invalid filter");
        }
    }

    private static async Task<IResult> AnalyzeAsync(
        IEventQuery events, TimeWindow spike, TimeWindow baseline, Predicate? filter, int count, QueryLimitOptions limits, RateChangeGate gate,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var spikeTotal = gate.RunAsync(() => events.AggregateAsync(
            new EventAggregation { Query = CountQuery with { Where = filter }, From = spike.From, To = spike.To, Now = now }, cancellationToken), cancellationToken);
        var baselineTotal = gate.RunAsync(() => events.AggregateAsync(
            new EventAggregation { Query = CountQuery with { Where = filter }, From = baseline.From, To = baseline.To, Now = now }, cancellationToken), cancellationToken);
        var perSlice = limits.CapRows(SlicePerSample);
        var spikeSample = SampleAsync(events, gate, filter, spike, perSlice, now, cancellationToken);
        var baselineSample = SampleAsync(events, gate, filter, baseline, perSlice, now, cancellationToken);
        await Task.WhenAll(spikeTotal, baselineTotal, spikeSample, baselineSample);

        var total = Count((await spikeTotal).Rows);
        var totalBaseline = Count((await baselineTotal).Rows);
        if (total == 0 && totalBaseline == 0)
        {
            return TypedResults.Ok(new RateChangeDto(spike.From, spike.To, baseline.From, baseline.To, 0, 0, 0, [], false));
        }

        var candidates = Candidates(await spikeSample, await baselineSample);
        var perProperty = limits.CapRows(ValuesPerProperty);
        var windows = new Windows(spike, baseline);
        // One past the values kept: whether a value past them changed enough to report.
        var queries = (Plain: windows.PerValue(total, totalBaseline, perProperty + 1, false), Labelled: windows.PerValue(total, totalBaseline, perProperty + 1, true));
        var ranges = new[] { spike, baseline };
        var start = Min(spike.From, baseline.From);
        var end = Max(spike.To, baseline.To);
        var found = await Task.WhenAll(candidates.Select(property => gate.RunAsync(async () =>
        {
            var labelled = property is BuiltInProperty { Field: BuiltIn.EventType };
            var result = await events.AggregateAsync(
                new EventAggregation
                {
                    Query = (labelled ? queries.Labelled : queries.Plain) with
                    {
                        GroupBy = [new PropertyGroup(property, default)],
                        Where = And(filter, new HasPredicate(property, default)),
                    },
                    From = start,
                    To = end,
                    Ranges = ranges,
                    Now = now,
                    Limit = perProperty + 1,
                },
                cancellationToken);
            var rows = result.Rows.Select(r => Row(property, r, total, totalBaseline, labelled)).ToList();
            // Ordered by the size of the change, so one past the kept ones tells whether any more were large enough.
            var more = rows.Count > perProperty && rows[perProperty] is { } next && Reported(next);
            return (Rows: rows.Take(perProperty).OfType<RateChangeRowDto>().Where(Reported).ToList(), More: more || result.Truncated);
        }, cancellationToken)));

        // Changes are rounded, so ones equal but for floating-point error (1 - 1/3 and 2/3) tie.
        var ranked = found.SelectMany(f => f.Rows)
            .OrderByDescending(r => r.ZScore is not { } z || Math.Abs(z) >= Significant)
            .ThenByDescending(r => Math.Round(Math.Abs(r.Change), 9))
            .ThenByDescending(r => r.Events)
            .ThenBy(r => r.Property.Name, StringComparer.Ordinal)
            .ThenBy(r => JsonSerializer.Serialize(r.Value), StringComparer.Ordinal)
            .ToList();
        var shown = Shown(ranked, count);
        return TypedResults.Ok(new RateChangeDto(
            spike.From, spike.To, baseline.From, baseline.To, total, totalBaseline, candidates.Count, shown,
            ranked.Count > shown.Count || found.Any(f => f.More)));
    }

    private static bool Reported(RateChangeRowDto? row) => row is not null && Math.Abs(row.Change) >= MinChange;

    /// <summary>
    /// The first <paramref name="count"/> of <paramref name="ranked"/>, at most <see cref="ValuesShown"/> per property;
    /// then, while there is room, the ones that left out, in order.
    /// </summary>
    internal static List<RateChangeRowDto> Shown(IReadOnlyList<RateChangeRowDto> ranked, int count)
    {
        var picked = new bool[ranked.Count];
        var perProperty = new Dictionary<string, int>(StringComparer.Ordinal);
        var taken = 0;
        for (var i = 0; i < ranked.Count && taken < count; i++)
        {
            var name = ranked[i].Property.Name;
            var shown = perProperty.GetValueOrDefault(name);
            if (shown < ValuesShown)
            {
                perProperty[name] = shown + 1;
                picked[i] = true;
                taken++;
            }
        }

        for (var i = 0; i < ranked.Count && taken < count; i++)
        {
            if (!picked[i])
            {
                picked[i] = true;
                taken++;
            }
        }

        return [.. ranked.Where((_, i) => picked[i])];
    }

    /// <summary>
    /// Up to <paramref name="perSlice"/> of the newest events in each of <see cref="SampleSlices"/> equal slices of
    /// <paramref name="window"/>, so a change early in it is sampled too.
    /// </summary>
    private static async Task<IReadOnlyList<LogEvent>> SampleAsync(
        IEventQuery events, RateChangeGate gate, Predicate? filter, TimeWindow window, int perSlice, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var ticks = (window.To - window.From).Ticks;
        var slices = (int)Math.Min(SampleSlices, ticks);
        DateTimeOffset Boundary(int i) => i == slices ? window.To : window.From + TimeSpan.FromTicks((long)((Int128)ticks * i / slices));
        var samples = await Task.WhenAll(Enumerable.Range(0, slices).Select(i => gate.RunAsync(
            () => events.SearchAsync(new EventSearch { Filter = filter, From = Boundary(i), To = Boundary(i + 1), Limit = perSlice, Now = now }, cancellationToken),
            cancellationToken)));
        return [.. samples.SelectMany(s => s)];
    }

    /// <summary>
    /// The properties to compare: <see cref="BuiltIns"/>, then up to <see cref="MaxAttributes"/> attribute paths with a
    /// scalar value and <see cref="MaxResourceKeys"/> resource keys, the ones whose sampled values shifted most between
    /// <paramref name="spike"/> and <paramref name="baseline"/> first. Left out: properties none of whose values (nor
    /// whether they are there at all) changed share by <see cref="MinChange"/> in the samples, and attributes and keys
    /// whose every sampled value differs (in at least <see cref="MinUniqueSample"/> events).
    /// </summary>
    internal static IReadOnlyList<Property> Candidates(IReadOnlyList<LogEvent> spike, IReadOnlyList<LogEvent> baseline)
    {
        var builtIns = new Dictionary<string, Tally>(StringComparer.Ordinal);
        var attributes = new Dictionary<string, Tally>(StringComparer.Ordinal);
        var resource = new Dictionary<string, Tally>(StringComparer.Ordinal);
        foreach (var (sample, inSpike) in new[] { (spike, true), (baseline, false) })
        {
            foreach (var e in sample)
            {
                foreach (var b in BuiltIns)
                {
                    if (BuiltInValue(e, b) is { } value)
                    {
                        Get(builtIns, b.ToString(), [b.ToString()]).Add(inSpike, value);
                    }
                }

                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (key, value) in e.Attributes)
                {
                    Walk([key], value, inSpike, attributes, seen);
                }

                foreach (var (key, value) in e.Resource)
                {
                    if (!BuiltInResourceKeys.Contains(key))
                    {
                        Get(resource, key, [key]).Add(inSpike, value);
                    }
                }
            }
        }

        var sizes = (Spike: spike.Count, Baseline: baseline.Count);
        return
        [
            .. BuiltIns.Where(b => builtIns.TryGetValue(b.ToString(), out var t) && t.Shift(sizes).Change >= MinChange)
                .Select(b => new BuiltInProperty(b, default)),
            .. Top(attributes.Values, MaxAttributes, sizes).Select(t => new AttributeProperty(t.Path, default)),
            .. Top(resource.Values, MaxResourceKeys, sizes).Select(t => new ResourceProperty(t.Path[0], default)),
        ];
    }

    private static string? BuiltInValue(LogEvent e, BuiltIn field) => field switch
    {
        BuiltIn.Level => e.Level,
        BuiltIn.Service => e.Service,
        BuiltIn.Environment => e.Environment,
        BuiltIn.EventType => e.TemplateHash.ToString(CultureInfo.InvariantCulture),
        _ => null,
    };

    private static void Walk(string[] path, JsonElement value, bool inSpike, Dictionary<string, Tally> attributes, HashSet<string> seen)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object when path.Length < PropertyCatalog.MaxDepth:
                foreach (var property in value.EnumerateObject())
                {
                    Walk([.. path, property.Name], property.Value, inSpike, attributes, seen);
                }

                break;
            case JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False:
                var id = string.Join('\0', path); // keys can't hold NUL
                if (seen.Add(id))
                {
                    Get(attributes, id, path).Add(inSpike, value.ValueKind == JsonValueKind.String ? "s" + value.GetString() : "j" + value.GetRawText());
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

    private static IEnumerable<Tally> Top(IEnumerable<Tally> tallies, int count, (int Spike, int Baseline) sizes) =>
        tallies.Where(t => !(t.AllDifferent && t.Events >= MinUniqueSample))
            .Select(t => (Tally: t, Shift: t.Shift(sizes)))
            .Where(t => t.Shift.Change >= MinChange)
            .OrderByDescending(t => t.Shift.Z)
            .ThenByDescending(t => t.Shift.Change)
            .ThenByDescending(t => t.Tally.Events)
            .ThenBy(t => string.Join('.', t.Tally.Path), StringComparer.Ordinal)
            .Take(count)
            .Select(t => t.Tally);

    // A property's sampled values: how many events of each window's sample had each, and whether any value repeated.
    private sealed class Tally(string[] path)
    {
        private readonly Dictionary<string, (int Spike, int Baseline)> _values = new(StringComparer.Ordinal);

        public string[] Path { get; } = path;

        public int Events { get; private set; }

        public bool AllDifferent { get; private set; } = true;

        public void Add(bool inSpike, string value)
        {
            Events++;
            var (spike, baseline) = _values.GetValueOrDefault(value);
            _values[value] = inSpike ? (spike + 1, baseline) : (spike, baseline + 1);
            AllDifferent &= spike + baseline == 0;
        }

        /// <summary>
        /// The largest change in share of any value, or of the property not being there, between the samples, and the
        /// largest z-score (infinite when a sample is empty).
        /// </summary>
        public (double Change, double Z) Shift((int Spike, int Baseline) sizes)
        {
            var (change, z) = (0.0, 0.0);
            var absent = sizes;
            foreach (var (spike, baseline) in _values.Values)
            {
                absent = (absent.Spike - spike, absent.Baseline - baseline);
                Compare(spike, baseline);
            }

            Compare(absent.Spike, absent.Baseline);
            return (change, z);

            void Compare(int spike, int baseline)
            {
                change = Math.Max(change, Math.Abs(Share(spike, sizes.Spike) - Share(baseline, sizes.Baseline)));
                z = Math.Max(z, ZScore(spike, sizes.Spike, baseline, sizes.Baseline) is { } score ? Math.Abs(score) : double.PositiveInfinity);
            }
        }
    }

    /// <summary>
    /// The two-proportion z-score of <paramref name="count"/> of <paramref name="total"/> against
    /// <paramref name="baselineCount"/> of <paramref name="baselineTotal"/>; null when a window has no events (or none
    /// can be had: shares past 100%).
    /// </summary>
    internal static double? ZScore(long count, long total, long baselineCount, long baselineTotal)
    {
        if (total <= 0 || baselineTotal <= 0)
        {
            return null;
        }

        var change = Share(count, total) - Share(baselineCount, baselineTotal);
        var pooled = Math.Clamp((double)(count + baselineCount) / (total + baselineTotal), 0, 1);
        var error = Math.Sqrt(pooled * (1 - pooled) * ((1.0 / total) + (1.0 / baselineTotal)));
        return error > 0 ? change / error : change == 0 ? 0 : null;
    }

    // A count over its window's events, at most 1: events ingested late into a window between its total and a
    // property's query could make it more.
    private static double Share(long count, long total) => total > 0 ? Math.Min((double)count / total, 1) : 0;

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
        var share = Share(count, events);
        var baselineShare = Share(baseline, baselineEvents);
        return new RateChangeRowDto(
            PropertyDto(property), value, labelled ? row[3] as string : null, count, baseline, share, baselineShare, share - baselineShare,
            baselineShare > 0 ? share / baselineShare : null, ZScore(count, events, baseline, baselineEvents));
    }

    private static RateChangePropertyDto PropertyDto(Property property) => property switch
    {
        BuiltInProperty b => new(property.ToString()!, b.Field.ToString(), null, null),
        AttributeProperty a => new(property.ToString()!, null, a.Path, null),
        ResourceProperty r => new(property.ToString()!, null, null, r.Key),
        _ => throw new ArgumentOutOfRangeException(nameof(property), property, null),
    };

    private static long Count(IReadOnlyList<object?[]> rows) => rows is [var row, ..] ? Count(row[0]) : 0;

    private static long Count(object? value) => value is double number && double.IsFinite(number) ? (long)number : 0;

    private static Predicate? And(Predicate? left, Predicate right) => left is null ? right : new AndPredicate(left, right, default);

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static IResult Invalid(string key, string message) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [key] = [message] });

    /// <summary>
    /// The two windows as TQL: conditions on <c>@Timestamp</c> (written by the server, so always valid). The windows
    /// differ (the endpoint refuses the same one twice), so their two counts are different columns.
    /// </summary>
    private sealed class Windows(TimeWindow spike, TimeWindow baseline)
    {
        private readonly string _inSpike = $"@Timestamp >= '{Text(spike.From)}' and @Timestamp < '{Text(spike.To)}'";
        private readonly string _inBaseline = $"@Timestamp >= '{Text(baseline.From)}' and @Timestamp < '{Text(baseline.To)}'";

        /// <summary>
        /// <c>select</c> the events in the spike window, then in the baseline window (and <c>first(@MessageTemplate)</c>
        /// when <paramref name="labelled"/>), the <paramref name="limit"/> groups whose share changed most first: by the
        /// square of the change, which orders as its size does.
        /// </summary>
        public AggregateQuery PerValue(long events, long baselineEvents, int limit, bool labelled)
        {
            var spikeCount = $"sum(if {_inSpike} then 1 else 0)";
            var baselineCount = $"sum(if {_inBaseline} then 1 else 0)";
            var change = $"({spikeCount} / {Number(events)} - {baselineCount} / {Number(baselineEvents)})";
            return TqlParser.ParseAggregate(
                $"select {spikeCount}, {baselineCount}{(labelled ? ", first(@MessageTemplate)" : "")} order by {change} * {change} desc limit {limit.ToString(CultureInfo.InvariantCulture)}");
        }

        // A window with no events has no shares: dividing by 1 keeps its counts (all 0) at 0.
        private static string Number(long count) => Math.Max(count, 1).ToString(CultureInfo.InvariantCulture);

        private static string Text(DateTimeOffset time) =>
            time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The windows compared, their events (<paramref name="Events"/> in the spike window), how many properties were
    /// compared, and the values whose share changed most, significant changes first, then the largest.
    /// </summary>
    public sealed record RateChangeDto(
        DateTimeOffset From, DateTimeOffset To, DateTimeOffset BaselineFrom, DateTimeOffset BaselineTo, long Events, long BaselineEvents,
        int Properties, IReadOnlyList<RateChangeRowDto> Changes, bool Truncated);

    /// <summary>
    /// A property value: its events and share in each window (a share at most 1), <paramref name="Change"/> (share
    /// minus baseline share), <paramref name="Ratio"/> (share over baseline share; null when it had no baseline events)
    /// and <paramref name="ZScore"/> (the two-proportion z-score of the change; null when a window had no events).
    /// <paramref name="Value"/> is text for a text built-in or resource key, a number for <c>@EventType</c>, and the JSON
    /// value for an attribute; <paramref name="Label"/> is an <c>@EventType</c>'s message template.
    /// </summary>
    public sealed record RateChangeRowDto(
        RateChangePropertyDto Property, object Value, string? Label, long Events, long BaselineEvents, double Share, double BaselineShare,
        double Change, double? Ratio, double? ZScore);

    /// <summary>
    /// A property: <paramref name="Name"/> as TQL, and one of <paramref name="BuiltIn"/> (without the <c>@</c>),
    /// <paramref name="Path"/> (an attribute's key path) or <paramref name="Resource"/> (a resource key).
    /// </summary>
    public sealed record RateChangePropertyDto(string Name, string? BuiltIn, IReadOnlyList<string>? Path, string? Resource);
}

/// <summary>
/// Store queries of rate change analysis running at once, across requests: each analysis runs a dozen or more, so a
/// few at a time leaves the store to everything else.
/// </summary>
public sealed class RateChangeGate : IDisposable
{
    /// <summary>Queries at once.</summary>
    public const int Size = 4;

    private readonly SemaphoreSlim _semaphore = new(Size);

    /// <summary>Runs <paramref name="query"/> once a slot is free.</summary>
    public async Task<T> RunAsync<T>(Func<Task<T>> query, CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            return await query();
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public void Dispose() => _semaphore.Dispose();
}
