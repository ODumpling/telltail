using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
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
/// one pass (reading only the two windows, <see cref="EventAggregation.Ranges"/>) and fetches the
/// <see cref="ValuesFetched"/> whose share changed most, of which <see cref="ValuesPerProperty"/> are kept, significant
/// ones first, and, for the attributes and resource keys whose sampled values come and go (sessions, jobs), a count of
/// their events and values in each window with events (<see cref="ReferenceAsync"/>). A value's
/// share is its events over the window's events. The sample is <see cref="SlicePerSample"/> events of each of
/// <see cref="SampleSlices"/> equal slices of the window and of its <see cref="HotBuckets"/> buckets that most outnumber
/// the other window's rate (a burst, wherever it is), each of those a minute or longer at its own part of the minute
/// (<see cref="SampleRanges"/>), the others newest or oldest first in turn, and, when the hottest of those holds more
/// events than that, the newest of the hottest of <see cref="HistogramBuckets"/> finer buckets in it (a burst behind
/// newer steady events), and the oldest of that finer bucket (or of the hottest bucket, when it is a second and can't be
/// split) when it holds more (a burst at the start of a busy second): per window, a histogram, at most 12 searches and
/// one more histogram. The properties compared are <see cref="BuiltIns"/>, always, then the attributes and resource keys
/// whose sampled values shifted most between the windows (by the largest two-proportion z-score of any value, or of the
/// property being there at all; a few places kept for ones with a value only one sample has), leaving out the ones whose
/// sampled values didn't shift at all and the ones whose values are each seen only in a short stretch of each sample,
/// none repeating (request ids). A change's significance allows for every property compared (with a value that could be
/// significant) and every value of its own that could be (<see cref="Eligible"/>), counted past those fetched too
/// (<see cref="FamilyAsync"/>); a value that is one of many coming and going in both windows, by its own counts
/// (<see cref="Ordinary"/>), isn't significant. When the windows
/// overlap (a baseline holding the spike), everything but the listed counts and shares is worked out on each window's
/// time outside the other (<see cref="Region"/>), so each event counts once. At most
/// <see cref="RateChangeGate.Analyses"/> analyses run at once across requests, each at most
/// <see cref="RateChangeGate.QueriesPerAnalysis"/> store queries at a time; a query that fails stops the others, and the
/// analysis ends only once they have.
/// </remarks>
public static class RateChangeEndpoints
{
    /// <summary>Default number of values returned.</summary>
    public const int DefaultLimit = 25;

    /// <summary>Most values returned.</summary>
    public const int MaxLimit = 100;

    /// <summary>
    /// Values kept per property: of the <see cref="ValuesFetched"/>, the significant ones first, then the ones whose share
    /// changed most.
    /// </summary>
    public const int ValuesPerProperty = 10;

    /// <summary>
    /// Values fetched per property, the ones whose share changed most, and judged before <see cref="ValuesPerProperty"/>
    /// are kept: ordinary turnover (jobs that came and went in both windows) changes as much as a value that ran away, and
    /// would otherwise take every place; it can change more, so a runaway is found behind up to this many ordinary
    /// values (jobs, sessions) in the same query, a few more rows of it. All of a property's values when it has no
    /// more, so the ones of them that could be significant (<see cref="Eligible"/>) are how many it compares
    /// (<see cref="IsSignificant"/>); when it has more, the store counts those (<see cref="FamilyAsync"/>).
    /// </summary>
    public const int ValuesFetched = 500;

    /// <summary>Values returned per property, unless fewer than the limit are returned otherwise.</summary>
    public const int ValuesShown = 3;

    /// <summary>Most attributes compared, besides the built-ins and resource keys.</summary>
    public const int MaxAttributes = 12;

    /// <summary>Most resource keys compared.</summary>
    public const int MaxResourceKeys = 4;

    /// <summary>
    /// Most time buckets (whole seconds wide) each window's events are counted in, to find where they are: fewer when
    /// <c>Query:MaxRows</c> can't hold their rows (<see cref="HistogramWidth(Region, int)"/>).
    /// </summary>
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
    /// The fewest events expected in each cell of a change's two-by-two table (the value or not, in each window) for its
    /// z-score to be trusted; with fewer, Fisher's exact test decides (<see cref="IsSignificant"/>).
    /// </summary>
    public const double MinExpectedEvents = 5;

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
    // spike several times as many as the others' one. Also how many times an ordinary value's events one only one window
    // has is on, at most, to be ordinary (Ordinary).
    private const int RepeatMultiple = 3;

    // The fewest values of a property seen on 2 or more events of the two windows' samples for one on an unbroken run of
    // consecutive events to be counted as confined (Tally.Run): a request's lines, among others before and after it; not
    // two or three hosts or error codes that each took over for a while (beside one-off values, which say nothing of it).
    private const int RunValues = 4;

    // The fewest values of a property in one window's sample for one only that window has to be one of many coming and
    // going there (Tally.Churns).
    private const int OrdinaryValues = 3;

    // Equal parts of each window's time (outside the other) that the per-property query counts each value's events in,
    // to tell where a value is (RateChangeEndpoints.Ordinary): the counts' own record, so a value the samples missed too.
    private const int SpanParts = 10;

    // The most adjacent parts (of SpanParts) a value's events are in for it to be confined to a short stretch of its
    // window: one spanning under ConfinedSpan of it always is (a session, a crash-looping pod); one spanning 0.3 or more
    // never is (a client sending all along). Also the most of the spike's time a short baseline is (Short).
    private const int ConfinedParts = 3;

    // The share of the time a property spans in a window's sample under which a value seen more than once there spans
    // (the median value) for its values to be confined: each to a short stretch, as a request id is to its request's
    // lines; a user or a status code is seen across the window. A property whose values are confined and don't repeat
    // is left out.
    private const double ConfinedSpan = 0.2;

    // As ConfinedSpan, for a short baseline (Short): it is shorter than a session or a pod lives, so whether a value
    // comes and goes there is whether it spans under half of it (pods that ran through it span all of it).
    private const double ShortConfinedSpan = 0.5;

    // How many times the largest of a property's other ordinary values a value cut where the windows meet is on, at
    // most, to be ordinary (Churn.Ordinary): it is one value carried across the edge, so about one of them.
    private const int EdgeCutMultiple = 2;

    // How many times the mean of a property's other values in a window a fetched value is on there to be left out of
    // the measure of an ordinary value (Churn.Outsized): a dominant value or a runaway, not the long end of ordinary
    // sizes. RepeatMultiple squared: a value RepeatMultiple times the others is still one an ordinary value can be.
    private const int OutsizedMultiple = RepeatMultiple * RepeatMultiple;

