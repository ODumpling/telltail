using System.Runtime.InteropServices;
using TellTail.Data.Alerts;

namespace TellTail.Alerts.Anomaly;

/// <summary>
/// The expected value of a series at one time, from its baseline: <see cref="Lower"/> and <see cref="Upper"/> are
/// <see cref="Expected"/> ∓ N × <see cref="Spread"/> for the rule's sensitivity N.
/// </summary>
/// <param name="Source">
/// <c>w</c>: learned from the same hour of the week; <c>d</c>: from the same hour of other days; <c>a</c>: from all hours
/// since a level shift.
/// </param>
public sealed record AnomalyBand(double Expected, double Spread, double Lower, double Upper, char Source);

/// <summary>
/// The anomaly baseline: robust, seasonal and cheap. A series' history is cut into window-wide buckets (each one value of
/// the rule's query, as one evaluation computes it), and each bucket goes to the hour of the week (UTC) its middle falls
/// in: 168 slots. For each slot:
/// <list type="bullet">
/// <item>with values from at least <see cref="MinPeriods"/> different weeks: the median of each week's median is the
/// expected value (source <c>w</c>), so one week's incident is one vote however many windows it filled; with up to
/// <see cref="MaxReferenceWeeks"/> weeks, the daily profile's median counts as one more week;</item>
/// <item>otherwise, with values from at least <see cref="MinPeriods"/> different days at that hour of the day, on weekdays
/// for a weekday slot and on weekends (Saturday and Sunday, UTC) for a weekend one: the median of those (a daily profile,
/// while there is too little history for a weekly one; source <c>d</c>). As it can't tell a weekly pattern from noise
/// yet, its spread is widened by how far that hour's days of the week differ from each other, beyond what noise
/// explains;</item>
/// <item>otherwise nothing is expected there (no anomaly can fire in that hour yet).</item>
/// </list>
/// The spread is the slot's values' median absolute deviation × <see cref="MadScale"/> (a standard deviation for
/// normal data, but not thrown by outliers; for a weekly slot, the median over its weeks of each one's around the expected
/// value). A slot of few values (fewer than <see cref="PoolValues"/>: a 1h window has one per week or day) can't tell its
/// spread well on its own: it takes the deviations (each from its own slot's median) of other slots whose typical level
/// is within 2× of its own (<see cref="SimilarLevels"/>), the same hour on the nearest days first, then the nearest hours
/// of the day, until there are <see cref="PoolValues"/> values, so busy hours' noise doesn't widen quiet ones and the
/// other way round. An hour of the day joins only if its noise (the root mean square of its deviations, the largest
/// <see cref="NoiseTrim"/> left out, smoothed over the hours either side) is within <see cref="SimilarNoise"/>× of this
/// hour's: a series at one level that is noisy by day and calm at night keeps each its own. If those are too few, it also
/// takes the others', rescaled to this slot's level (a value's deviation in proportion to its level, a count's to its
/// square root). It uses its own only when they are clearly wider (more than twice the pooled spread, from at least
/// <see cref="OwnSpreadValues"/> values: fewer can't tell a noisier hour from one outlier). As the expected value is
/// itself a median of few values, the spread is widened by how far that is typically off: × √(1 + π / 2n) for n values
/// (√1.5 for 2). On normally distributed values, about 0.3% of windows fall outside N = 3 spreads, as for a known mean
/// and deviation.
/// The spread is at least a floor, so a flat series doesn't fire on noise: <see cref="RelativeFloor"/> of the expected
/// value and of the series' typical size (the median of its absolute values over all hours) and, for counts,
/// √expected (at least 1: the noise of events arriving at random). A value deviates when it is more than N spreads from
/// the expected value in the rule's direction, and by at least the rule's least deviation.
/// Before that, what isn't the series' normal is left out: a count's outages (<see cref="WithoutOutages"/>: traffic that
/// stops keeps firing and isn't learned as normal) and past multi-day incidents (<see cref="WithoutIncidents"/>: days off
/// from their hours' usual and from the same day of other weeks, so they don't widen their hours' bands).
/// A lasting change of level (a third or more of the last 21, 14 or 7 days outside the bands learned from before them,
/// on one side, and still so in the last day) is learned from where it started (<see cref="ShiftedAt"/>; hours it has
/// too little of take the other daily profile, or all its values), so it fires for two or three days and then becomes
/// the new normal, until it fills the lookback, rather than firing until the weeks' medians catch up and then flapping.
/// A second step is learned from its own start once it has held two days (not both levels as one); a trend, or an
/// incident that comes and goes on many windows, isn't a level, and isn't learned as one.
/// </summary>
public static class AnomalyModel
{
    /// <summary>Scales a median absolute deviation to a standard deviation (for normally distributed values).</summary>
    public const double MadScale = 1.4826;

    /// <summary>The spread is at least this share of the expected value and of the series' typical size.</summary>
    public const double RelativeFloor = 0.05;

    /// <summary>A slot needs values from this many weeks (else, days) to expect anything.</summary>
    public const int MinPeriods = 2;

    /// <summary>
    /// A slot with fewer values than this (a 1h window has one a week) also takes its spread from the nearest hours of
    /// the week at a similar level, until there are this many.
    /// </summary>
    public const int PoolValues = 120;

    /// <summary>
    /// When the hours at a similar level have fewer values than this, others (rescaled) are pooled too, up to this many.
    /// </summary>
    public const int MinPoolValues = 60;

    /// <summary>A slot of fewer pooled values uses its own spread only from this many values (see <see cref="AnomalyModel"/>).</summary>
    public const int OwnSpreadValues = 5;

    /// <summary>Two slots' levels are similar (their deviations pool as they are) within this ratio.</summary>
    public const double SimilarLevels = 2;

    /// <summary>
    /// A value series' level for pooling is at least this share of its typical size, so the hours of a series around 0
    /// count as similar.
    /// </summary>
    public const double LevelFloor = 0.25;

    /// <summary>Pooled deviations past this many pooled spreads (a past incident's) are left out of it.</summary>
    public const double TrimSpreads = 5;

    /// <summary>
    /// An hour of the day pools with a slot's own only if its noise is within this ratio of that hour's (see <see cref="AnomalyModel"/>):
    /// a time of day that is noisier (or quieter) than another at the same level keeps its own.
    /// </summary>
    public const double SimilarNoise = 2;

    /// <summary>The share of an hour's largest deviations (an incident's) left out when comparing its noise to others'.</summary>
    public const double NoiseTrim = 0.15;

    /// <summary>A weekly slot with values from this many weeks or fewer counts its daily profile as one more week.</summary>
    public const int MaxReferenceWeeks = 3;

    /// <summary>The spans of recent history a level shift is looked for in, the longest first (see <see cref="ShiftedAt"/>).</summary>
    public static readonly TimeSpan[] ShiftSpans = [TimeSpan.FromDays(21), TimeSpan.FromDays(14), TimeSpan.FromDays(7)];

    /// <summary>
    /// A level shift puts more than this share of a span's values outside the bands learned from before it, on one side
    /// (see <see cref="ShiftedAt"/>): normal values are about 0.3% of the time, a shift of 1.5× with its noise 1.5× too
    /// about 70%.
    /// </summary>
    public const double ShiftShare = 1.0 / 3;

    /// <summary>A level shift is looked for only in at least this many values.</summary>
    public const int MinShiftValues = 24;

    /// <summary>
    /// A series that shifted again since a shift learns the later level once it is this long (see <see cref="ShiftedAt"/>):
    /// before, the new step fires as the first did.
    /// </summary>
    public static readonly TimeSpan MinLevel = TimeSpan.FromDays(2);

