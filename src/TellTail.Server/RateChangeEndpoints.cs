using System.Diagnostics;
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
/// Built from TQL aggregates, so every store runs it the same way: a count of each window's events in
/// <see cref="HistogramBuckets"/> time buckets (its total, and where its events are), a sample of each window to pick the
/// attributes and resource keys worth comparing, then one query per property that counts each value in both windows in
/// one pass (reading only the two windows, <see cref="EventAggregation.Ranges"/>) and keeps the
/// <see cref="ValuesPerProperty"/> whose share changed most. A value's share is its events over the window's events.
/// The sample is the newest <see cref="SlicePerSample"/> events of each of <see cref="SampleSlices"/> equal slices of
/// the window and of its <see cref="HotBuckets"/> buckets that most outnumber the other window's rate (a burst, wherever
/// it is), and, when the hottest of those holds more events than that, of the hottest of <see cref="HistogramBuckets"/>
/// finer buckets in it (a burst behind newer steady events): per window, a histogram, at most 11 searches and one more
/// histogram. The properties compared are <see cref="BuiltIns"/>, always, then the attributes and resource keys whose
/// sampled values shifted most between the windows (by the largest two-proportion z-score of any value, or of the
/// property being there at all), leaving out the ones whose sampled values didn't shift at all and the ones with a
/// different value on nearly every sampled event (request ids). At most <see cref="RateChangeGate.Analyses"/> analyses run
/// at once across requests, each at most <see cref="RateChangeGate.QueriesPerAnalysis"/> store queries at a time.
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

    /// <summary>Time buckets (whole seconds wide) each window's events are counted in, to find where they are.</summary>
    public const int HistogramBuckets = 60;

    /// <summary>Equal slices of each window sampled to pick the attributes and resource keys.</summary>
    public const int SampleSlices = 5;

    /// <summary>
    /// Buckets of each window sampled besides the slices: the ones with the most events over what the other window's
    /// rate would put in them.
    /// </summary>
    public const int HotBuckets = 5;

    /// <summary>Newest events sampled from each slice and bucket.</summary>
    public const int SlicePerSample = 50;

    /// <summary>
    /// The smallest change in share reported (half a percentage point): values that changed less are left out.
    /// </summary>
    public const double MinChange = 0.005;

    /// <summary>A change whose z-score is at least this large (95% two-sided) is ranked before the ones that aren't.</summary>
    public const double Significant = 1.96;

    // Properties sampled fewer times than this are kept even when every value differs (too few to tell).
    private const int MinUniqueSample = 10;

    // Distinct values per sampled event at or past which a property is left out (a request id, a timestamp).
    private const double NearlyUniqueShare = 0.9;

    /// <summary>Built-ins compared, always, in this order.</summary>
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
        var started = Stopwatch.GetTimestamp();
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

        // Half of Query:Timeout from the start, so the analysis has the rest; a timeout that passes anyway (it is the
        // endpoint's) is query_timeout, not busy.
        var timeout = limits.Value.Timeout;
        var left = (timeout / 2) - Stopwatch.GetElapsedTime(started);
        var wait = timeout <= TimeSpan.Zero ? Timeout.InfiniteTimeSpan : left > TimeSpan.Zero ? left : TimeSpan.Zero;
        var analysis = await gate.EnterAsync(wait, cancellationToken);
        if (analysis is null)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Rate change analysis busy",
                detail: "Other rate change analyses are running. Try again in a moment.",
                extensions: new Dictionary<string, object?> { ["code"] = QueryLimits.BusyCode });
        }

        using (analysis)
        {
            try
            {
                return await AnalyzeAsync(
                    events, new TimeWindow(spikeFrom, spikeTo), new TimeWindow(baseFrom, baseTo), combined, limits.Value.CapRows(limit ?? DefaultLimit),
                    limits.Value, analysis, time.GetUtcNow(), cancellationToken);
            }
            catch (TqlException ex)
            {
                // The queries are the server's own, so only the filter as a store reads it can get here.
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["filter"] = [ex.Message] }, title: "Invalid filter");
            }
        }
    }

    private static async Task<IResult> AnalyzeAsync(
        IEventQuery events, TimeWindow spike, TimeWindow baseline, Predicate? filter, int count, QueryLimitOptions limits,
        RateChangeGate.Analysis gate, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var spikeHistogram = gate.RunAsync(() => HistogramAsync(events, filter, spike, now, cancellationToken), cancellationToken);
        var baselineHistogram = gate.RunAsync(() => HistogramAsync(events, filter, baseline, now, cancellationToken), cancellationToken);
        await Task.WhenAll(spikeHistogram, baselineHistogram);

        var spikeBuckets = await spikeHistogram;
        var baselineBuckets = await baselineHistogram;
        var total = spikeBuckets.Sum(b => b.Events);
        var totalBaseline = baselineBuckets.Sum(b => b.Events);
        if (total == 0 && totalBaseline == 0)
        {
            return TypedResults.Ok(new RateChangeDto(spike.From, spike.To, baseline.From, baseline.To, 0, 0, 0, [], false));
        }

        // Both windows' parts worked out before either is sampled, so nothing can throw while queries run.
        var perSlice = limits.CapRows(SlicePerSample);
        var spikeParts = new SampleParts(spike, spikeBuckets, Rate(totalBaseline, baseline), perSlice);
        var baselineParts = new SampleParts(baseline, baselineBuckets, Rate(total, spike), perSlice);
        var spikeSample = SampleAsync(events, gate, filter, spikeParts, now, cancellationToken);
        var baselineSample = SampleAsync(events, gate, filter, baselineParts, now, cancellationToken);
        await Task.WhenAll(spikeSample, baselineSample);

        var candidates = Candidates(await spikeSample, await baselineSample);
        var perProperty = limits.CapRows(ValuesPerProperty);
        var windows = new Windows(spike, baseline);
        var ranges = new[] { spike, baseline };
        var start = Min(spike.From, baseline.From);
        var end = Max(spike.To, baseline.To);
        var found = await Task.WhenAll(candidates.Select(property => gate.RunAsync(async () =>
        {
            var labelled = property is BuiltInProperty { Field: BuiltIn.EventType };
            var result = await events.AggregateAsync(
                new EventAggregation
                {
                    // One past the values kept: whether a value past them changed enough to report.
                    Query = windows.PerValue(property, total, totalBaseline, perProperty + 1, labelled) with
                    {
                        Where = And(filter, new HasPredicate(property, default)),
                    },
                    From = start,
                    To = end,
                    Ranges = ranges,
                    Now = now,
                    Limit = perProperty + 1,
                },
                cancellationToken);
            var rows = result.Rows;
            // Ordered by the size of the change, so one past the kept ones tells whether any more were large enough,
            // whatever its value (one a filter can't name isn't returned, but those after it may be). (The query's own
            // limit is the aggregation's, so the result is never truncated.)
            var more = rows.Count > perProperty && Math.Abs(Change(rows[perProperty], total, totalBaseline)) >= MinChange;
            return (
                Rows: rows.Take(perProperty).Select(r => Row(property, r, total, totalBaseline, labelled)).OfType<RateChangeRowDto>().Where(Reported).ToList(),
                More: more);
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

    private static bool Reported(RateChangeRowDto row) => Math.Abs(row.Change) >= MinChange;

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
    /// <paramref name="window"/>'s events counted in <see cref="HistogramBuckets"/> buckets (<see cref="BucketWidth"/>;
    /// one more when they don't line up with it: they are whole seconds wide, from the Unix epoch), each cut to the
    /// window; buckets without events aren't listed.
    /// </summary>
    private static async Task<IReadOnlyList<Bucket>> HistogramAsync(
        IEventQuery events, Predicate? filter, TimeWindow window, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var width = BucketWidth(window);
        var result = await events.AggregateAsync(
            new EventAggregation
            {
                Query = CountQuery with { Where = filter, GroupBy = [new TimeBucket(width, default)] },
                From = window.From,
                To = window.To,
                Now = now,
                Limit = HistogramBuckets + 1,
            },
            cancellationToken);
        return
        [
            .. result.Rows.Where(r => r[0] is DateTimeOffset).Select(r =>
            {
                var start = (DateTimeOffset)r[0]!;
                var to = DateTimeOffset.MaxValue - start < width ? window.To : Min(start + width, window.To);
                return new Bucket(new TimeWindow(Max(start, window.From), to), Count(r[1]));
            }),
        ];
    }

    /// <summary>The whole seconds (at least one) that split <paramref name="window"/> into at most <see cref="HistogramBuckets"/>.</summary>
    internal static TimeSpan BucketWidth(TimeWindow window)
    {
        var perBucket = HistogramBuckets * TimeSpan.TicksPerSecond;
        return TimeSpan.FromSeconds(Math.Max(1, ((window.To - window.From).Ticks + perBucket - 1) / perBucket));
    }

    // Events per tick of a window: the rate the other window's buckets are held to.
    private static double Rate(long events, TimeWindow window) => (double)events / (window.To - window.From).Ticks;

    /// <summary>
    /// The parts of <paramref name="window"/> to sample: those of its <see cref="SampleSlices"/> equal slices that have
    /// events, then the <see cref="HotBuckets"/> of its <paramref name="buckets"/> with the most events over
    /// <paramref name="otherRate"/> (the other window's events per tick) times their length, so a burst is sampled
    /// wherever it falls in a slice.
    /// </summary>
    internal static IReadOnlyList<TimeWindow> SampleRanges(TimeWindow window, IReadOnlyList<Bucket> buckets, double otherRate)
    {
        var ticks = (window.To - window.From).Ticks;
        var slices = (int)Math.Min(SampleSlices, ticks);
        DateTimeOffset Boundary(int i) => i == slices ? window.To : window.From + TimeSpan.FromTicks((long)((Int128)ticks * i / slices));
        var withEvents = buckets.Where(b => b.Events > 0).ToList();
        return
        [
            .. Enumerable.Range(0, slices).Select(i => new TimeWindow(Boundary(i), Boundary(i + 1)))
                .Where(slice => withEvents.Any(b => b.Window.From < slice.To && b.Window.To > slice.From)),
            .. Hottest(withEvents, otherRate).Take(HotBuckets).Select(b => b.Window),
        ];
    }

    /// <summary>
    /// <paramref name="buckets"/> with events, the ones with the most events over <paramref name="otherRate"/> times
    /// their length first.
    /// </summary>
    private static IEnumerable<Bucket> Hottest(IEnumerable<Bucket> buckets, double otherRate) =>
        buckets.Where(b => b.Events > 0)
            .OrderByDescending(b => b.Events - (otherRate * (b.Window.To - b.Window.From).Ticks))
            .ThenBy(b => b.Window.From);

    /// <summary>
    /// The bucket to look into for a burst: the hottest (<see cref="Hottest"/>) when it has more events than its sample
    /// takes and is wider than its own buckets (<see cref="BucketWidth"/>); otherwise null.
    /// </summary>
    internal static Bucket? ZoomBucket(IReadOnlyList<Bucket> buckets, double otherRate, int perRange) =>
        Hottest(buckets, otherRate).Take(1).Where(b => b.Events > perRange && BucketWidth(b.Window) < b.Window.To - b.Window.From)
            .Select(b => (Bucket?)b).FirstOrDefault();

    /// <summary>
    /// A window's sample: up to <paramref name="parts"/>' per-range newest events of each of its ranges and, when it has
    /// a <see cref="SampleParts.Zoom"/> bucket, of that bucket's hottest bucket (its events counted in
    /// <see cref="HistogramBuckets"/> finer ones: a burst behind newer steady events in its bucket); each event once
    /// (the ranges overlap).
    /// </summary>
    private static async Task<IReadOnlyList<LogEvent>> SampleAsync(
        IEventQuery events, RateChangeGate.Analysis gate, Predicate? filter, SampleParts parts, DateTimeOffset now, CancellationToken cancellationToken)
    {
        Task<IReadOnlyList<LogEvent>> Search(TimeWindow range) => gate.RunAsync(
            () => events.SearchAsync(new EventSearch { Filter = filter, From = range.From, To = range.To, Limit = parts.PerRange, Now = now }, cancellationToken),
            cancellationToken);

        async Task<IReadOnlyList<LogEvent>> ZoomAsync(Bucket bucket)
        {
            var finer = await gate.RunAsync(() => HistogramAsync(events, filter, bucket.Window, now, cancellationToken), cancellationToken);
            return Hottest(finer, parts.OtherRate).Select(b => (Bucket?)b).FirstOrDefault() is { } hottest ? await Search(hottest.Window) : [];
        }

        var samples = await Task.WhenAll([.. parts.Ranges.Select(Search), .. parts.Zoom is { } zoom ? [ZoomAsync(zoom)] : Array.Empty<Task<IReadOnlyList<LogEvent>>>()]);
        return [.. samples.SelectMany(s => s).DistinctBy(e => e.Id)];
    }

    /// <summary>
    /// What to sample of <paramref name="Window"/>: <see cref="Ranges"/> (<see cref="SampleRanges"/>) and the
    /// <see cref="Zoom"/> bucket (<see cref="ZoomBucket"/>), <paramref name="PerRange"/> events of each.
    /// </summary>
    private sealed record SampleParts(TimeWindow Window, IReadOnlyList<Bucket> Buckets, double OtherRate, int PerRange)
    {
        public IReadOnlyList<TimeWindow> Ranges { get; } = SampleRanges(Window, Buckets, OtherRate);

        public Bucket? Zoom { get; } = ZoomBucket(Buckets, OtherRate, PerRange);
    }

    /// <summary>A time bucket of a window (cut to it) and its events.</summary>
    internal readonly record struct Bucket(TimeWindow Window, long Events);

    /// <summary>
    /// The properties to compare: <see cref="BuiltIns"/> (always: a sample can miss a change their queries find, and
    /// unchanged values aren't reported), then up to <see cref="MaxAttributes"/> attribute paths with a scalar value and
    /// <see cref="MaxResourceKeys"/> resource keys, the ones whose sampled values shifted most between
    /// <paramref name="spike"/> and <paramref name="baseline"/> first. Left out: attributes and keys none of whose values
    /// (nor whether they are there at all) changed share at all in the samples (the per-property query applies
    /// <see cref="MinChange"/>: a sample sees a small change a few times, if at all), and those with a different value
    /// on nearly every sampled event (<see cref="NearlyUniqueShare"/> of them, in at least <see cref="MinUniqueSample"/>;
    /// each event once: overlapping windows sample some events twice).
    /// </summary>
    internal static IReadOnlyList<Property> Candidates(IReadOnlyList<LogEvent> spike, IReadOnlyList<LogEvent> baseline)
    {
        var attributes = new Dictionary<string, Tally>(StringComparer.Ordinal);
        var resource = new Dictionary<string, Tally>(StringComparer.Ordinal);
        var inSpikeSample = spike.Select(e => e.Id).ToHashSet();
        foreach (var (sample, inSpike) in new[] { (spike, true), (baseline, false) })
        {
            foreach (var e in sample)
            {
                // An event in both windows (they overlap) counts in both samples, but its value doesn't repeat.
                var again = !inSpike && inSpikeSample.Contains(e.Id);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (key, value) in e.Attributes)
                {
                    Walk([key], value, inSpike, again, attributes, seen);
                }

                foreach (var (key, value) in e.Resource)
                {
                    if (!BuiltInResourceKeys.Contains(key))
                    {
                        Get(resource, key, [key]).Add(inSpike, again, value);
                    }
                }
            }
        }

        var sizes = (Spike: spike.Count, Baseline: baseline.Count);
        return
        [
            .. BuiltIns.Select(b => new BuiltInProperty(b, default)),
            .. Top(attributes.Values, MaxAttributes, sizes).Select(t => new AttributeProperty(t.Path, default)),
            .. Top(resource.Values, MaxResourceKeys, sizes).Select(t => new ResourceProperty(t.Path[0], default)),
        ];
    }

    private static void Walk(string[] path, JsonElement value, bool inSpike, bool again, Dictionary<string, Tally> attributes, HashSet<string> seen)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object when path.Length < PropertyCatalog.MaxDepth:
                foreach (var property in value.EnumerateObject())
                {
                    Walk([.. path, property.Name], property.Value, inSpike, again, attributes, seen);
                }

                break;
            case JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False:
                var id = string.Join('\0', path); // keys can't hold NUL
                if (seen.Add(id))
                {
                    Get(attributes, id, path).Add(inSpike, again, value.ValueKind == JsonValueKind.String ? "s" + value.GetString() : "j" + value.GetRawText());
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
        tallies.Where(t => !t.NearlyUnique)
            .Select(t => (Tally: t, Shift: t.Shift(sizes)))
            .Where(t => t.Shift.Change > 0)
            .OrderByDescending(t => t.Shift.Z)
            .ThenByDescending(t => t.Shift.Change)
            .ThenByDescending(t => t.Tally.Events)
            .ThenBy(t => string.Join('.', t.Tally.Path), StringComparer.Ordinal)
            .Take(count)
            .Select(t => t.Tally);

    // A property's sampled values: how many events of each window's sample had each, and how many events had it.
    private sealed class Tally(string[] path)
    {
        private readonly Dictionary<string, (int Spike, int Baseline)> _values = new(StringComparer.Ordinal);

        public string[] Path { get; } = path;

        /// <summary>Sampled events with the property, each once.</summary>
        public int Events { get; private set; }

        /// <summary>
        /// Whether at least <see cref="NearlyUniqueShare"/> of its events had a value no other had (request ids), in at
        /// least <see cref="MinUniqueSample"/> events.
        /// </summary>
        public bool NearlyUnique => Events >= MinUniqueSample && _values.Count >= NearlyUniqueShare * Events;

        /// <summary>Counts <paramref name="value"/> in a window's sample; <paramref name="again"/>: an event already counted in the other.</summary>
        public void Add(bool inSpike, bool again, string value)
        {
            Events += again ? 0 : 1;
            var (spike, baseline) = _values.GetValueOrDefault(value);
            _values[value] = inSpike ? (spike + 1, baseline) : (spike, baseline + 1);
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

    // A row's change in share: its spike events (column 1) over the spike's, less its baseline events (column 2) over the baseline's.
    private static double Change(object?[] row, long events, long baselineEvents) =>
        Share(Count(row[1]), events) - Share(Count(row[2]), baselineEvents);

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
        /// when <paramref name="labelled"/>) <c>group by</c> <paramref name="property"/>, the <paramref name="limit"/>
        /// groups whose share changed most first: by the square of the change, which orders as its size does; ties by
        /// events in the spike window, then by value, so every store keeps the same ones.
        /// </summary>
        public AggregateQuery PerValue(Property property, long events, long baselineEvents, int limit, bool labelled)
        {
            var spikeCount = $"sum(if {_inSpike} then 1 else 0)";
            var baselineCount = $"sum(if {_inBaseline} then 1 else 0)";
            var change = $"({spikeCount} / {Number(events)} - {baselineCount} / {Number(baselineEvents)})";
            var query = TqlParser.ParseAggregate(
                $"select {spikeCount}, {baselineCount}{(labelled ? ", first(@MessageTemplate)" : "")} order by {change} * {change} desc limit {limit.ToString(CultureInfo.InvariantCulture)}");
            var group = new PropertyGroup(property, default);
            return query with
            {
                GroupBy = [group],
                OrderBy = [.. query.OrderBy, new OrderKey(query.Aggregates[0], Descending: true, default), new OrderKey(group, Descending: false, default)],
            };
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
/// Rate change analyses running at once across requests, and the store queries each runs at a time: an analysis runs a
/// dozen or more, so a few at a time leaves the store to everything else. Analyses are admitted whole, so the ones
/// running finish rather than sharing their turns with every new one.
/// </summary>
public sealed class RateChangeGate : IDisposable
{
    /// <summary>Analyses at once.</summary>
    public const int Analyses = 2;

    /// <summary>Store queries at once per analysis.</summary>
    public const int QueriesPerAnalysis = 4;

    private readonly SemaphoreSlim _analyses = new(Analyses);

    /// <summary>
    /// A turn for an analysis once one is free, waiting at most <paramref name="wait"/> (<see cref="Timeout.InfiniteTimeSpan"/>:
    /// as long as it takes); null when none came free in time.
    /// </summary>
    public async Task<Analysis?> EnterAsync(TimeSpan wait, CancellationToken cancellationToken) =>
        await _analyses.WaitAsync(wait, cancellationToken) ? new Analysis(_analyses) : null;

    public void Dispose() => _analyses.Dispose();

    /// <summary>An admitted analysis: runs its store queries <see cref="QueriesPerAnalysis"/> at a time; disposing it ends its turn.</summary>
    public sealed class Analysis(SemaphoreSlim analyses) : IDisposable
    {
        private readonly SemaphoreSlim _queries = new(QueriesPerAnalysis);
        private int _disposed;

        /// <summary>Runs <paramref name="query"/> once one of this analysis' slots is free.</summary>
        public async Task<T> RunAsync<T>(Func<Task<T>> query, CancellationToken cancellationToken)
        {
            await _queries.WaitAsync(cancellationToken);
            try
            {
                return await query();
            }
            finally
            {
                _queries.Release();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _queries.Dispose();
                analyses.Release();
            }
        }
    }
}
