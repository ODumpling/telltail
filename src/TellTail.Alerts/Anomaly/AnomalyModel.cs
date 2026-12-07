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
/// value, and their median absolute deviation × <see cref="MadScale"/> (a standard deviation for normal data, but not
/// thrown by outliers) the spread (source <c>w</c>);</item>
/// <item>otherwise, with values from at least <see cref="MinPeriods"/> different days at that hour of the day: the same
/// over those (a daily profile, while there is too little history for a weekly one; source <c>d</c>);</item>
/// <item>otherwise nothing is expected there (no anomaly can fire in that hour yet).</item>
/// </list>
/// A slot of few values (fewer than <see cref="PoolValues"/>: a 1h window has one per week or day) can't tell its
/// spread well on its own: it is at least that of the deviations of the nearest hours of the week from their own
/// expected values, pooled until there are <see cref="PoolValues"/> values (so neighbouring hours' different levels
/// don't widen it). And as the expected value is itself a median of few values, the spread is widened by how far that
/// is typically off: × √(1 + π / 2n) for n values. On normally distributed values, about 0.3% of windows fall outside
/// N = 3 spreads, as for a known mean and deviation.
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
    /// the week, until there are this many.
    /// </summary>
    public const int PoolValues = 60;

    /// <summary>Up to this many values, a slot's deviations to pool are its pairs' differences (see <see cref="Learn"/>).</summary>
    public const int PairwiseValues = 12;

    /// <summary>The smallest spread at all, so a series of zeros doesn't divide by zero.</summary>
    public const double MinSpread = 1e-9;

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
        var daily = new List<(double Value, long Day)>[24];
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
            (daily[slot % 24] ??= []).Add((value, days));
            all.Add(Math.Abs(value));
        }

        var scale = all.Count == 0 ? 0 : Median(all);

        // Each slot's values: its hour of the week's (a group of its own) or its hour of the day's (a group shared by
        // that hour on every day of the week).
        var groups = new Group?[BaselineSlots.Count + 24];
        var groupOf = new int[BaselineSlots.Count];
        var sources = new char[BaselineSlots.Count];
        for (var slot = 0; slot < BaselineSlots.Count; slot++)
        {
            (groupOf[slot], sources[slot]) = (-1, '-');
            if (weekly[slot] is { } week && week.Select(v => v.Week).Distinct().Count() >= MinPeriods)
            {
                (groupOf[slot], sources[slot]) = (slot, 'w');
                groups[slot] = new Group([.. week.Select(v => v.Value)]);
            }
            else if (daily[slot % 24] is { } day && day.Select(v => v.Day).Distinct().Count() >= MinPeriods)
            {
                (groupOf[slot], sources[slot]) = (BaselineSlots.Count + (slot % 24), 'd');
                groups[groupOf[slot]] ??= new Group([.. day.Select(v => v.Value)]);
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
            var estimate = group.Mad;
            if (group.Values.Count < PoolValues)
            {
                // Too few values to trust their own spread: also the spread around their own expected values of the
                // nearest hours of the week, out to at least PoolValues values.
                var pool = new List<double>();
                var seen = new HashSet<int>();
                var pooled = 0;
                for (var k = 0; k <= BaselineSlots.Count / 2 && pooled < PoolValues; k++)
                {
                    foreach (var near in k == 0 ? [slot] : new[] { (slot + k) % BaselineSlots.Count, (slot - k + BaselineSlots.Count) % BaselineSlots.Count })
                    {
                        if (groupOf[near] >= 0 && seen.Add(groupOf[near]))
                        {
                            var other = groups[groupOf[near]]!;
                            pool.AddRange(other.Deviations);
                            pooled += other.Values.Count;
                        }
                    }
                }

                estimate = Math.Max(estimate, MadScale * Median(pool));
            }

            // The expected value is a median of few values itself: widened by how far that is off, typically.
            var n = group.Values.Count;
            expected[slot] = group.Median;
            spread[slot] = Math.Max(estimate * Math.Sqrt(1 + (Math.PI / (2 * n))), Floor(group.Median, scale, counts));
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

    // One slot's (or hour of the day's) values: their median, their scaled median absolute deviation, and their
    // deviations to pool with other slots' (absolute, on the scale of one value's: for a few values, each pair's
    // difference / √2, as a deviation from their own median would be too small; else from the median, × √(n / (n − 1))).
    private sealed class Group
    {
        public Group(List<double> values)
        {
            Values = values;
            Median = AnomalyModel.Median([.. values]);
            var median = Median;
            Mad = MadScale * AnomalyModel.Median([.. values.Select(v => Math.Abs(v - median))]);
            if (values.Count <= PairwiseValues)
            {
                for (var i = 0; i < values.Count; i++)
                {
                    for (var j = i + 1; j < values.Count; j++)
                    {
                        Deviations.Add(Math.Abs(values[i] - values[j]) / Math.Sqrt(2));
                    }
                }
            }
            else
            {
                var correction = Math.Sqrt(values.Count / (values.Count - 1.0));
                Deviations.AddRange(values.Select(v => Math.Abs(v - median) * correction));
            }
        }

        public List<double> Values { get; }

        public double Median { get; }

        public double Mad { get; }

        public List<double> Deviations { get; } = [];
    }
}