    /// <summary>
    /// Since a shift, values whose rank correlation with time is at least this (or at most minus this) are a trend, not a
    /// level, and aren't learned as one (see <see cref="ShiftedAt"/>).
    /// </summary>
    public const double TrendCorrelation = 0.7;

    /// <summary>
    /// A value within this many spreads of what the bands before a shift expected is still at the old level (see
    /// <see cref="ShiftedAt"/>): an incident that comes and goes leaves many of them, a shift next to none.
    /// </summary>
    public const double OldLevel = 1.5;

    /// <summary>A count at most this share of what its hour usually has is part of an outage (see <see cref="WithoutOutages"/>).</summary>
    public const double OutageShare = 0.01;

    /// <summary>
    /// An hour's usual count (to find outages by) is from its values over <see cref="OutageShare"/> of its value at this
    /// quantile: an outage is left out until it is all but a tenth of that hour's values in the lookback (see
    /// <see cref="WithoutOutages"/>).
    /// </summary>
    public const double OutageQuantile = 0.9;

    /// <summary>An outage is looked for only in hours that usually have at least this many (per window).</summary>
    public const double OutageLevel = 5;

    /// <summary>
    /// How long after a firing's start a count may have stopped (or its level shifted) for that to be what it fired on
    /// (see <see cref="Stop"/>).
    /// </summary>
    public static readonly TimeSpan StopFiring = TimeSpan.FromDays(1);

    /// <summary>The shortest outage (see <see cref="WithoutOutages"/>).</summary>
    public static readonly TimeSpan MinOutage = TimeSpan.FromHours(1);

    /// <summary>An outage is at least this many windows long.</summary>
    public const int MinOutageWindows = 3;

    /// <summary>A day is an incident's this many times as far off as days usually are (see <see cref="WithoutIncidents"/>).</summary>
    public const double IncidentSpreads = 5;

    /// <summary>Incident days are left out only while they are at most this share of the days.</summary>
    public const double MaxIncidentShare = 0.45;

    /// <summary>The smallest spread at all, so a series of zeros doesn't divide by zero.</summary>
    public const double MinSpread = 1e-9;

    private const int DailyGroups = 48;

    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    // Each slot's Nearest, made once.
    private static readonly List<int[]>[] NearestHours = [.. Enumerable.Range(0, BaselineSlots.Count).Select(Nearest)];

    /// <summary>The hour of the week (UTC) <paramref name="at"/> falls in: 0 is Sunday 00:00–01:00.</summary>
    public static int Slot(DateTimeOffset at) => ((int)at.UtcDateTime.DayOfWeek * 24) + at.UtcDateTime.Hour;

    /// <summary>The hour of the week of a window ending at <paramref name="end"/>: the hour its middle falls in.</summary>
    public static int SlotOf(DateTimeOffset end, TimeSpan window) => Slot(end - (window / 2));

    /// <summary>
    /// Learns a series' slots from its values: one per window-wide bucket (by the bucket's start), already filled with
    /// 0 for buckets without events where the query counts. <paramref name="counts"/>: the query counts (its spread is
    /// at least √expected). Outages (of a count) and past incidents are left out (<see cref="WithoutOutages"/>,
    /// <see cref="WithoutIncidents"/>), and a series whose level has shifted (<see cref="ShiftedAt"/>) learns only from
    /// since it did (<see cref="BaselineSlots.ShiftedAt"/>). A count that is stopped at the end says where it stopped, and
    /// whether its outage is learned as normal yet (<see cref="Stopped"/>).
    /// </summary>
    public static BaselineSlots Learn(IEnumerable<(DateTimeOffset Start, double Value)> values, TimeSpan window, bool counts)
    {
        var list = values.Where(v => double.IsFinite(v.Value)).OrderBy(v => v.Start).ToList();
        var all = list;
        if (counts)
        {
            list = WithoutOutages(list, window);
        }

        var clean = WithoutIncidents(list, window, counts);
        BaselineSlots slots;
        if (ShiftedAt(clean, window, counts) is not { } from)
        {
            // Hours a long outage left too few days of take the other daily profile's, or all values, as after a shift.
            slots = LearnAll(CollectionsMarshal.AsSpan(clean), window, counts, fill: list.Count < all.Count);
        }
        else
        {
            // The incidents since the shift only: days of the level before it would move what is usual, and leave out others.
            var since = list.FindIndex(v => v.Start >= from);
            slots = LearnAll(CollectionsMarshal.AsSpan(WithoutIncidents(list[since..], window, counts)), window, counts, fill: true) with { ShiftedAt = from };
        }

        return counts ? Stopped(all, slots, window) : slots;
    }

    /// <summary>
    /// <paramref name="slots"/> with where the count stopped, when it is stopped at the end of <paramref name="all"/>: its
    /// values at the end each at most <see cref="OutageShare"/> of what its hour of the day (on weekdays, or on weekends)
    /// usually has (as <see cref="WithoutOutages"/> finds it, from all its values), with at least
    /// <see cref="MinOutage"/> and <see cref="MinOutageWindows"/> of them in hours that usually have at least
    /// <see cref="OutageLevel"/>, from the first of those. <see cref="BaselineSlots.StoppedAt"/> when its outage is learned as normal (one of those
    /// hours now expects at most that share of its usual count) and is at least half the values: it has stopped for most of
    /// the lookback; else <see cref="BaselineSlots.OutageSince"/> (still an outage: it fires in the hours that usually have
    /// traffic, and hours that usually have few can't tell it from their usual). Each hour is judged by its own usual count,
    /// so a count that is busy by day and quiet at night (or on weekends) is found stopped as soon as one that isn't.
    /// </summary>
    private static BaselineSlots Stopped(List<(DateTimeOffset Start, double Value)> all, BaselineSlots slots, TimeSpan window)
    {
        if (all.Count == 0)
        {
            return slots;
        }

        var levels = Levels(all, window);
        double Level(int i) => levels[Daily(SlotOf(all[i].Start + window, window))];
        var from = all.Count;
        while (from > 0 && all[from - 1].Value <= OutageShare * Level(from - 1))
        {
            from--;
        }

        // As the hours that usually have traffic see it: long enough in those alone (a chance 0 next to an idle night isn't
        // an outage), and from the first of them (not the idle hours before it, at 0 at any level).
        var busy = Enumerable.Range(from, all.Count - from).Where(i => Level(i) >= OutageLevel).ToList();
        if (busy.Count < MinOutageWindows || window * busy.Count < MinOutage)
        {
            return slots;
        }

        var learned = busy.Any(i => slots.Expected[SlotOf(all[i].Start + window, window)] is { } expected && expected <= OutageShare * Level(i));
        var at = all[busy[0]].Start;
        return learned && all.Count - from >= all.Count / 2 ? slots with { StoppedAt = at } : slots with { OutageSince = at };
    }

