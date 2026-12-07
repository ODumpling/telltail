using TellTail.Alerts.Anomaly;
using TellTail.Data.Alerts;
using TellTail.Query;

namespace TellTail.IntegrationTests;

/// <summary>
/// The anomaly baseline's math (<see cref="AnomalyModel"/>): weekly and daily seasonality, the spread's floor, learning
/// and direction. Pure: no server.
/// </summary>
public sealed class AnomalyModelTests
{
    // A Sunday, 00:00 UTC: hour of the week 0.
    private static readonly DateTimeOffset Sunday = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    [Fact]
    public void Slots_are_the_hour_of_the_week_of_the_window_middle()
    {
        Assert.Equal(0, AnomalyModel.Slot(Sunday));
        Assert.Equal(24 + 9, AnomalyModel.Slot(Sunday.AddDays(1).AddHours(9).AddMinutes(59)));
        Assert.Equal(167, AnomalyModel.Slot(Sunday.AddDays(7).AddMinutes(-1)));

        // A 1h window ending at 10:00 is 9:00–10:00: hour 9. A 10m window ending at 10:05 has its middle at 10:00: hour 10.
        Assert.Equal(24 + 9, AnomalyModel.SlotOf(Sunday.AddDays(1).AddHours(10), Hour));
        Assert.Equal(24 + 10, AnomalyModel.SlotOf(Sunday.AddDays(1).AddHours(10).AddMinutes(5), TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void Weekly_seasonality_learns_each_hour_of_the_week_on_its_own()
    {
        // Three weeks: Mondays 9:00 are busy (100), every other hour quiet (10), with a little noise.
        var values = Hours(Sunday, 21 * 24, at => (at.DayOfWeek == DayOfWeek.Monday && at.Hour == 9 ? 100 : 10) + Noise(at));
        var slots = AnomalyModel.Learn(values, Hour, counts: true);

        var monday9 = AnomalyModel.Band(slots, Sunday.AddDays(22).AddHours(10), Hour, 3)!;
        Assert.Equal('w', monday9.Source);
        Assert.InRange(monday9.Expected, 99, 101);
        var tuesday9 = AnomalyModel.Band(slots, Sunday.AddDays(23).AddHours(10), Hour, 3)!;
        Assert.InRange(tuesday9.Expected, 9, 11);

        // The busy Monday is normal for Monday, and an anomaly on Tuesday.
        Assert.False(AnomalyModel.Deviates(monday9, 103, AnomalyDirection.Both, 0));
        Assert.True(AnomalyModel.Deviates(tuesday9, 100, AnomalyDirection.Both, 0));
        Assert.Equal(168, slots.Sources.Count(c => c == 'w'));
    }

    [Fact]
    public void With_one_week_each_hour_comes_from_the_same_hour_of_other_days()
    {
        // Six days: too few weeks for any hour of the week, enough days for every hour of the day.
        var values = Hours(Sunday, 6 * 24, at => at.Hour is >= 9 and < 17 ? 50 : 5);
        var slots = AnomalyModel.Learn(values, Hour, counts: true);

        Assert.All(slots.Sources, c => Assert.Equal('d', c));
        var saturdayNoon = AnomalyModel.Band(slots, Sunday.AddDays(6).AddHours(13), Hour, 3)!;
        Assert.Equal(('d', 50.0), (saturdayNoon.Source, saturdayNoon.Expected));

        // One day: nothing to expect yet.
        var oneDay = AnomalyModel.Learn(Hours(Sunday, 24, _ => 5), Hour, counts: true);
        Assert.All(oneDay.Sources, c => Assert.Equal('-', c));
        Assert.Null(AnomalyModel.Band(oneDay, Sunday.AddDays(1).AddHours(5), Hour, 3));
    }

    [Fact]
    public void Flat_series_have_a_floor_under_their_spread()
    {
        // Always 4 errors an hour: no deviation at all, but a count's spread is at least √4 = 2, so only more than 4 + 3 × 2 = 10 deviates.
        var counts = AnomalyModel.Learn(Hours(Sunday, 14 * 24, _ => 4), Hour, counts: true);
        var band = AnomalyModel.Band(counts, Sunday.AddDays(15), Hour, 3)!;
        Assert.Equal((4.0, 2.0), (band.Expected, band.Spread));
        Assert.False(AnomalyModel.Deviates(band, 10, AnomalyDirection.Both, 0));
        Assert.True(AnomalyModel.Deviates(band, 10.5, AnomalyDirection.Both, 0));

        // A count's band starts at 0: 4 − 3 × 2 is "usual range 0 to 10".
        Assert.Equal((-2.0, 0.0), (band.Lower, AnomalyModel.Band(counts, Sunday.AddDays(15), Hour, 3, counts: true)!.Lower));

        // Zeros: a count's spread is at least 1, so 3 or fewer errors where none are expected don't fire.
        var zeros = AnomalyModel.Band(AnomalyModel.Learn(Hours(Sunday, 14 * 24, _ => 0), Hour, counts: true), Sunday.AddDays(15), Hour, 3)!;
        Assert.Equal(1.0, zeros.Spread);
        Assert.False(AnomalyModel.Deviates(zeros, 3, AnomalyDirection.Above, 0));
        Assert.True(AnomalyModel.Deviates(zeros, 4, AnomalyDirection.Above, 0));

        // Not a count: 5% of the value (a latency of 200 ms: a spread of 10 ms).
        var latency = AnomalyModel.Band(AnomalyModel.Learn(Hours(Sunday, 14 * 24, _ => 200), Hour, counts: false), Sunday.AddDays(15), Hour, 3)!;
        Assert.Equal(10.0, latency.Spread, 9);
        Assert.Equal((170.0, 230.0), (Math.Round(latency.Lower, 9), Math.Round(latency.Upper, 9)));

        // Or 5% of the series' typical size, where the hour expects 0 of a series that is usually 100.
        var mostly = AnomalyModel.Learn(Hours(Sunday, 14 * 24, at => at.Hour == 3 ? 0 : 100), Hour, counts: false);
        Assert.Equal(5.0, AnomalyModel.Band(mostly, Sunday.AddDays(15).AddHours(4), Hour, 3)!.Spread, 9);
    }

    [Fact]
    public void Spread_is_robust_to_outliers()
    {
        // 9 to 11, and 1000 on some Mondays at 13:00: that hour's median and its deviation barely move.
        var values = Hours(Sunday, 28 * 24, at => at.Day % 9 == 0 && at.Hour == 13 ? 1000 : 10 + (at.Hour % 3) - 1);
        var band = AnomalyModel.Band(AnomalyModel.Learn(values, Hour, counts: false), Sunday.AddDays(29).AddHours(14), Hour, 3)!;
        Assert.Equal(10, band.Expected);
        Assert.InRange(band.Spread, 0.5, 2);
    }

    [Fact]
    public void Direction_and_least_deviation_decide_what_fires()
    {
        var band = new AnomalyBand(100, 10, 70, 130, 'w');
        Assert.True(AnomalyModel.Deviates(band, 131, AnomalyDirection.Both, 0));
        Assert.True(AnomalyModel.Deviates(band, 69, AnomalyDirection.Both, 0));
        Assert.False(AnomalyModel.Deviates(band, 130, AnomalyDirection.Both, 0));
        Assert.True(AnomalyModel.Deviates(band, 131, AnomalyDirection.Above, 0));
        Assert.False(AnomalyModel.Deviates(band, 69, AnomalyDirection.Above, 0));
        Assert.True(AnomalyModel.Deviates(band, 69, AnomalyDirection.Below, 0));
        Assert.False(AnomalyModel.Deviates(band, 131, AnomalyDirection.Below, 0));
        Assert.False(AnomalyModel.Deviates(band, null, AnomalyDirection.Both, 0));

        // Past the band, but less than the least deviation from the expected value.
        Assert.False(AnomalyModel.Deviates(band, 131, AnomalyDirection.Both, 50));
        Assert.True(AnomalyModel.Deviates(band, 150, AnomalyDirection.Both, 50));
    }

    [Fact]
    public void A_baseline_learns_until_it_has_the_least_history()
    {
        var baseline = new AlertBaseline
        {
            SeriesId = "",
            Basis = "x",
            HistoryFrom = Sunday,
            ComputedAt = Sunday.AddDays(5),
            Slots = new BaselineSlots(new double?[168], new double?[168], new string('-', 168)),
        };
        Assert.False(AnomalyModel.Ready(baseline, TimeSpan.FromDays(7)));
        Assert.Equal(Sunday.AddDays(7), AnomalyModel.ReadyAt(baseline, TimeSpan.FromDays(7)));
        Assert.True(AnomalyModel.Ready(baseline, TimeSpan.FromDays(5)));
    }

    [Theory]
    [InlineData(1, 7)]
    [InlineData(1, 28)]
    [InlineData(10, 14)]
    [InlineData(60, 7)]
    [InlineData(60, 14)]
    [InlineData(60, 21)]
    [InlineData(60, 28)]
    public void Normal_noise_rarely_deviates(int windowMinutes, int days)
    {
        // A flat series of normally distributed values, N(200, 20): with N = 3 about 0.3% of windows fall outside the band
        // where the mean and deviation are known. Few values per hour of the week (a 1h window has one a week) once let the
        // spread shrink and fired on 5–11% of normal hours.
        var window = TimeSpan.FromMinutes(windowMinutes);
        var perHour = 60 / windowMinutes;
        var (outside, judged) = (0, 0);
        for (var seed = 0; seed < (windowMinutes == 1 ? 2 : 20); seed++)
        {
            var random = new Random((seed * 7919) + days);
            var values = Enumerable.Range(0, days * 24 * perHour).Select(i => (Sunday + (window * i), Normal(random, 200, 20))).ToList();
            var slots = AnomalyModel.Learn(values, window, counts: false);

            // The week after.
            for (var i = values.Count; i < values.Count + (7 * 24 * perHour); i++)
            {
                var start = Sunday + (window * i);
                if (AnomalyModel.Band(slots, start + window, window, 3) is { } band)
                {
                    judged++;
                    outside += AnomalyModel.Deviates(band, Normal(random, 200, 20), AnomalyDirection.Both, 0) ? 1 : 0;
                }
            }
        }

        Assert.True(judged > 1000, $"{judged} judged");
        Assert.True(outside < judged / 100.0, $"{outside} of {judged} windows deviated ({100.0 * outside / judged:F2}%)");
    }

    [Fact]
    public void A_slot_of_few_values_takes_its_spread_from_the_nearest_hours_too()
    {
        // Two weeks of a 1h window: two values per hour of the week. Every hour 100 ± 10 (alternating), except that
        // Mondays 9:00 happen to be 100 both times: alone, that hour would have no spread at all (only its floor, 5).
        var values = Hours(Sunday, 14 * 24, at => at.DayOfWeek == DayOfWeek.Monday && at.Hour == 9 ? 100 : 100 + (at.Day % 2 == 0 ? 10 : -10));
        var band = AnomalyModel.Band(AnomalyModel.Learn(values, Hour, counts: false), Sunday.AddDays(15).AddHours(10), Hour, 3)!;
        Assert.Equal(('w', 100.0), (band.Source, band.Expected));

        // The neighbours' pairs differ by 20: deviations of 20 / √2, scaled as a median absolute deviation (× 1.4826) and
        // widened for a median of two (× √(1 + π / 4)): about 28.
        Assert.InRange(band.Spread, 27, 29);
        Assert.False(AnomalyModel.Deviates(band, 150, AnomalyDirection.Both, 0));
        Assert.True(AnomalyModel.Deviates(band, 190, AnomalyDirection.Both, 0));
    }

    [Fact]
    public void Least_history_is_at_most_a_day_less_than_the_lookback()
    {
        var lookback = TimeSpan.FromDays(28);
        Assert.Equal(TimeSpan.FromDays(27), AnomalyBaselines.MaxMinHistory(lookback));
        Assert.Equal(TimeSpan.FromDays(7), AnomalyBaselines.MinHistory(TimeSpan.FromDays(7), lookback));

        // A rule saved with more, before the lookback was shortened, needs only what can be had.
        Assert.Equal(TimeSpan.FromDays(27), AnomalyBaselines.MinHistory(TimeSpan.FromDays(28), lookback));
        Assert.Equal(TimeSpan.FromDays(1), AnomalyBaselines.MinHistory(TimeSpan.FromDays(7), TimeSpan.FromDays(2)));
        Assert.Equal(TimeSpan.Zero, AnomalyBaselines.MinHistory(TimeSpan.FromDays(7), TimeSpan.FromHours(12)));
        Assert.False(AnomalyBaselines.Usable(TimeSpan.FromHours(47)));
        Assert.True(AnomalyBaselines.Usable(TimeSpan.FromDays(2)));
    }

    [Fact]
    public void Rules_without_a_usable_baseline_are_learned_first()
    {
        var now = Sunday.AddDays(30);
        AlertRule Rule(int id, string query, DateTimeOffset? refreshed, string? basis = null)
        {
            var rule = new AlertRule { Id = id, Title = "t", Query = query, Window = Hour, BaselineRefreshedAt = refreshed };
            rule.BaselineBasis = basis ?? AnomalyBaselines.Basis(rule, ComputedFields.Empty);
            return rule;
        }

        var rules = new[]
        {
            Rule(1, "a", now.AddHours(-2)),
            Rule(2, "b", now.AddMinutes(-5), basis: "edited"),
            Rule(3, "c", null),
            Rule(4, "d", now.AddMinutes(-5)),
            Rule(5, "e", now.AddHours(-3)),
        };

        // Never learned (3) and edited (2) first, then the longest since learned; 4 isn't due.
        Assert.Equal([3, 2, 5, 1], AnomalyBaselineJob.Due(rules, ComputedFields.Empty, now, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void The_basis_covers_the_computed_fields_the_rule_uses()
    {
        var rule = new AlertRule { Title = "t", Query = "$Kb > 10", Window = Hour };
        var kb = new ComputedFields([("kb", "Bytes / 1024")]);
        var basis = AnomalyBaselines.Basis(rule, kb);
        Assert.Equal(basis, AnomalyBaselines.Basis(rule, new ComputedFields([("kb", "Bytes / 1024"), ("other", "Size")])));
        Assert.NotEqual(basis, AnomalyBaselines.Basis(rule, new ComputedFields([("kb", "Bytes / 1000")])));
        Assert.NotEqual(basis, AnomalyBaselines.Basis(rule, ComputedFields.Empty));
    }

    private static List<(DateTimeOffset, double)> Hours(DateTimeOffset from, int hours, Func<DateTimeOffset, double> value) =>
        [.. Enumerable.Range(0, hours).Select(h => from.AddHours(h)).Select(at => (at, value(at)))];

    private static double Normal(Random random, double mean, double deviation) =>
        mean + (deviation * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()));

    // -1, 0 or +1 by hour: a little noise that doesn't move the medians.
    private static double Noise(DateTimeOffset at) => (at.Day + at.Hour) % 3 - 1;
}
