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
/// The spread is at least a floor, so a flat series doesn't fire on noise: <see cref="RelativeFloor"/> of the expected
/// value and of the series' typical size (the median of its absolute values) and, for counts, √expected (at least 1:
/// the noise of events arriving at random). A value deviates when it is more than N spreads from the expected value in
/// the rule's direction, and by at least the rule's least deviation.
/// </summary>
public static class AnomalyModel
{
    /// <summary>Scales a median absolute deviation to a standard deviation (for normally distributed values).</summary>
    public const double MadScale = 1.4826;

    /// <summary>The spread is at least this share of the expected value and of the series' typical size.</summary>
    public const double RelativeFloor = 0.05;

    /// <summary>A slot needs values from this many weeks (else, days) to expect anything.</summary>
    public const int MinPeriods = 2;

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
        var expected = new double?[BaselineSlots.Count];
        var spread = new double?[BaselineSlots.Count];
        var sources = new char[BaselineSlots.Count];
        for (var slot = 0; slot < BaselineSlots.Count; slot++)
        {
            List<double>? sample = null;
            var source = '-';
            if (weekly[slot] is { } week && week.Select(v => v.Week).Distinct().Count() >= MinPeriods)
            {
                (sample, source) = ([.. week.Select(v => v.Value)], 'w');
            }
            else if (daily[slot % 24] is { } day && day.Select(v => v.Day).Distinct().Count() >= MinPeriods)
            {
                (sample, source) = ([.. day.Select(v => v.Value)], 'd');
            }

            sources[slot] = source;
            if (sample is null)
            {
                continue;
            }

            var median = Median(sample);
            var mad = Median([.. sample.Select(v => Math.Abs(v - median))]);
            expected[slot] = median;
            spread[slot] = Math.Max(MadScale * mad, Floor(median, scale, counts));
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

    /// <summary>Whether a baseline has enough history to judge by: at least <paramref name="minHistory"/> of it.</summary>
    public static bool Ready(AlertBaseline baseline, TimeSpan minHistory) => baseline.ComputedAt - baseline.HistoryFrom >= minHistory;

    /// <summary>When a baseline will have enough history (<see cref="Ready"/>), if its series keeps reporting.</summary>
    public static DateTimeOffset ReadyAt(AlertBaseline baseline, TimeSpan minHistory) => baseline.HistoryFrom + minHistory;

    private static double Median(List<double> values)
    {
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }
}