    /// <summary>
    /// Where the level of a series (<paramref name="values"/>, oldest first) shifted, if it did in one of its last
    /// <see cref="ShiftSpans"/> (the longest first): when more than <see cref="ShiftShare"/> of a span's values are outside
    /// (on the same side) the bands (N = 3) learned from the history before the span, and its last day at least half as
    /// often, the start of the stretch of them most often outside on that side (each value outside counting 1 −
    /// <see cref="ShiftShare"/>, each other one −<see cref="ShiftShare"/>), once that is at least <see cref="ShiftShare"/>
    /// of the span ago (a count's windows that expect 0 and have 0 aren't judged, so one with traffic in few hours needs as
    /// much calendar time as one with traffic in all); and then where it last settled, if it shifted
    /// again since (a second step: the latest level at least <see cref="MinLevel"/> long, see <see cref="Level"/>). Null if in
    /// none, or with too little history to tell (a span is looked at only with over a day before it). Each span is judged
    /// by the history before it, so a shift is found while that history is all (the longest span over it) or mostly (a
    /// shorter one) of the old level, until the new level fills the lookback. A stretch that has ended (its last day back
    /// inside) isn't one, nor one that trends (<see cref="TrendCorrelation"/>: a trend is learned in steps, as each
    /// stretch of it settles, or not at all) or that is still often at the old level in the hours it moved (an incident that
    /// comes and goes, <see cref="OldLevel"/>).
    /// </summary>
    public static DateTimeOffset? ShiftedAt(List<(DateTimeOffset Start, double Value)> values, TimeSpan window, bool counts)
    {
        if (values.Count == 0)
        {
            return null;
        }

        var end = values[^1].Start + window;
        var lastDay = values.FindIndex(v => v.Start >= end - TimeSpan.FromDays(1));
        foreach (var span in ShiftSpans)
        {
            var recent = end - span;
            if (values[0].Start >= recent - TimeSpan.FromDays(1))
            {
                continue;
            }

            var first = values.FindIndex(v => v.Start >= recent);
            var before = LearnAll(CollectionsMarshal.AsSpan(values)[..first], window, counts);
            var sides = new int?[values.Count - first];
            var idle = new bool[values.Count - first];
            var (above, below, judged) = Outside(values, first, before, window, counts, sides, idle);
            var outside = Math.Max(above, below);
            if (judged < MinShiftValues || outside <= judged * ShiftShare)
            {
                continue;
            }

            // Still shifted: its last day at least half as often outside on that side as the whole span (a count's last day
            // of traffic, when its last day was idle: a weekend without any).
            var side = above > below ? 1 : -1;
            var last = sides[(lastDay - first)..].Where(s => s is not null).ToList();
            if (last.Count == 0 && counts)
            {
                var latest = values[first + Array.FindLastIndex(sides, s => s is not null)].Start + window;
                last = [.. sides[(values.FindIndex(first, v => v.Start >= latest - TimeSpan.FromDays(1)) - first)..].Where(s => s is not null)];
            }

            if (last.Count == 0 || (double)last.Count(s => s == side) / last.Count < (double)outside / judged / 2)
            {
                continue;
            }

            var (score, best, at) = (0.0, double.MinValue, first);
            for (var i = sides.Length - 1; i >= 0; i--)
            {
                if (sides[i] is { } s)
                {
                    score += s == side ? 1 - ShiftShare : -ShiftShare;
                    if (score > best)
                    {
                        (best, at) = (score, first + i);
                    }
                }
            }

            // From just after the last value judged before it (hours the bands before had too little of are judged by none;
            // idle ones were, and are the same at either level).
            while (at > first && sides[at - first - 1] is null && !idle[at - first - 1])
            {
                at--;
            }

            // And it has lasted that share of the span in calendar time too: a count with traffic in few hours (weekdays 9
            // to 17 only) has its share judged by those hours, so it would otherwise learn an incident of two of its days.
            if (end - values[at].Start < span * ShiftShare)
            {
                continue;
            }

            if (Level(values, at, before, window, counts, side) is { } level)
            {
                return values[level].Start;
            }
        }

        return null;
    }

    /// <summary>
    /// Where the level a shift found at <paramref name="from"/> (on <paramref name="side"/> of the bands
    /// <paramref name="before"/> it) settled: the start of its last stretch at one level, when it shifted again since
    /// (<see cref="Split"/>), once that is <see cref="MinLevel"/> long; null if what follows <paramref name="from"/> isn't a
    /// level at all: it trends (<see cref="TrendCorrelation"/>), or it is an incident that comes and goes
    /// (<see cref="Intermittent"/>). Each value is measured from what <paramref name="before"/> expected, as a ratio (a
    /// series that is always positive: log value / expected, log (value + 1) / (expected + 1) for a count) and in its
    /// spreads: a series' shape (its hours, its noise) is much the same before and after a shift, so what is left is its
    /// level. A second level is one each hour of the day (on weekdays, or on weekends) moved to, most of them the same way,
    /// so a week's pattern (its weekdays and weekend, in the series' own time zone) after a single step isn't one.
    /// </summary>
    private static int? Level(List<(DateTimeOffset Start, double Value)> values, int from, BaselineSlots before, TimeSpan window, bool counts, int side)
    {
        var (index, z, ratio, daily) = (new List<int>(values.Count - from), new List<double>(values.Count - from), new List<double>(values.Count - from), new List<int>(values.Count - from));
        var positive = true;
        for (var i = from; i < values.Count; i++)
        {
            var (start, value) = values[i];
            if (Expect(before, start + window, window, out var expected, out var spread))
            {
                index.Add(i);
                z.Add((value - expected) / spread);
                daily.Add(Daily(SlotOf(start + window, window)));
                positive &= counts || (value > 0 && expected > 0);
                ratio.Add(positive ? Math.Log(counts ? (Math.Max(value, 0) + 1) / (Math.Max(expected, 0) + 1) : value / expected) : 0);
            }
        }

        // Where a series is always positive, its level is also judged by its ratio to what was expected: a step × k moves
        // every hour by the same log k, however busy (in spreads, a busy hour moves further than a quiet one).
        var level = positive ? ratio : z;

        // Each later level that holds, the latest last: it starts just after the last value judged at the level before.
        var end = values[^1].Start + window;
        var (s, at) = (0, from);
        while (Split(level, z, daily, s, i => values[index[i]].Start) is { } c && end - values[index[c - 1] + 1].Start >= MinLevel)
        {
            (s, at) = (c, index[c - 1] + 1);
        }

        return z.Count - s >= MinShiftValues && ((s == 0 && Math.Abs(Trend(Residuals(level, daily, s), 0)) >= TrendCorrelation) || Intermittent(z, daily, s, side)) ? null : at;
    }

    // The latest change of level in level[from..] (each value's ratio to what was expected, or its z; `daily`: each one's
    // daily group, `time`: its start), with each hour of the day (on weekdays, or on weekends) at its own level: after a
    // step, the hours of the day can differ in how far they moved, and the weekend from the weekdays. Where splitting it
    // in two fits each daily group's two parts by their own medians best (the least sum of absolute differences; the
    // earlier part a day or more, so it has every time of day, and each at least MinShiftValues long), if the groups with
    // values in both parts moved together (Moved), both in `level` and in spreads (z, by at least one spread of the bands
    // it is measured in). Else null: the weekdays and the weekend after one step don't differ within a group, so they are
    // no second level, nor (judged by ratio) a day that is another day where the series' users are.
    private static int? Split(List<double> level, List<double> z, List<int> daily, int from, Func<int, DateTimeOffset> time)
    {
        var n = level.Count - from;
        if (n < 2 * MinShiftValues)
        {
            return null;
        }

        // Each group's values in order, and the cost of fitting each of its prefixes and suffixes by its median.
        var members = Members(level, daily, from);
        var prefix = new double[DailyGroups][];
        var suffix = new double[DailyGroups][];
        var cost = 0.0;
        for (var g = 0; g < DailyGroups; g++)
        {
            if (members[g] is { } m)
            {
                (prefix[g], suffix[g]) = (MedianCosts(m, 0, m.Count, 1), MedianCosts(m, m.Count - 1, -1, -1));
                cost += suffix[g][^1];
            }
        }

        // Moving each value from the later part to the earlier one changes only its group's cost.
        double Cost(int g, int earlier) =>
            (earlier > 0 ? prefix[g][earlier - 1] : 0) + (earlier < members[g]!.Count ? suffix[g][members[g]!.Count - earlier - 1] : 0);
        var counts = new int[DailyGroups];
        var (best, at) = (double.MaxValue, -1);
        for (var k = 1; k <= n - MinShiftValues; k++)
        {
            var g = daily[from + k - 1];
            cost += Cost(g, counts[g] + 1) - Cost(g, counts[g]);
            counts[g]++;
            if (k >= MinShiftValues && cost < best && time(from + k) - time(from) >= TimeSpan.FromDays(1))
            {
                (best, at) = (cost, from + k);
            }
        }

        return at >= 0 && Moved(level, daily, from, at, 0) && (ReferenceEquals(level, z) || Moved(z, daily, from, at, 1)) ? at : null;
    }

