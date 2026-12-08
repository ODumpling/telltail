using System.Collections.Concurrent;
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
/// The sample is <see cref="SlicePerSample"/> events of each of <see cref="SampleSlices"/> equal slices of the window
/// and of its <see cref="HotBuckets"/> buckets that most outnumber the other window's rate (a burst, wherever it is),
/// each of those a minute or longer at its own part of the minute (<see cref="SampleRanges"/>), the others newest or
/// oldest first in turn, and, when the hottest of those holds more events than that, the
/// newest of the hottest of <see cref="HistogramBuckets"/> finer buckets in it (a burst behind newer steady events), and
/// the oldest of that finer bucket (or of the hottest bucket, when it is a second and can't be split) when it holds more
/// (a burst at the start of a busy second): per window, a histogram, at most 12 searches and one more histogram. The
/// properties compared are <see cref="BuiltIns"/>, always, then the attributes and resource keys whose sampled values
/// shifted most between the windows (by the largest two-proportion z-score of any value, or of the property being there
/// at all; a few places kept for ones with a value only one sample has), leaving out the ones whose sampled values
/// didn't shift at all and the ones whose values are each seen only in a short stretch of each sample, none repeating
/// (request ids). A change's significance allows for every property compared (that the windows have) and every value
/// of its own, the samples' estimate of those the per-property query didn't keep; a value only one window has that is
/// one of many coming and going in both windows, by its own counts (<see cref="Ordinary"/>), isn't significant. When
/// the windows overlap (a baseline holding the spike), both are judged against the baseline's events outside the spike
/// (<see cref="Judged"/>), each event counted once. At most
/// <see cref="RateChangeGate.Analyses"/> analyses run at once across requests, each at most
/// <see cref="RateChangeGate.QueriesPerAnalysis"/> store queries at a time.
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

    /// <summary>
    /// The smallest z-score (95% two-sided) of a significant change, when one value is compared: more values need more
    /// (<see cref="SignificantZ"/>).
    /// </summary>
    public const double Significant = 1.96;

    /// <summary>
    /// The fewest events a value has in one of the windows for its change to be significant: a few events swing a small
    /// window's share by more than the z-score allows for.
    /// </summary>
    public const int MinSignificantEvents = 5;

    /// <summary>
    /// Of <see cref="MaxAttributes"/>, how many go to attributes with a value only one window's sample has (a new or
    /// vanished value the sample saw once or twice, so its sampled shift is small) before others that shifted more.
    /// </summary>
    public const int OneWindowAttributes = 4;

    /// <summary>As <see cref="OneWindowAttributes"/>, of <see cref="MaxResourceKeys"/>.</summary>
    public const int OneWindowResourceKeys = 1;

    // The fewest events of one window's sample with the same value at which a property's values repeat (and at least
    // RepeatMultiple times its values' median there): one that repeats is compared however its other values look (a
    // client address most requests have their own of, but one client sends 1% of the spike). Properties sampled fewer
    // times are kept, as too few to tell.
    private const int RepeatEvents = 3;

    // How many times the median events per value of a property in one window's sample a value is on to repeat: a
    // request id on the 4 or 30 log lines of its request is on about as many as the others, a client sending 1% of the
    // spike several times as many as the others' one.
    private const int RepeatMultiple = 3;

    // The fewest values of a property seen on 2 or more events of the two windows' samples for one on an unbroken run of
    // consecutive events to be counted as confined (Tally.Run): a request's lines, among others before and after it; not
    // two or three hosts or error codes that each took over for a while (beside one-off values, which say nothing of it).
    private const int RunValues = 4;

    // The fewest values of a property in one window's sample for one only that window has to be one of many coming and
    // going there (Tally.Churns).
    private const int OrdinaryValues = 3;

    // Equal parts of each window that the per-property query counts each value's events in, to tell where a value only
    // one window has is (RateChangeEndpoints.Ordinary): the counts' own record, so a value the samples missed too.
    private const int SpanParts = 10;

    // The most adjacent parts (of SpanParts) a value's events are in for it to be confined to a short stretch of its
    // window: one spanning under ConfinedSpan of it always is (a session, a crash-looping pod); one spanning 0.3 or more
    // never is (a client sending all along).
    private const int ConfinedParts = 3;

    // The share of the time a property spans in a window's sample under which a value seen more than once there spans
    // (the median value) for its values to be confined: each to a short stretch, as a request id is to its request's
    // lines; a user or a status code is seen across the window. A property whose values are confined and don't repeat
    // is left out.
    private const double ConfinedSpan = 0.2;

    // A minute, the period of the parts of it that sample ranges are taken from (SampleRanges).
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    // The tail probability below which LowerTailQuantile's approximation holds.
    private const double LowTail = 0.02425;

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
    /// and <c>Query:MaxRows</c>), <c>truncated</c> when more changed (also an object or array value, which a filter
    /// can't name and isn't returned). Changes under <see cref="MinChange"/> are left out; significant ones
    /// (<see cref="IsSignificant"/>) come first, then the largest change; at most <see cref="ValuesShown"/> per property
    /// unless the limit leaves room. Windows include their start and exclude their end; they may overlap (each change is
    /// then judged against the baseline outside the spike: <see cref="Judged"/>) but not be the same.
    /// <c>Query:MaxRange</c> applies to the span from the earlier start to the later end.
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
        // Overlapping windows share the overlap's events (a baseline holding the spike): when it is only part of each, the
        // spike's histogram counts them too.
        var overlap = Overlap.Of(spike, baseline);
        var spikeHistogram = gate.RunAsync(() => HistogramAsync(events, filter, spike, overlap is { Partial: true } ? overlap.Window : null, now, cancellationToken), cancellationToken);
        var baselineHistogram = gate.RunAsync(() => HistogramAsync(events, filter, baseline, null, now, cancellationToken), cancellationToken);
        await Task.WhenAll(spikeHistogram, baselineHistogram);

        var spikeBuckets = (await spikeHistogram).Buckets;
        var baselineBuckets = (await baselineHistogram).Buckets;
        var total = spikeBuckets.Sum(b => b.Events);
        var totalBaseline = baselineBuckets.Sum(b => b.Events);
        // The windows' events a change is judged by: the outer window's less the overlap's (Judged).
        var judged = Judged.Of(overlap, total, totalBaseline, (await spikeHistogram).Within);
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

        var sampled = Candidates(await spikeSample, await baselineSample);
        var candidates = sampled.Properties;
        // The two windows' events (an event in both counted in each) and the share of them sampled: how many values the
        // samples missed.
        var windowEvents = total + totalBaseline;
        var fraction = Math.Min(1, (double)sampled.Events / windowEvents);
        var perProperty = limits.CapRows(ValuesPerProperty);
        var windows = new Windows(spike, baseline, overlap);
        var ranges = new[] { spike, baseline };
        var start = Min(spike.From, baseline.From);
        var end = Max(spike.To, baseline.To);
        var found = await Task.WhenAll(candidates.Select((property, i) => gate.RunAsync(async () =>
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
            // A kept value a filter can't name (an object or array) isn't returned: when it changed enough to report, more
            // changed than is shown.
            var unnamed = rows.Take(perProperty).Any(r =>
                r[0] is JsonElement { ValueKind: JsonValueKind.Object or JsonValueKind.Array } && Math.Abs(Change(r, total, totalBaseline)) >= MinChange);
            // The kept values were picked from all the property's values by how much they changed, so all of them count:
            // as many as the samples saw and the estimate of those they missed (Tally.Estimate).
            var compared = Math.Max(Math.Min(rows.Count, perProperty), sampled.Values[i].Estimate(fraction, windowEvents));
            var kept = rows.Take(perProperty)
                .Select(r => (Row: Row(property, r, total, totalBaseline, labelled), Parts: property is BuiltInProperty ? null : Parts(r), Judged: windows.JudgedOf(r)))
                .Where(r => r.Row is not null)
                .Select(r => new Counted(
                    r.Row! with { ZScore = ZScore(r.Judged.Events, judged.Events, r.Judged.BaselineEvents, judged.BaselineEvents) }, r.Parts, r.Judged))
                .ToList();
            return (
                Rows: kept.Where(r => Reported(r.Row)).ToList(),
                Kept: kept,
                Compared: compared,
                Present: rows.Count > 0,
                More: more || unnamed);
        }, cancellationToken)));

        // Significant against every value of the property, reported or not, and its share of the chance: the 5% is
        // shared equally among the properties compared that the windows have (one with no values, such as an
        // @Environment nothing sets, compares nothing), then among each one's values, so a property with many values
        // (a client address) needs a larger z-score for its own changes and not for others'. A value only one window
        // has that is ordinary for its property (Ordinary: one more session of the many that start and end in both
        // windows) isn't significant, however large its change. Both by the counts a change is judged by (Judged: with a
        // baseline holding the spike, its events outside the spike).
        var present = Math.Max(found.Count(f => f.Present), 1);
        var significant = found.Select((f, i) =>
        {
            var cut = SignificantZ(present * Math.Max(f.Compared, 1));
            return f.Rows.Select(r => r.Row with
            {
                Significant = IsSignificant(r.Judged.Events, r.Judged.BaselineEvents, r.Row.ZScore, cut) && !Ordinary(sampled.Values[i], r, f.Kept),
            });
        });

        // Changes are rounded, so ones equal but for floating-point error (1 - 1/3 and 2/3) tie.
        var ranked = significant.SelectMany(rows => rows)
            .OrderByDescending(r => r.Significant)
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
    /// Whether <paramref name="value"/>, of an attribute or resource key whose sampled values are <paramref name="tally"/>
    /// and whose kept values are <paramref name="kept"/>, is a value only one window has that is ordinary for it: one
    /// more of many values that each come and go in both windows, such as a session among sessions. So when the
    /// property churns in that window (<see cref="Tally.Churns"/>, from the samples) and isn't steady in the other
    /// (<see cref="Tally.Steady"/>: when a version or pods ran through the other window, their turnover is the change
    /// itself), and, from the value's own counts, whether the samples saw it or not: its events are in at most
    /// <see cref="ConfinedParts"/> adjacent parts of the window (<see cref="SpanParts"/>), and they are at most
    /// <see cref="RepeatMultiple"/> times as many as an ordinary value's (<see cref="OrdinaryEvents"/>). Not: a client
    /// sending all along, or a burst of requests from one client (or two at once, or several in turn) among clients that
    /// each send one; hotfix versions or crash-looping pods after a version or pods that ran through the other window; a
    /// new version beside one both windows have; a host that replaced another (seen across its window). Built-ins are
    /// compared whatever the samples show, so their values are never ordinary (they have no parts). So a bad hotfix
    /// logging up to <see cref="RepeatMultiple"/> times as much as its peers, among hotfixes coming and going in both
    /// windows, is ordinary (its errors show in <c>@Level</c>); a smaller multiple makes the jobs a runaway replaced, and
    /// sessions of heavy-tailed sizes, significant. Which window a value is only in, and its count there, are as its change
    /// is judged (<see cref="Counted.Judged"/>): against a baseline holding the spike, a job only the spike has is in the
    /// spike only, though the baseline's count includes it.
    /// </summary>
    private static bool Ordinary(Tally tally, Counted value, IReadOnlyList<Counted> kept) =>
        value.Window is { } window
        && Confined(value.Parts)
        && tally.Churns(window)
        && !tally.Steady(1 - window)
        && value.Count <= RepeatMultiple * OrdinaryEvents(tally, window, kept);

    /// <summary>
    /// About how many events an ordinary value only <paramref name="window"/> has is on: the most events of
    /// <paramref name="window"/>'s sample on one of the property's values that doesn't repeat there
    /// (<see cref="Tally.MostSampled"/>), or the median of the kept values only the other window has, confined
    /// (<see cref="Confined"/>), when more: the ones that came and went there, as large as the property's churn comes.
    /// Not the kept values only <paramref name="window"/> has: they are the ones that changed most there, so similar
    /// anomalies (two bots) would be each other's measure.
    /// </summary>
    private static double OrdinaryEvents(Tally tally, int window, IReadOnlyList<Counted> kept)
    {
        List<double> churn = [.. kept.Where(k => k.Window == 1 - window && Confined(k.Parts)).Select(k => (double)k.Count)];
        return Math.Max(tally.MostSampled(window), churn.Count > 0 ? Median(churn) : 0);
    }

    /// <summary>
    /// Whether events counted in <paramref name="parts"/> (<see cref="SpanParts"/> of a window) are in at most
    /// <see cref="ConfinedParts"/> adjacent ones; not when there are no parts (a built-in) or no events in them.
    /// </summary>
    private static bool Confined(long[]? parts)
    {
        if (parts is null)
        {
            return false;
        }

        var first = Array.FindIndex(parts, p => p > 0);
        var last = Array.FindLastIndex(parts, p => p > 0);
        return first >= 0 && last - first < ConfinedParts;
    }

    // A kept row's events in each of SpanParts parts of its window (the columns after the two windows' counts).
    private static long[] Parts(object?[] row) => [.. Enumerable.Range(3, SpanParts).Select(i => Count(row[i]))];

    /// <summary>
    /// A kept value of a property, for an attribute or resource key its events in each of <see cref="SpanParts"/>
    /// parts of its window (one only one window has; of both windows' parts when in both), and its events as its change
    /// is judged (<see cref="Judged"/>: with a baseline holding the spike, a value only the spike has is one the
    /// baseline has nowhere else).
    /// </summary>
    private sealed record Counted(RateChangeRowDto Row, long[]? Parts, Judged Judged)
    {
        /// <summary>The window (0: spike, 1: baseline) a value only one window has is in; null when in both.</summary>
        public int? Window => (Judged.Events == 0) == (Judged.BaselineEvents == 0) ? null : Judged.Events > 0 ? 0 : 1;

        /// <summary>Its events in its <see cref="Window"/>.</summary>
        public long Count => Window == 1 ? Judged.BaselineEvents : Judged.Events;
    }

    /// <summary>
    /// Where two windows overlap (<paramref name="Window"/>) and the one with time outside the other
    /// (<paramref name="Outer"/>: 1, the baseline, unless it lies inside the spike, then 0). They share the overlap's
    /// events, which a z-score would count as two independent samples: a value whose events are all in the spike would
    /// look as common in a baseline holding the spike as anywhere, so ordinary churn (a job, a session) would read as
    /// a significant rise. So a change is judged against the outer window's events outside the other (<see cref="Judged"/>).
    /// </summary>
    /// <remarks>
    /// <paramref name="Partial"/>: the overlap is only part of each window, so its events are counted on their own
    /// (a column of their own); otherwise it is the inner window, and its events are that window's.
    /// </remarks>
    private sealed record Overlap(TimeWindow Window, int Outer, bool Partial)
    {
        public static Overlap? Of(TimeWindow spike, TimeWindow baseline)
        {
            var from = Max(spike.From, baseline.From);
            var to = Min(spike.To, baseline.To);
            if (from >= to)
            {
                return null;
            }

            var window = new TimeWindow(from, to);
            return new(window, baseline.From < spike.From || baseline.To > spike.To ? 1 : 0, window != spike && window != baseline);
        }
    }

    /// <summary>
    /// Events in the spike and the baseline as a change is judged (its z-score, <see cref="IsSignificant"/> and
    /// <see cref="Ordinary"/>): when the windows overlap, the outer window's (<see cref="Overlap.Outer"/>) less those
    /// in the overlap, so each event counts once. Reported counts and shares are the windows' own.
    /// </summary>
    private readonly record struct Judged(long Events, long BaselineEvents)
    {
        /// <summary>
        /// <paramref name="events"/> and <paramref name="baselineEvents"/>, less those in the overlap from the outer
        /// window's (none below 0: events ingested between two counts): <paramref name="inPart"/> when it is
        /// <see cref="Overlap.Partial"/>, otherwise the inner window's.
        /// </summary>
        public static Judged Of(Overlap? overlap, long events, long baselineEvents, long inPart) => overlap switch
        {
            null => new(events, baselineEvents),
            { Outer: 1 } => new(events, Math.Max(baselineEvents - (overlap.Partial ? inPart : events), 0)),
            _ => new(Math.Max(events - baselineEvents, 0), baselineEvents),
        };
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }

    // An attribute's scalar value as a tally key: text, a number by its value (1 and 1.0 are one), or other JSON.
    private static string AttributeKey(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => "s" + value.GetString(),
        JsonValueKind.Number when value.TryGetDouble(out var number) => "n" + number.ToString("R", CultureInfo.InvariantCulture),
        _ => "j" + value.GetRawText(),
    };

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
    /// window; buckets without events aren't listed. With <paramref name="within"/> (a part of the window), also its
    /// events in that part, in the same query.
    /// </summary>
    private static async Task<Histogram> HistogramAsync(
        IEventQuery events, Predicate? filter, TimeWindow window, TimeWindow? within, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var width = BucketWidth(window);
        var query = within is { } part ? TqlParser.ParseAggregate($"select count(*), sum(if {Windows.In(part.From, part.To)} then 1 else 0)") : CountQuery;
        var result = await events.AggregateAsync(
            new EventAggregation
            {
                Query = query with { Where = filter, GroupBy = [new TimeBucket(width, default)] },
                From = window.From,
                To = window.To,
                Now = now,
                Limit = HistogramBuckets + 1,
            },
            cancellationToken);
        var rows = result.Rows.Where(r => r[0] is DateTimeOffset).ToList();
        return new Histogram(
            [
                .. rows.Select(r =>
                {
                    var start = (DateTimeOffset)r[0]!;
                    var to = DateTimeOffset.MaxValue - start < width ? window.To : Min(start + width, window.To);
                    return new Bucket(new TimeWindow(Max(start, window.From), to), Count(r[1]));
                }),
            ],
            within is null ? 0 : rows.Sum(r => Count(r[2])));
    }

    /// <summary>A window's buckets (<see cref="HistogramAsync"/>) and its events in a part of it, when asked.</summary>
    private sealed record Histogram(IReadOnlyList<Bucket> Buckets, long Within);

    /// <summary>The whole seconds (at least one) that split <paramref name="window"/> into at most <see cref="HistogramBuckets"/>.</summary>
    internal static TimeSpan BucketWidth(TimeWindow window)
    {
        var perBucket = HistogramBuckets * TimeSpan.TicksPerSecond;
        return TimeSpan.FromSeconds(Math.Max(1, ((window.To - window.From).Ticks + perBucket - 1) / perBucket));
    }

    // Events per tick of a window: the rate the other window's buckets are held to.
    private static double Rate(long events, TimeWindow window) => (double)events / (window.To - window.From).Ticks;

    /// <summary>
    /// The parts of <paramref name="window"/> to sample, and from which end: those of its <see cref="SampleSlices"/>
    /// equal slices that have events, then the <see cref="HotBuckets"/> of its <paramref name="buckets"/> with the most
    /// events over <paramref name="otherRate"/> (the other window's events per tick) times their length, so a burst is
    /// sampled wherever it falls in a slice. Of the K of them a minute or longer, the k-th is sampled at the k-th of K
    /// equal parts of the minute (<see cref="AtPartOfMinute"/>), so steady traffic is sampled across the minute: a value
    /// on the same second of every minute is sampled while a search's events span a part. Shorter ones newest and oldest
    /// first in turn, starting with the newest in each list (the hottest bucket's newest).
    /// </summary>
    internal static IReadOnlyList<SampleRange> SampleRanges(TimeWindow window, IReadOnlyList<Bucket> buckets, double otherRate)
    {
        var ticks = (window.To - window.From).Ticks;
        var slices = (int)Math.Min(SampleSlices, ticks);
        DateTimeOffset Boundary(int i) => i == slices ? window.To : window.From + TimeSpan.FromTicks((long)((Int128)ticks * i / slices));
        var withEvents = buckets.Where(b => b.Events > 0).ToList();
        TimeWindow[][] lists =
        [
            [
                .. Enumerable.Range(0, slices).Select(i => new TimeWindow(Boundary(i), Boundary(i + 1)))
                    .Where(slice => withEvents.Any(b => b.Window.From < slice.To && b.Window.To > slice.From)),
            ],
            [.. Hottest(withEvents, otherRate).Take(HotBuckets).Select(b => b.Window)],
        ];
        var minutes = lists.Sum(list => list.Count(range => range.To - range.From >= Minute));
        var part = 0;
        return
        [
            .. lists.SelectMany(list => list.Select((range, i) => range.To - range.From >= Minute
                ? AtPartOfMinute(range, part++, minutes)
                : new SampleRange(range, i % 2 == 0 ? EventOrder.NewestFirst : EventOrder.OldestFirst))),
        ];
    }

    /// <summary>
    /// Where to sample <paramref name="range"/> (a minute or longer) so its sample has the <paramref name="part"/>-th of
    /// <paramref name="parts"/> equal parts of the minute (from the first time it starts in the range): from there,
    /// oldest first, or, when less of the range is after its start than before its end, up to its end, newest first.
    /// </summary>
    private static SampleRange AtPartOfMinute(TimeWindow range, int part, int parts)
    {
        var length = Minute / parts;
        var into = range.From.UtcTicks % Minute.Ticks;
        var start = range.From + TimeSpan.FromTicks((((length * part).Ticks - into) % Minute.Ticks + Minute.Ticks) % Minute.Ticks);
        var end = Min(start + length, range.To);
        return range.To - start >= end - range.From
            ? new SampleRange(new TimeWindow(start, range.To), EventOrder.OldestFirst)
            : new SampleRange(new TimeWindow(range.From, end), EventOrder.NewestFirst);
    }

    /// <summary>A part of a window to sample, and from which end.</summary>
    internal readonly record struct SampleRange(TimeWindow Window, EventOrder Order);

    /// <summary>
    /// <paramref name="buckets"/> with events, the ones with the most events over <paramref name="otherRate"/> times
    /// their length first; ties in an order scrambled by their start (Fibonacci hashing), so among buckets as busy (steady
    /// traffic) the ones sampled aren't always the first of the window or, in a finer count, the first seconds of the
    /// minute.
    /// </summary>
    private static IEnumerable<Bucket> Hottest(IEnumerable<Bucket> buckets, double otherRate) =>
        buckets.Where(b => b.Events > 0)
            .OrderByDescending(b => b.Events - (otherRate * (b.Window.To - b.Window.From).Ticks))
            .ThenBy(b => unchecked((ulong)b.Window.From.UtcTicks * 0x9E3779B97F4A7C15UL))
            .ThenBy(b => b.Window.From);

    /// <summary>
    /// The bucket to look into for a burst: the hottest (<see cref="Hottest"/>) when it has more events than its sample
    /// takes; otherwise null. One that <see cref="Bucket.Splits"/> has its events counted again in finer buckets; one
    /// that can't (a second) has its oldest events sampled instead.
    /// </summary>
    internal static Bucket? ZoomBucket(IReadOnlyList<Bucket> buckets, double otherRate, int perRange) =>
        Hottest(buckets, otherRate).Take(1).Where(b => b.Events > perRange).Select(b => (Bucket?)b).FirstOrDefault();

    /// <summary>
    /// A window's sample: up to <paramref name="parts"/>' per-range events of each of its ranges (newest or oldest) and, when it has
    /// a <see cref="SampleParts.Zoom"/> bucket, of the hottest bucket in it (its events counted in
    /// <see cref="HistogramBuckets"/> finer ones: a burst behind newer steady events in its bucket); of that finer
    /// bucket when it holds more than a search takes, or of the zoom bucket itself when it can't be split, the oldest
    /// too (a burst at the start of a busy second). Each event once (the ranges overlap), and the time the searches covered.
    /// </summary>
    private static async Task<Sample> SampleAsync(
        IEventQuery events, RateChangeGate.Analysis gate, Predicate? filter, SampleParts parts, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var covered = new ConcurrentBag<(long From, long To)>();
        async Task<IReadOnlyList<LogEvent>> Search(TimeWindow range, EventOrder order)
        {
            var found = await gate.RunAsync(
                () => events.SearchAsync(
                    new EventSearch { Filter = filter, From = range.From, To = range.To, Limit = parts.PerRange, Order = order, Now = now }, cancellationToken),
                cancellationToken);
            // All of the range (its end excluded) when it had fewer events than a search takes; otherwise from the end it
            // was searched from to just before its last event found: events on that event's tick may have been cut.
            covered.Add(
                found.Count < parts.PerRange ? (range.From.UtcTicks, range.To.UtcTicks - 1)
                : order == EventOrder.OldestFirst ? (range.From.UtcTicks, found.Max(e => e.Timestamp.UtcTicks) - 1)
                : (found.Min(e => e.Timestamp.UtcTicks) + 1, range.To.UtcTicks - 1));
            return found;
        }

        // The newest events of a zoom bucket that can't be split (a second) are sampled already: it is the window's
        // hottest bucket, under a minute, so sampled newest first.
        async Task<IReadOnlyList<LogEvent>> ZoomAsync(Bucket bucket)
        {
            if (!bucket.Splits)
            {
                return await Search(bucket.Window, EventOrder.OldestFirst);
            }

            var finer = await gate.RunAsync(() => HistogramAsync(events, filter, bucket.Window, null, now, cancellationToken), cancellationToken);
            if (Hottest(finer.Buckets, parts.OtherRate).Select(b => (Bucket?)b).FirstOrDefault() is not { } hottest)
            {
                return [];
            }

            var newest = Search(hottest.Window, EventOrder.NewestFirst);
            var oldest = hottest.Events > parts.PerRange ? Search(hottest.Window, EventOrder.OldestFirst) : Task.FromResult<IReadOnlyList<LogEvent>>([]);
            return [.. await newest, .. await oldest];
        }

        var samples = await Task.WhenAll(
        [
            .. parts.Ranges.Select(range => Search(range.Window, range.Order)),
            .. parts.Zoom is { } zoom ? [ZoomAsync(zoom)] : Array.Empty<Task<IReadOnlyList<LogEvent>>>(),
        ]);
        return new Sample([.. samples.SelectMany(s => s).DistinctBy(e => e.Id)], new Coverage(covered), parts.Window);
    }

    /// <summary>
    /// What to sample of <paramref name="Window"/>: <see cref="Ranges"/> (<see cref="SampleRanges"/>) and the
    /// <see cref="Zoom"/> bucket (<see cref="ZoomBucket"/>), <paramref name="PerRange"/> events of each.
    /// </summary>
    private sealed record SampleParts(TimeWindow Window, IReadOnlyList<Bucket> Buckets, double OtherRate, int PerRange)
    {
        public IReadOnlyList<SampleRange> Ranges { get; } = SampleRanges(Window, Buckets, OtherRate);

        public Bucket? Zoom { get; } = ZoomBucket(Buckets, OtherRate, PerRange);
    }

    /// <summary>A time bucket of a window (cut to it) and its events.</summary>
    internal readonly record struct Bucket(TimeWindow Window, long Events)
    {
        /// <summary>Whether it is wider than the buckets its events would be counted in again (<see cref="BucketWidth"/>).</summary>
        public bool Splits => BucketWidth(Window) < Window.To - Window.From;
    }

    /// <summary>
    /// The properties to compare: <see cref="BuiltIns"/> (always: a sample can miss a change their queries find, and
    /// unchanged values aren't reported), then up to <see cref="MaxAttributes"/> attribute paths with a scalar value and
    /// <see cref="MaxResourceKeys"/> resource keys, the ones whose sampled values shifted most between
    /// <paramref name="spike"/> and <paramref name="baseline"/> first, but for <see cref="OneWindowAttributes"/> and
    /// <see cref="OneWindowResourceKeys"/> places kept for ones with a value only one sample has (a small change, which
    /// a sample sees once or twice, shifts less than noise in attributes that vary). Left out: attributes and keys none
    /// of whose values (nor whether they are there at all) changed share at all in the samples (the per-property query
    /// applies <see cref="MinChange"/>: a sample sees a small change a few times, if at all), and request ids: ones whose
    /// values are each confined to a short stretch of a sample and none of which repeats (<see cref="Tally.NearlyUnique"/>),
    /// once sampled <see cref="RepeatEvents"/> times (each event once: overlapping windows sample some events twice).
    /// With each property, its sampled values (<see cref="Tally.Estimate"/>).
    /// </summary>
    private static SampledProperties Candidates(Sample spike, Sample baseline)
    {
        Layout[] layouts = [Layout.Of(spike), Layout.Of(baseline)];
        var builtIns = BuiltIns.ToDictionary(b => b, b => new Tally([b.ToString()], layouts));
        var attributes = new Dictionary<string, Tally>(StringComparer.Ordinal);
        var resource = new Dictionary<string, Tally>(StringComparer.Ordinal);
        var inSpikeSample = spike.Events.Select(e => e.Id).ToHashSet();
        foreach (var (sample, inSpike) in new[] { (spike.Events, true), (baseline.Events, false) })
        {
            // Each event's place in its window's sample by time: a value's events next to each other there are a run.
            var rank = 0;
            foreach (var e in sample.OrderBy(e => e.Timestamp.UtcTicks).ThenBy(e => e.Id))
            {
                // An event in both windows (they overlap) counts in both samples, but once in the property's events.
                var again = !inSpike && inSpikeSample.Contains(e.Id);
                var at = new Place(e.Timestamp.UtcTicks, rank++);
                builtIns[BuiltIn.Level].Add(inSpike, again, e.Level, at);
                builtIns[BuiltIn.EventType].Add(inSpike, again, e.TemplateHash.ToString(CultureInfo.InvariantCulture), at);
                if (e.Service is { } service)
                {
                    builtIns[BuiltIn.Service].Add(inSpike, again, service, at);
                }

                if (e.Environment is { } environment)
                {
                    builtIns[BuiltIn.Environment].Add(inSpike, again, environment, at);
                }

                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (key, value) in e.Attributes)
                {
                    Walk([key], value, inSpike, again, at, attributes, seen, layouts);
                }

                foreach (var (key, value) in e.Resource)
                {
                    if (!BuiltInResourceKeys.Contains(key))
                    {
                        Get(resource, key, [key], layouts).Add(inSpike, again, value, at);
                    }
                }
            }
        }

        var sizes = (Spike: spike.Events.Count, Baseline: baseline.Events.Count);
        (Property, Tally)[] picked =
        [
            .. BuiltIns.Select(b => ((Property)new BuiltInProperty(b, default), builtIns[b])),
            .. Top(attributes.Values, MaxAttributes, OneWindowAttributes, sizes).Select(t => ((Property)new AttributeProperty(t.Path, default), t)),
            .. Top(resource.Values, MaxResourceKeys, OneWindowResourceKeys, sizes).Select(t => ((Property)new ResourceProperty(t.Path[0], default), t)),
        ];
        return new SampledProperties([.. picked.Select(p => p.Item1)], [.. picked.Select(p => p.Item2)], spike.Events.Count + baseline.Events.Count);
    }

    /// <summary>
    /// The properties to compare, each one's sampled values (in the same order), and the events sampled (an event in both
    /// windows' samples counted in each).
    /// </summary>
    private sealed record SampledProperties(IReadOnlyList<Property> Properties, IReadOnlyList<Tally> Values, int Events);

    private static void Walk(string[] path, JsonElement value, bool inSpike, bool again, Place at, Dictionary<string, Tally> attributes, HashSet<string> seen, Layout[] layouts)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object when path.Length < PropertyCatalog.MaxDepth:
                foreach (var property in value.EnumerateObject())
                {
                    Walk([.. path, property.Name], property.Value, inSpike, again, at, attributes, seen, layouts);
                }

                break;
            case JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False:
                var id = string.Join('\0', path); // keys can't hold NUL
                if (seen.Add(id))
                {
                    Get(attributes, id, path, layouts).Add(inSpike, again, AttributeKey(value), at);
                }

                break;
        }
    }

    private static Tally Get(Dictionary<string, Tally> tallies, string id, string[] path, Layout[] layouts)
    {
        if (!tallies.TryGetValue(id, out var tally))
        {
            tallies[id] = tally = new Tally(path, layouts);
        }

        return tally;
    }

    /// <summary>
    /// Up to <paramref name="count"/> of <paramref name="tallies"/> that shifted (and aren't nearly unique), most first,
    /// but for <paramref name="oneWindow"/> places for the ones that shifted most of those with a value only one
    /// window's sample has.
    /// </summary>
    private static IEnumerable<Tally> Top(IEnumerable<Tally> tallies, int count, int oneWindow, (int Spike, int Baseline) sizes)
    {
        var ranked = tallies.Where(t => !t.NearlyUnique)
            .Select(t => (Tally: t, Shift: t.Shift(sizes)))
            .Where(t => t.Shift.Change > 0)
            .OrderByDescending(t => t.Shift.Z)
            .ThenByDescending(t => t.Shift.Change)
            .ThenByDescending(t => t.Tally.Events)
            .ThenBy(t => string.Join('.', t.Tally.Path), StringComparer.Ordinal)
            .Select(t => t.Tally)
            .ToList();
        var picked = ranked.Take(count - oneWindow).Concat(ranked.Skip(count - oneWindow).Where(t => t.OneWindow).Take(oneWindow)).ToHashSet();
        // Any places left go to the next most shifted.
        picked.UnionWith(ranked.Where(t => !picked.Contains(t)).Take(count - picked.Count));
        return ranked.Where(picked.Contains);
    }

    /// <summary>A window's sampled events (each once), the time its searches covered (<see cref="Coverage"/>) and the window.</summary>
    private sealed record Sample(IReadOnlyList<LogEvent> Events, Coverage Covered, TimeWindow Window);

    /// <summary>
    /// A window's sample as the tallies see it: the time its searches covered, its events' times (UTC ticks) in order (an
    /// event's place in it is its rank) and the window.
    /// </summary>
    private sealed record Layout(Coverage Covered, long[] Times, TimeWindow Window)
    {
        /// <summary>The window's start (UTC ticks).</summary>
        public long From => Window.From.UtcTicks;

        /// <summary>The window's end (UTC ticks, excluded).</summary>
        public long To => Window.To.UtcTicks;

        public static Layout Of(Sample sample) => new(sample.Covered, [.. sample.Events.Select(e => e.Timestamp.UtcTicks).Order()], sample.Window);
    }

    /// <summary>
    /// The time a window's searches covered, each event in it sampled: a search's range when it returned fewer events
    /// than it takes, otherwise from the end of the range it was searched from to the tick before its last event found
    /// (others on that tick may have been cut). Spans (UTC ticks, both ends included) merged where they meet or overlap.
    /// </summary>
    private sealed class Coverage
    {
        private readonly List<(long From, long To)> _spans = [];

        public Coverage(IEnumerable<(long From, long To)> spans)
        {
            foreach (var span in spans.Where(s => s.From <= s.To).OrderBy(s => s.From))
            {
                if (_spans.Count > 0 && span.From <= _spans[^1].To + 1)
                {
                    _spans[^1] = (_spans[^1].From, Math.Max(_spans[^1].To, span.To));
                }
                else
                {
                    _spans.Add(span);
                }
            }
        }

        /// <summary>Whether every event after <paramref name="after"/> and before <paramref name="before"/> (UTC ticks) was sampled.</summary>
        public bool Between(long after, long before) =>
            after + 1 > before - 1 || _spans.Any(s => s.From <= after + 1 && before - 1 <= s.To);
    }

    // The first and last of some times (UTC ticks) or places, when there are any.
    private readonly record struct Stretch(long First, long Last, bool Any)
    {
        public long Length => Last - First;

        public Stretch With(long at) => Any ? new(Math.Min(First, at), Math.Max(Last, at), true) : new(at, at, true);
    }

    // When an event of a window's sample was (UTC ticks) and its place in the sample by time.
    private readonly record struct Place(long At, int Rank);

    // A property's sampled values: how many events of each window's sample had each (and of both, each event once) and
    // when, and how many events had it. Windows are indexed 0 (spike) and 1 (baseline); when they overlap, Outside is
    // the outer window's sampled events outside the other (Overlap.Outer).
    private sealed class Tally(string[] path, Layout[] layouts)
    {
        // The index of the outer window's sampled events outside the other, when the windows overlap.
        private const int Outside = 2;

        private readonly Dictionary<string, Seen> _values = new(StringComparer.Ordinal);

        // When the events of each window's sample with the property were (spike, baseline, Outside).
        private readonly Stretch[] _stretches = new Stretch[3];

        // When the windows overlap, the one with time outside the other (Overlap.Outer: the baseline unless it lies
        // inside the spike): its sample then holds the other's own events, so the other window is judged against its
        // sampled events outside the other (Steady, Spreads).
        private readonly int? _outer = Overlap.Of(layouts[0].Window, layouts[1].Window)?.Outer;

        // The median events of its values in each window's sample, once counted (RepeatsIn).
        private double[]? _medianCounts;

        // How many of its values each window's sample (and Outside) has, once counted (ValuesIn).
        private int[]? _valuesIn;

        // How many of its values are on 2 or more sampled events, once counted (ValuesTwice).
        private int? _valuesTwice;

        public string[] Path { get; } = path;

        /// <summary>Sampled events with the property, each once.</summary>
        public int Events { get; private set; }

        /// <summary>
        /// Whether it looks like a request id, its events at least <see cref="RepeatEvents"/>: its values confined
        /// (<see cref="Confined"/>), none repeating (<see cref="Repeats"/>) nor spread out (<see cref="Spreads"/>), and
        /// those seen more than once many or few of its events (<see cref="ManyRepeated"/>).
        /// </summary>
        public bool NearlyUnique => Events >= RepeatEvents && Confined() && !Repeats() && !Spreads() && ManyRepeated();

        /// <summary>Whether one of its values is in one window's sample and not the other's.</summary>
        public bool OneWindow => _values.Values.Any(v => (v.Counts[0] == 0) != (v.Counts[1] == 0));

        /// <summary>
        /// Counts <paramref name="value"/> at <paramref name="at"/> in a window's sample; <paramref name="again"/>: an
        /// event already counted in the other.
        /// </summary>
        public void Add(bool inSpike, bool again, string value, Place at)
        {
            var window = inSpike ? 0 : 1;
            var once = again ? 0 : 1;
            Events += once;
            _stretches[window] = _stretches[window].With(at.At);
            if (!_values.TryGetValue(value, out var seen))
            {
                _values[value] = seen = new Seen();
            }

            seen.Counts[window]++;
            seen.Stretches[window] = seen.Stretches[window].With(at.At);
            seen.Ranks[window] = seen.Ranks[window].With(at.Rank);
            seen.Once += once;
            if (window == _outer && (at.At < layouts[1 - window].From || at.At >= layouts[1 - window].To))
            {
                _stretches[Outside] = _stretches[Outside].With(at.At);
                seen.Counts[Outside]++;
                seen.Stretches[Outside] = seen.Stretches[Outside].With(at.At);
                seen.Ranks[Outside] = seen.Ranks[Outside].With(at.Rank);
            }
        }

        /// <summary>
        /// About how many values it has in windows of <paramref name="windowEvents"/> events that the samples were
        /// <paramref name="fraction"/> of: those the samples saw, and an estimate of those they missed from how many they
        /// saw once and twice (Chao and Lin's, for a sample drawn without replacement: none when the samples are the
        /// windows, about as many again as were seen once for each event not sampled per one sampled when none was seen
        /// twice). The samples are runs of up to 50 consecutive events, not drawn at random, so a value whose events are
        /// close together is seen more times than its share would be, and the values missed are underestimated. At most
        /// as many as could have <see cref="MinSignificantEvents"/> events in a window, as fewer can't be significant.
        /// </summary>
        public long Estimate(double fraction, long windowEvents)
        {
            var once = _values.Values.Count(v => v.Once == 1);
            var twice = _values.Values.Count(v => v.Once == 2);
            var below = (Events > 1 ? 2.0 * twice * Events / (Events - 1) : 0) + (fraction < 1 ? once * fraction / (1 - fraction) : double.PositiveInfinity);
            var missed = once > 0 && below > 0 ? (double)once * once / below : 0;
            return (long)Math.Min(_values.Count + missed, windowEvents / MinSignificantEvents);
        }

        /// <summary>
        /// The largest change in share of any value, or of the property not being there, between the samples, and the
        /// largest z-score (infinite when a sample is empty).
        /// </summary>
        public (double Change, double Z) Shift((int Spike, int Baseline) sizes)
        {
            var (change, z) = (0.0, 0.0);
            var absent = sizes;
            foreach (var seen in _values.Values)
            {
                var (spike, baseline) = (seen.Counts[0], seen.Counts[1]);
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

        /// <summary>
        /// Whether its values come and go in a window's sample, so a value only that window has can be one of many
        /// (<see cref="Ordinary"/>): that window's sample has <see cref="OrdinaryValues"/> or more of them, confined
        /// (<see cref="ConfinedIn"/>). A value seen across both windows among them (a stuck session, a health check's
        /// id) doesn't stop the others coming and going; whether a version or pods ran through the other window is
        /// <see cref="Steady"/>'s to say. The whole window's sample, also when it holds the other: how its values come
        /// and go there is the property's, and the part outside the other can be too small to tell.
        /// </summary>
        public bool Churns(int window) => ValuesIn(window) >= OrdinaryValues && ConfinedIn(window);

        /// <summary>
        /// The most events of a window's sample that one of its values that doesn't repeat there (<see cref="RepeatsIn"/>)
        /// is on; 0 when it has none.
        /// </summary>
        public int MostSampled(int window) =>
            _values.Values.Select(v => v.Counts[window]).Where(c => c > 0 && !RepeatsIn(window, c)).DefaultIfEmpty(0).Max();

        /// <summary>
        /// Whether its values are each seen in a short stretch of the time it is seen in, in each window's sample:
        /// <see cref="ConfinedIn"/> both.
        /// </summary>
        private bool Confined() => ConfinedIn(0) && ConfinedIn(1);

        /// <summary>
        /// Whether its values are each seen in a short stretch of the time it is seen in, in a window's sample: of its
        /// values on 2 or more events there, the median spans under <see cref="ConfinedSpan"/> of the time the property
        /// spans there (<see cref="Span"/>: a request id on its request's lines; a user or a status code is seen across
        /// it); so too when none is (every value differs). Each window on its own, so pods that each live a few minutes of
        /// the spike don't outnumber the ones that ran through the baseline.
        /// </summary>
        private bool ConfinedIn(int window)
        {
            List<double> spans = [.. _values.Values.Where(v => v.Counts[window] >= 2).Select(v => Span(v, window))];
            return spans.Count == 0 || Median(spans) < ConfinedSpan;
        }

        /// <summary>
        /// The share of the time the property spans in a window's sample that <paramref name="seen"/> spans there (1 when
        /// the property spans none); none when its events there are a run (<see cref="Run"/>). For <see cref="Outside"/>,
        /// the share of the outer window's time outside the other: when the other is most of it, the searches outside it
        /// can be a minute or two apart, and a 3-minute job would span most of the time they cover.
        /// </summary>
        private double Span(Seen seen, int window)
        {
            if (Run(seen, window))
            {
                return 0;
            }

            var whole = window == Outside ? OutsideTime() : _stretches[window].Length;
            return whole > 0 ? (double)Length(seen.Stretches[window], window) / whole : 1;
        }

        // The outer window's time outside the other (UTC ticks).
        private long OutsideTime()
        {
            var (outer, other) = (layouts[_outer!.Value], layouts[1 - _outer.Value]);
            return outer.To - outer.From - Math.Max(0, Math.Min(outer.To, other.To) - Math.Max(outer.From, other.From));
        }

        /// <summary>
        /// The time <paramref name="stretch"/> of a window's sample spans: for <see cref="Outside"/>, less the other
        /// window's time in it (outside events either side of it span the time between them, less the other's).
        /// </summary>
        private long Length(Stretch stretch, int window)
        {
            if (window != Outside || _outer is not { } outer)
            {
                return stretch.Length;
            }

            var other = layouts[1 - outer];
            return stretch.Length - Math.Max(0, Math.Min(stretch.Last, other.To) - Math.Max(stretch.First, other.From));
        }

        // The layout of a window's sample (Outside: the outer window's).
        private Layout LayoutOf(int window) => layouts[window == Outside ? _outer!.Value : window];

        /// <summary>
        /// Whether <paramref name="seen"/>'s events in a window's sample are a run: next to each other in the sample,
        /// between two events of other values (or the window's start or end) with every event from the one to the other
        /// sampled (<see cref="Coverage"/>), so the value is on an unbroken run of consecutive events and has no more
        /// there, as a request's lines are; while the sample has another of its values and the samples have
        /// <see cref="RunValues"/> on 2 or more events. A request's lines in a window too short for the time to tell (12
        /// lines 1.2 s apart span a fifth of a minute), not two or three error codes or hosts in turn (one-off values
        /// beside them don't count), nor error codes whose runs are longer than a search (no search has a whole run).
        /// </summary>
        private bool Run(Seen seen, int window)
        {
            if (ValuesTwice() < RunValues || ValuesIn(window) < 2 || seen.Ranks[window].Length + 1 != seen.Counts[window])
            {
                return false;
            }

            // Every event between the sampled ones either side (or the window's start, included, and end) was sampled.
            var layout = LayoutOf(window);
            var (first, last) = (seen.Ranks[window].First, seen.Ranks[window].Last);
            var before = first > 0 ? layout.Times[first - 1] : layout.From - 1;
            var after = last < layout.Times.Length - 1 ? layout.Times[last + 1] : layout.To;
            return layout.Covered.Between(before, after);
        }

        /// <summary>
        /// Whether its values seen on 2 or more sampled events are <see cref="RunValues"/> or more, or hold under half
        /// its sampled events (request ids, a few retried): not two or three error codes or hosts that each took over for
        /// a while, beside one-off values.
        /// </summary>
        private bool ManyRepeated() =>
            ValuesTwice() >= RunValues || 2 * _values.Values.Where(v => v.Once >= 2).Sum(v => v.Once) < Events;

        // How many of its values are on 2 or more sampled events, each once. Asked once the samples are counted.
        private int ValuesTwice() => _valuesTwice ??= _values.Values.Count(v => v.Once >= 2);

        // How many of its values a window's sample has. Asked once the samples are counted.
        private int ValuesIn(int window)
        {
            _valuesIn ??= [.. Enumerable.Range(0, 3).Select(w => _values.Values.Count(v => v.Counts[w] > 0))];
            return _valuesIn[window];
        }

        /// <summary>
        /// Whether one of its values, on at least <see cref="RepeatEvents"/> events of a window's sample, spans
        /// <see cref="ConfinedSpan"/> or more of the time the property spans there (<see cref="Span"/>, so not a run),
        /// and doesn't also spread across the other window's sample (<see cref="SpreadsIn"/>): a job running away for a
        /// stretch of the window among jobs that each run a few minutes, sampled about as often as they are, whether or
        /// not the other window has some of its run (a baseline that holds the spike, a spike dragged after it started,
        /// the same id run briefly before). A request's lines are each in a short stretch, or a run; a value spread
        /// across both samples (a health check's id, a fallback id, a request retried all along) says nothing of the
        /// others.
        /// </summary>
        private bool Spreads() => Enumerable.Range(0, 2).Any(w => _values.Values.Any(v =>
            v.Counts[w] >= RepeatEvents && Span(v, w) >= ConfinedSpan && !SpreadsIn(v, 1 - w)));

        /// <summary>
        /// Whether <paramref name="seen"/> spreads across a window's sample, the other's in <see cref="Spreads"/>: is on
        /// 2 or more events there, spanning <see cref="ConfinedSpan"/> or more of the time the property spans there. In
        /// a window that overlaps the other and has time outside it (<see cref="_outer"/>: a baseline holding the spike),
        /// only its events outside the other count, and the time the property spans there, less the other's
        /// (<see cref="Length"/>): the other's own events in it aren't its say (a runaway job a fifth or more of the whole
        /// range is still compared; a health check spreads outside the spike too).
        /// </summary>
        private bool SpreadsIn(Seen seen, int window)
        {
            if (window != _outer)
            {
                return seen.Counts[window] >= 2 && Span(seen, window) >= ConfinedSpan;
            }

            if (seen.Counts[Outside] < 2 || Run(seen, window))
            {
                return false;
            }

            var whole = Length(_stretches[Outside], Outside);
            return (whole > 0 ? (double)Length(seen.Stretches[Outside], Outside) / whole : 1) >= ConfinedSpan;
        }

        /// <summary>
        /// Whether its values were seen across a window's sample: one is on 2 or more of its events, and they aren't
        /// each in a short stretch of it (<see cref="ConfinedIn"/>), as a version or pods running throughout. For a
        /// window that holds the other (<see cref="_outer"/>), its sampled events outside the other, as its counts are
        /// judged (<see cref="Judged"/>): hotfixes in the spike don't make a version that ran through the rest of a
        /// whole-range baseline look like churn.
        /// </summary>
        public bool Steady(int window)
        {
            var view = window == _outer ? Outside : window;
            return _values.Values.Any(v => v.Counts[view] >= 2) && !ConfinedIn(view);
        }

        /// <summary>
        /// Whether one of its values repeats: is on at least <see cref="RepeatEvents"/> events of a window's sample and
        /// <see cref="RepeatMultiple"/> times the median of its values there (a client sending 1% of the spike among
        /// addresses each on one event; a stuck session among ones each on a request's few lines).
        /// </summary>
        private bool Repeats() => Enumerable.Range(0, 2).Any(w => _values.Values.Any(v => v.Counts[w] > 0 && RepeatsIn(w, v.Counts[w])));

        // Whether a value on count events of a window's sample repeats there (Repeats). Asked once the samples are counted.
        private bool RepeatsIn(int window, int count)
        {
            _medianCounts ??=
            [
                .. Enumerable.Range(0, 2).Select(w =>
                    _values.Values.Where(v => v.Counts[w] > 0).Select(v => (double)v.Counts[w]).ToList() is { Count: > 0 } counts ? Median(counts) : 0),
            ];
            return count >= Math.Max(RepeatEvents, RepeatMultiple * _medianCounts[window]);
        }

        // A value's events in each window's sample (spike, baseline, and the outer window's outside the other: Outside),
        // when they were and their places in the sample, and its events in both, each once.
        private sealed class Seen
        {
            public int[] Counts { get; } = new int[3];

            public Stretch[] Stretches { get; } = new Stretch[3];

            public Stretch[] Ranks { get; } = new Stretch[3];

            public int Once { get; set; }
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

    /// <summary>
    /// Whether a change of a value with <paramref name="events"/> and <paramref name="baselineEvents"/> and z-score
    /// <paramref name="z"/> is significant: one of its counts is at least <see cref="MinSignificantEvents"/>, and its
    /// z-score at least <paramref name="cut"/> either way (<see cref="SignificantZ"/>) or null (a window had no events:
    /// with nothing to compare against, every value on enough events is significant).
    /// </summary>
    internal static bool IsSignificant(long events, long baselineEvents, double? z, double cut) =>
        Math.Max(events, baselineEvents) >= MinSignificantEvents && (z is not { } score || Math.Abs(score) >= cut);

    /// <summary>
    /// The z-score a change needs when it is one of <paramref name="compared"/> (the properties compared times its
    /// property's values): the 5% chance of a change that large (two-sided) shared among them (Bonferroni), at least
    /// <see cref="Significant"/>. 1.96 for one, 2.81 for 10, 3.48 for 100.
    /// </summary>
    internal static double SignificantZ(long compared)
    {
        // Each tail of each value's share of 5%.
        var tail = 0.025 / Math.Max(compared, 1);
        return tail >= LowTail ? Significant : Math.Max(Significant, -LowerTailQuantile(tail));
    }

    // The standard normal quantile of p < LowTail (negative): Acklam's rational approximation of its lower tail,
    // relative error under 1.2e-9.
    private static double LowerTailQuantile(double p)
    {
        var q = Math.Sqrt(-2 * Math.Log(p));
        return (((((-7.784894002430293e-03 * q - 3.223964580411365e-01) * q - 2.400758277161838e+00) * q - 2.549671010422411e+00) * q + 4.374664141464968e+00) * q + 2.938163982698783e+00)
            / ((((7.784695709041462e-03 * q + 3.224671290700398e-01) * q + 2.445134137142996e+00) * q + 3.754408661907416e+00) * q + 1);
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
            baselineShare > 0 ? share / baselineShare : null, ZScore(count, events, baseline, baselineEvents), Significant: false);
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
    private sealed class Windows(TimeWindow spike, TimeWindow baseline, Overlap? overlap)
    {
        private readonly string _inSpike = In(spike.From, spike.To);
        private readonly string _inBaseline = In(baseline.From, baseline.To);

        // The events in the k-th of SpanParts equal parts of either window, for each k: a value only one window has is
        // counted in that window's parts. When they overlap, the outer window's parts count only its events outside the
        // other, so a value only one window has (Judged) is counted in that window's parts alone.
        private readonly string _parts = string.Concat(Enumerable.Range(0, SpanParts).Select(k =>
            $", sum(if ({In(Part(spike, k), Part(spike, k + 1))}{Outside(overlap, 0, baseline)}) or ({In(Part(baseline, k), Part(baseline, k + 1))}{Outside(overlap, 1, spike)}) then 1 else 0)"));

        // When the windows overlap partly (Overlap.Partial), the events in the overlap: the last column.
        private readonly string _overlap = overlap is { Partial: true } o ? $", sum(if {In(o.Window.From, o.Window.To)} then 1 else 0)" : "";

        /// <summary>
        /// <c>select</c> the events in the spike window, then in the baseline window (and <c>first(@MessageTemplate)</c>
        /// when <paramref name="labelled"/>; for an attribute or resource key, then its events in each of
        /// <see cref="SpanParts"/> parts of the windows; when they overlap partly, last, its events in the overlap)
        /// <c>group by</c> <paramref name="property"/>, the <paramref name="limit"/> groups whose share changed most
        /// first: by the square of the change, which orders as its size does; ties by events in the spike window, then
        /// by value, so every store keeps the same ones.
        /// </summary>
        public AggregateQuery PerValue(Property property, long events, long baselineEvents, int limit, bool labelled)
        {
            var spikeCount = $"sum(if {_inSpike} then 1 else 0)";
            var baselineCount = $"sum(if {_inBaseline} then 1 else 0)";
            var change = $"({spikeCount} / {Number(events)} - {baselineCount} / {Number(baselineEvents)})";
            var extra = labelled ? ", first(@MessageTemplate)" : property is BuiltInProperty ? "" : _parts;
            var query = TqlParser.ParseAggregate(
                $"select {spikeCount}, {baselineCount}{extra}{_overlap} order by {change} * {change} desc limit {limit.ToString(CultureInfo.InvariantCulture)}");
            var group = new PropertyGroup(property, default);
            return query with
            {
                GroupBy = [group],
                OrderBy = [.. query.OrderBy, new OrderKey(query.Aggregates[0], Descending: true, default), new OrderKey(group, Descending: false, default)],
            };
        }

        /// <summary>A row's events (<see cref="PerValue"/>) as its change is judged (<see cref="RateChangeEndpoints.Judged"/>).</summary>
        public Judged JudgedOf(object?[] row) => Judged.Of(overlap, Count(row[1]), Count(row[2]), overlap is { Partial: true } ? Count(row[^1]) : 0);

        // A window may have no events: dividing by 1 keeps its counts (all 0) at 0.
        private static string Number(long count) => Math.Max(count, 1).ToString(CultureInfo.InvariantCulture);

        // For the outer window (Overlap.Outer) when the windows overlap, the condition that leaves out the other's events.
        private static string Outside(Overlap? overlap, int window, TimeWindow other) => overlap?.Outer == window ? $" and not ({In(other.From, other.To)})" : "";

        /// <summary>A condition on <c>@Timestamp</c>: from <paramref name="from"/> (included) to <paramref name="to"/>.</summary>
        public static string In(DateTimeOffset from, DateTimeOffset to) => $"@Timestamp >= '{Text(from)}' and @Timestamp < '{Text(to)}'";

        // The start of the k-th of SpanParts equal parts of a window (its end for the last one's end).
        private static DateTimeOffset Part(TimeWindow window, int k) =>
            k == SpanParts ? window.To : window.From + TimeSpan.FromTicks((long)((Int128)(window.To - window.From).Ticks * k / SpanParts));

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
    /// minus baseline share), <paramref name="Ratio"/> (share over baseline share; null when it had no baseline events),
    /// <paramref name="ZScore"/> (the two-proportion z-score of the change; against a baseline that overlaps the spike,
    /// of the spike against the baseline's events outside it, each event counted once; null when a window, or the
    /// baseline outside the spike, had no events) and
    /// <paramref name="Significant"/> (<see cref="IsSignificant"/>, against <see cref="SignificantZ"/> of the properties
    /// compared times its property's values, compared and the ones they were picked from). <paramref name="Value"/> is text for a text built-in or resource key, a number for <c>@EventType</c>,
    /// and the JSON value for an attribute; <paramref name="Label"/> is an <c>@EventType</c>'s message template.
    /// </summary>
    public sealed record RateChangeRowDto(
        RateChangePropertyDto Property, object Value, string? Label, long Events, long BaselineEvents, double Share, double BaselineShare,
        double Change, double? Ratio, double? ZScore, bool Significant);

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
