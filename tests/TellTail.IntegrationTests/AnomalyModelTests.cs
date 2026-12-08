using System.Globalization;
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
    public void With_one_week_each_hour_comes_from_the_same_hour_of_other_weekdays_or_weekend_days()
    {
        // A week: too few weeks for any hour of the week, enough days for every hour of the day. Weekdays are busy from
        // 9:00 to 17:00 (50), weekends quiet (5): a weekend hour learns from weekend days, not from the busy weekdays.
        var values = Hours(Sunday, 7 * 24, at => at.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && at.Hour is >= 9 and < 17 ? 50 : 5);
        var slots = AnomalyModel.Learn(values, Hour, counts: true);

        Assert.All(slots.Sources, c => Assert.Equal('d', c));
        var saturdayNoon = AnomalyModel.Band(slots, Sunday.AddDays(13).AddHours(13), Hour, 3)!;
        Assert.Equal(('d', 5.0), (saturdayNoon.Source, saturdayNoon.Expected));
        var mondayNoon = AnomalyModel.Band(slots, Sunday.AddDays(8).AddHours(13), Hour, 3)!;
        Assert.Equal(('d', 50.0), (mondayNoon.Source, mondayNoon.Expected));
        Assert.False(AnomalyModel.Deviates(saturdayNoon, 5, AnomalyDirection.Both, 0));

        // Sunday to Friday: one weekend day seen, so nothing is expected on Saturday yet (rather than a weekday's level).
        var sixDays = AnomalyModel.Learn(Hours(Sunday, 6 * 24, at => at.Hour is >= 9 and < 17 ? 50 : 5), Hour, counts: true);
        Assert.Null(AnomalyModel.Band(sixDays, Sunday.AddDays(6).AddHours(13), Hour, 3));
        Assert.Equal('d', AnomalyModel.Band(sixDays, Sunday.AddDays(8).AddHours(13), Hour, 3)!.Source);

        // One day: nothing to expect yet.
        var oneDay = AnomalyModel.Learn(Hours(Sunday, 24, _ => 5), Hour, counts: true);
        Assert.All(oneDay.Sources, c => Assert.Equal('-', c));
        Assert.Null(AnomalyModel.Band(oneDay, Sunday.AddDays(1).AddHours(5), Hour, 3));
    }

    [Fact]
    public void Flat_series_have_a_floor_under_their_spread()
    {
        // Always 4 errors an hour: no deviation at all, but a count's spread is at least √4 = 2, widened (as any spread) for
        // an expected value that is a median of two weeks' values (× √1.5): only more than 4 + 3 × 2.45 = 11.3 deviates.
        var widened = Math.Sqrt(1.5);
        var counts = AnomalyModel.Learn(Hours(Sunday, 14 * 24, _ => 4), Hour, counts: true);
        var band = AnomalyModel.Band(counts, Sunday.AddDays(15), Hour, 3)!;
        Assert.Equal((4.0, 2 * widened), (band.Expected, band.Spread));
        Assert.False(AnomalyModel.Deviates(band, 11, AnomalyDirection.Both, 0));
        Assert.True(AnomalyModel.Deviates(band, 12, AnomalyDirection.Both, 0));

        // A count's band starts at 0.
        Assert.True(band.Lower < 0);
        Assert.Equal(0.0, AnomalyModel.Band(counts, Sunday.AddDays(15), Hour, 3, counts: true)!.Lower);

        // Zeros: a count's spread is at least 1, so 3 or fewer errors where none are expected don't fire.
        var zeros = AnomalyModel.Band(AnomalyModel.Learn(Hours(Sunday, 14 * 24, _ => 0), Hour, counts: true), Sunday.AddDays(15), Hour, 3)!;
        Assert.Equal(widened, zeros.Spread);
        Assert.False(AnomalyModel.Deviates(zeros, 3, AnomalyDirection.Above, 0));
        Assert.True(AnomalyModel.Deviates(zeros, 4, AnomalyDirection.Above, 0));

        // Not a count: 5% of the value (a latency of 200 ms: a spread of 10 ms, widened).
        var latency = AnomalyModel.Band(AnomalyModel.Learn(Hours(Sunday, 14 * 24, _ => 200), Hour, counts: false), Sunday.AddDays(15), Hour, 3)!;
        Assert.Equal(10 * widened, latency.Spread, 9);
        Assert.False(AnomalyModel.Deviates(latency, 236, AnomalyDirection.Both, 0));
        Assert.True(AnomalyModel.Deviates(latency, 237, AnomalyDirection.Both, 0));

        // Or 5% of the series' typical size, where the hour expects 0 of a series that is usually 100.
        var mostly = AnomalyModel.Learn(Hours(Sunday, 14 * 24, at => at.Hour == 3 ? 0 : 100), Hour, counts: false);
        Assert.Equal(5 * widened, AnomalyModel.Band(mostly, Sunday.AddDays(15).AddHours(4), Hour, 3)!.Spread, 9);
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

        // The neighbours' values are 10 from their median: deviations of 10 × √2 (for a median of two), scaled as a median
        // absolute deviation (× 1.4826) and widened for a median of two (× √1.5): about 25.7.
        Assert.InRange(band.Spread, 25, 26.5);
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

    [Fact]
    public void A_rule_edited_while_others_are_learned_goes_next()
    {
        var now = Sunday.AddDays(30);
        var rules = new[] { 1, 2, 3 }.Select(id =>
        {
            var rule = new AlertRule { Id = id, Title = "t", Query = $"q{id}", Window = Hour, BaselineRefreshedAt = now.AddHours(-2 - id) };
            rule.BaselineBasis = AnomalyBaselines.Basis(rule, ComputedFields.Empty);
            return rule;
        }).ToList();

        // All three due by interval, the longest since learned first.
        var done = new HashSet<int>();
        Assert.Equal(3, AnomalyBaselineJob.Next(rules, ComputedFields.Empty, now, Hour, done));
        done.Add(3);

        // While 3 was learned, 1 was edited: it goes before 2, which is merely due.
        rules[0].Query = "edited";
        Assert.Equal(1, AnomalyBaselineJob.Next(rules, ComputedFields.Empty, now, Hour, done));
        done.Add(1);
        Assert.Equal(2, AnomalyBaselineJob.Next(rules, ComputedFields.Empty, now, Hour, done));
        done.Add(2);
        Assert.Null(AnomalyBaselineJob.Next(rules, ComputedFields.Empty, now, Hour, done));
    }

    [Theory]
    [InlineData(0, 7)]
    [InlineData(0, 10)]
    [InlineData(0, 13)]
    [InlineData(0, 14)]
    [InlineData(0, 28)]
    [InlineData(10, 7)]
    [InlineData(10, 14)]
    [InlineData(-5, 14)]
    public void Business_hours_rarely_fire_on_weekends_or_weekdays(int utcOffset, int days)
    {
        // Requests an hour (random arrivals): weekdays 1000 from 9:00 to 17:00 and 200 at night, weekends 100, in a time
        // zone `utcOffset` hours from UTC; 1h windows, both directions. With under two weeks each hour of the week learns
        // from the same hour of other weekdays (or weekend days), widened by how much those days differ: once the weekdays'
        // level was expected on weekends, and fired on 34–45% of weekend hours.
        var (all, weekend) = ((0, 0), (0, 0));
        for (var seed = 0; seed < 7; seed++)
        {
            var random = new Random((seed * 131) + days + utcOffset);
            var start = Sunday.AddDays(seed);
            var (o, j, wo, wj) = Judge(days, Hour, counts: true, start, (at, judged) => Poisson(random, Business(at, utcOffset)), at => Weekend(at, utcOffset));
            all = (all.Item1 + o, all.Item2 + j);
            weekend = (weekend.Item1 + wo, weekend.Item2 + wj);
        }

        Assert.True(all.Item2 > 1000, $"{all.Item2} judged");
        Assert.True(all.Item1 < all.Item2 / 100.0, $"{all.Item1} of {all.Item2} hours fired");
        Assert.True(weekend.Item1 < Math.Max(2, weekend.Item2 / 100.0), $"{weekend.Item1} of {weekend.Item2} weekend hours fired");
    }

    [Theory]
    [InlineData(14)]
    [InlineData(28)]
    public void Busy_hours_noise_doesnt_hide_anomalies_in_quiet_hours(int days)
    {
        // A latency, 1000 ± 100 in weekday business hours and 100 ± 5 otherwise, 1h windows: each hour's spread pools the
        // nearest hours at a similar level, so busy hours don't fire on their wider noise and quiet ones next to them
        // still catch 5 of their own spreads (pooled with busy hours, they fired 7% and caught it a quarter of the time).
        var (fired, judged, caught, edges) = (0, 0, 0, 0);
        for (var seed = 0; seed < 10; seed++)
        {
            var random = new Random((seed * 17) + days);
            var start = Sunday.AddDays(seed % 7);
            var values = Enumerable.Range(0, days * 24).Select(h => start.AddHours(h)).Select(at => (at, Latency(random, at))).ToList();
            var slots = AnomalyModel.Learn(values, Hour, counts: false);
            for (var at = start.AddDays(days); at < start.AddDays(days + 7); at = at.AddHours(1))
            {
                var band = AnomalyModel.Band(slots, at + Hour, Hour, 3)!;
                judged++;
                fired += AnomalyModel.Deviates(band, Latency(random, at), AnomalyDirection.Both, 0) ? 1 : 0;
                if (at.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && at.Hour is 8 or 17)
                {
                    edges++;
                    caught += AnomalyModel.Deviates(band, Latency(random, at) + 25, AnomalyDirection.Both, 0) ? 1 : 0;
                }
            }
        }

        Assert.True(fired < judged / 100.0, $"{fired} of {judged} hours fired");
        Assert.True(caught >= edges * 0.7, $"{caught} of {edges} quiet hours next to busy ones caught +5σ");
    }

    [Theory]
    [InlineData(7)]
    [InlineData(14)]
    [InlineData(28)]
    public void More_history_catches_as_much(int days)
    {
        // N(200, 20) in 1h windows, 5 spreads (+100) above it the week after: caught at least as often with more history
        // (a slot's own spread of two values once widened it: 84% at 7 days, 63% at 14).
        var (caught, judged) = (0, 0);
        for (var seed = 0; seed < 10; seed++)
        {
            var random = new Random((seed * 101) + days);
            var (o, j, _, _) = Judge(days, Hour, counts: false, Sunday.AddDays(seed % 7), (_, after) => Normal(random, 200, 20) + (after ? 100 : 0), _ => false);
            (caught, judged) = (caught + o, judged + j);
        }

        Assert.True(caught >= judged * 0.75, $"{caught} of {judged} caught");
    }

    [Theory]
    [InlineData(1, 14)]
    [InlineData(1, 28)]
    [InlineData(10, 14)]
    [InlineData(10, 28)]
    [InlineData(60, 14)]
    [InlineData(60, 28)]
    public void A_past_incident_barely_dulls_its_hours(int windowMinutes, int days)
    {
        // N(200, 20), with one 6-hour incident at 10× (Tuesday 10:00–16:00 of the last week learned): those hours still
        // catch 5 spreads the week after nearly as well as without it. One of two values once set a 1h slot's expected
        // value and spread halfway to the incident (caught 0–6%); and as half of a 1m or 10m slot's values over two weeks
        // it set them for the whole slot (caught 0%; 45–80% at 28 days), before they were taken week by week.
        var window = TimeSpan.FromMinutes(windowMinutes);
        double Caught(bool incident)
        {
            var (caught, judged) = (0, 0);
            for (var seed = 0; seed < (windowMinutes == 60 ? 20 : windowMinutes == 10 ? 5 : 2); seed++)
            {
                var random = new Random((seed * 7) + days + windowMinutes);
                var from = Sunday.AddDays(days - 5).AddHours(10);
                var values = Enumerable.Range(0, (int)(TimeSpan.FromDays(days) / window)).Select(i => Sunday + (window * i))
                    .Select(at => (at, incident && at >= from && at < from.AddHours(6) ? 2000 : Normal(random, 200, 20))).ToList();
                var slots = AnomalyModel.Learn(values, window, counts: false);
                for (var at = Sunday.AddDays(days + 2).AddHours(10); at < Sunday.AddDays(days + 2).AddHours(16); at += window)
                {
                    judged++;
                    caught += AnomalyModel.Deviates(AnomalyModel.Band(slots, at + window, window, 3)!, Normal(random, 300, 20), AnomalyDirection.Both, 0) ? 1 : 0;
                }
            }

            return (double)caught / judged;
        }

        var (with, without) = (Caught(true), Caught(false));
        Assert.True(with >= 0.6 && with >= without - 0.2, $"caught {with:P0} after the incident, {without:P0} without one");
    }

    [Theory]
    [InlineData(10, 14, false)]
    [InlineData(10, 28, false)]
    [InlineData(60, 14, false)]
    [InlineData(60, 28, false)]
    [InlineData(10, 14, true)]
    [InlineData(60, 14, true)]
    [InlineData(60, 28, true)]
    public void Noise_that_changes_with_the_time_of_day_keeps_each_times_own(int windowMinutes, int days, bool mirrored)
    {
        // Always about 100, but noisy (σ 40) from 08:00 to 20:59 and calm (σ 5) otherwise, or the other way round. Every
        // hour is at a similar level, so a 1h slot once pooled its spread from the 15 hours either side, noisy and calm
        // alike: noisy hours fired on 33–57% of windows, and calm ones caught 5 of their own spreads 1–32% of the time.
        var window = TimeSpan.FromMinutes(windowMinutes);
        bool Noisy(DateTimeOffset at) => (at.Hour is >= 8 and <= 20) != mirrored;
        var (fired, noisy, caught, calm) = (0, 0, 0, 0);
        for (var seed = 0; seed < (windowMinutes == 60 ? 30 : 5); seed++)
        {
            var random = new Random((seed * 17) + days + windowMinutes + (mirrored ? 1000 : 0));
            var start = Sunday.AddDays(seed % 7);
            var buckets = (int)(TimeSpan.FromDays(days) / window);
            var values = Enumerable.Range(0, buckets).Select(i => start + (window * i)).Select(at => (at, Normal(random, 100, Noisy(at) ? 40 : 5))).ToList();
            var slots = AnomalyModel.Learn(values, window, counts: false);
            for (var i = buckets; i < buckets + (int)(TimeSpan.FromDays(7) / window); i++)
            {
                var at = start + (window * i);
                var band = AnomalyModel.Band(slots, at + window, window, 3)!;
                if (Noisy(at))
                {
                    noisy++;
                    fired += AnomalyModel.Deviates(band, Normal(random, 100, 40), AnomalyDirection.Both, 0) ? 1 : 0;
                }
                else
                {
                    calm++;
                    caught += AnomalyModel.Deviates(band, Normal(random, 125, 5), AnomalyDirection.Both, 0) ? 1 : 0;
                }
            }
        }

        Assert.True(fired < noisy * (windowMinutes == 60 && days == 14 ? 0.02 : 0.01), $"{fired} of {noisy} noisy windows fired");
        Assert.True(caught >= calm * 0.65, $"{caught} of {calm} calm windows caught +5σ");
    }

    [Theory]
    [InlineData(10)]
    [InlineData(60)]
    public void A_lasting_change_of_level_becomes_the_new_normal(int windowMinutes)
    {
        // N(200, 20) for four weeks, then N(300, 20) for good, learned again each day from the last 28 days: it fires while
        // the change is new, then (once over half of the last week is outside the old band) learns the new level and
        // fires on what departs from it, rather than firing for a week and flapping for another as the weeks' medians move.
        var window = TimeSpan.FromMinutes(windowMinutes);
        var random = new Random(windowMinutes);
        var step = Sunday.AddDays(28).AddHours(13);
        var all = new List<(DateTimeOffset At, double Value)>();
        for (var at = Sunday; at < step.AddDays(15); at += window)
        {
            all.Add((at, Normal(random, at >= step ? 300 : 200, 20)));
        }

        double Fired(int day, double shift = 0)
        {
            var to = step.AddDays(day);
            var slots = AnomalyModel.Learn(all.Where(v => v.At >= to.AddDays(-28) && v.At + window <= to), window, counts: false);
            var day1 = all.Where(v => v.At >= to && v.At < to.AddDays(1)).ToList();
            return (double)day1.Count(v => AnomalyModel.Band(slots, v.At + window, window, 3) is { } band && AnomalyModel.Deviates(band, v.Value + shift, AnomalyDirection.Both, 0))
                / day1.Count;
        }

        Assert.True(Fired(1) > 0.6, $"{Fired(1):P0} fired the day after the change");

        // Then it rarely fires (a day of 1h windows is 24: one or two of them while the new level has a week of history).
        var after = Enumerable.Range(6, 8).Select(day => Fired(day)).ToList();
        Assert.True(after.Max() <= 0.1 && after.Average() < 0.04, $"{string.Join(", ", after.Select(f => f.ToString("P0", CultureInfo.InvariantCulture)))} fired 6–13 days after the change");

        Assert.True(Fired(8, shift: 100) > 0.5, $"{Fired(8, shift: 100):P0} of +5σ from the new level caught 8 days after the change");
    }

    [Theory]
    [InlineData(14)]
    [InlineData(28)]
    public void A_weekly_peak_is_normal_on_its_day_and_an_anomaly_on_another(int days)
    {
        // N(200, 20), but 1000 on Mondays 9:00–12:00.
        static bool Monday(DateTimeOffset at) => at.DayOfWeek == DayOfWeek.Monday && at.Hour is >= 9 and < 12;
        var (peakFired, peaks, otherFired, others) = (0, 0, 0, 0);
        for (var seed = 0; seed < 10; seed++)
        {
            var random = new Random((seed * 3) + days);
            var start = Sunday.AddDays(seed % 7);
            var values = Enumerable.Range(0, days * 24).Select(h => start.AddHours(h)).Select(at => (at, Normal(random, Monday(at) ? 1000 : 200, 20))).ToList();
            var slots = AnomalyModel.Learn(values, Hour, counts: false);
            for (var at = start.AddDays(days); at < start.AddDays(days + 7); at = at.AddHours(1))
            {
                var band = AnomalyModel.Band(slots, at + Hour, Hour, 3)!;
                if (Monday(at))
                {
                    peaks++;
                    peakFired += AnomalyModel.Deviates(band, Normal(random, 1000, 20), AnomalyDirection.Both, 0) ? 1 : 0;
                }
                else if (at.DayOfWeek == DayOfWeek.Tuesday && at.Hour is >= 9 and < 12)
                {
                    others++;
                    otherFired += AnomalyModel.Deviates(band, Normal(random, 1000, 20), AnomalyDirection.Both, 0) ? 1 : 0;
                }
            }
        }

        Assert.Equal((0, others), (peakFired, otherFired));
        Assert.Equal(30, peaks);
    }

    [Theory]
    [InlineData(1, 14)]
    [InlineData(10, 14)]
    [InlineData(60, 7)]
    [InlineData(60, 14)]
    [InlineData(60, 28)]
    public void Random_counts_rarely_deviate(int windowMinutes, int days)
    {
        // Events arriving at random, 5 a minute and (sparse) 3 an hour: a median of few counts is often below their rate,
        // so a count's floor is also √ of the level of the hours it pools with.
        var window = TimeSpan.FromMinutes(windowMinutes);
        foreach (var rate in new[] { 5.0, 0.05 })
        {
            var (fired, judged) = (0, 0);
            for (var seed = 0; seed < (windowMinutes == 1 ? 2 : 10); seed++)
            {
                var random = new Random((seed * 31) + days + windowMinutes);
                var (o, j, _, _) = Judge(days, window, counts: true, Sunday.AddDays(seed % 7), (_, _) => Poisson(random, rate * windowMinutes), _ => false);
                (fired, judged) = (fired + o, judged + j);
            }

            Assert.True(fired < judged / 100.0, $"{fired} of {judged} windows fired at {rate} a minute");
        }
    }

    [Theory]
    [InlineData(1, 1.5)]
    [InlineData(1, 10)]
    [InlineData(1, 0)]
    [InlineData(10, 1.5)]
    [InlineData(10, 10)]
    [InlineData(10, 0)]
    [InlineData(60, 1.5)]
    [InlineData(60, 10)]
    [InlineData(60, 0)]
    public void A_level_shift_stays_learned_until_it_fills_the_lookback(int windowMinutes, double factor)
    {
        // N(200, 20) for four weeks, then `factor` times that (its noise too; 0: exactly 0) for four more, learned again
        // every 8 hours to 2 days from the last 28 days. Once about half a slot's weeks were at the new level, the weeks' medians
        // sat between the two with a wide spread: it fired again two to three weeks after the change (up to every window
        // of a day) and caught nothing in between, as the shift was looked for only against the last 7 days. Each span of
        // the last 21, 14 and 7 days is now judged against the history before it.
        var window = TimeSpan.FromMinutes(windowMinutes);
        var random = new Random(windowMinutes + (int)(factor * 10));
        var step = Sunday.AddDays(28).AddHours(13);
        var (fired, caught, judged) = Rolling(
            window, step, 28, TimeSpan.FromHours(windowMinutes == 1 ? 48 : windowMinutes == 10 ? 12 : 8), counts: false,
            at => at < step ? Normal(random, 200, 20) : factor == 0 ? 0 : Normal(random, 200 * factor, 20 * factor),
            at => factor == 0 ? 100 : 100 * factor);

        // Every window has a band, even the day after the change (when the new level's weekdays or weekend had too few
        // days of their own, hours had nothing expected for up to a day).
        Assert.All(judged, j => Assert.Equal(1, j));
        var days = Days(fired, caught, from: 6);
        Assert.True(fired.Skip(6).All(f => f <= 0.1), $"fired by day: {days}");
        Assert.True(caught.Skip(6).All(c => c > 0.5), $"+5σ caught by day: {days}");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(60)]
    public void A_second_level_shift_learns_the_latest_level(int windowMinutes)
    {
        // N(200, 20), then 1.5× (noise too) and, 5 days later, 1.5× that. Shifts were looked for over the last 21 days first
        // and the first found returned: the first step's start, so the baseline learned both levels as one and its spread
        // took both (twice the second level's own): +5σ was caught on 0–25% of windows for about a week. The latest level
        // that holds two days is learned now.
        var window = TimeSpan.FromMinutes(windowMinutes);
        var random = new Random(windowMinutes);
        var step = Sunday.AddDays(28).AddHours(13);
        var second = step.AddDays(5);
        var (fired, caught, judged) = Rolling(
            window, step, 16, TimeSpan.FromHours(windowMinutes == 1 ? 24 : windowMinutes == 10 ? 12 : 6), counts: false,
            at => at < step ? Normal(random, 200, 20) : at < second ? Normal(random, 300, 30) : Normal(random, 450, 45),
            at => at < second ? 150 : 225);

        Assert.All(judged, j => Assert.Equal(1, j));
        var days = Days(fired, caught, from: 0);
        Assert.True(fired[5] > 0.5, $"fired by day: {days}");
        Assert.True(fired.Skip(8).All(f => f <= 0.1), $"fired by day: {days}");

        // A day of 1h windows is 24: a few more or fewer of them caught moves it a lot.
        Assert.True(caught.Skip(8).All(c => c > (windowMinutes == 60 ? 0.35 : 0.5)) && caught.Skip(8).Average() > 0.55, $"+5σ caught by day: {days}");
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(60, false)]
    [InlineData(10, true)]
    [InlineData(60, true)]
    public void A_step_in_a_weekly_pattern_is_one_level(int windowMinutes, bool fixedNoise)
    {
        // Business hours at UTC+10 (random arrivals: 1000 a window on weekdays from 9:00 to 17:00, 200 at night, 100 on
        // weekends; or that plus N(0, 20), noise that doesn't grow with it), 2× (or 3×) from a Wednesday on. A second step
        // was looked for in spreads across all hours: the new level's weekend (a quiet one, many of the old level's spreads
        // from the weekdays) looked like another level, learned on its own, and its weekdays then fired: up to 92% of windows
        // on day 4, and again on days 11–12. Each hour of the day (on weekdays, or on weekends) is now judged from its own
        // level, and a step × k is judged as a ratio, the same in busy and quiet hours.
        var window = TimeSpan.FromMinutes(windowMinutes);
        var random = new Random(windowMinutes + (fixedNoise ? 3 : 0));
        var step = Sunday.AddDays(31).AddHours(13);
        var factor = fixedNoise ? 3 : 2;
        double Rate(DateTimeOffset at) => Business(at, 10) * (at >= step ? factor : 1);
        var (fired, caught, judged) = Rolling(
            window, step, 14, TimeSpan.FromHours(windowMinutes == 10 ? 12 : 6), counts: !fixedNoise,
            at => fixedNoise ? Rate(at) + Normal(random, 0, 20) : Poisson(random, Rate(at)),
            at => fixedNoise ? 100 : 5 * Math.Sqrt(Rate(at)));

        Assert.All(judged, j => Assert.Equal(1, j));
        var days = Days(fired, caught, from: 0);
        Assert.True(fired[0] > 0.5, $"fired by day: {days}");
        Assert.True(fired.Skip(4).All(f => f <= 0.1), $"fired by day: {days}");
    }

    [Theory]
    [InlineData(10)]
    [InlineData(60)]
    public void A_trend_isnt_learned_as_one_level(int windowMinutes)
    {
        // N(200, 20), then growing by a tenth of that a day. Once well outside the bands before it, it was found to be a
        // level shift and learned from where it started: a band as wide as the trend had gone, which fired on nothing and
        // caught 0–28% of +5σ from day 9 to day 20 (1h: 0–12%). A trending stretch is no level: it fires, or is learned in
        // steps of a few days, so the band stays near where it is now.
        var window = TimeSpan.FromMinutes(windowMinutes);
        var random = new Random(windowMinutes + 1);
        var start = Sunday.AddDays(28).AddHours(13);
        double Level(DateTimeOffset at) => at < start ? 1 : 1 + (0.1 * (at - start).TotalDays);
        var (fired, caught, _) = Rolling(
            window, start, 21, TimeSpan.FromHours(windowMinutes == 10 ? 12 : 6), counts: false,
            at => Normal(random, 200 * Level(at), 20), _ => 100);

        // Learned in steps of a few days, so the day after one catches less (and a day of 1h windows is 24 of them).
        var days = Days(fired, caught, from: 9);
        Assert.True(caught.Skip(9).Average() > (windowMinutes == 60 ? 0.5 : 0.7) && caught.Skip(9).All(c => c > 0.2), $"+5σ caught by day: {days}");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public void An_incident_that_comes_and_goes_isnt_learned_as_normal(int windowMinutes)
    {
        // N(200, 20), but from one day on 40% of windows (at random) are 2×. Over a third of the windows outside on one
        // side looked like a level shift, learned from day 6: the incident's windows stopped firing, and the band (both
        // levels) caught +5σ on 8–19% of the others. Since the shift, many of its hours' values are still at the old level:
        // an incident, not a level.
        var window = TimeSpan.FromMinutes(windowMinutes);
        var random = new Random(windowMinutes + 2);
        var start = Sunday.AddDays(28).AddHours(13);
        var (fired, caught, _) = Rolling(
            window, start, 12, TimeSpan.FromHours(windowMinutes == 1 ? 24 : 12), counts: false,
            at => at >= start && random.NextDouble() < 0.4 ? Normal(random, 400, 40) : Normal(random, 200, 20), _ => 100);

        // The incident's windows (40%) fire, and +5σ on the others too (caught: on all windows).
        var days = Days(fired, caught, from: 0);
        Assert.True(fired.All(f => f > 0.3), $"fired by day: {days}");
        Assert.True(caught.All(c => c > 0.7), $"+5σ caught by day: {days}");
    }

    [Theory]
    [InlineData(10, 8)]
    [InlineData(60, 8)]
    [InlineData(10, 20)]
    [InlineData(60, 20)]
    public void An_outage_keeps_firing_and_coming_back_doesnt(int windowMinutes, int length)
    {
        // 50 events a minute, none for 8 or 20 days, then back: it once learned the outage as the new normal after 3–4 days
        // (stopped firing) and then fired on the recovery; then, once it was half the lookback (14 days), still did.
        var window = TimeSpan.FromMinutes(windowMinutes);
        var random = new Random(windowMinutes + length);
        var stop = Sunday.AddDays(28).AddHours(13);
        var (fired, _, judged) = Rolling(
            window, stop, length + 6, TimeSpan.FromHours(windowMinutes == 10 ? 12 : 8), counts: true,
            at => at >= stop && at < stop.AddDays(length) ? 0 : Poisson(random, 50 * windowMinutes), _ => 0);
        var days = Days(fired, fired, from: 0);
        Assert.All(judged, j => Assert.Equal(1, j));
        Assert.True(fired.Take(length).All(f => f >= 0.95), $"fired by day: {days}");
        Assert.True(fired.Skip(length).All(f => f <= 0.05), $"fired by day: {days}");
    }

    [Theory]
    [InlineData(60, false)]
    [InlineData(60, true)]
    [InlineData(10, true)]
    public void Every_resolve_of_a_count_that_stopped_says_why(int windowMinutes, bool businessHours)
    {
        // A count that stops for good, learned again every hour. Its resolve said why only when the firing had started
        // within a day of the stop: at 1h a steady count (10 a minute) learns the outage hour by hour on the day it does, so
        // it fired and resolved again then without a reason. One busy by day and quiet otherwise (business hours at UTC+10, 20
        // a minute and 1) was found stopped from its usual count over all hours, which its quiet hours kept under 5, so only
        // in the last few days, after its resolves: none said why (at 10m, the quiet hours' range takes in 0, so it also
        // resolves there every day). Each hour is now judged by its own usual count, and a resolve while the count is still
        // stopped says so too.
        var window = TimeSpan.FromMinutes(windowMinutes);
        var random = new Random(windowMinutes + (businessHours ? 1 : 0));
        var stop = Sunday.AddDays(28).AddHours(13);
        double Rate(DateTimeOffset at) => !businessHours ? 10 : Weekend(at, 10) || at.AddHours(10).Hour is < 9 or >= 17 ? 1 : 20;
        var (fired, resolves) = Alerting(window, stop, 30, at => at >= stop ? 0 : Poisson(random, Rate(at) * window.TotalMinutes));

        var days = Days(fired, fired, from: 0);
        Assert.True(fired[0] > 0.2 && fired.Skip(28).All(f => f == 0), $"fired by day: {days}");
        Assert.NotEmpty(resolves);
        Assert.All(resolves, r => Assert.True(r.Stop is { } s && (s.At - stop).Duration() <= Hour, $"resolve at {r.At:u} (firing since {r.Since:u}) said nothing"));
        Assert.True(resolves[^1].Stop!.Value.Learned || businessHours, $"last resolve at {resolves[^1].At:u}");
        if (!businessHours)
        {
            // It fired again on the day the outage was learned, and resolved again.
            Assert.True(resolves.Count >= 2 && resolves[^1].Since > stop.AddDays(20), string.Join(", ", resolves.Select(r => $"{r.Since:u}–{r.At:u}")));
        }
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(10, 2)]
    [InlineData(60, 2)]
    [InlineData(60, 10)]
    public void A_step_in_a_count_with_traffic_on_weekdays_only_is_learned(int windowMinutes, double factor)
    {
        // Events only on weekdays from 9:00 to 17:00 UTC (20 a minute, a quarter of the hours), `factor` times as many from
        // a Sunday on. The hours without traffic, 0 at either level, counted as windows that hadn't moved, so under a third
        // were outside: the step was never learned, fired on every busy window and caught nothing more. A count's window
        // that expects 0 and has 0 isn't judged for a shift now (and a step is learned once it is as old as a count with
        // traffic in all hours needs, below).
        var window = TimeSpan.FromMinutes(windowMinutes);
        var random = new Random(windowMinutes + (int)factor);
        var step = Sunday.AddDays(28).AddHours(13);
        double Rate(DateTimeOffset at) => WeekdayHours(at) ? 20 * window.TotalMinutes * (at >= step ? factor : 1) : 0;
        var (fired, caught, judged) = Rolling(
            window, step, 14, TimeSpan.FromHours(windowMinutes == 1 ? 24 : 6), counts: true,
            at => Poisson(random, Rate(at)), Rate, counted: WeekdayHours);

        // Busy windows only: a weekend has none. Twice as many on top is caught once the step is learned (day 3).
        var days = Days(fired, caught, from: 0);
        var busy = Enumerable.Range(4, 10).Where(d => judged[d] > 0).ToList();
        Assert.True(fired[1] > 0.5 && fired[2] > 0.5, $"fired by day: {days}");
        Assert.True(busy.All(d => fired[d] <= 0.02) && busy.All(d => caught[d] > 0.9), $"fired by day: {days}");
    }

    [Theory]
    [InlineData(10, 20, 3.0)]
    [InlineData(10, 20, 0.05)]
    [InlineData(60, 20, 0.3)]
    [InlineData(60, 3, 3.0)]
    public void A_two_day_incident_in_a_count_with_traffic_on_weekdays_only_isnt_learned(int windowMinutes, double rate, double factor)
    {
        // Events on weekdays from 9:00 to 17:00 UTC only, `factor` times as many on a Monday and Tuesday: as only the busy
        // windows were judged for a shift, the incident's 16 hours were over a third of the last 7 days', so it was learned
        // as a new level on Tuesday, and Wednesday, back to normal, fired on 88% of windows. A shift now needs to be a third
        // of the span old in calendar time too (2⅓ days for the last 7), as a count with traffic in all hours does.
        var window = TimeSpan.FromMinutes(windowMinutes);
        var random = new Random(windowMinutes + (int)(factor * 100) + 2 + (int)rate);
        var start = Sunday.AddDays(29).AddHours(9);
        var end = start.AddDays(2);
        var (fired, _, _) = Rolling(
            window, start, 4, Hour, counts: true,
            at => WeekdayHours(at) ? Poisson(random, rate * window.TotalMinutes * (at >= start && at < end ? factor : 1)) : 0, _ => 0, counted: WeekdayHours);

        var days = Days(fired, fired, from: 0);
        Assert.True(fired[0] > 0.9 && fired[1] > 0.9, $"fired by day: {days}");
        Assert.True(fired[2] <= 0.05 && fired[3] <= 0.05, $"fired by day: {days}");
    }

    [Fact]
    public void A_count_with_traffic_on_weekdays_only_is_stopped_from_its_first_busy_window()
    {
        // 20 a minute on weekdays from 9:00 to 17:00 UTC, in 10m windows. Stopped from a Tuesday at 9:00, it was said to be
        // at or near 0 since Monday at 17:00 (the idle evening and night before were at 0 too); and one window at 0 by chance,
        // the first of the day after an idle night or the last before an idle evening, was an outage, the idle hours making
        // it an hour long. The outage starts at its first window in an hour that usually has traffic now, and needs an hour
        // (and 3 windows) of those.
        var window = TimeSpan.FromMinutes(10);
        var tuesday = Sunday.AddDays(23).AddHours(9);
        BaselineSlots Learn(DateTimeOffset end, Func<DateTimeOffset, bool> zero)
        {
            var random = new Random(5);
            var values = new List<(DateTimeOffset Start, double Value)>();
            for (var at = Sunday; at < end; at += window)
            {
                values.Add((at, WeekdayHours(at) && !zero(at) ? Poisson(random, 200) : 0));
            }

            return AnomalyModel.Learn(values, window, counts: true);
        }

        var stopped = Learn(tuesday.AddHours(3), at => at >= tuesday);
        Assert.Equal(tuesday, stopped.OutageSince);
        Assert.Null(stopped.StoppedAt);

        var first = Learn(tuesday + window, at => at >= tuesday);
        Assert.Null(first.OutageSince);
        Assert.Null(first.StoppedAt);

        var last = Learn(tuesday.AddHours(11), at => at == tuesday.AddHours(8) - window);
        Assert.Null(last.OutageSince);
        Assert.Null(last.StoppedAt);
    }

    [Theory]
    [InlineData(1, 10.0, 72)]
    [InlineData(10, 0.5, 82)]
    public void A_count_that_starts_again_and_resolves_before_the_next_refresh_isnt_said_to_be_stopped(int windowMinutes, double rate, int seed)
    {
        // 10 a minute, stopped for 27 days (its outage learned as normal), then back at `rate` a minute: it fired on the
        // traffic, and a resolve on a low window (3 events, or 2 at 10m, where 0 is expected) before the next refresh found
        // it going again said the baseline learned the outage as normal. A resolve is the stop's only with the value at most
        // 1% of what the hour expects, as while the count is still stopped.
        var window = TimeSpan.FromMinutes(windowMinutes);
        var random = new Random(seed);
        var stop = Sunday.AddDays(1).AddHours(13);
        var restart = Sunday.AddDays(28).AddHours(13);
        var (_, resolves) = Alerting(window, restart.AddDays(-1), 4, at => Poisson(random, (at < stop ? 10 : at < restart ? 0 : rate) * windowMinutes));

        Assert.Contains(resolves, r => r.Since < restart && r.Stop is { Learned: true });
        var after = resolves.Where(r => r.Since >= restart).ToList();
        Assert.NotEmpty(after);
        Assert.All(after, r => Assert.True(r.Stop is null, $"resolve at {r.At:u} (firing since {r.Since:u}) said the count stopped"));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(60)]
    public void A_past_multi_day_incident_leaves_its_hours_catching(int windowMinutes)
    {
        // N(200, 20) with a 10-day incident at 1.5×: once it was over, its days widened their hours' bands for the rest of
        // the lookback (+5σ caught 0–17% for over two weeks). Its days are now left out of what is learned.
        var window = TimeSpan.FromMinutes(windowMinutes);
        var random = new Random(windowMinutes);
        var start = Sunday.AddDays(28).AddHours(13);
        var end = start.AddDays(10);
        var (fired, caught, _) = Rolling(
            window, end, 18, TimeSpan.FromHours(windowMinutes == 10 ? 12 : 8), counts: false,
            at => at >= start && at < end ? Normal(random, 300, 20) : Normal(random, 200, 20), _ => 100);
        var days = Days(fired, caught, from: 1);
        Assert.True(fired.Skip(1).All(f => f <= 0.1), $"fired by day: {days}");
        Assert.True(caught.Skip(1).All(c => c > 0.5), $"+5σ caught by day: {days}");
    }

    // A series of `value` from four weeks before `from` to `days` after it, learned again every `every` from its last 28
    // days and judged (N = 3, both directions) until the next: by day from `from`, the share of windows that fired, that
    // caught the value plus `delta`, and that had a band (of the windows `counted`, if given).
    private static (double[] Fired, double[] Caught, double[] Judged) Rolling(
        TimeSpan window, DateTimeOffset from, int days, TimeSpan every, bool counts, Func<DateTimeOffset, double> value, Func<DateTimeOffset, double> delta,
        Func<DateTimeOffset, bool>? counted = null)
    {
        var start = from.AddDays(-28);
        var all = new List<(DateTimeOffset Start, double Value)>();
        for (var at = start; at < from.AddDays(days); at += window)
        {
            all.Add((at, value(at)));
        }

        var (fired, caught, judged, total) = (new int[days], new int[days], new int[days], new int[days]);
        for (var learned = from; learned < from.AddDays(days); learned += every)
        {
            var first = (int)((learned.AddDays(-28) - start) / window);
            var last = (int)((learned - start) / window);
            var slots = AnomalyModel.Learn(all[first..last], window, counts);
            for (var i = last; i < Math.Min(all.Count, last + (int)(every / window)); i++)
            {
                var (at, v) = all[i];
                if (counted?.Invoke(at) == false)
                {
                    continue;
                }

                var day = (int)((at - from).Ticks / TimeSpan.TicksPerDay);
                total[day]++;
                if (AnomalyModel.Band(slots, at + window, window, 3, counts) is { } band)
                {
                    judged[day]++;
                    fired[day] += AnomalyModel.Deviates(band, v, AnomalyDirection.Both, 0) ? 1 : 0;
                    caught[day] += AnomalyModel.Deviates(band, v + delta(at), AnomalyDirection.Both, 0) ? 1 : 0;
                }
            }
        }

        return (
            [.. fired.Select((f, d) => (double)f / Math.Max(1, judged[d]))],
            [.. caught.Select((c, d) => (double)c / Math.Max(1, judged[d]))],
            [.. judged.Select((j, d) => (double)j / Math.Max(1, total[d]))]);
    }

    // A count of `value` from four weeks before `from` to `days` after it, learned again every hour from its last 28 days
    // and evaluated every window (N = 3, both directions) as an alert would: by day from `from`, the share of windows
    // that fired; and each resolve after `from`, with why (AnomalyModel.Stop).
    private static (double[] Fired, List<(DateTimeOffset At, DateTimeOffset Since, (DateTimeOffset At, bool Learned)? Stop)> Resolves) Alerting(
        TimeSpan window, DateTimeOffset from, int days, Func<DateTimeOffset, double> value)
    {
        var start = from.AddDays(-28);
        var all = new List<(DateTimeOffset Start, double Value)>();
        for (var at = start; at < from.AddDays(days); at += window)
        {
            all.Add((at, value(at)));
        }

        var (fired, judged) = (new int[days], new int[days]);
        var resolves = new List<(DateTimeOffset, DateTimeOffset, (DateTimeOffset, bool)?)>();
        DateTimeOffset? since = null;
        for (var learned = from; learned < from.AddDays(days); learned += Hour)
        {
            var first = (int)((learned.AddDays(-28) - start) / window);
            var last = (int)((learned - start) / window);
            var slots = AnomalyModel.Learn(all[first..last], window, counts: true);
            for (var i = last; i < Math.Min(all.Count, last + (int)(Hour / window)); i++)
            {
                var (at, v) = all[i];
                if (AnomalyModel.Band(slots, at + window, window, 3, counts: true) is not { } band)
                {
                    continue;
                }

                var day = (int)((at - from).Ticks / TimeSpan.TicksPerDay);
                var met = AnomalyModel.Deviates(band, v, AnomalyDirection.Both, 0);
                (fired[day], judged[day]) = (fired[day] + (met ? 1 : 0), judged[day] + 1);
                if (met)
                {
                    since ??= at + window;
                }
                else if (since is { } s)
                {
                    resolves.Add((at + window, s, AnomalyModel.Stop(slots, band, s, v)));
                    since = null;
                }
            }
        }

        return ([.. fired.Select((f, d) => (double)f / Math.Max(1, judged[d]))], resolves);
    }

    private static string Days(double[] fired, double[] caught, int from) =>
        string.Join(", ", Enumerable.Range(from, fired.Length - from).Select(d => string.Create(CultureInfo.InvariantCulture, $"{d}: {fired[d]:P0}/{caught[d]:P0}")));

    // Learns `days` of `value` in `window`-wide buckets from `start`, then judges the week after (N = 3, both directions):
    // how many deviated of how many judged, and of those where `counted`.
    private static (int Deviated, int Judged, int CountedDeviated, int Counted) Judge(
        int days, TimeSpan window, bool counts, DateTimeOffset start, Func<DateTimeOffset, bool, double> value, Func<DateTimeOffset, bool> counted)
    {
        var buckets = (int)(TimeSpan.FromDays(days) / window);
        var values = Enumerable.Range(0, buckets).Select(i => start + (window * i)).Select(at => (at, value(at, false))).ToList();
        var slots = AnomalyModel.Learn(values, window, counts);
        var (deviated, judged, countedDeviated, total) = (0, 0, 0, 0);
        for (var i = buckets; i < buckets + (int)(TimeSpan.FromDays(7) / window); i++)
        {
            var at = start + (window * i);
            if (AnomalyModel.Band(slots, at + window, window, 3, counts) is not { } band)
            {
                continue;
            }

            var fires = AnomalyModel.Deviates(band, value(at, true), AnomalyDirection.Both, 0);
            (deviated, judged) = (deviated + (fires ? 1 : 0), judged + 1);
            if (counted(at))
            {
                (countedDeviated, total) = (countedDeviated + (fires ? 1 : 0), total + 1);
            }
        }

        return (deviated, judged, countedDeviated, total);
    }

    private static bool Weekend(DateTimeOffset at, int utcOffset) => at.AddHours(utcOffset).DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    // Weekdays from 9:00 to 17:00 UTC.
    private static bool WeekdayHours(DateTimeOffset at) => !Weekend(at, 0) && at.Hour is >= 9 and < 17;

    private static double Business(DateTimeOffset at, int utcOffset) =>
        Weekend(at, utcOffset) ? 100 : at.AddHours(utcOffset).Hour is >= 9 and < 17 ? 1000 : 200;

    private static double Latency(Random random, DateTimeOffset at) =>
        at.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && at.Hour is >= 9 and < 17 ? Normal(random, 1000, 100) : Normal(random, 100, 5);

    // Random arrivals at `rate`: Poisson (normal, rounded, past 50).
    private static double Poisson(Random random, double rate)
    {
        if (rate > 50)
        {
            return Math.Max(0, Math.Round(Normal(random, rate, Math.Sqrt(rate))));
        }

        var (limit, k, p) = (Math.Exp(-rate), 0, 1.0);
        do
        {
            k++;
            p *= random.NextDouble();
        }
        while (p > limit);
        return k - 1;
    }

    private static List<(DateTimeOffset, double)> Hours(DateTimeOffset from, int hours, Func<DateTimeOffset, double> value) =>
        [.. Enumerable.Range(0, hours).Select(h => from.AddHours(h)).Select(at => (at, value(at)))];

    private static double Normal(Random random, double mean, double deviation) =>
        mean + (deviation * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()));

    // -1, 0 or +1 by hour: a little noise that doesn't move the medians.
    private static double Noise(DateTimeOffset at) => (at.Day + at.Hour) % 3 - 1;
}