    // Each daily group's values of values[from..], in order.
    private static List<double>?[] Members(List<double> values, List<int> daily, int from)
    {
        var members = new List<double>?[DailyGroups];
        for (var i = from; i < values.Count; i++)
        {
            (members[daily[i]] ??= []).Add(values[i]);
        }

        return members;
    }

    // Whether values[at..] moved from values[from..at], each daily group from its own level: of the groups with values in
    // both, the median of their moves (the later part's median less the earlier part's) is more than 2 spreads of the
    // earlier part (around its groups' medians) and at least `least`, and most of them moved that way by over a spread.
    private static bool Moved(List<double> values, List<int> daily, int from, int at, double least)
    {
        var (earlier, later) = (Members(values, daily, from), new int[DailyGroups]);
        for (var i = at; i < values.Count; i++)
        {
            later[daily[i]]++;
        }

        var (moves, residuals) = (new List<double>(), new List<double>(at - from));
        for (var g = 0; g < DailyGroups; g++)
        {
            if (earlier[g] is not { } all || all.Count == later[g])
            {
                continue;
            }

            var before = all[..^later[g]];
            var middle = Median([.. before]);
            residuals.AddRange(OneValue([.. before.Select(v => Math.Abs(v - middle)).Order()]));
            if (later[g] > 0)
            {
                moves.Add(Median(all[^later[g]..]) - middle);
            }
        }

        if (moves.Count == 0 || residuals.Count == 0)
        {
            return false;
        }

        var spread = MadScale * Median(residuals);
        var step = Median(moves);
        var agree = moves.Count(d => Math.Sign(d) == Math.Sign(step) && Math.Abs(d) > spread);
        return Math.Abs(step) > 2 * spread && Math.Abs(step) >= least && agree * 2 > moves.Count;
    }

    // values[from..] less the median of its daily group's (there), so a level's hours of the day don't trend with time.
    private static List<double> Residuals(List<double> values, List<int> daily, int from)
    {
        var medians = Members(values, daily, from).Select(m => m is null ? 0 : Median([.. m])).ToArray();
        return [.. Enumerable.Range(from, values.Count - from).Select(i => values[i] - medians[daily[i]])];
    }

    // Σ |z − median| of z[from..to) (by `direction`) for each length 1, 2, …: a running median from two heaps.
    private static double[] MedianCosts(List<double> z, int from, int to, int direction)
    {
        var costs = new double[Math.Abs(to - from)];
        var lower = new PriorityQueue<double, double>();
        var upper = new PriorityQueue<double, double>();
        var (lowerSum, upperSum) = (0.0, 0.0);
        for (var (i, k) = (from, 0); i != to; i += direction, k++)
        {
            var v = z[i];
            if (lower.Count == 0 || v <= lower.Peek())
            {
                lower.Enqueue(v, -v);
                lowerSum += v;
            }
            else
            {
                upper.Enqueue(v, v);
                upperSum += v;
            }

            if (lower.Count > upper.Count + 1)
            {
                var moved = lower.Dequeue();
                (lowerSum, upperSum) = (lowerSum - moved, upperSum + moved);
                upper.Enqueue(moved, moved);
            }
            else if (upper.Count > lower.Count)
            {
                var moved = upper.Dequeue();
                (lowerSum, upperSum) = (lowerSum + moved, upperSum - moved);
                lower.Enqueue(moved, -moved);
            }

            var median = lower.Peek();
            costs[k] = (median * lower.Count) - lowerSum + upperSum - (median * upper.Count);
        }

        return costs;
    }

    // The rank correlation of z[from..] with time: near 0 for a level (however noisy), near ±1 for a steady trend.
    private static double Trend(List<double> z, int from)
    {
        var n = z.Count - from;
        var order = Enumerable.Range(from, n).OrderBy(i => z[i]).ToArray();
        var ranks = new double[n];
        for (var a = 0; a < n;)
        {
            var b = a;
            while (b + 1 < n && z[order[b + 1]] == z[order[a]])
            {
                b++;
            }

            for (var k = a; k <= b; k++)
            {
                ranks[order[k] - from] = (a + b) / 2.0;
            }

            a = b + 1;
        }

        var mean = (n - 1) / 2.0;
        var (covariance, variance) = (0.0, 0.0);
        for (var k = 0; k < n; k++)
        {
            covariance += (k - mean) * (ranks[k] - mean);
            variance += (k - mean) * (k - mean);
        }

        // Both ranks have (about) the same variance.
        return variance == 0 ? 0 : covariance / variance;
    }

    // Whether z[from..] is an incident that comes and goes rather than a level: in the hours of the day that are outside
    // on `side` at least a quarter of the time, over ShiftShare of the values are still at the old level (within
    // OldLevel of what was expected). A shift that moves only some hours leaves the others out; one that moves them all
    // leaves next to none at the old level.
    private static bool Intermittent(List<double> z, List<int> daily, int from, int side)
    {
        var (counts, outside, old) = (new int[DailyGroups], new int[DailyGroups], new int[DailyGroups]);
        for (var i = from; i < z.Count; i++)
        {
            counts[daily[i]]++;
            outside[daily[i]] += side * z[i] > 3 ? 1 : 0;
            old[daily[i]] += Math.Abs(z[i]) <= OldLevel ? 1 : 0;
        }

        var (shifted, atOld) = (0, 0);
        for (var g = 0; g < DailyGroups; g++)
        {
            if (counts[g] > 0 && outside[g] * 4 >= counts[g])
            {
                (shifted, atOld) = (shifted + counts[g], atOld + old[g]);
            }
        }

        return shifted > 0 && atOld > shifted * ShiftShare;
    }

    /// <summary>
    /// A count series' values without its outages: stretches of at least <see cref="MinOutage"/> (and
    /// <see cref="MinOutageWindows"/> windows) in a row at most <see cref="OutageShare"/> of what that hour of the day
    /// (on weekdays, or on weekends) usually has (from its values that aren't an outage's, <see cref="OutageQuantile"/>),
    /// where that is at least <see cref="OutageLevel"/>. So traffic that stops isn't learned as the new normal while its
    /// hours have some in the lookback (it keeps firing until it has been stopped for nine tenths of their days in it), and
    /// coming back isn't then an anomaly (<see cref="Learn"/> fills hours it left with too few days, as after a shift).
    /// </summary>
    public static List<(DateTimeOffset Start, double Value)> WithoutOutages(List<(DateTimeOffset Start, double Value)> values, TimeSpan window)
    {
        var levels = Levels(values, window);
        bool Out((DateTimeOffset Start, double Value) v) =>
            levels[Daily(Slot(v.Start + (window / 2)))] is var level && level >= OutageLevel && v.Value <= OutageShare * level;

        List<(DateTimeOffset Start, double Value)>? kept = null;
        for (var i = 0; i < values.Count;)
        {
            if (!Out(values[i]))
            {
                kept?.Add(values[i]);
                i++;
                continue;
            }

            var j = i;
            while (j + 1 < values.Count && values[j + 1].Start == values[j].Start + window && Out(values[j + 1]))
            {
                j++;
            }

            if (j - i + 1 < MinOutageWindows || window * (j - i + 1) < MinOutage)
            {
                kept?.AddRange(values[i..(j + 1)]);
            }
            else
            {
                kept ??= values[..i];
            }

            i = j + 1;
        }

        return kept ?? values;
    }