    // Of a property's fetched values (ValuesFetched, in the query's order: the largest change first), how many the
    // churn of the other window is measured from (Churn.OrdinaryEvents): the ones that changed most, so the larger of
    // the values that came and went there.
    private const int ChurnValues = 50;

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
        api.MapGet("/events/rate-change", Analyze).WithName("AnalyzeRateChange").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped);
        return api;
    }

    /// <summary>
    /// The property values whose share of the events matching <c>filter</c> and <c>signals</c> (as
    /// <c>GET /api/events</c> takes them) changed most from the baseline window (<c>baselineFrom</c> to
    /// <c>baselineTo</c>; default the window as long just before <c>from</c>) to the spike window (<c>from</c> to
    /// <c>to</c>, both required): at most <c>limit</c> (default <see cref="DefaultLimit"/>, max <see cref="MaxLimit"/>
    /// and <c>Query:MaxRows</c>), <c>truncated</c> when more changed, or may have (values past the fetched ones, when
    /// <c>Query:MaxRows</c> leaves no room for the one after them; also an object or array value, which a filter can't
    /// name and isn't returned). Changes under <see cref="MinChange"/> are left out; significant ones
    /// (<see cref="IsSignificant"/>) come first, then the largest change; at most <see cref="ValuesShown"/> per property
    /// unless the limit leaves room. Windows include their start and exclude their end; they may overlap (each change is
    /// then judged on the windows' time outside each other: <see cref="Region"/>) but not be the same.
    /// <c>Query:MaxRange</c> applies to the span from the earlier start to the later end.
    /// </summary>
    private static async Task<IResult> Analyze(
        IEventQuery events, DateTimeOffset? from, DateTimeOffset? to, DateTimeOffset? baselineFrom, DateTimeOffset? baselineTo,
        string? filter, string? signals, int? limit, SignalService signalService, RateChangeGate gate, RequestAccessScope access,
        IOptions<QueryLimitOptions> limits, TimeProvider time, HttpContext http, CancellationToken cancellationToken)
    {
        // From when the request's Query:Timeout started, before any wait for a Query:MaxConcurrent turn.
        var started = QueryLimits.Started(http);
        if (from is not { } fromAt || to is not { } toAt)
        {
            return Invalid("from", "Give the spike window's from and to.");
        }

        // In UTC from here: arithmetic on a time with an offset checks its local clock too, which can be out of range
        // where its UTC time isn't (01:00-05:00 on 1 January of year 1 less an hour).
        var (spikeFrom, spikeTo) = (fromAt.ToUniversalTime(), toAt.ToUniversalTime());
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

        var baseFrom = baselineFrom?.ToUniversalTime() ?? spikeFrom - length;
        var baseTo = baselineTo?.ToUniversalTime() ?? spikeFrom;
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
        var (combined, invalid) = await EventEndpoints.ResolveFilterAsync(filter, signals, start, end, signalService, limits.Value, time, access, cancellationToken);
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
                    limits.Value, analysis, time.GetUtcNow(), analysis.Token);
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
        // Each window's time outside the other (all of it, unless they overlap): what changes are judged on.
        var overlap = Overlap.Of(spike, baseline);
        Region[] regions = [Region.Of(spike, overlap, 0), Region.Of(baseline, overlap, 1)];
        var spikeHistogram = gate.RunAsync(() => HistogramAsync(events, filter, regions[0], limits.MaxRows, now, cancellationToken), cancellationToken);
        var baselineHistogram = gate.RunAsync(() => HistogramAsync(events, filter, regions[1], limits.MaxRows, now, cancellationToken), cancellationToken);
        // Overlapping only in part, the overlap is in neither region: its events are counted on their own, for the windows' totals.
        var overlapEvents = overlap is { Partial: true }
            ? gate.RunAsync(() => CountAsync(events, filter, overlap.Window, now, cancellationToken), cancellationToken)
            : Task.FromResult(0L);
        await gate.WhenAll(spikeHistogram, baselineHistogram, overlapEvents);

        var spikeBuckets = await spikeHistogram;
        var baselineBuckets = await baselineHistogram;
        var judged = new Judged(spikeBuckets.Sum(b => b.Events), baselineBuckets.Sum(b => b.Events));
        var inOverlap = overlap switch
        {
            null => 0,
            { Partial: true } => await overlapEvents,
            { Outer: 1 } => judged.Events,
            _ => judged.BaselineEvents,
        };
        var total = judged.Events + (regions[0].Hole is null ? 0 : inOverlap);
        var totalBaseline = judged.BaselineEvents + (regions[1].Hole is null ? 0 : inOverlap);
        if (total == 0 && totalBaseline == 0)
        {
            return TypedResults.Ok(new RateChangeDto(spike.From, spike.To, baseline.From, baseline.To, 0, 0, 0, [], false));
        }

        // Both windows' parts worked out before either is sampled, so nothing can throw while queries run.
        var perSlice = limits.CapRows(SlicePerSample);
        var spikeParts = new SampleParts(regions[0], spikeBuckets, Rate(judged.BaselineEvents, regions[1]), perSlice, limits.MaxRows);
        var baselineParts = new SampleParts(regions[1], baselineBuckets, Rate(judged.Events, regions[0]), perSlice, limits.MaxRows);
        var spikeSample = SampleAsync(events, gate, filter, spikeParts, now, cancellationToken);
        var baselineSample = SampleAsync(events, gate, filter, baselineParts, now, cancellationToken);
        await gate.WhenAll(spikeSample, baselineSample);

        var sampled = Candidates(await spikeSample, await baselineSample);
        var candidates = sampled.Properties;
        // The windows' events as judged: at most a fifth of them are values that could be significant.
        var windowEvents = judged.Events + judged.BaselineEvents;
        var perProperty = limits.CapRows(ValuesPerProperty);
        var fetched = limits.CapRows(ValuesFetched);
        // One row past the values fetched, whether a value past them changed enough to report, when Query:MaxRows leaves
        // room for it; otherwise only that there are more (and they may have). Either way the query has no limit of its
        // own, so the store reads one row past the rows it returns, as for any aggregate, and says when there are more
        // (AggregateResult.Truncated); a query limit of the rows returned would hide that (EventAggregation.RowsToRead).
        var sentinel = limits.CapRows(fetched + 1) > fetched;
        // Changes are judged on each window's time outside the other (Judged), none when a window's events are all in the
        // overlap: there is nothing outside it to judge by.
        var judgeable = overlap is null || ((judged.Events > 0 || total == 0) && (judged.BaselineEvents > 0 || totalBaseline == 0));
        // Overlapping, a value is listed by its change as judged too (a significant one, however little its listed
        // shares moved), so the values fetched are the ones whose change was largest either way.
        Judged? ranking = overlap is not null && judgeable ? judged : null;
        var windows = new Windows(spike, baseline, regions);
        var ranges = new[] { spike, baseline };
        var start = Min(spike.From, baseline.From);
        var end = Max(spike.To, baseline.To);
        // Short windows' shapes, for the sample's churn; only a property whose values come and go in a window can have
        // ordinary values (Churn), so only those need the reference counts, and only of regions with events.
        var shapes = new Shapes(regions);
        var churning = candidates.Where((p, i) => p is not BuiltInProperty && Enumerable.Range(0, 2).Any(w => sampled.Values[i].Churns(w, shapes.Short(w)))).ToList();
        var reference = ReferenceAsync(events, gate, filter, regions, [judged.Events > 0, judged.BaselineEvents > 0], churning, now, cancellationToken);
        var perValue = Task.WhenAll(candidates.Select((property, i) => gate.RunAsync(async () =>
        {
            var labelled = property is BuiltInProperty { Field: BuiltIn.EventType };
            var result = await events.AggregateAsync(
                new EventAggregation
                {
                    Query = windows.PerValue(property, total, totalBaseline, ranking, labelled) with
                    {
                        Where = And(filter, new HasPredicate(property, default)),
                    },
                    From = start,
                    To = end,
                    Ranges = ranges,
                    Now = now,
                    Limit = sentinel ? fetched + 1 : fetched,
                },
                cancellationToken);
            // More values than fetched: the row past them, or the store's word when there's no room for it.
            return (result.Rows, More: result.Rows.Count > fetched || result.Truncated);
        }, cancellationToken)));
        // Both awaited before either is read: a query that fails cancels the others (RateChangeGate.Analysis), and
        // none may run once the analysis ends.
        await gate.WhenAll(perValue, reference);
        var found = await perValue;
        var references = await reference;

        var properties = found.Select((result, i) =>
        {
            var property = candidates[i];
            var labelled = property is BuiltInProperty { Field: BuiltIn.EventType };
            var counted = result.Rows.Take(fetched)
                .Select(r => (Row: Row(property, r, total, totalBaseline, labelled ? windows.LabelColumn : null), Parts: property is BuiltInProperty ? null : windows.PartsOf(r), Judged: windows.JudgedOf(r)))
                .Where(r => r.Row is not null)
                .Select(r => new Counted(r.Row! with { ZScore = judgeable ? ZScore(r.Judged.Events, judged.Events, r.Judged.BaselineEvents, judged.BaselineEvents) : null }, r.Parts, r.Judged))
                .ToList();
            if (ranking is not null)
            {
                // Fetched by the larger of the two changes; in the order of the listed change from here, as without an
                // overlap (ties on it and on spike events as the query had them: by that larger change, then value); rounded
                // as the ranking is, so a change and its opposite tie.
                counted = [.. counted.OrderByDescending(c => Math.Round(Math.Abs(c.Row.Change), 9)).ThenByDescending(c => c.Row.Events)];
            }

            return (Property: property, Rows: result.Rows, result.More, Counted: counted, Reference: references.GetValueOrDefault(property));
        }).ToList();

        // How many of each property's values could be significant (each a test the 5% is shared among): those on
        // MinSignificantEvents or more in the windows' regions together (Eligible). Counted from the rows when all its
        // values were fetched; when it has more, by the store the same way (FamilyAsync: a query more, only for such
        // properties), so the count doesn't jump when a property passes the values fetched. At most as many as the
        // windows' events allow MinSignificantEvents each.
        var most = windowEvents / MinSignificantEvents;
        // The values fetched that could be significant: all of them for a property with no more values, and the fewest it
        // can have otherwise. Such a property's count is needed only when one of its changes could be significant and
        // listed at that fewest (and the fewest properties compared that gives: Listed and SignificantAmong, as the
        // response judges it), or when none of those fetched could be, so that whether it is compared at all is known.
        // Otherwise its count only raises its own cut, where none of its listed changes is significant anyway, and it is
        // compared either way, so no other property's cut moves: the response is the same without the query, and a
        // property of many values none of which changed much (or none of which can be significant: ordinary, or judged
        // the other way) costs none more. Nor is any count needed unless both windows have events as judged: with one
        // empty, no change has a z-score, so whether one is significant doesn't depend on how many values are compared
        // (IsSignificant), and with none judgeable, none is.
        var fewest = properties.Select(p => Math.Min(p.Rows.Take(fetched).Count(r => Eligible(windows.JudgedOf(r))), most)).ToList();
        var fewestPresent = Math.Max(fewest.Count(c => c > 0), 1);
        var churns = properties.Select((p, i) => new Churn(sampled.Values[i], p.Counted, p.Reference, shapes)).ToList();
        var counts = judgeable && judged.Events > 0 && judged.BaselineEvents > 0;
        var crowded = properties.Where((p, i) => counts && p.More
                && (fewest[i] == 0 || p.Counted.Any(r => Listed(r) && SignificantAmong(r, churns[i], fewestPresent * fewest[i]))))
            .Select(p => p.Property).ToList();
        var family = await FamilyAsync(events, gate, filter, regions, crowded, limits.CapRows(EventAggregation.MaxLimit), now, cancellationToken);
        var compared = properties.Select((p, i) => crowded.Contains(p.Property) ? Math.Min(family.GetValueOrDefault(p.Property), most) : fewest[i]).ToList();

        // Significant against every value of the property that could be, reported or not, and its share of the chance:
        // the 5% is shared equally among the properties compared with such values (one with none, such as an
        // @Environment nothing sets, or one whose values are all in the overlap, compares nothing), then among each
        // one's values, so a property with many values (a client address) needs a larger z-score for its own changes and
        // not for others'. A value that is ordinary for its property (Ordinary: one more session of the many that start
        // and end in both windows) isn't significant, however large its change; nor one whose change as judged is the
        // other way from its listed change (windows overlapping in part). All by the counts of each window's time
        // outside the other (Judged).
        var present = Math.Max(compared.Count(c => c > 0), 1);
        var perPropertyRows = properties.Select((p, i) =>
        {
            var (rows, counted) = (p.Rows, p.Counted);
            var tests = present * Math.Max(compared[i], 1);
            var reported = counted
                .Where(Listed)
                .Select(r => r.Row with { Significant = SignificantAmong(r, churns[i], tests) })
                .Where(r => r.Significant || Reportable(r.Events, r.BaselineEvents, total, totalBaseline))
                .ToList();
            // Kept: the significant ones first, then in the order of the listed change (ties by spike events, then as
            // the query ordered them, which every store does alike: by value, or, when the windows overlap, by the larger
            // of the listed and judged change first).
            var kept = reported.Where(r => r.Significant).Concat(reported.Where(r => !r.Significant)).Take(perProperty).ToList();
            // A value past the fetched ones that changed enough either way it is listed by (the one after them; without
            // room for it, any): its listed change, or, overlapping, its change as judged, half a point or more, whether
            // or not significant (a judged one is listed only when it is, which isn't checked: truncated says more changed,
            // or may have); or one a filter can't name (an object or array) that did: more changed than is shown.
            var more = reported.Count > kept.Count
                || (p.More && (!sentinel || Reportable(rows[fetched], total, totalBaseline) || JudgedReportable(windows.JudgedOf(rows[fetched]))))
                || rows.Take(fetched).Any(r => r[0] is JsonElement { ValueKind: JsonValueKind.Object or JsonValueKind.Array } && Reportable(r, total, totalBaseline));
            return (Rows: kept, More: more);
        }).ToList();

        // Changes are rounded, so ones equal but for floating-point error (1 - 1/3 and 2/3) tie.
        var ranked = perPropertyRows.SelectMany(p => p.Rows)
            .OrderByDescending(r => r.Significant)
            .ThenByDescending(r => Math.Round(Math.Abs(r.Change), 9))
            .ThenByDescending(r => r.Events)
            .ThenBy(r => r.Property.Name, StringComparer.Ordinal)
            .ThenBy(r => JsonSerializer.Serialize(r.Value), StringComparer.Ordinal)
            .ToList();
        var shown = Shown(ranked, count);
        return TypedResults.Ok(new RateChangeDto(
            spike.From, spike.To, baseline.From, baseline.To, total, totalBaseline, candidates.Count, shown,
            ranked.Count > shown.Count || perPropertyRows.Any(p => p.More)));

        // Whether a value's change as judged is half a point or more, so it can be listed when significant: only when
        // the windows overlap (otherwise it is the listed change) and can be judged.
        bool JudgedReportable(Judged value) => ranking is { } totals && Reportable(value.Events, value.BaselineEvents, totals.Events, totals.BaselineEvents);

        // Whether a value can be listed: its listed change is half a point or more, or, when the windows overlap, its
        // change as judged is, and then only when significant (SignificantAmong; errors from 2% to 4% for most of a
        // range, against the whole range, however little the listed shares moved). One that may be chance is listed
        // only by its listed change (each of many crash-looping pods in a long spike, judged against a few minutes
        // outside it, says nothing listed as may be chance).
        bool Listed(Counted value) =>
            Reportable(value.Row.Events, value.Row.BaselineEvents, total, totalBaseline) || JudgedReportable(value.Judged);

        // Whether a value's change is significant when its property's values compared make `tests` in all: by the
        // judged counts, the same way as judged as listed, and not ordinary for its property (Churn).
        bool SignificantAmong(Counted value, Churn churn, long tests) =>
            judgeable
            && IsSignificant(value.Judged.Events, judged.Events, value.Judged.BaselineEvents, judged.BaselineEvents, value.Row.ZScore, tests)
            && (value.Row.ZScore is not { } z || Math.Sign(z) == Math.Sign(value.Row.Change))
            && !churn.Ordinary(value);
    }

    /// <summary>
    /// Whether a value on <paramref name="value"/>'s events in the windows' regions could be significant: on
    /// <see cref="MinSignificantEvents"/> or more of them together, so some split of them between the windows could
    /// (every value whose total could reach the 5-event floor). By its total, not how it split: a value on 3 events in
    /// each window is one of the tests its property's changes are among, as 6 and 0 would have been; one on 4 events in
    /// all can't be.
    /// </summary>
    private static bool Eligible(Judged value) => value.Events + value.BaselineEvents >= MinSignificantEvents;

    // Values on MinSignificantEvents or more (Eligible), one row each; group by and filter are set per property.
    private static readonly AggregateQuery EligibleQuery =
        TqlParser.ParseAggregate($"select count(*) having count(*) >= {MinSignificantEvents.ToString(CultureInfo.InvariantCulture)}");

    /// <summary>
    /// For each of <paramref name="properties"/> (ones with more values than the per-value query fetches), how many of
    /// its values could be significant (<see cref="Eligible"/>: on <see cref="MinSignificantEvents"/> in the two
    /// windows' regions together, <see cref="Region"/>, not the overlap's, which have no judged change), as for a
    /// property whose values were all fetched: a query per property grouped by it, the groups kept by <c>having</c>, at
    /// most <paramref name="rows"/> (<c>Query:MaxRows</c>) read. Past those, at most its distinct values there, of which
    /// at most (its events there − distinct) / 4 could be (each has an event, and each that could 4 more): one query more
    /// for up to 8 such properties (<see cref="DistinctAsync"/>). Only after the per-value queries, and only for a
    /// property that had more values than it fetched and whose count can change the response (never when a window has
    /// no events as judged), so most analyses don't
    /// run it; each reads both regions once more, as each property's query did.
    /// </summary>
    private static async Task<Dictionary<Property, long>> FamilyAsync(
        IEventQuery events, RateChangeGate.Analysis gate, Predicate? filter, Region[] regions, IReadOnlyList<Property> properties,
        int rows, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var pieces = regions.SelectMany(r => r.Pieces).Where(p => p.From < p.To).ToList();
        if (properties.Count == 0 || pieces.Count == 0)
        {
            return [];
        }

        var eligible = properties.Select(property => gate.RunAsync(
            async () =>
            {
                var result = await events.AggregateAsync(
                    new EventAggregation
                    {
                        Query = EligibleQuery with { Where = And(filter, new HasPredicate(property, default)), GroupBy = [new PropertyGroup(property, default)] },
                        From = pieces.Min(p => p.From),
                        To = pieces.Max(p => p.To),
                        Ranges = pieces,
                        Now = now,
                        Limit = rows,
                    },
                    cancellationToken);
                return result.Truncated ? (long?)null : result.Rows.Count;
            },
            cancellationToken)).ToArray();
        await gate.WhenAll(eligible);
        var family = new Dictionary<Property, long>();
        var past = new List<Property>();
        for (var i = 0; i < properties.Count; i++)
        {
            if (await eligible[i] is { } count)
            {
                family[properties[i]] = count;
            }
            else
            {
                past.Add(properties[i]);
            }
        }

        foreach (var (property, (distinct, own)) in await DistinctAsync(events, gate, filter, pieces, past, now, cancellationToken))
        {
            family[property] = Math.Max(rows + 1L, Math.Min(distinct, (own - distinct) / (MinSignificantEvents - 1)));
        }

        return family;
    }

    /// <summary>
    /// For each of <paramref name="properties"/>, its distinct values in <paramref name="pieces"/> and the events it is
    /// on there: one query for up to half <see cref="TqlParser.MaxAggregates"/> properties (two aggregates each).
    /// </summary>
    private static async Task<Dictionary<Property, (long Distinct, long Events)>> DistinctAsync(
        IEventQuery events, RateChangeGate.Analysis gate, Predicate? filter, IReadOnlyList<TimeWindow> pieces, IReadOnlyList<Property> properties,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (properties.Count == 0)
        {
            return [];
        }

        var chunks = properties.Chunk(TqlParser.MaxAggregates / 2).ToList();
        var counts = chunks.Select(chunk => gate.RunAsync(
            async () =>
            {
                var result = await events.AggregateAsync(
                    new EventAggregation
                    {
                        Query = new AggregateQuery(
                            [.. chunk.SelectMany(p => new[] { new Aggregate(AggregateFunction.CountDistinct, p, null, default), new Aggregate(AggregateFunction.Count, p, null, default) })],
                            filter, [], default),
                        From = pieces.Min(p => p.From),
                        To = pieces.Max(p => p.To),
                        Ranges = pieces,
                        Now = now,
                        Limit = 1,
                    },
                    cancellationToken);
                return result.Rows.Count > 0 ? result.Rows[0] : [];
            },
            cancellationToken)).ToArray();
        await gate.WhenAll(counts);
        var distinct = new Dictionary<Property, (long Distinct, long Events)>();
        for (var c = 0; c < chunks.Count; c++)
        {
            var row = await counts[c];
            for (var i = 0; i < chunks[c].Length; i++)
            {
                distinct[chunks[c][i]] = row.Length > (2 * i) + 1 ? (Count(row[2 * i]), Count(row[(2 * i) + 1])) : (0, 0);
            }
        }

        return distinct;
    }

    /// <summary>
    /// Whether the change of a value on <paramref name="events"/> of <paramref name="total"/> and
    /// <paramref name="baselineEvents"/> of <paramref name="totalBaseline"/> is large enough to report: at least
    /// <see cref="MinChange"/>, worked out exactly (in windows of 200 events, from 2 to 3 is as much as from 198 to 197,
    /// though not in floating point). Shares are at most 1 (<see cref="Share"/>).
    /// </summary>
    private static bool Reportable(long events, long baselineEvents, long total, long totalBaseline)
    {
        var (spikeTotal, baselineTotal) = (Math.Max(total, 1), Math.Max(totalBaseline, 1));
        var (a, b) = (Math.Clamp(events, 0, spikeTotal), Math.Clamp(baselineEvents, 0, baselineTotal));
        var difference = Int128.Abs(((Int128)a * baselineTotal) - ((Int128)b * spikeTotal));
        return difference * (Int128)Math.Round(1 / MinChange) >= (Int128)spikeTotal * baselineTotal;
    }

    // Reportable, of a per-value row (columns 1 and 2: its events in each window).
    private static bool Reportable(object?[] row, long total, long totalBaseline) => Reportable(Count(row[1]), Count(row[2]), total, totalBaseline);

    /// <summary>
    /// Whether values of one attribute or resource key (its sampled values, <see cref="Tally"/>; its fetched values,
    /// <paramref name="Kept"/>; its events and values in each window, <paramref name="Reference"/>) are ordinary for it:
    /// one more of many values that each come and go in both windows, such as a session among sessions.
    /// </summary>
    private sealed record Churn(Tally Tally, IReadOnlyList<Counted> Kept, Reference? Reference, Shapes Shapes)
    {
        /// <summary>
        /// Whether <paramref name="value"/> is ordinary. A value only one window has (as judged, <see cref="Counted.Window"/>)
        /// is when the property comes and goes in that window (<see cref="Tally.Churns"/>, from the samples, so it isn't
        /// steady there either: pods that ran through a baseline outside the spike aren't one of many) and isn't steady in
        /// the other (<see cref="Tally.Steady"/>: when a version or pods ran through the other window, their turnover is
        /// the change itself), and, from the value's own counts, whether the samples saw it or not: its events are in at
        /// most <see cref="ConfinedParts"/> adjacent parts of the window (<see cref="SpanParts"/>; of a short baseline,
        /// under half of it: <see cref="Shapes.Confined"/>), and they are at most <see cref="RepeatMultiple"/> times as many
        /// as an ordinary value's (<see cref="OrdinaryEvents"/>). A value in both is when it is cut by where the windows meet
        /// (<see cref="Shapes.EdgeCut"/>: a job running across the spike's start, or a session across the edge of a short
        /// baseline, the time outside a spike dragged across most of the range): confined in each, the property coming and
        /// going in one (a baseline of two 2-minute slivers has too few values to tell), its events at most
        /// <see cref="RepeatMultiple"/> times an ordinary value's of either window. Not: a client sending all along, or a
        /// burst of requests from one client (or two at once, or several in turn) among clients that each send one;
        /// hotfix versions or crash-looping pods after a version or pods that ran through the other window; a new version
        /// beside one both windows have; a host that replaced another (seen across its window). Built-ins are compared
        /// whatever the samples show, so their values are never ordinary (they have no parts). So a bad hotfix logging up
        /// to <see cref="RepeatMultiple"/> times as much as its peers, among hotfixes coming and going in both windows, is
        /// ordinary (its errors show in <c>@Level</c>); a smaller multiple makes the jobs a runaway replaced, and sessions
        /// of heavy-tailed sizes, significant.
        /// </summary>
        public bool Ordinary(Counted value)
        {
            if (value.Parts is not { } parts)
            {
                return false;
            }

            if (value.Window is { } window)
            {
                return Shapes.Confined(parts[window], window)
                    && Tally.Churns(window, Shapes.Short(window))
                    && !Tally.Steady(1 - window, Shapes.Short(1 - window))
                    && value.Count <= RepeatMultiple * OrdinaryEvents(window, value);
            }

            // Cut where the windows meet: one ordinary value carried on, so the property comes and goes on both sides
            // (neither steady: a bad deploy replacing a version that ran through the baseline is the change itself), and
            // its events on both sides together are no more than an ordinary value's, nor more than EdgeCutMultiple times
            // the largest of the property's ordinary values only one window has (a runaway job twice its peers' size, started just
            // before the spike, is not one of them; sessions of heavy-tailed sizes are; another value cut there isn't its measure).
            var total = value.Judged.Events + value.Judged.BaselineEvents;
            return Shapes.EdgeCut(parts)
                && Enumerable.Range(0, 2).All(w => Shapes.Confined(parts[w], w) && !Tally.Steady(w, Shapes.Shorter(w)))
                && Enumerable.Range(0, 2).Any(w => Tally.Churns(w, Shapes.Short(w)))
                && total <= RepeatMultiple * Math.Max(OrdinaryEvents(0, value), OrdinaryEvents(1, value))
                && total <= EdgeCutMultiple * LargestOther();
        }

        /// <summary>
        /// About how many events an ordinary value of <paramref name="window"/> other than <paramref name="value"/> is
        /// on: the mean of its other values' events there (<see cref="Mean"/>: the windows' own counts, not a sample's), or
        /// the median of the values only the other window has, confined (<see cref="Shapes.Confined"/>), of the
        /// <see cref="ChurnValues"/> whose share changed most, when more: the ones that came and went there, as large as the
        /// property's churn comes (the larger ones: sessions of heavy-tailed sizes are measured by the long ones, not the
        /// typical one, which would make the longest significant). Not the fetched values only
        /// <paramref name="window"/> has: they are the ones that changed most there, so similar anomalies (two bots)
        /// would be each other's measure.
        /// </summary>
        private double OrdinaryEvents(int window, Counted value)
        {
            List<double> churn = [.. Kept.Take(ChurnValues).Where(k => k.Window == 1 - window && Shapes.Confined(k.Parts?[1 - window], 1 - window)).Select(k => (double)k.Count)];
            return Math.Max(Mean(window, value), churn.Count > 0 ? Median(churn) : 0);
        }

        /// <summary>
        /// The mean events in <paramref name="window"/> of the property's values there (<see cref="Reference"/>) but
        /// <paramref name="value"/> itself and the fetched ones too large to be ordinary (<see cref="Outsized"/>): a
        /// value doesn't measure itself, nor does a dominant value (a user <c>anonymous</c> on most events, a load
        /// balancer's address) or a runaway (another bot, a larger runaway) raise the measure of the others.
        /// </summary>
        private double Mean(int window, Counted value)
        {
            if (Reference is null)
            {
                return 0;
            }

            // Itself left out, then the outsized ones; when that leaves none (a dominant value beside it), the others as
            // they are: there is nothing smaller to measure it by.
            var self = value.In(window) > 0 ? 1 : 0;
            var outsized = Outsized(window);
            var (events, values) = (Reference.Events[window] - outsized.Sum(k => k.In(window)), Reference.Values[window] - outsized.Count);
            if (self > 0 && !outsized.Contains(value))
            {
                (events, values) = (events - value.In(window), values - 1);
            }

            if (values <= 0)
            {
                (events, values) = (Reference.Events[window] - value.In(window), Reference.Values[window] - self);
            }

            return values > 0 ? Math.Max(events, 0) / (double)values : 0;
        }

        /// <summary>
        /// The fetched values with more than <see cref="OutsizedMultiple"/> times as many events in
        /// <paramref name="window"/> as the mean of its other values there (each window's, once): one pass, so a huge
        /// value and a medium one are each measured with the other among the rest, and a medium one is left in the
        /// measure; the medium one's own measure leaves out itself and the huge one. Repeating until none was left
        /// peeled the larger values of any skewed property in turn (sessions of heavy-tailed sizes down to about 2× the
        /// mean), making ordinary long sessions significant.
        /// </summary>
        private HashSet<Counted> Outsized(int window)
        {
            if (_outsized[window] is { } found)
            {
                return found;
            }

            var outsized = new HashSet<Counted>(ReferenceEqualityComparer.Instance);
            if (Reference is { } reference && reference.Values[window] > 1)
            {
                var (events, values) = (reference.Events[window], reference.Values[window]);
                outsized.UnionWith(Kept.Where(k => k.In(window) > 0 && k.In(window) > OutsizedMultiple * ((double)(events - k.In(window)) / (values - 1))));
            }

            return _outsized[window] = outsized;
        }

        private readonly HashSet<Counted>?[] _outsized = new HashSet<Counted>?[2];

        /// <summary>
        /// The most events of the property's fetched values only one window has (not another value cut where the windows
        /// meet: two runaways cut by a spike's start and end would be each other's measure) that look ordinary: confined there, and not <see cref="Outsized"/>; 0 when none.
        /// The fetched values are the ones whose share changed most, so the largest of the values that came and went.
        /// </summary>
        private long LargestOther() =>
            Kept.Where(k => k.Window is not null && k.Parts is { } p
                    && Enumerable.Range(0, 2).All(w => k.In(w) == 0 || (Shapes.Confined(p[w], w) && !Outsized(w).Contains(k))))
                .Select(k => k.Count)
                .DefaultIfEmpty(0)
                .Max();
    }

    /// <summary>
    /// Where each window's time outside the other is (<paramref name="Regions"/>), for where a value's events are:
    /// confined to a short stretch, and cut by where the windows meet.
    /// </summary>
    private sealed record Shapes(Region[] Regions)
    {
        /// <summary>
        /// Whether <paramref name="window"/>'s time (outside the other) is at most <see cref="ConfinedParts"/> of
        /// <see cref="SpanParts"/> of the other's, and it is the baseline, or the spike around a baseline inside it (the
        /// two slivers of a spike outside the baseline, as of a baseline holding a spike dragged across most of it):
        /// shorter than a session or a pod of the other window may live, so most of its values span much of it, and are
        /// cut by its edges. Its values are confined when under half of it (<see cref="ShortConfinedSpan"/>). Of windows that
        /// overlap in part, only the baseline's part outside the spike can be short, as of windows apart: the spike's part is
        /// never, as a spike with no baseline inside it, so a 10-minute spike keeps its confinement however it is placed.
        /// </summary>
        public bool Short(int window) => (window == 1 || Regions[window].Hole is not null) && Shorter(window);

        /// <summary>
        /// Whether <paramref name="window"/>'s time (outside the other) is at most <see cref="ConfinedParts"/> of
        /// <see cref="SpanParts"/> of the other's, whichever it is: where a value cut where the windows meet is ordinary
        /// only when neither window is steady (<see cref="Churn.Ordinary"/>), steady as in a <see cref="Short"/> window,
        /// so 3-minute jobs in a 10-minute spike come and go there. It differs from <see cref="Short"/> for a spike with no
        /// baseline inside it on purpose: such a spike keeps its confinement for values only it has (a new client there for
        /// a few minutes is the change), while the jobs its start and end cut in two are judged as a short window's, or
        /// every 3-minute job cut by a 15-minute spike's edges would read as significant.
        /// </summary>
        public bool Shorter(int window) => (Int128)Regions[window].Ticks * SpanParts <= (Int128)Regions[1 - window].Ticks * ConfinedParts;

        /// <summary>
        /// Whether a value's events in a window, in <paramref name="parts"/> of its time (<see cref="SpanParts"/>), are in at
        /// most <see cref="ConfinedParts"/> adjacent ones (of a short window, under half of them); not when there are no
        /// parts (a built-in) or no events in them.
        /// </summary>
        public bool Confined(Parts? parts, int window) =>
            parts is { Any: true } p && p.Last - p.First < (Short(window) ? SpanParts / 2 : ConfinedParts);

        /// <summary>
        /// Whether a value's events, in <paramref name="parts"/> of each window's time (<see cref="SpanParts"/>), run up to a
        /// time where one window's time ends and the other's starts (the spike's start, or its end within the whole
        /// range) on one side and from it on the other: a job or a session that time cuts in two.
        /// </summary>
        public bool EdgeCut(Parts[] parts) =>
            Regions[0].Pieces.Any(a => Regions[1].Pieces.Any(b =>
                (a.To == b.From && parts[0].Last == Regions[0].PartBefore(a.To) && parts[1].First == Regions[1].PartFrom(b.From))
                || (b.To == a.From && parts[1].Last == Regions[1].PartBefore(b.To) && parts[0].First == Regions[0].PartFrom(a.From))));
    }

    /// <summary>
    /// A kept value of a property, for an attribute or resource key the first and last of <see cref="SpanParts"/> parts
    /// of each window's time outside the other that its events are in, and its events there (<see cref="Judged"/>: what
    /// its change is judged by).
    /// </summary>
    private sealed record Counted(RateChangeRowDto Row, Parts[]? Parts, Judged Judged)
    {
        /// <summary>The window (0: spike, 1: baseline) a value only one window has is in; null when in both.</summary>
        public int? Window => (Judged.Events == 0) == (Judged.BaselineEvents == 0) ? null : Judged.Events > 0 ? 0 : 1;

        /// <summary>Its events in its <see cref="Window"/>.</summary>
        public long Count => Window == 1 ? Judged.BaselineEvents : Judged.Events;

        /// <summary>Its events in <paramref name="window"/> (0: spike, 1: baseline), as judged.</summary>
        public long In(int window) => window == 0 ? Judged.Events : Judged.BaselineEvents;
    }

    /// <summary>
    /// Where two windows overlap (<paramref name="Window"/>) and the one with time outside the other
    /// (<paramref name="Outer"/>: 1, the baseline, unless it lies inside the spike, then 0). They share the overlap's
    /// events, which a z-score would count as two independent samples: a value whose events are all in the spike would
    /// look as common in a baseline holding the spike as anywhere, so ordinary churn (a job, a session) would read as
    /// a significant rise. So changes are judged on each window's time outside the other (<see cref="Region"/>).
    /// </summary>
    /// <remarks>
    /// <paramref name="Partial"/>: the overlap is only part of each window, so both lose it; otherwise it is the inner
    /// window, which keeps all its time, and the outer loses it.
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
    /// The time of <paramref name="Window"/> a change is judged on: all of it, or, when the windows overlap and it has
    /// time outside the other (<see cref="Overlap"/>), that time, less <paramref name="Hole"/> (one or two
    /// <see cref="Pieces"/>). So the two windows' regions never overlap, and each event counts in one at most: the
    /// histograms, samples, parts and judged counts are of the regions; only the listed counts and shares are of the
    /// windows.
    /// </summary>
    private sealed record Region(TimeWindow Window, TimeWindow? Hole)
    {
        public static Region Of(TimeWindow window, Overlap? overlap, int index) =>
            new(window, overlap is not null && (overlap.Partial || overlap.Outer == index) ? overlap.Window : null);

        /// <summary>The region's time in order: the window, or its time before and after the hole.</summary>
        public IReadOnlyList<TimeWindow> Pieces { get; } = Hole is not { } hole
            ? [Window]
            : [.. new[] { new TimeWindow(Window.From, hole.From), new TimeWindow(hole.To, Window.To) }.Where(p => p.From < p.To)];

        /// <summary>Its length (ticks).</summary>
        public long Ticks => Pieces.Sum(p => (p.To - p.From).Ticks);

        /// <summary>The time <paramref name="into"/> ticks into the region (past the hole), its end at or past its length.</summary>
        public DateTimeOffset At(long into)
        {
            foreach (var piece in Pieces)
            {
                var length = (piece.To - piece.From).Ticks;
                if (into < length)
                {
                    return piece.From + TimeSpan.FromTicks(into);
                }

                into -= length;
            }

            return Pieces[^1].To;
        }

        /// <summary>The region's ticks from <paramref name="from"/> to <paramref name="to"/> (UTC ticks).</summary>
        public long Within(long from, long to) =>
            Pieces.Sum(p => Math.Max(0, Math.Min(to, p.To.UtcTicks) - Math.Max(from, p.From.UtcTicks)));

        /// <summary>
        /// The end of the <paramref name="k"/>-th part (of <see cref="SpanParts"/>): the region's times before it, from
        /// the end of the one before (the region's start), are in it.
        /// </summary>
        public DateTimeOffset PartEnd(int k) => Boundary(k + 1);

        /// <summary>The part (of <see cref="SpanParts"/>) holding the time just before <paramref name="time"/>.</summary>
        public int PartBefore(DateTimeOffset time) => PartAt(Within(long.MinValue, time.UtcTicks) - 1);

        /// <summary>The part (of <see cref="SpanParts"/>) holding <paramref name="time"/>.</summary>
        public int PartFrom(DateTimeOffset time) => PartAt(Within(long.MinValue, time.UtcTicks));

        // The part holding the time into ticks into the region.
        private int PartAt(long into)
        {
            var ticks = Ticks;
            return ticks <= 0 ? 0 : (int)Math.Clamp((long)((Int128)Math.Max(into, 0) * SpanParts / ticks), 0, SpanParts - 1);
        }

        // The start of the k-th of SpanParts equal parts (the region's end for the last one's end).
        private DateTimeOffset Boundary(int k) => k == SpanParts ? Pieces[^1].To : At((long)((Int128)Ticks * k / SpanParts));
    }

    /// <summary>
    /// Events in the spike's and the baseline's regions (<see cref="Region"/>): what a change is judged by (its z-score,
    /// <see cref="IsSignificant"/> and <see cref="Churn.Ordinary"/>). Without an overlap, the windows' own.
    /// </summary>
    private readonly record struct Judged(long Events, long BaselineEvents);

    /// <summary>
    /// The first and last of <see cref="SpanParts"/> equal parts of a window's time (<see cref="Region"/>) that a value's
    /// events there are in: whether they are confined to a stretch of it, and where.
    /// </summary>
    private readonly record struct Parts(int First, int Last)
    {
        /// <summary>Whether it has events there.</summary>
        public bool Any => First <= Last;
    }

    /// <summary>
    /// A property's events (with it) and values in each region (<see cref="ReferenceAsync"/>): about how many events an
    /// ordinary value of it is on there (<see cref="Churn.Mean"/>).
    /// </summary>
    private sealed record Reference(long[] Events, long[] Values);

    /// <summary>
    /// For each of <paramref name="properties"/> (attributes and resource keys), its events and distinct values in each
    /// region: one query per region with events (<paramref name="withEvents"/>; the others have none), all properties in it.
    /// </summary>
    private static async Task<Dictionary<Property, Reference>> ReferenceAsync(
        IEventQuery events, RateChangeGate.Analysis gate, Predicate? filter, Region[] regions, bool[] withEvents, IReadOnlyList<Property> properties,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (properties.Count == 0)
        {
            return [];
        }

        // As many properties to a query as its aggregates allow (two each): at most 16 properties, so two queries.
        var chunks = properties.Chunk(TqlParser.MaxAggregates / 2).ToList();
        var counts = await Task.WhenAll(chunks.SelectMany(chunk => regions.Select((region, w) => !withEvents[w] ? Task.FromResult<object?[]>([]) : gate.RunAsync(
            async () =>
            {
                var result = await events.AggregateAsync(
                    new EventAggregation
                    {
                        Query = new AggregateQuery(
                            [.. chunk.SelectMany(p => new[] { new Aggregate(AggregateFunction.Count, p, null, default), new Aggregate(AggregateFunction.CountDistinct, p, null, default) })],
                            filter, [], default),
                        From = region.Window.From,
                        To = region.Window.To,
                        Ranges = region.Hole is null ? null : region.Pieces,
                        Now = now,
                        Limit = 1,
                    },
                    cancellationToken);
                return result.Rows.Count > 0 ? result.Rows[0] : [];
            },
            cancellationToken))));
        var references = new Dictionary<Property, Reference>();
        for (var c = 0; c < chunks.Count; c++)
        {
            for (var i = 0; i < chunks[c].Length; i++)
            {
                var rows = new[] { counts[2 * c], counts[(2 * c) + 1] };
                references[chunks[c][i]] = new Reference(
                    [.. rows.Select(row => row.Length > 2 * i ? Count(row[2 * i]) : 0)],
                    [.. rows.Select(row => row.Length > (2 * i) + 1 ? Count(row[(2 * i) + 1]) : 0)]);
            }
        }

        return references;
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }

    // An attribute's scalar value as a tally key: text, an integer exactly (stores keep integers past 2^53 apart), any
    // other number by its double value (1 and 1.0 are one), or other JSON. Zero is one value, signed or not (-0 = 0).
    private static string AttributeKey(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => "s" + value.GetString(),
        JsonValueKind.Number when value.TryGetDecimal(out var exact) && exact == 0 => "n0",
        JsonValueKind.Number when value.TryGetDecimal(out var exact) && exact == decimal.Truncate(exact) =>
            "n" + decimal.Truncate(exact).ToString(CultureInfo.InvariantCulture),
        JsonValueKind.Number when value.TryGetDouble(out var number) => "n" + (number == 0 ? "0" : number.ToString("R", CultureInfo.InvariantCulture)),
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
    /// <paramref name="region"/>'s events counted in time buckets of it (<see cref="HistogramWidth(Region, int)"/>: up to
    /// <see cref="HistogramBuckets"/>, fewer when <paramref name="maxRows"/>, <c>Query:MaxRows</c>, can't hold their
    /// rows), each cut to the region (a bucket the hole is inside is two, its events shared by their lengths); buckets
    /// without events aren't listed. When it can't hold the rows of even one bucket (under 4: each of the region's pieces
    /// can start and end in buckets of their own), the region is counted whole, in one row, as one bucket of each piece,
    /// its events shared by their lengths. So every event is counted, whatever <c>Query:MaxRows</c> is.
    /// </summary>
    private static async Task<IReadOnlyList<Bucket>> HistogramAsync(
        IEventQuery events, Predicate? filter, Region region, int maxRows, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var width = HistogramWidth(region, maxRows);
        var result = await events.AggregateAsync(
            new EventAggregation
            {
                Query = CountQuery with { Where = filter, GroupBy = width is { } bucket ? [new TimeBucket(bucket, default)] : [] },
                From = region.Window.From,
                To = region.Window.To,
                Ranges = region.Hole is null ? null : region.Pieces,
                Now = now,
                Limit = width is null ? 1 : Math.Min(maxRows, HistogramBuckets + 4),
            },
            cancellationToken);
        if (width is not { } size)
        {
            var all = result.Rows.Count > 0 ? Count(result.Rows[0][0]) : 0;
            return all > 0 ? [.. Shared(region.Pieces, all)] : [];
        }

        return
        [
            .. result.Rows.Where(r => r[0] is DateTimeOffset).SelectMany(r =>
            {
                var start = (DateTimeOffset)r[0]!;
                var to = DateTimeOffset.MaxValue - start < size ? region.Window.To : Min(start + size, region.Window.To);
                return Shared(new Region(new TimeWindow(Max(start, region.Window.From), to), region.Hole).Pieces, Count(r[1]));
            }),
        ];

        // Events over one or two pieces of time, shared by their lengths.
        static IEnumerable<Bucket> Shared(IReadOnlyList<TimeWindow> pieces, long events)
        {
            if (pieces.Count < 2)
            {
                return pieces.Select(p => new Bucket(p, events));
            }

            var first = (long)((Int128)events * (pieces[0].To - pieces[0].From).Ticks / pieces.Sum(p => (p.To - p.From).Ticks));
            return [new Bucket(pieces[0], first), new Bucket(pieces[1], events - first)];
        }
    }

    // The events in a window matching the filter.
    private static async Task<long> CountAsync(IEventQuery events, Predicate? filter, TimeWindow window, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var result = await events.AggregateAsync(
            new EventAggregation { Query = CountQuery with { Where = filter }, From = window.From, To = window.To, Now = now, Limit = 1 },
            cancellationToken);
        return result.Rows.Count > 0 ? Count(result.Rows[0][0]) : 0;
    }

    /// <summary>
    /// <see cref="HistogramWidth(Region, int)"/> of <paramref name="window"/> less <paramref name="hole"/>.
    /// </summary>
    internal static TimeSpan? HistogramWidth(TimeWindow window, TimeWindow? hole, int maxRows) => HistogramWidth(new Region(window, hole), maxRows);

    /// <summary>
    /// The width of <paramref name="region"/>'s histogram buckets (<see cref="HistogramAsync"/>): the narrowest whole
    /// seconds (at least one), no narrower than splits its time into <see cref="HistogramBuckets"/>, whose rows
    /// <paramref name="maxRows"/> (<c>Query:MaxRows</c>) holds. A store's buckets are whole seconds from the Unix epoch,
    /// so a piece of the region that starts or ends inside one has a row more: they are counted exactly
    /// (<see cref="AlignedBuckets"/>), so 60 buckets need at most 64 rows with a hole, 61 without. Under 64, a wider
    /// width can need more rows than a narrower one (it lines up worse), so every width up to one bucket's (the region's
    /// time) is tried in turn, a run of them at a time: the rows change only where a piece's first or last bucket does, so
    /// each step skips to the next width at which one of them changes. That is a step per width, or per change of those
    /// four buckets when they change less often, whichever is fewer: at most a few thousand from 4 rows up for a window
    /// near now, and some hundred thousand (tens of milliseconds) at worst, under 4 rows for weeks near the earliest or
    /// latest time. Null when not even one bucket's rows fit (under 4).
    /// </summary>
    private static TimeSpan? HistogramWidth(Region region, int maxRows)
    {
        if (maxRows < 1)
        {
            return null;
        }

        var ticks = region.Ticks;
        // The second (from the epoch) each piece starts in, and the one it ends in: in a width of s seconds, a second x is
        // in bucket floor(x / s), as a store's buckets are (AlignedBuckets).
        var bounds = region.Pieces.Where(p => p.From < p.To)
            .SelectMany(p => new[] { Second(p.From.UtcTicks), Second(p.To.UtcTicks - 1) }).ToArray();
        // A piece is in at least as many buckets as its length fills, and two pieces share one at most: narrower widths
        // than this can't fit.
        var fewest = Math.Min(HistogramBuckets, maxRows + Math.Max(bounds.Length / 2, 1) - 1L) * TimeSpan.TicksPerSecond;
        var widest = Math.Max(1, CeilingDivide(ticks, TimeSpan.TicksPerSecond));
        var seconds = Math.Max(1, CeilingDivide(ticks, fewest));
        while (seconds <= widest)
        {
            // The rows at this width (AlignedBuckets: a bucket two pieces share once), and the next width they can change at.
            var (rows, last, next) = (0L, long.MinValue, long.MaxValue);
            for (var i = 0; i < bounds.Length; i += 2)
            {
                var (first, end) = (FloorDivide(bounds[i], seconds), FloorDivide(bounds[i + 1], seconds));
                rows += Math.Max(0, end - Math.Max(first, last + 1) + 1);
                last = Math.Max(last, end);
                next = Math.Min(next, Math.Min(Changes(bounds[i], first), Changes(bounds[i + 1], end)));
            }

            if (rows <= maxRows)
            {
                return TimeSpan.FromSeconds(seconds);
            }

            seconds = next;
        }

        return null;

        static long Second(long ticks) => FloorDivide(ticks - DateTimeOffset.UnixEpoch.UtcTicks, TimeSpan.TicksPerSecond);

        // The narrowest width past the one tried at which second x, in bucket q there (floor(x / s)), is in another, if any:
        // from q > 0, the first s with x / s < q; from q < -1, the first with x / s >= q + 1. Always past the one tried.
        static long Changes(long x, long q) => q switch
        {
            0 or -1 => long.MaxValue,
            > 0 => (x / q) + 1,
            _ => CeilingDivide(-x, -(q + 1)),
        };
    }

    // a / b rounded down, and up, for b > 0.
    private static long FloorDivide(long a, long b)
    {
        var (quotient, remainder) = Math.DivRem(a, b);
        return remainder < 0 ? quotient - 1 : quotient;
    }

    private static long CeilingDivide(long a, long b) => (a / b) + (a % b > 0 ? 1 : 0);

    /// <summary>
    /// The buckets <paramref name="width"/> wide from the Unix epoch that <paramref name="pieces"/> (in order, apart)
    /// have time in: the most rows a store's count of their events in such buckets returns.
    /// </summary>
    internal static long AlignedBuckets(IReadOnlyList<TimeWindow> pieces, TimeSpan width)
    {
        var (buckets, last) = (0L, long.MinValue);
        foreach (var piece in pieces.Where(p => p.From < p.To))
        {
            var (first, end) = (Math.Max(Index(piece.From.UtcTicks), last + 1), Index(piece.To.UtcTicks - 1));
            buckets += Math.Max(0, end - first + 1);
            last = Math.Max(last, end);
        }

        return buckets;

        // The bucket holding a tick, rounded down before the epoch too.
        long Index(long ticks) => FloorDivide(ticks - DateTimeOffset.UnixEpoch.UtcTicks, width.Ticks);
    }

    // Events per tick of a region: the rate the other window's buckets are held to.
    private static double Rate(long events, Region region) => region.Ticks > 0 ? (double)events / region.Ticks : 0;

    /// <summary>
    /// The parts of <paramref name="window"/> to sample, and from which end (<see cref="SampleRanges(Region, IReadOnlyList{Bucket}, double)"/>).
    /// </summary>
    internal static IReadOnlyList<SampleRange> SampleRanges(TimeWindow window, IReadOnlyList<Bucket> buckets, double otherRate) =>
        SampleRanges(new Region(window, null), buckets, otherRate);

    /// <summary>
    /// The parts of <paramref name="region"/> to sample, and from which end: those of its <see cref="SampleSlices"/>
    /// equal slices (of its time: a slice can span the hole, whose events its searches leave out) that have events,
    /// then the <see cref="HotBuckets"/> of its <paramref name="buckets"/> with the most events over
    /// <paramref name="otherRate"/> (the other window's events per tick) times their length, so a burst is sampled
    /// wherever it falls in a slice. Of the K of them a minute or longer, the k-th is sampled at the k-th of K equal parts
    /// of the minute (<see cref="AtPartOfMinute"/>), so steady traffic is sampled across the minute: a value on the same
    /// second of every minute is sampled while a search's events span a part. Shorter ones newest and oldest first in
    /// turn, starting with the newest in each list (the hottest bucket's newest). A range's length and its part of the
    /// minute are wall-clock time, the hole's too: a slice that spans the hole may be a minute long with less of the
    /// region in it, and its part may start in the hole, so its search starts at the hole's end instead (another part of
    /// the minute for that one range; its other parts are still taken by the others).
    /// </summary>
    private static IReadOnlyList<SampleRange> SampleRanges(Region region, IReadOnlyList<Bucket> buckets, double otherRate)
    {
        var ticks = region.Ticks;
        var slices = (int)Math.Min(SampleSlices, ticks);
        DateTimeOffset Boundary(int i) => i == slices ? region.Pieces[^1].To : region.At((long)((Int128)ticks * i / slices));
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
        // The range is a minute or longer and starts less than a minute before `start`, so `start` is in it; its end
        // may be the last time there is (DateTimeOffset.MaxValue), so `start + length` is taken only when it is before.
        var end = range.To - start <= length ? range.To : start + length;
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
    /// takes; otherwise null. One wider than the finer buckets it can be counted in (<see cref="HistogramWidth(Region, int)"/>)
    /// has its events counted again in them; one that can't be split (a second) has its oldest events sampled instead.
    /// </summary>
    internal static Bucket? ZoomBucket(IReadOnlyList<Bucket> buckets, double otherRate, int perRange) =>
        Hottest(buckets, otherRate).Take(1).Where(b => b.Events > perRange).Select(b => (Bucket?)b).FirstOrDefault();

    /// <summary>
    /// A window's sample: up to <paramref name="parts"/>' per-range events of each of its ranges (newest or oldest) and, when it has
    /// a <see cref="SampleParts.Zoom"/> bucket, of the hottest bucket in it (its events counted in
    /// <see cref="HistogramBuckets"/> finer ones: a burst behind newer steady events in its bucket); of that finer
    /// bucket when it holds more than a search takes, or of the zoom bucket itself when it can't be split, the oldest
    /// too (a burst at the start of a busy second). Each event once (the ranges overlap), and the time the searches
    /// covered. Only the region's events: a window with a hole (<see cref="Region"/>) is searched without its events.
    /// </summary>
    private static async Task<Sample> SampleAsync(
        IEventQuery events, RateChangeGate.Analysis gate, Predicate? filter, SampleParts parts, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var region = parts.Region;
        var inRegion = region.Hole is { } hole ? And(filter, TqlParser.Parse($"not ({Windows.In(hole.From, hole.To)})")) : filter;
        var covered = new ConcurrentBag<(long From, long To)>();
        async Task<IReadOnlyList<LogEvent>> Search(TimeWindow range, EventOrder order)
        {
            var found = await gate.RunAsync(
                () => events.SearchAsync(
                    new EventSearch { Filter = inRegion, From = range.From, To = range.To, Limit = parts.PerRange, Order = order, Now = now }, cancellationToken),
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
        // hottest bucket, under a minute, so sampled newest first. (Nor can one when Query:MaxRows, under 3, holds the
        // rows of only one finer bucket of it; then only its oldest are sampled here.)
        async Task<IReadOnlyList<LogEvent>> ZoomAsync(Bucket bucket)
        {
            var zoomed = new Region(bucket.Window, null);
            if (HistogramWidth(zoomed, parts.MaxRows) is not { } finerWidth || finerWidth >= bucket.Window.To - bucket.Window.From)
            {
                return await Search(bucket.Window, EventOrder.OldestFirst);
            }

            var finer = await gate.RunAsync(() => HistogramAsync(events, inRegion, zoomed, parts.MaxRows, now, cancellationToken), cancellationToken);
            if (Hottest(finer, parts.OtherRate).Select(b => (Bucket?)b).FirstOrDefault() is not { } hottest)
            {
                return [];
            }

            var newest = Search(hottest.Window, EventOrder.NewestFirst);
            var oldest = hottest.Events > parts.PerRange ? Search(hottest.Window, EventOrder.OldestFirst) : Task.FromResult<IReadOnlyList<LogEvent>>([]);
            // Both awaited before either is read, so neither still runs if the other fails.
            await gate.WhenAll(newest, oldest);
            return [.. await newest, .. await oldest];
        }

        var samples = await Task.WhenAll(
        [
            .. parts.Ranges.Select(range => Search(range.Window, range.Order)),
            .. parts.Zoom is { } zoom ? [ZoomAsync(zoom)] : Array.Empty<Task<IReadOnlyList<LogEvent>>>(),
        ]);
        return new Sample([.. samples.SelectMany(s => s).DistinctBy(e => e.Id)], new Coverage(covered), region);
    }

    /// <summary>
    /// What to sample of <paramref name="Region"/>: <see cref="Ranges"/> (<see cref="SampleRanges(Region, IReadOnlyList{Bucket}, double)"/>)
    /// and the <see cref="Zoom"/> bucket (<see cref="ZoomBucket"/>), <paramref name="PerRange"/> events of each, its
    /// finer count within <paramref name="MaxRows"/> (<c>Query:MaxRows</c>) rows.
    /// </summary>
    private sealed record SampleParts(Region Region, IReadOnlyList<Bucket> Buckets, double OtherRate, int PerRange, int MaxRows)
    {
        public IReadOnlyList<SampleRange> Ranges { get; } = SampleRanges(Region, Buckets, OtherRate);

        public Bucket? Zoom { get; } = ZoomBucket(Buckets, OtherRate, PerRange);
    }

    /// <summary>A time bucket of a window (cut to it) and its events.</summary>
    internal readonly record struct Bucket(TimeWindow Window, long Events);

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
    /// once sampled <see cref="RepeatEvents"/> times. The samples are of the windows' regions (<see cref="Region"/>), which
    /// don't overlap. With each property, its sampled values (<see cref="Tally"/>).
    /// </summary>
    private static SampledProperties Candidates(Sample spike, Sample baseline)
    {
        Layout[] layouts = [Layout.Of(spike), Layout.Of(baseline)];
        var builtIns = BuiltIns.ToDictionary(b => b, b => new Tally([b.ToString()], layouts));
        var attributes = new Dictionary<string, Tally>(StringComparer.Ordinal);
        var resource = new Dictionary<string, Tally>(StringComparer.Ordinal);
        foreach (var (sample, inSpike) in new[] { (spike.Events, true), (baseline.Events, false) })
        {
            // Each event's place in its window's sample by time: a value's events next to each other there are a run.
            var rank = 0;
            foreach (var e in sample.OrderBy(e => e.Timestamp.UtcTicks).ThenBy(e => e.Id))
            {
                var at = new Place(e.Timestamp.UtcTicks, rank++);
                builtIns[BuiltIn.Level].Add(inSpike, e.Level, at);
                builtIns[BuiltIn.EventType].Add(inSpike, e.TemplateHash.ToString(CultureInfo.InvariantCulture), at);
                if (e.Service is { } service)
                {
                    builtIns[BuiltIn.Service].Add(inSpike, service, at);
                }

                if (e.Environment is { } environment)
                {
                    builtIns[BuiltIn.Environment].Add(inSpike, environment, at);
                }

                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (key, value) in e.Attributes)
                {
                    Walk([key], value, inSpike, at, attributes, seen, layouts);
                }

                foreach (var (key, value) in e.Resource)
                {
                    if (!BuiltInResourceKeys.Contains(key))
                    {
                        Get(resource, key, [key], layouts).Add(inSpike, value, at);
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
        return new SampledProperties([.. picked.Select(p => p.Item1)], [.. picked.Select(p => p.Item2)]);
    }

    /// <summary>The properties to compare and each one's sampled values (in the same order).</summary>
    private sealed record SampledProperties(IReadOnlyList<Property> Properties, IReadOnlyList<Tally> Values);

    private static void Walk(string[] path, JsonElement value, bool inSpike, Place at, Dictionary<string, Tally> attributes, HashSet<string> seen, Layout[] layouts)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object when path.Length < PropertyCatalog.MaxDepth:
                foreach (var property in value.EnumerateObject())
                {
                    Walk([.. path, property.Name], property.Value, inSpike, at, attributes, seen, layouts);
                }

                break;
            case JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False:
                var id = string.Join('\0', path); // keys can't hold NUL
                if (seen.Add(id))
                {
                    Get(attributes, id, path, layouts).Add(inSpike, AttributeKey(value), at);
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

    /// <summary>A window's sampled events (each once), the time its searches covered (<see cref="Coverage"/>) and its region.</summary>
    private sealed record Sample(IReadOnlyList<LogEvent> Events, Coverage Covered, Region Region);

    /// <summary>
    /// A window's sample as the tallies see it: the time its searches covered, its events' times (UTC ticks) in order (an
    /// event's place in it is its rank) and its region.
    /// </summary>
    private sealed record Layout(Coverage Covered, long[] Times, Region Region)
    {
        /// <summary>The window's start (UTC ticks).</summary>
        public long From => Region.Window.From.UtcTicks;

        /// <summary>The window's end (UTC ticks, excluded).</summary>
        public long To => Region.Window.To.UtcTicks;

        public static Layout Of(Sample sample) => new(sample.Covered, [.. sample.Events.Select(e => e.Timestamp.UtcTicks).Order()], sample.Region);
    }

    /// <summary>
    /// The time a window's searches covered, each event in it sampled: a search's range when it returned fewer events
    /// than it takes, otherwise from the end of the range it was searched from to the tick before its last event found
    /// (others on that tick may have been cut). Spans (UTC ticks, both ends included) merged where they meet or overlap.
    /// A window's hole (<see cref="Region"/>) has none of its events, so a search across it covers it.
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

    // A property's sampled values: how many events of each window's sample had each (and of both) and when, and how many
    // events had it. Windows are indexed 0 (spike) and 1 (baseline); their samples are of their regions (Region), which
    // don't overlap, so the time a stretch spans leaves out the hole of a window with one.
    private sealed class Tally(string[] path, Layout[] layouts)
    {
        private readonly Dictionary<string, Seen> _values = new(StringComparer.Ordinal);

        // When the events of each window's sample with the property were.
        private readonly Stretch[] _stretches = new Stretch[2];

        // Each window's sampled events with the property, by rank, and their values (Run).
        private readonly List<(int Rank, Seen Value)>[] _events = [[], []];

        // The median events of its values in each window's sample, once counted (RepeatsIn).
        private double[]? _medianCounts;

        // How many of its values each window's sample has, once counted (ValuesIn).
        private int[]? _valuesIn;

        // How many of its values are on 2 or more sampled events, once counted (ValuesTwice).
        private int? _valuesTwice;

        public string[] Path { get; } = path;

        /// <summary>Sampled events with the property.</summary>
        public int Events { get; private set; }

        /// <summary>
        /// Whether it looks like a request id, its events at least <see cref="RepeatEvents"/>: its values confined
        /// (<see cref="Confined"/>), none repeating (<see cref="Repeats"/>) nor spread out (<see cref="Spreads"/>), and
        /// those seen more than once many or few of its events (<see cref="ManyRepeated"/>).
        /// </summary>
        public bool NearlyUnique => Events >= RepeatEvents && Confined() && !Repeats() && !Spreads() && ManyRepeated();

        /// <summary>Whether one of its values is in one window's sample and not the other's.</summary>
        public bool OneWindow => _values.Values.Any(v => (v.Counts[0] == 0) != (v.Counts[1] == 0));

        /// <summary>Counts <paramref name="value"/> at <paramref name="at"/> in a window's sample.</summary>
        public void Add(bool inSpike, string value, Place at)
        {
            var window = inSpike ? 0 : 1;
            Events++;
            _stretches[window] = _stretches[window].With(at.At);
            if (!_values.TryGetValue(value, out var seen))
            {
                _values[value] = seen = new Seen();
            }

            seen.Counts[window]++;
            seen.Stretches[window] = seen.Stretches[window].With(at.At);
            seen.Ranks[window] = seen.Ranks[window].With(at.Rank);
            _events[window].Add((at.Rank, seen));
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
        /// (<see cref="Churn.Ordinary"/>): that window's sample has <see cref="OrdinaryValues"/> or more of them,
        /// confined (<see cref="ConfinedIn"/>; in a <paramref name="short"/> window, under half of it). A value seen across
        /// both windows among them (a stuck session, a health check's id) doesn't stop the others coming and going;
        /// whether a version or pods ran through the other window is <see cref="Steady"/>'s to say. Not when it is steady
        /// in the window itself: they are confined there.
        /// </summary>
        public bool Churns(int window, bool @short) => ValuesIn(window) >= OrdinaryValues && ConfinedIn(window, @short);

        /// <summary>
        /// Whether its values are each seen in a short stretch of the time it is seen in, in each window's sample:
        /// <see cref="ConfinedIn"/> both.
        /// </summary>
        private bool Confined() => ConfinedIn(0, false) && ConfinedIn(1, false);

        /// <summary>
        /// Whether its values are each seen in a short stretch of the time it is seen in, in a window's sample: of its
        /// values on 2 or more events there, the median spans under <see cref="ConfinedSpan"/> of the time the property
        /// spans there (<see cref="Span"/>; in a <paramref name="short"/> window, <see cref="ShortConfinedSpan"/>: a
        /// request id on its request's lines; a user or a status code is seen across it); so too when none is (every
        /// value differs). Each window on its own, so pods that each live a few minutes of the spike don't outnumber the
        /// ones that ran through the baseline.
        /// </summary>
        private bool ConfinedIn(int window, bool @short)
        {
            List<double> spans = [.. _values.Values.Where(v => v.Counts[window] >= 2).Select(v => Span(v, window))];
            return spans.Count == 0 || Median(spans) < (@short ? ShortConfinedSpan : ConfinedSpan);
        }

        /// <summary>
        /// The share of the time the property spans in a window's sample that <paramref name="seen"/> spans there (1 when
        /// the property spans none), less the window's hole in either (<see cref="Region"/>); none when its events there
        /// are a run (<see cref="Run"/>).
        /// </summary>
        private double Span(Seen seen, int window) => Run(seen, window) ? 0 : SpanOf(seen, window);

        // Span, whether or not its events are a run.
        private double SpanOf(Seen seen, int window)
        {
            var whole = Length(_stretches[window], window);
            return whole > 0 ? (double)Length(seen.Stretches[window], window) / whole : 1;
        }

        // The time a stretch of a window's sample spans, less the window's hole.
        private long Length(Stretch stretch, int window) => layouts[window].Region.Within(stretch.First, stretch.Last);

        /// <summary>
        /// Whether <paramref name="seen"/>'s events in a window's sample are a run: next to each other in the sample,
        /// between two events of other values (or the window's start or end) with every event from the one to the other
        /// sampled (<see cref="Coverage"/>), so the value is on an unbroken run of consecutive events and has no more
        /// there, as a request's lines are; while the sample has another of its values and the samples have
        /// <see cref="RunValues"/> on 2 or more events. A request's lines in a window too short for the time to tell (12
        /// lines 1.2 s apart span a fifth of a minute), not two or three error codes or hosts in turn (one-off values
        /// beside them don't count), nor error codes whose runs are longer than a search (no search has a whole run).
        /// Events among them of a value spread across the other window's sample (a health check's id) don't break the
        /// run: they say nothing of it.
        /// </summary>
        private bool Run(Seen seen, int window)
        {
            if (ValuesTwice() < RunValues || ValuesIn(window) < 2)
            {
                return false;
            }

            var (first, last) = (seen.Ranks[window].First, seen.Ranks[window].Last);
            var others = last - first + 1 - seen.Counts[window];
            if (others > 0 && others != _events[window].Count(e => e.Rank > first && e.Rank < last && e.Value != seen && Background(e.Value, 1 - window)))
            {
                return false;
            }

            // Every event between the sampled ones either side (or the window's start, included, and end) was sampled.
            var layout = layouts[window];
            var before = first > 0 ? layout.Times[first - 1] : layout.From - 1;
            var after = last < layout.Times.Length - 1 ? layout.Times[last + 1] : layout.To;
            return layout.Covered.Between(before, after);
        }

        // Whether a value spreads across a window's sample (SpreadsIn), its events a run or not.
        private bool Background(Seen seen, int window) => seen.Counts[window] >= 2 && SpanOf(seen, window) >= ConfinedSpan;

        /// <summary>
        /// Whether its values seen on 2 or more sampled events are <see cref="RunValues"/> or more, or hold under half
        /// its sampled events (request ids, a few retried): not two or three error codes or hosts that each took over for
        /// a while, beside one-off values.
        /// </summary>
        private bool ManyRepeated() =>
            ValuesTwice() >= RunValues || 2 * _values.Values.Where(v => v.Total >= 2).Sum(v => v.Total) < Events;

        // How many of its values are on 2 or more sampled events. Asked once the samples are counted.
        private int ValuesTwice() => _valuesTwice ??= _values.Values.Count(v => v.Total >= 2);

        // How many of its values a window's sample has. Asked once the samples are counted.
        private int ValuesIn(int window)
        {
            _valuesIn ??= [.. Enumerable.Range(0, 2).Select(w => _values.Values.Count(v => v.Counts[w] > 0))];
            return _valuesIn[window];
        }

        /// <summary>
        /// Whether one of its values, on at least <see cref="RepeatEvents"/> events of a window's sample, spans
        /// <see cref="ConfinedSpan"/> or more of the time the property spans there (<see cref="Span"/>, so not a run),
        /// and doesn't also spread across the other window's sample (<see cref="SpreadsIn"/>): a job running away for a
        /// stretch of the window among jobs that each run a few minutes, sampled about as often as they are, whether or
        /// not the other window has some of its run (a spike dragged after it started, the same id run briefly before).
        /// A request's lines are each in a short stretch, or a run; a value spread across both samples (a health check's
        /// id, a fallback id, a request retried all along) says nothing of the others.
        /// </summary>
        private bool Spreads() => Enumerable.Range(0, 2).Any(w => _values.Values.Any(v =>
            v.Counts[w] >= RepeatEvents && Span(v, w) >= ConfinedSpan && !SpreadsIn(v, 1 - w)));

        /// <summary>
        /// Whether <paramref name="seen"/> spreads across a window's sample, the other's in <see cref="Spreads"/>: is on
        /// 2 or more events there, spanning <see cref="ConfinedSpan"/> or more of the time the property spans there; or on
        /// one, where its share of the other window's sample would put under 2 (a health check's once a minute, in a
        /// minute's spike); or on none, where it would put under 1, in a window at most <see cref="ConfinedParts"/> tenths of the
        /// other's time (the same health check, in a spike of 45 seconds between two of its lines, against the whole range).
        /// </summary>
        private bool SpreadsIn(Seen seen, int window) => seen.Counts[window] switch
        {
            >= 2 => Span(seen, window) >= ConfinedSpan,
            1 => 2L * _events[1 - window].Count > (long)seen.Counts[1 - window] * _events[window].Count,
            _ => _events[window].Count > 0 && Shorter(window) && _events[1 - window].Count > (long)seen.Counts[1 - window] * _events[window].Count,
        };

        // Whether a window's time (outside the other) is at most ConfinedParts of SpanParts of the other's (Shapes.Shorter).
        private bool Shorter(int window) =>
            (Int128)layouts[window].Region.Ticks * SpanParts <= (Int128)layouts[1 - window].Region.Ticks * ConfinedParts;

        /// <summary>
        /// Whether its values were seen across a window's sample: one is on 2 or more of its events, and they aren't
        /// each in a short stretch of it (<see cref="ConfinedIn"/>; of a <paramref name="short"/> window, under half of
        /// it), as a version or pods running throughout. A baseline's sample is of its time outside the spike, so
        /// hotfixes in the spike don't make a version that ran through the rest of a whole-range baseline look like churn.
        /// </summary>
        public bool Steady(int window, bool @short) => _values.Values.Any(v => v.Counts[window] >= 2) && !ConfinedIn(window, @short);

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

        // A value's events in each window's sample, when they were and their places in the sample.
        private sealed class Seen
        {
            public int[] Counts { get; } = new int[2];

            public Stretch[] Stretches { get; } = new Stretch[2];

            public Stretch[] Ranks { get; } = new Stretch[2];

            /// <summary>Its events in both samples.</summary>
            public int Total => Counts[0] + Counts[1];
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
    /// Whether a change of <paramref name="count"/> of <paramref name="total"/> events against
    /// <paramref name="baselineCount"/> of <paramref name="baselineTotal"/>, with z-score <paramref name="z"/>, is
    /// significant when it is one of <paramref name="compared"/>: one of its counts is at least
    /// <see cref="MinSignificantEvents"/>, and its z-score at least <see cref="SignificantZ"/> either way, or null (a
    /// window had no events: with nothing to compare against, every value on enough events is significant). When a cell
    /// of its two-by-two table would hold fewer than <see cref="MinExpectedEvents"/> events by chance (a rare value, or a
    /// window of a few events), the z-score's normal approximation overstates it, so Fisher's exact test decides
    /// instead, at the same share of the 5% (<see cref="FisherExact"/>).
    /// </summary>
    internal static bool IsSignificant(long count, long total, long baselineCount, long baselineTotal, double? z, long compared)
    {
        if (Math.Max(count, baselineCount) < MinSignificantEvents)
        {
            return false;
        }

        if (z is not { } score)
        {
            return true;
        }

        var (a, b) = (Math.Min(count, total), Math.Min(baselineCount, baselineTotal));
        var (k, n) = (a + b, total + baselineTotal);
        var expected = (double)Math.Min(k, n - k) * Math.Min(total, baselineTotal) / n;
        return expected < MinExpectedEvents
            ? FisherExact(a, total, b, baselineTotal) <= 0.05 / Math.Max(compared, 1)
            : Math.Abs(score) >= SignificantZ(compared);
    }

    /// <summary>
    /// Fisher's exact test, two-sided: the chance, with the windows' totals and the value's events in both fixed, of a
    /// split of them between the windows as unlikely as <paramref name="count"/> in the spike or less (hypergeometric).
    /// </summary>
    /// <remarks>
    /// The splits' chances rise to the most likely one (the mode) and fall after it, so those as unlikely as the observed
    /// one (or less) are the two tails: each is found by bisection and summed outward until what is left can't matter
    /// (<see cref="FisherTerms"/> at most each), so a table of millions of events costs a few dozen terms, not one per
    /// split. Each split's chance is worked out against the mode's, from the factors between them
    /// (<see cref="LogFactorialRatio"/>), never as a difference of log-factorials of the windows' totals: at 10^8 events
    /// those are 10^9 or more, where one rounding step is larger than the differences between the chances compared, so a
    /// tail could be left out, or the mode itself counted as unlikely. The table is first turned so that its smallest
    /// margin is the value's events (<c>k</c>), which leaves every split's chance as it was: then the factors between any
    /// two are at most <c>k</c>, a few when the test is used. Otherwise a window of 7 events against a value on half of
    /// 10^15 compares factorials 10^15 apart, whose logs differ by more digits than a double holds (0.057 for 0.0156).
    /// Whether a split is as unlikely as the observed one is decided by those logs only when they are clearly apart;
    /// nearly as likely, the two splits' chances are compared exactly (<see cref="FisherNearTie"/>).
    /// </remarks>
    internal static double FisherExact(long count, long total, long baselineCount, long baselineTotal)
    {
        var (k, n) = (count + baselineCount, total + baselineTotal);
        if (Math.Min(total, baselineTotal) < Math.Min(k, n - k))
        {
            // Transposed: the value's events and the others are the windows, the windows the value's columns.
            (total, baselineCount, baselineTotal) = (k, total - count, n - k);
            k = count + baselineCount;
        }

        if (n - k < k)
        {
            // The others as the value: the same splits, mirrored.
            (count, baselineCount) = (total - count, baselineTotal - baselineCount);
            k = n - k;
        }

        var (low, high) = (Math.Max(0, k - baselineTotal), Math.Min(k, total));
        // The split's cells: x of the value's events in the spike, k - x in the baseline, and the others: total - x in
        // the spike, rest + x in the baseline.
        var rest = baselineTotal - k;
        // The most likely split: from the distribution's mode, a step either way while the next is more likely, by the
        // exact ratio of neighbouring splits' chances, (k - x)(total - x) / ((x + 1)(rest + x + 1)).
        var mode = Math.Clamp((long)((((double)k + 1) * ((double)total + 1)) / ((double)n + 2)), low, high);
        while (mode < high && (Int128)(k - mode) * (total - mode) > (Int128)(mode + 1) * (rest + mode + 1))
        {
            mode++;
        }

        while (mode > low && (Int128)(k - mode + 1) * (total - mode + 1) < (Int128)mode * (rest + mode))
        {
            mode--;
        }

        // ln of a split's chance over the mode's: 0 at the mode, negative elsewhere.
        double Relative(long x) => -(LogFactorialRatio(x, mode) + LogFactorialRatio(k - x, k - mode)
            + LogFactorialRatio(total - x, total - mode) + LogFactorialRatio(rest + x, rest + mode));
        // ln of the mode's chance, C(k, mode) C(n - k, total - mode) / C(n, total), as ratios of factorials at most k
        // apart: k! / (k - mode)! / mode! * total! / (total - mode)! * baselineTotal! / (rest + mode)! / (n! / (n - k)!).
        var atMode = LogFactorialRatio(k, k - mode) - LogFactorialRatio(mode, 0) + LogFactorialRatio(total, total - mode)
            + LogFactorialRatio(baselineTotal, rest + mode) - LogFactorialRatio(n, n - k);
        var observed = Relative(count);
        // Above the mode, the first split as unlikely as the observed one (or less); below it, the last one.
        var (up, down) = (First(mode, high, Unlikely), Last(low, mode - 1, Unlikely));
        return Math.Min(Sum(up, high, 1) + Sum(down, low, -1), 1);

        // Whether split x is as unlikely as the observed one or less: by the logs of their chances when they are
        // further apart than rounding could make them (FisherNearTie), otherwise exactly (as likely counts).
        bool Unlikely(long x)
        {
            var difference = Relative(x) - observed;
            return Math.Abs(difference) > FisherNearTie || Math.Abs(x - count) > FisherTerms ? difference <= 0 : NoMoreLikely(x);
        }

        // Exactly, in whole numbers: neighbouring splits' chances differ by the ratio above, so those of x and of the
        // observed split by the product of the ratios between them, which is compared with 1. Splits far apart in a near
        // symmetric table can be nearly as likely: 0 and 7 of 7 events against windows of 100,000,004 and 100,000,003
        // differ by 7e-8 in their logs, which a rounding allowance of 1e-7 took for a tie, counting the more likely one
        // too (0.0156 for 0.0078). At most FisherTerms ratios, multiplied in halves.
        bool NoMoreLikely(long x)
        {
            var (from, to) = (Math.Min(x, count), Math.Max(x, count));
            var rising = Product(from, to, j => (System.Numerics.BigInteger)(k - j) * (total - j));
            var falling = Product(from, to, j => (System.Numerics.BigInteger)(j + 1) * (rest + j + 1));
            // The later split's chance over the earlier one's is rising / falling.
            return x >= count ? rising <= falling : falling <= rising;
        }

        static System.Numerics.BigInteger Product(long from, long to, Func<long, System.Numerics.BigInteger> factor) =>
            (to - from) switch
            {
                0 => System.Numerics.BigInteger.One,
                1 => factor(from),
                var length => Product(from, from + (length / 2), factor) * Product(from + (length / 2), to, factor),
            };

        // The chances of the splits from `from` to `to` (one way), until the rest can't change the sum.
        double Sum(long from, long to, int step)
        {
            var sum = 0.0;
            for (var (x, terms) = (from, 0); (step > 0 ? x <= to : x >= to) && terms < FisherTerms; x += step, terms++)
            {
                var term = Math.Exp(atMode + Relative(x));
                sum += term;
                if (term <= sum * 1e-17)
                {
                    break;
                }
            }

            return sum;
        }

        // The first x from a to b (rising) where test holds, test holding from there on; past b when none.
        static long First(long a, long b, Func<long, bool> test)
        {
            var (lo, hi) = (a, b + 1);
            while (lo < hi)
            {
                var mid = lo + ((hi - lo) / 2);
                (lo, hi) = test(mid) ? (lo, mid) : (mid + 1, hi);
            }

            return lo;
        }

        // The last x from a to b (rising) where test holds, test holding up to there; before a when none.
        static long Last(long a, long b, Func<long, bool> test)
        {
            var (lo, hi) = (a - 1, b);
            while (lo < hi)
            {
                var mid = hi - ((hi - lo) / 2);
                (lo, hi) = test(mid) ? (mid, hi) : (lo, mid - 1);
            }

            return lo;
        }
    }

    // The most terms of each tail FisherExact sums, so twice this in all: they shrink at least as fast as a geometric
    // series once past the mode's few standard deviations, which are few events when it is used (an expected cell under
    // MinExpectedEvents); the bound keeps any table inside the deadline without a cancellation check in the loop.
    private const int FisherTerms = 10_000;

    // How far apart (ln) the chances of two splits FisherExact compares by their logs must be to be told apart that way:
    // closer, they are compared exactly. The logs are good to about 1e-12 (the table turned, every factorial ratio is
    // at most its smallest margin apart), so this is ample.
    private const double FisherNearTie = 1e-7;

    /// <summary>
    /// ln(<paramref name="y"/>! / <paramref name="x"/>!), from the factors between them: past the small factorials, as
    /// ln Γ(a + d) − ln Γ(a) (a = x + 1, d = y − x) by Stirling's series written as (a − ½) ln(1 + d/a) + d (ln(a + d) − 1)
    /// plus its corrections' difference, which is about d ln y in size rather than y ln y, so as precise for 10^9 and
    /// 10^9 − 4 as for 10 and 6.
    /// </summary>
    private static double LogFactorialRatio(long y, long x)
    {
        if (y < x)
        {
            return -LogFactorialRatio(x, y);
        }

        if (y == x)
        {
            return 0;
        }

        if (x < SmallLogFactorials.Length)
        {
            return LogFactorial(y) - SmallLogFactorials[x];
        }

        var (a, d) = ((double)x + 1, (double)(y - x));
        return ((a - 0.5) * LogOnePlus(d / a)) + (d * (Math.Log(a + d) - 1)) + StirlingCorrection(a + d) - StirlingCorrection(a);
    }

    // ln Γ(z) less (z − ½) ln z − z + ½ ln 2π, for z past the small factorials (the next term is under 1e-20 there).
    private static double StirlingCorrection(double z) => (1 / (12 * z)) - (1 / (360 * z * z * z)) + (1 / (1260 * z * z * z * z * z));

    // ln(1 + u), precise for small u, where Math.Log(1 + u) loses u's digits to the rounding of 1 + u.
    private static double LogOnePlus(double u)
    {
        var w = 1 + u;
        return w == 1 ? u : Math.Log(w) * u / (w - 1);
    }

    private static readonly double[] SmallLogFactorials = [.. Enumerable.Range(0, 256).Select(n => Enumerable.Range(1, n).Sum(i => Math.Log(i)))];

    // ln(n!): summed up to 255, Stirling's series past that (error far under 1e-10).
    private static double LogFactorial(long n)
    {
        if (n < SmallLogFactorials.Length)
        {
            return SmallLogFactorials[n];
        }

        var x = (double)n;
        return (x * Math.Log(x)) - x + (0.5 * Math.Log(2 * Math.PI * x)) + (1 / (12 * x)) - (1 / (360 * x * x * x));
    }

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

    // One row of a property's counts as a result (its z-score set once judged), or null for a value that a filter can't
    // name (an object or array).
    private static RateChangeRowDto? Row(Property property, object?[] row, long events, long baselineEvents, int? labelColumn)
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
            PropertyDto(property), value, labelColumn is { } label ? row[label] as string : null, count, baseline, share, baselineShare, share - baselineShare,
            baselineShare > 0 ? share / baselineShare : null, ZScore: null, Significant: false);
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

    /// <summary>
    /// The two windows as TQL: conditions on <c>@Timestamp</c> (written by the server, so always valid). The windows
    /// differ (the endpoint refuses the same one twice), so their two counts are different columns.
    /// </summary>
    private sealed class Windows(TimeWindow spike, TimeWindow baseline, Region[] regions)
    {
        private readonly string _inSpike = In(spike.From, spike.To);
        private readonly string _inBaseline = In(baseline.From, baseline.To);

        // For each window (spike, then baseline), the first and last of SpanParts equal parts of its region that the
        // events are in: the least and the most of each event's part (SpanParts outside the region for the least, -1 for
        // the most).
        // Parsed one at a time: a query's text is at most 4096 characters.
        private readonly Aggregate[] _parts =
        [
            .. regions.SelectMany(region => new[] { Parse($"min({PartOf(region, SpanParts)})"), Parse($"max({PartOf(region, -1)})") }),
        ];

        // When the windows overlap, each window's events in its region (Judged).
        private readonly string _judged = string.Concat(regions.Where(r => r.Hole is not null).Select(region => $", sum(if {InAny(region.Pieces)} then 1 else 0)"));

        // The columns after the windows' counts: each window's events in its region, of the windows with a hole (the
        // others' are their counts).
        private readonly int _first = 3 + regions.Count(r => r.Hole is not null);

        /// <summary>
        /// <c>select</c> the events in the spike window, then in the baseline window (when they overlap, then in each
        /// one's region; then <c>first(@MessageTemplate)</c> when <paramref name="labelled"/>; for an attribute or
        /// resource key, then the first and last of <see cref="SpanParts"/> parts of each window's region its events are in)
        /// <c>group by</c> <paramref name="property"/>, the groups whose share changed most first: by the square of the
        /// change, which orders as its size does, or, with <paramref name="judged"/> (the regions' events, when the windows
        /// overlap), by the larger of that and the square of its change as judged (each region's events), so a value whose
        /// judged change is large is fetched however little its listed shares moved; ties by events in the spike window,
        /// then by value, so every store keeps the same ones. A change is worked out as (a·M − b·N) / N / M (a of N
        /// events against b of M), not a / N − b / M: its numerator is exact while each window's events times the other's
        /// total are under 2^53, so a change and its opposite (red up as far as blue went down) square to the same number
        /// and tie, rather than being ordered by rounding. No <c>limit</c> of its own: the rows read are the
        /// aggregation's <see cref="EventAggregation.Limit"/>, one past which the store reads to tell whether there are more.
        /// </summary>
        public AggregateQuery PerValue(Property property, long events, long baselineEvents, Judged? judged, bool labelled)
        {
            var spikeCount = $"sum(if {_inSpike} then 1 else 0)";
            var baselineCount = $"sum(if {_inBaseline} then 1 else 0)";
            var change = Change(spikeCount, events, baselineCount, baselineEvents);
            var label = labelled ? ", first(@MessageTemplate)" : "";
            var query = TqlParser.ParseAggregate(
                $"select {spikeCount}, {baselineCount}{_judged}{label} order by {change} * {change} desc");
            var order = query.OrderBy[0];
            if (judged is { } totals)
            {
                // Built from its parts: the whole would be longer than a query's text may be.
                string InRegion(int w, string count) => regions[w].Hole is null ? count : $"sum(if {InAny(regions[w].Pieces)} then 1 else 0)";
                var judgedChange = Change(InRegion(0, spikeCount), totals.Events, InRegion(1, baselineCount), totals.BaselineEvents);
                var listed = (Operand)order.Key;
                var asJudged = (Operand)TqlParser.ParseAggregate($"select count(*) order by {judgedChange} * {judgedChange} desc").OrderBy[0].Key;
                order = order with { Key = new Conditional(new ValueComparison(listed, ComparisonOperator.GreaterThanOrEqual, asJudged, default), listed, asJudged, default) };
            }

            var group = new PropertyGroup(property, default);
            return query with
            {
                Aggregates = property is BuiltInProperty ? query.Aggregates : [.. query.Aggregates, .. _parts],
                GroupBy = [group],
                OrderBy = [order, new OrderKey(query.Aggregates[0], Descending: true, default), new OrderKey(group, Descending: false, default)],
            };
        }

        /// <summary>A row's events (<see cref="PerValue"/>) as its change is judged (<see cref="RateChangeEndpoints.Judged"/>).</summary>
        public Judged JudgedOf(object?[] row)
        {
            var column = 3;
            long In(int w) => Count(row[regions[w].Hole is null ? 1 + w : column++]);
            return new(In(0), In(1));
        }

        /// <summary>An attribute's or resource key's row's events (<see cref="PerValue"/>) in each part of each window's region.</summary>
        public Parts[] PartsOf(object?[] row)
        {
            var first = _first;
            return [.. Enumerable.Range(0, 2).Select(w => new Parts((int)PartNumber(row[first + (2 * w)]), (int)PartNumber(row[first + (2 * w) + 1])))];
        }

        // A column's number (-1 when missing: no events).
        private static long PartNumber(object? value) => value is double number && double.IsFinite(number) ? (long)number : -1;

        // The part (of SpanParts) of its region an event is in, as TQL; outside it, outside.
        private static string PartOf(Region region, int outside) =>
            $"if {InAny(region.Pieces)} then " + Enumerable.Range(0, SpanParts - 1).Reverse().Aggregate(
                (SpanParts - 1).ToString(CultureInfo.InvariantCulture),
                (rest, k) => $"(if @Timestamp < '{Text(region.PartEnd(k))}' then {k.ToString(CultureInfo.InvariantCulture)} else {rest})")
            + $" else {outside.ToString(CultureInfo.InvariantCulture)}";

        private static Aggregate Parse(string aggregate) => TqlParser.ParseAggregate("select " + aggregate).Aggregates[0];

        /// <summary>The column a labelled row's message template is in.</summary>
        public int LabelColumn => _first;

        // A window may have no events: dividing by 1 keeps its counts (all 0) at 0.
        private static string Number(long count) => Math.Max(count, 1).ToString(CultureInfo.InvariantCulture);

        // The change in share of a value on `count` of `events` against `baselineCount` of `baselineEvents` (PerValue).
        private static string Change(string count, long events, string baselineCount, long baselineEvents) =>
            $"(({count} * {Number(baselineEvents)} - {baselineCount} * {Number(events)}) / {Number(events)} / {Number(baselineEvents)})";

        /// <summary>A condition on <c>@Timestamp</c>: from <paramref name="from"/> (included) to <paramref name="to"/>.</summary>
        public static string In(DateTimeOffset from, DateTimeOffset to) => $"@Timestamp >= '{Text(from)}' and @Timestamp < '{Text(to)}'";

        // A condition on @Timestamp: in one of some ranges (none: never).
        private static string InAny(IEnumerable<TimeWindow> ranges)
        {
            var conditions = ranges.Select(r => $"({In(r.From, r.To)})").ToList();
            return conditions.Count == 0 ? "1 = 0" : conditions.Count == 1 ? conditions[0] : "(" + string.Join(" or ", conditions) + ")";
        }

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
    /// <paramref name="ZScore"/> (the two-proportion z-score of the change; when the windows overlap, of each window's
    /// events outside the other, each event counted once; null when a window had no events, or, overlapping, one had
    /// none outside the other) and <paramref name="Significant"/> (<see cref="IsSignificant"/>, against
    /// <see cref="SignificantZ"/> of the properties compared times its property's values that could be significant, all of
    /// them, fetched or not; never when the windows overlap and one has no events outside the other). <paramref name="Value"/> is
    /// text for a text built-in or resource key, a number for <c>@EventType</c>, and the JSON value for an attribute;
    /// <paramref name="Label"/> is an <c>@EventType</c>'s message template.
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
        await _analyses.WaitAsync(wait, cancellationToken) ? new Analysis(_analyses, cancellationToken) : null;

    public void Dispose() => _analyses.Dispose();

    /// <summary>
    /// An admitted analysis: runs its store queries <see cref="QueriesPerAnalysis"/> at a time; disposing it ends its
    /// turn. Its queries take <see cref="Token"/>, which the first query that fails (other than by being cancelled)
    /// cancels, so the others stop rather than run on unread; the analysis awaits all it started (<see cref="WhenAll"/>)
    /// before it ends, and fails with that first failure.
    /// </summary>
    public sealed class Analysis(SemaphoreSlim analyses, CancellationToken cancellationToken) : IDisposable
    {
        private readonly SemaphoreSlim _queries = new(QueriesPerAnalysis);
        private readonly CancellationTokenSource _failed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        private ExceptionDispatchInfo? _failure;
        private int _disposed;

        /// <summary>The request's cancellation, and a failed query's.</summary>
        public CancellationToken Token => _failed.Token;

        /// <summary>
        /// Runs <paramref name="query"/> once one of this analysis' slots is free. Whatever it throws once
        /// <see cref="Token"/> is cancelled is its cancellation: a store may report a query it stopped as an error of its
        /// own (a server's "query was cancelled"), which isn't why the analysis failed.
        /// </summary>
        public async Task<T> RunAsync<T>(Func<Task<T>> query, CancellationToken cancellationToken)
        {
            await _queries.WaitAsync(cancellationToken);
            try
            {
                return await query();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (_failed.IsCancellationRequested || cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ex.Message, ex, _failed.Token);
                }

                if (Interlocked.CompareExchange(ref _failure, ExceptionDispatchInfo.Capture(ex), null) is null)
                {
                    await _failed.CancelAsync();
                }

                throw;
            }
            finally
            {
                _queries.Release();
            }
        }

        /// <summary>
        /// Awaits all of <paramref name="tasks"/> (this analysis' queries, or work that runs them), then throws the
        /// first query failure (<see cref="RunAsync"/>), not whichever of theirs comes first: one that failed stops the
        /// others, which end cancelled.
        /// </summary>
        public async Task WhenAll(params Task[] tasks)
        {
            try
            {
                await Task.WhenAll(tasks);
            }
            catch when (Volatile.Read(ref _failure) is { } failure)
            {
                failure.Throw();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _queries.Dispose();
                _failed.Dispose();
                analyses.Release();
            }
        }
    }
}
