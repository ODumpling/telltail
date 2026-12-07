using TellTail.Data.Alerts;

namespace TellTail.Alerts.Anomaly;

/// <summary>
/// The expected value of a series at one time, from its baseline: <see cref="Lower"/> and <see cref="Upper"/> are
/// <see cref="Expected"/> ∓ N × <see cref="Spread"/> for the rule's sensitivity N.
/// </summary>
/// <param name="Source"><c>w</c>: learned from the same hour of the week; <c>d</c>: from the same hour of any day.</param>
public sealed record AnomalyBand(double Expected, double Spread, double Lower, double Upper, char Source);

/// <summary>
/// The anomaly baseline: robust, seasonal and cheap. A series' history is cut into window-wide buckets (each one value of
/// the rule's query, as one evaluation computes it), and each bucket goes to the hour of the week (UTC) its middle falls
/// in: 168 slots. For each slot:
/// <list type="bullet">
/// <item>with values from at least <see cref="MinPeriods"/> different weeks: the median of those values is the expected
/// value (source <c>w</c>);</item>
/// <item>otherwise, with values from at least <see cref="MinPeriods"/> different days at that hour of the day, on weekdays
/// for a weekday slot and on weekends (Saturday and Sunday, UTC) for a weekend one: the median of those (a daily profile,
/// while there is too little history for a weekly one; source <c>d</c>). As it can't tell a weekly pattern from noise
/// yet, its spread is widened by how far that hour's days of the week differ from each other, beyond what noise
/// explains;</item>
/// <item>otherwise nothing is expected there (no anomaly can fire in that hour yet).</item>
/// </list>
/// The spread is the slot's values' median absolute deviation × <see cref="MadScale"/> (a standard deviation for
/// normal data, but not thrown by outliers). A slot of few values (fewer than <see cref="PoolValues"/>: a 1h window has
/// one per week or day) can't tell its spread well on its own: it takes the deviations (each from its own slot's median)
/// of the nearest hours of the week whose typical level is within 2× of its own (<see cref="SimilarLevels"/>), until
/// there are <see cref="PoolValues"/> values, so busy hours' noise doesn't widen quiet ones and the other way round;
/// if those are too few, also the others', rescaled to this slot's level (a value's deviation in proportion to its
/// level, a count's to its square root). It uses its own only when they are clearly wider (more than twice the pooled
/// spread, from at least <see cref="OwnSpreadValues"/> values: fewer can't tell a noisier hour from one outlier). A
/// weekly slot of 2 or 3 values also counts its daily profile's median as one more value for its expected value, so a
/// single past incident doesn't move it. As the expected value is itself a median of few values, the spread is widened
/// by how far that is typically off: × √(1 + π / 2n) for n values (√1.5 for 2). On normally distributed values, about
/// 0.3% of windows fall outside N = 3 spreads, as for a known mean and deviation.
/// The spread is at least a floor, so a flat series doesn't fire on noise: <see cref="RelativeFloor"/> of the expected
/// value and of the series' typical size (the median of its absolute values over all hours) and, for counts,
/// √expected (at least 1: the noise of events arriving at random). A value deviates when it is more than N spreads from
/// the expected value in the rule's direction, and by at least the rule's least deviation.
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

    /// <summary>The smallest spread at all, so a series of zeros doesn't divide by zero.</summary>
    public const double MinSpread = 1e-9;

    private const int DailyGroups = 48;

    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    /// <summary>The hour of the week (UTC) <paramref name="at"/> falls in: 0 is Sunday 00:00–01:00.</summary>
    public static int Slot(DateTimeOffset at) => ((int)at.UtcDateTime.DayOfWeek * 24) + at.UtcDateTime.Hour;

    /// <summary>The hour of the week of a window ending at <paramref name="end"/>: the hour its middle falls in.</summary>
    public static int SlotOf(DateTimeOffset end, TimeSpan window) => Slot(end - (window / 2));

    /// <summary>
    /// Learns a series' slots from its values: one per window-wide bucket (by the bucket's start), already filled with
    /// 0 for buckets without events where the query counts. <paramref name="counts"/>: the query counts (its spread is
    /// at least √expected).
    /// </summary>
    public static BaselineSlots Learn(IEnumerable<(DateTimeOffset Start, double Value)> values, TimeSpan window, bool counts)
    {
        var weekly = new List<(double Value, long Week)>[BaselineSlots.Count];
        var daily = new List<(double Value, long Day)>[DailyGroups];
        var all = new List<double>();
        foreach (var (start, value) in values)
        {
            if (!double.IsFinite(value))
            {
                continue;
            }

            var middle = start + (window / 2);
            var slot = Slot(middle);
            var days = (long)Math.Floor((middle - Epoch).TotalDays);
            (weekly[slot] ??= []).Add((value, (long)Math.Floor(days / 7.0)));
            (daily[Daily(slot)] ??= []).Add((value, days));
            all.Add(Math.Abs(value));
        }

        var scale = all.Count == 0 ? 0 : Median(all);

        // Each slot's values: its hour of the week's (a group of its own) or its hour of the day's on weekdays or weekends
        // (a group shared by that hour on those days).
        var groups = new Group?[BaselineSlots.Count + DailyGroups];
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
                var reference = week.Count <= 3 ? dailyGroups[Daily(slot)]?.Median : null;
                groups[slot] = new Group([.. week.Select(v => (v.Value, 0L))], counts, scale, reference);
            }
            else if (dailyGroups[Daily(slot)] is { } day)
            {
                (groupOf[slot], sources[slot]) = (BaselineSlots.Count + Daily(slot), 'd');
                groups[groupOf[slot]] = day;
            }
        }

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
                (var pooled, level) = Pooled(slot, group, groups, groupOf, counts);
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

    // A slot's daily group: its hour of the day on weekdays (0–23) or on weekends (24–47).
    private static int Daily(int slot) => (slot % 24) + (slot / 24 is 0 or 6 ? 24 : 0);

    // Whether two levels are within SimilarLevels of each other.
    private static bool Similar(double a, double b) => Math.Max(a, b) <= SimilarLevels * Math.Min(a, b);

    // A slot's pooled spread: the deviations of its own group and of the nearest hours' groups at a similar level, then (if
    // still under PoolValues values) of the others, rescaled to its level. Also the median expected value of the similar
    // ones (its own included).
    private static (double Spread, double Level) Pooled(int slot, Group group, Group?[] groups, int[] groupOf, bool counts)
    {
        var pool = new List<double>();
        var levels = new List<double>();
        var seen = new HashSet<int>();
        var pooled = 0;
        for (var pass = 0; pass < 2 && pooled < (pass == 0 ? PoolValues : MinPoolValues); pass++)
        {
            for (var k = 0; k <= BaselineSlots.Count / 2 && pooled < (pass == 0 ? PoolValues : MinPoolValues); k++)
            {
                foreach (var near in k == 0 ? [slot] : new[] { (slot + k) % BaselineSlots.Count, (slot - k + BaselineSlots.Count) % BaselineSlots.Count })
                {
                    if (groupOf[near] < 0 || groups[groupOf[near]] is not { } other)
                    {
                        continue;
                    }

                    var similar = Similar(other.Level, group.Level);
                    if (similar != (pass == 0) || !seen.Add(groupOf[near]))
                    {
                        continue;
                    }

                    var factor = similar ? 1 : counts ? Math.Sqrt(group.Level / other.Level) : group.Level / other.Level;
                    pool.AddRange(other.Deviations.Select(d => d * factor));
                    pooled += other.Values.Count;
                    if (similar)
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
    private sealed class Group
    {
        private readonly List<(double Value, long Day)> _days;

        // reference: a weekly slot of 2 or 3 values' daily profile median, counted as one more value for its expected value.
        public Group(List<(double Value, long Day)> values, bool counts, double scale, double? reference = null)
        {
            _days = values;
            Values = [.. values.Select(v => v.Value)];
            Median = AnomalyModel.Median([.. Values]);
            Expected = reference is { } r ? AnomalyModel.Median([.. Values, r]) : Median;
            var median = Median;
            var deviations = Values.Select(v => Math.Abs(v - median)).Order().ToList();
            Mad = MadScale * AnomalyModel.Median([.. deviations]);
            Level = counts ? Math.Max(Expected, 1) : Math.Max(Math.Max(Math.Abs(Expected), LevelFloor * Math.Abs(scale)), MinSpread);
            var n = Values.Count;
            if (n >= 2)
            {
                var correction = n == 2 ? Math.Sqrt(2) : n % 2 == 1 ? 1 : 1 + (1.6 / n);
                Deviations = [.. deviations.Skip(n % 2).Select(d => d * correction)];
            }
        }

        public List<double> Values { get; }

        public double Median { get; }

        /// <summary>The expected value: <see cref="Median"/>, with a weekly slot's reference counted in.</summary>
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