    // Each hour of the day's (on weekdays, or on weekends) usual count, for finding outages (Usual; 0 for one without values).
    private static double[] Levels(List<(DateTimeOffset Start, double Value)> values, TimeSpan window)
    {
        var daily = new List<double>[DailyGroups];
        foreach (var (start, value) in values)
        {
            (daily[Daily(Slot(start + (window / 2)))] ??= []).Add(value);
        }

        return [.. daily.Select(d => d is null ? 0 : Usual(d))];
    }

    // An hour's usual count, for finding outages: the median of its values that aren't an outage's (over OutageShare of
    // its OutageQuantile value), so an outage stays one until it is all but that share of the hour's values.
    private static double Usual(List<double> values)
    {
        values.Sort();
        var top = values[(int)Math.Floor(OutageQuantile * (values.Count - 1))];
        var live = values.Where(v => v > OutageShare * top).ToList();
        return live.Count == 0 ? 0 : Median(live);
    }

    /// <summary>
    /// A series' values without its past incidents: the days (24 hours back from its end, then the 24 before, …) whose
    /// level (the median of their values' differences from their hour of the day's median on weekdays, or on weekends) is
    /// more than <see cref="IncidentSpreads"/> times as far from the days' typical level as one day's level usually is
    /// from the next's (and at least one value's typical deviation within a day), when a week or more of them are in a row,
    /// or each is as far from the same day in other weeks too: a day off only from its own weekday's usual is a weekly
    /// pattern, not an incident. A stretch of such days that reaches the end is left in (a level shift,
    /// see <see cref="ShiftedAt"/>), and nothing is left out when they would be over <see cref="MaxIncidentShare"/> of the days
    /// (a series that varies that much from day to day). So a past multi-day incident doesn't set or widen its hours.
    /// </summary>
    public static List<(DateTimeOffset Start, double Value)> WithoutIncidents(List<(DateTimeOffset Start, double Value)> values, TimeSpan window, bool counts = false)
    {
        if (values.Count == 0)
        {
            return values;
        }

        var end = values[^1].Start + window;
        int Day((DateTimeOffset Start, double Value) v) => (int)((end - (v.Start + (window / 2))).Ticks / TimeSpan.TicksPerDay);

        // Then again with each hour's usual level (and each day's peers) from the days outside the first pass's week-long
        // stretches only, a shift's up to the end too: days at another level (either side of a shift, a long incident) moved
        // it, and made days at the other look off, an old weekend among them once a weekend of the new level was one of its
        // peers. (Not without its shorter ones: those may be all of an hour's days of the new level, a weekend's.)
        // A series that is always positive is judged by ratios (its logarithm): a step × k moves its busy days and its quiet
        // ones alike, so the days since it are one stretch up to the end, not busy days off and a quiet weekend that isn't.
        Func<double, double> scale = counts || values.All(v => v.Value > 0) ? v => Math.Log(Math.Max(v, 0) + (counts ? 1 : 0)) : v => v;
        if (IncidentDays(values, window, Day, scale, null, out var marked) is null || IncidentDays(values, window, Day, scale, Stretches(marked, 7), out _) is not { } sides)
        {
            return values;
        }

        // The second pass clears days the first found (each hour's level from days at another level made them look off), and
        // adds at most a day either side of one it found on that side (an incident's edge, a day partly of it): no more, as a
        // trend's old level, measured against the trend alone, would look further off still, its days up to the trend's
        // middle with it.
        for (var d = 0; d < sides.Length; d++)
        {
            var edge = (d > 0 && marked[d - 1] == sides[d]) || (d + 1 < sides.Length && marked[d + 1] == sides[d]);
            sides[d] = sides[d] == marked[d] || (marked[d] == 0 && edge) ? sides[d] : 0;
        }

        var left = sides.Count(s => s != 0);
        return left == 0 || left > sides.Length * MaxIncidentShare ? values : [.. values.Where(v => sides[Day(v)] == 0)];
    }

    // The sides of `sides` in stretches of at least `least` days in a row on the same side; 0 elsewhere.
    private static int[] Stretches(int[] sides, int least)
    {
        var kept = new int[sides.Length];
        for (var from = 0; from < sides.Length;)
        {
            var to = from;
            while (to < sides.Length && sides[to] == sides[from])
            {
                to++;
            }

            if (sides[from] != 0 && to - from >= least)
            {
                Array.Fill(kept, sides[from], from, to - from);
            }

            from = to;
        }

        return kept;
    }

    // WithoutIncidents' days (by Day, from the end): each one's side (+1, -1) if it is an incident's, else 0; null with too
    // few days to tell, or none. Each hour's usual level, and each day's peers, are taken from the days not in `excluded`
    // (if it has any). `marked`: the sides before a stretch up to the end is cleared (a shift's, not an incident).
    private static int[]? IncidentDays(
        List<(DateTimeOffset Start, double Value)> values, TimeSpan window, Func<(DateTimeOffset Start, double Value), int> day, Func<double, double> scale, int[]? excluded,
        out int[] marked)
    {
        marked = [];
        var daily = new List<double>[DailyGroups];
        var others = new List<double>[DailyGroups];
        foreach (var v in values)
        {
            var group = Daily(Slot(v.Start + (window / 2)));
            (daily[group] ??= []).Add(scale(v.Value));
            if (excluded is null || excluded[day(v)] == 0)
            {
                (others[group] ??= []).Add(scale(v.Value));
            }
        }

        var medians = daily.Select((d, g) => others[g] is { } o ? Median(o) : d is null ? 0 : Median(d)).ToArray();
        var days = day(values[0]) + 1;
        var differences = new List<double>?[days];
        foreach (var v in values)
        {
            (differences[day(v)] ??= []).Add(scale(v.Value) - medians[Daily(Slot(v.Start + (window / 2)))]);
        }

        var levels = differences.Select(d => d is { Count: >= 3 } ? Median(d) : (double?)null).ToArray();
        var known = levels.OfType<double>().ToList();

        // How much days' levels usually differ: from consecutive days' (a stretch of incident days moves only its two ends).
        var steps = Enumerable.Range(0, days - 1).Where(d => levels[d] is not null && levels[d + 1] is not null)
            .Select(d => Math.Abs(levels[d]!.Value - levels[d + 1]!.Value)).ToList();
        if (known.Count < 7 || steps.Count == 0)
        {
            return null;
        }

        // At least a value's typical deviation: within each day, around its own level (not moved by days at another level).
        var noise = differences.Select((d, i) => d is { Count: >= 3 } && levels[i] is { } level ? MadScale * Median([.. d.Select(v => Math.Abs(v - level))]) : double.NaN)
            .Where(double.IsFinite).ToList();
        var threshold = Math.Max(IncidentSpreads * MadScale * Median(steps) / Math.Sqrt(2), Median(noise));
        var center = Median([.. known]);

        // Each day's side, when off; then kept where it is a week or more in a row (no weekly pattern) or off from the same
        // day of other weeks too.
        var off = levels.Select(l => l is { } level && Math.Abs(level - center) > threshold ? Math.Sign(level - center) : 0).ToArray();
        var sides = new int[days];
        for (var d = 0; d < days; d++)
        {
            if (off[d] == 0)
            {
                continue;
            }

            var (from, to) = (d, d);
            while (from > 0 && off[from - 1] == off[d])
            {
                from--;
            }

            while (to < days - 1 && off[to + 1] == off[d])
            {
                to++;
            }

            var peers = Enumerable.Range(1, days / 7).SelectMany(w => new[] { d - (7 * w), d + (7 * w) })
                .Where(p => p >= 0 && p < days && levels[p] is not null && (excluded is null || excluded[p] == 0 || excluded[d] != 0))
                .Select(p => levels[p]!.Value).ToList();
            if (to - from + 1 >= 7 || (peers.Count > 0 && off[d] * (levels[d]!.Value - Median(peers)) > threshold))
            {
                sides[d] = off[d];
            }
        }

        // A stretch up to the end is a level shift's, not an incident.
        marked = [.. sides];
        var current = sides[0];
        for (var d = 0; d < days && current != 0 && sides[d] == current; d++)
        {
            sides[d] = 0;
        }

        return sides.Any(s => s != 0) ? sides : null;
    }

    // How many of values[from..] are above and below their bands, of how many judged; with each one's side (+1, -1, 0; null
    // with no band, or idle) into `sides`, and whether it is idle into `idle`. A count's window that expects 0 and has 0 is
    // idle, not judged: an hour without traffic can't move with a level, so a count with traffic in few hours (weekdays 9 to
    // 17 only) has its shift judged by those, not diluted by the hours that are 0 at any level.
    private static (int Above, int Below, int Judged) Outside(
        List<(DateTimeOffset Start, double Value)> values, int from, BaselineSlots slots, TimeSpan window, bool counts, int?[]? sides, bool[]? idle = null)
    {
        var (above, below, judged) = (0, 0, 0);
        for (var i = from; i < values.Count; i++)
        {
            var (start, value) = values[i];
            if (!Expect(slots, start + window, window, out var expected, out var spread))
            {
                continue;
            }

            if (counts && expected == 0 && value == 0)
            {
                idle?[i - from] = true;
                continue;
            }

            var lower = expected - (3 * spread);
            var side = value > expected + (3 * spread) ? 1 : value < (counts ? Math.Max(0, lower) : lower) ? -1 : 0;
            (above, below, judged) = (above + (side > 0 ? 1 : 0), below + (side < 0 ? 1 : 0), judged + 1);
            sides?[i - from] = side;
        }

        return (above, below, judged);
    }

    // fill: a slot with too little history of its own (and of its daily group) takes the other daily group (weekdays for
    // a weekend slot, and the other way round), or all the values (source a): for learning from a level shift, a day old.
    private static BaselineSlots LearnAll(ReadOnlySpan<(DateTimeOffset Start, double Value)> values, TimeSpan window, bool counts, bool fill = false)
    {
        var weekly = new List<(double Value, long Week)>[BaselineSlots.Count];
        var daily = new List<(double Value, long Day)>[DailyGroups];
        var dated = new List<(double Value, long Day)>(values.Length);
        var all = new List<double>(values.Length);
        foreach (var (start, value) in values)
        {
            var middle = start + (window / 2);
            var slot = Slot(middle);
            var days = (long)Math.Floor((middle - Epoch).TotalDays);
            (weekly[slot] ??= []).Add((value, (long)Math.Floor(days / 7.0)));
            (daily[Daily(slot)] ??= []).Add((value, days));
            dated.Add((value, days));
            all.Add(Math.Abs(value));
        }

        var scale = all.Count == 0 ? 0 : Median(all);

        // Each slot's values: its hour of the week's (a group of its own) or its hour of the day's on weekdays or weekends
        // (a group shared by that hour on those days).
        var groups = new Group?[BaselineSlots.Count + DailyGroups + 1];
        var dailyGroups = new Group?[DailyGroups];
        for (var d = 0; d < DailyGroups; d++)
        {
            if (daily[d] is { } day && day.Select(v => v.Day).Distinct().Count() >= MinPeriods)
            {
                dailyGroups[d] = new Group(day, counts, scale);
            }
        }

        var groupOf = new int[BaselineSlots.Count];
        var sources = new char[BaselineSlots.Count];
        for (var slot = 0; slot < BaselineSlots.Count; slot++)
        {
            (groupOf[slot], sources[slot]) = (-1, '-');
            if (weekly[slot] is { } week && week.Select(v => v.Week).Distinct().Count() >= MinPeriods)
            {
                (groupOf[slot], sources[slot]) = (slot, 'w');
                groups[slot] = new Group(week, counts, scale, dailyGroups[Daily(slot)], weekly: true);
            }
            else if (dailyGroups[Daily(slot)] is { } day)
            {
                (groupOf[slot], sources[slot]) = (BaselineSlots.Count + Daily(slot), 'd');
                groups[groupOf[slot]] = day;
            }
            else if (fill && dailyGroups[Other(Daily(slot))] is { } other)
            {
                (groupOf[slot], sources[slot]) = (BaselineSlots.Count + Other(Daily(slot)), 'd');
                groups[groupOf[slot]] = other;
            }
            else if (fill && dated.Count > 0)
            {
                (groupOf[slot], sources[slot]) = (BaselineSlots.Count + DailyGroups, 'a');
                groups[groupOf[slot]] ??= new Group(dated, counts, scale);
            }
        }

        var noiseCache = new Dictionary<string, double[]>(StringComparer.Ordinal);
        var expected = new double?[BaselineSlots.Count];
        var spread = new double?[BaselineSlots.Count];
        for (var slot = 0; slot < BaselineSlots.Count; slot++)
        {
            if (groupOf[slot] < 0)
            {
                continue;
            }

            var group = groups[groupOf[slot]]!;
            var n = group.Values.Count;
            var estimate = group.Mad;
            var level = group.Expected;
            if (n < PoolValues)
            {
                // Too few values to trust their own spread: the spread around their own medians of the nearest hours of the
                // week at a similar level (then of the others, rescaled), out to at least PoolValues values. Its own only
                // when clearly wider, from enough values not to be one outlier.
                (var pooled, level) = Pooled(slot, group, groups, groupOf, counts, noiseCache);
                estimate = n >= OwnSpreadValues && group.Mad > 2 * pooled ? group.Mad : pooled;
            }

            if (sources[slot] == 'd')
            {
                // A daily profile: also how far its days of the week differ, beyond what noise explains (a weekly pattern
                // it can't learn yet, or hours of the week that are another day where the series' users are).
                estimate = Math.Sqrt((estimate * estimate) + group.BetweenDays(estimate));
            }

            // The expected value is a median of few values itself: the spread (at least its floor; a count's from the level
            // of the hours it pooled with too, as a median of few counts is often low) widened by how far that is off, typically.
            var median = group.Expected;
            expected[slot] = median;
            var floor = Floor(counts ? Math.Max(median, level) : median, scale, counts);
            spread[slot] = Math.Max(estimate, floor) * Math.Sqrt(1 + (n <= 2 ? 0.5 : Math.PI / (2 * n)));
        }

        return new BaselineSlots(expected, spread, new string(sources));
    }

    /// <summary>The least spread for an expected value, given the series' typical size; see <see cref="AnomalyModel"/>.</summary>
    public static double Floor(double expected, double scale, bool counts) =>
        Math.Max(
            Math.Max(RelativeFloor * Math.Abs(expected), RelativeFloor * Math.Abs(scale)),
            counts ? Math.Sqrt(Math.Max(expected, 1)) : MinSpread);

    /// <summary>
    /// What <paramref name="slots"/> expect of a window ending at <paramref name="end"/>, with N =
    /// <paramref name="sensitivity"/>; null if its hour has too little history. A count's band starts at 0 at least
    /// (<paramref name="counts"/>): it can't be negative.
    /// </summary>
    public static AnomalyBand? Band(BaselineSlots slots, DateTimeOffset end, TimeSpan window, double sensitivity, bool counts = false)
    {
        var slot = SlotOf(end, window);
        if (slot >= slots.Expected.Length || slots.Expected[slot] is not { } expected || slots.Spread[slot] is not { } spread)
        {
            return null;
        }

        return new AnomalyBand(expected, spread, counts ? Math.Max(0, expected - (sensitivity * spread)) : expected - (sensitivity * spread), expected + (sensitivity * spread), slots.Sources[slot]);
    }

    /// <summary>
    /// Where a count stopped, when that is why a series firing since <paramref name="firingSince"/> no longer deviates
    /// from <paramref name="band"/> (learned from <paramref name="slots"/>) with <paramref name="value"/>: it stopped before the
    /// firing started (or within <see cref="StopFiring"/> after), and its baseline either learned the outage as normal
    /// (<see cref="BaselineSlots.StoppedAt"/>; Learned) or still finds it stopped (<see cref="BaselineSlots.OutageSince"/>:
    /// an hour whose range takes in 0, as it usually has few or varies widely), with the value at most
    /// <see cref="OutageShare"/> of what this hour expects either way (still stopped: a count that has started again since
    /// the refresh resolves on its own traffic, not on the stop). As the count stayed at or near 0 from the stop up to the
    /// refresh, a firing that started since was on the outage however long after the stop: a refresh learns the outage hour
    /// by hour, so a firing can start and resolve again on the day it does. Null otherwise.
    /// </summary>
    public static (DateTimeOffset At, bool Learned)? Stop(BaselineSlots slots, AnomalyBand band, DateTimeOffset firingSince, double? value)
    {
        if ((value ?? 0) > OutageShare * Math.Max(band.Expected, 0))
        {
            return null;
        }

        return slots.StoppedAt is { } stopped && stopped <= firingSince + StopFiring ? (stopped, true)
            : slots.OutageSince is { } outage && outage <= firingSince + StopFiring ? (outage, false)
            : null;
    }

    // What `slots` expect of a window ending at `end`, and its spread; false if its hour has too little history (Band
    // without a record per value, for judging many).
    private static bool Expect(BaselineSlots slots, DateTimeOffset end, TimeSpan window, out double expected, out double spread)
    {
        var slot = SlotOf(end, window);
        (expected, spread) = (0, 0);
        if (slot >= slots.Expected.Length || slots.Expected[slot] is not { } e || slots.Spread[slot] is not { } s)
        {
            return false;
        }

        (expected, spread) = (e, s);
        return true;
    }

    /// <summary>
    /// Whether <paramref name="value"/> deviates from <paramref name="band"/>: past its bound in
    /// <paramref name="direction"/>, and by at least <paramref name="minDeviation"/> from the expected value. No value never does.
    /// </summary>
    public static bool Deviates(AnomalyBand band, double? value, AnomalyDirection direction, double minDeviation)
    {
        if (value is not { } v || !double.IsFinite(v))
        {
            return false;
        }

        var deviation = v - band.Expected;
        var above = v > band.Upper && deviation >= minDeviation;
        var below = v < band.Lower && -deviation >= minDeviation;
        return direction switch
        {
            AnomalyDirection.Above => above,
            AnomalyDirection.Below => below,
            _ => above || below,
        };
    }

    /// <summary>
    /// Whether a baseline has enough history to judge by: at least <paramref name="minHistory"/> of it (the rule's, as
    /// <see cref="AnomalyBaselines.MinHistory"/> bounds it).
    /// </summary>
    public static bool Ready(AlertBaseline baseline, TimeSpan minHistory) => Ready(baseline.ComputedAt, baseline.HistoryFrom, minHistory);

    /// <summary>Whether a baseline learned up to <paramref name="computedAt"/> from history since <paramref name="historyFrom"/> is ready.</summary>
    public static bool Ready(DateTimeOffset computedAt, DateTimeOffset historyFrom, TimeSpan minHistory) => computedAt - historyFrom >= minHistory;

    /// <summary>When a baseline will have enough history (<see cref="Ready"/>), if its series keeps reporting.</summary>
    public static DateTimeOffset ReadyAt(AlertBaseline baseline, TimeSpan minHistory) => baseline.HistoryFrom + minHistory;

    // Sorts values.
    private static double Median(List<double> values)
    {
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }

    // Deviations from the median of their values (sorted), on the scale of one value's: for an odd number the median's own 0
    // is left out, and for an even number they are widened, as the two middle values sit closer to it than a value does to
    // the true level: × √2 for 2, about × (1 + 1.6 / n) else. None for one value.
    private static List<double> OneValue(List<double> deviations)
    {
        var n = deviations.Count;
        var correction = n == 2 ? Math.Sqrt(2) : n % 2 == 1 ? 1 : 1 + (1.6 / n);
        return n < 2 ? [] : [.. deviations.Skip(n % 2).Select(d => d * correction)];
    }

    // A slot's daily group: its hour of the day on weekdays (0–23) or on weekends (24–47).
    private static int Daily(int slot) => (slot % 24) + (slot / 24 is 0 or 6 ? 24 : 0);

    // The same hour of the day's other daily group: on weekends for a weekday one, and the other way round.
    private static int Other(int daily) => daily < 24 ? daily + 24 : daily - 24;

    // Whether two levels are within SimilarLevels of each other.
    private static bool Similar(double a, double b) => Math.Max(a, b) <= SimilarLevels * Math.Min(a, b);

    // Whether two spreads are within SimilarNoise of each other.
    private static bool SimilarSpread(double a, double b) => Math.Max(a, b) <= SimilarNoise * Math.Min(a, b);

    // How widely deviations are spread, to compare hours' noise: their root mean square without the largest NoiseTrim of
    // them (an incident's). From few values it is off by much less than their median is.
    private static double Noise(List<double> deviations)
    {
        var kept = deviations.Order().Take(deviations.Count - (int)Math.Ceiling(deviations.Count * NoiseTrim)).ToList();
        return kept.Count == 0 ? double.NaN : Math.Sqrt(kept.Average(d => d * d));
    }

    // The slots a slot pools with, nearest first (NearestHours): hours of the day by distance from its own (its own
    // first), each hour's slots by how many days away they are (its own first).
    private static List<int[]> Nearest(int slot)
    {
        var (hour, day) = (slot % 24, slot / 24);
        var days = Enumerable.Range(0, 7).OrderBy(d => Math.Min(Math.Abs(d - day), 7 - Math.Abs(d - day))).ThenBy(d => d < day).ToArray();
        var hours = new List<int[]>();
        for (var r = 0; r <= 12; r++)
        {
            foreach (var h in r is 0 or 12 ? [(hour + r) % 24] : new[] { (hour + r) % 24, (hour - r + 24) % 24 })
            {
                hours.Add([.. days.Select(d => (d * 24) + h)]);
            }
        }

        return hours;
    }

    // Whether candidates already have the group `id`.
    private static bool Contains(List<(int Id, Group Group, double Factor)> candidates, int id)
    {
        foreach (var candidate in candidates)
        {
            if (candidate.Id == id)
            {
                return true;
            }
        }

        return false;
    }

    // A slot's pooled spread: the deviations of its own group, then of the same hour on other days, then of the nearest
    // hours of the day, at a similar level; then (if still under MinPoolValues values) of the others, rescaled to its level.
    // An hour of the day whose noise (that of its slots that pool, Noise, as the median of it and its two neighbouring
    // hours': a step in noise stays where it is, but one hour off by chance doesn't count) is more than SimilarNoise times
    // as wide or as narrow as the slot's own hour's is left out: a noisier or quieter time of day. Also the median
    // expected value of the similar ones (its own included).
    private static (double Spread, double Level) Pooled(
        int slot, Group group, Group?[] groups, int[] groupOf, bool counts, Dictionary<string, double[]> noiseCache)
    {
        var pool = new List<double>();
        var levels = new List<double>();
        var seen = new HashSet<int>();
        var pooled = 0;
        var hours = NearestHours[slot];
        var reference = double.NaN;
        for (var pass = 0; pass < 2 && pooled < (pass == 0 ? PoolValues : MinPoolValues); pass++)
        {
            // Each hour of the day's groups that pool in this pass (at a similar level in the first, rescaled in the second),
            // and their noise.
            var candidates = new List<(int Id, Group Group, double Factor)>[24];
            foreach (var hour in hours)
            {
                var these = candidates[hour[0] % 24] = [];
                foreach (var near in hour)
                {
                    if (groupOf[near] >= 0 && groups[groupOf[near]] is { } other && Similar(other.Level, group.Level) == (pass == 0)
                        && !Contains(these, groupOf[near]))
                    {
                        these.Add((groupOf[near], other, pass == 0 ? 1 : counts ? Math.Sqrt(group.Level / other.Level) : group.Level / other.Level));
                    }
                }
            }

            // The first pass's noise is the same for every slot whose similar slots are the same (often all of them).
            var key = pass == 0
                ? new string([.. Enumerable.Range(0, BaselineSlots.Count).Select(s => groupOf[s] >= 0 && Similar(groups[groupOf[s]]!.Level, group.Level) ? '1' : '0')])
                : null;
            if (key is null || !noiseCache.TryGetValue(key, out var smoothed))
            {
                var noise = new double[24];
                for (var h = 0; h < 24; h++)
                {
                    noise[h] = Noise([.. candidates[h].SelectMany(c => c.Group.Deviations.Select(d => d * c.Factor))]);
                }

                smoothed = new double[24];
                for (var h = 0; h < 24; h++)
                {
                    var near = new[] { noise[(h + 23) % 24], noise[h], noise[(h + 1) % 24] }.Where(double.IsFinite).ToList();
                    smoothed[h] = near.Count == 0 ? double.NaN : Median(near);
                }

                if (key is not null)
                {
                    noiseCache[key] = smoothed;
                }
            }

            if (pass == 0)
            {
                reference = smoothed[slot % 24];
            }

            foreach (var hour in hours)
            {
                var h = hour[0] % 24;
                if (pooled >= (pass == 0 ? PoolValues : MinPoolValues))
                {
                    break;
                }

                if (double.IsFinite(reference) && double.IsFinite(smoothed[h]) && !SimilarSpread(smoothed[h], reference))
                {
                    continue;
                }

                foreach (var (id, other, factor) in candidates[h])
                {
                    if (pooled >= (pass == 0 ? PoolValues : MinPoolValues) || !seen.Add(id))
                    {
                        continue;
                    }

                    pool.AddRange(other.Deviations.Select(d => d * factor));
                    pooled += other.Values.Count;
                    if (pass == 0)
                    {
                        levels.Add(other.Expected);
                    }
                }
            }
        }

        var level = Median(levels);
        if (pool.Count == 0)
        {
            return (group.Mad, level);
        }

        // A past incident's deviations (more than TrimSpreads pooled spreads) left out, and the spread taken again: nearby
        // hours of one incident would otherwise be a good share of the pool.
        var spread = MadScale * Median(pool);
        var kept = pool.Where(d => d <= TrimSpreads * spread).ToList();
        return (kept.Count < pool.Count && kept.Count > 0 ? MadScale * Median(kept) : spread, level);
    }

    // One slot's (or daily profile's) values: their median, their scaled median absolute deviation, their level (to tell
    // which hours' noise is alike) and their deviations to pool with other slots' (absolute, from their median, on the
    // scale of one value's: for an odd number the median's own 0 is left out, and for an even number they are widened, as
    // the two middle values sit closer to it than a value does to the true level: × √2 for 2, about × (1 + 1.6 / n) else).
    // A weekly slot's expected value and own spread are taken week by week (see the constructor), so one week's incident
    // doesn't move them however many values it has.
    private sealed class Group
    {
        private readonly List<(double Value, long Day)> _days;

        // values: with their day (a daily profile) or week (weekly). daily: a weekly slot's daily profile, counted as one
        // more week while it has values from MaxReferenceWeeks weeks or fewer.
        public Group(List<(double Value, long Period)> values, bool counts, double scale, Group? daily = null, bool weekly = false)
        {
            _days = values;
            Values = [.. values.Select(v => v.Value)];
            Median = AnomalyModel.Median(Values);
            var median = Median;
            var deviations = Values.Select(v => Math.Abs(v - median)).Order().ToList();
            Mad = MadScale * AnomalyModel.Median(deviations);
            Expected = Median;
            if (weekly)
            {
                // The median of the weeks' medians (and of the daily profile's, with few weeks), and the median of their
                // spreads around it: an incident that fills an hour of one week (half the values of two weeks of a 1m
                // window) is one week of several, not the half that sets the median.
                var weeks = values.GroupBy(v => v.Period).Select(g => g.Select(v => v.Value).ToList()).ToList();
                var reference = weeks.Count <= MaxReferenceWeeks ? daily : null;
                if (reference is not null)
                {
                    weeks.Add(reference.Values);
                }

                var expected = AnomalyModel.Median([.. weeks.Select(AnomalyModel.Median)]);
                Expected = expected;
                Mad = AnomalyModel.Median([.. weeks.Select(w => MadScale * AnomalyModel.Median([.. w.Select(v => Math.Abs(v - expected))]))]);
            }

            Level = counts ? Math.Max(Expected, 1) : Math.Max(Math.Max(Math.Abs(Expected), LevelFloor * Math.Abs(scale)), MinSpread);
            Deviations = OneValue(deviations);
        }

        public List<double> Values { get; }

        public double Median { get; }

        /// <summary>The expected value: <see cref="Median"/>, or a weekly slot's median of its weeks' (see the constructor).</summary>
        public double Expected { get; }

        public double Mad { get; }

        public double Level { get; }

        public List<double> Deviations { get; } = [];

        // A daily profile's variance between its days of the week (each one's median from the profile's), less what
        // noise of spread `noise` explains of it (a median of n values is off by about π / 2n of its variance); 0 if less.
        public double BetweenDays(double noise)
        {
            var days = _days.GroupBy(v => (v.Day + 4) % 7).Select(g => (Median: AnomalyModel.Median([.. g.Select(v => v.Value)]), Count: g.Count())).ToList();
            if (days.Count < 2)
            {
                return 0;
            }

            var between = days.Average(d => (d.Median - Median) * (d.Median - Median));
            var explained = noise * noise * days.Average(d => d.Count == 1 ? 1 : d.Count == 2 ? 0.5 : Math.PI / (2 * d.Count));
            return Math.Max(0, between - explained);
        }
    }
}
