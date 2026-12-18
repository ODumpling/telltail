using TellTail.Reports;

namespace TellTail.IntegrationTests;

/// <summary>When reports run (<see cref="ReportSchedule"/>) and over what range (<see cref="ReportTimeRange"/>): cron in a time zone across daylight saving time, intervals, missed slots.</summary>
public sealed class ReportScheduleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 7, 15, 0, TimeSpan.Zero);

    private static ReportSchedule Schedule(string? cron, int? interval = null, string zone = "UTC")
    {
        var (schedule, errors) = ReportSchedule.ParseNew(cron, interval, zone, Now);
        Assert.Empty(errors);
        return schedule!;
    }

    private static DateTimeOffset Utc(int month, int day, int hour, int minute = 0, int year = 2026) => new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public void Intervals_count_from_the_epoch_in_utc()
    {
        var schedule = Schedule(null, 360, "Europe/Berlin");
        Assert.Equal(Utc(12, 18, 6), schedule.Previous(Now));
        Assert.Equal(Utc(12, 18, 12), schedule.Next(Now));
        Assert.Equal(Utc(12, 18, 12), schedule.Next(Utc(12, 18, 6)));
        Assert.Equal(Utc(12, 18, 6), schedule.Previous(Utc(12, 18, 6)));
    }

    [Fact]
    public void Cron_reads_its_time_zone_across_daylight_saving_time()
    {
        // Europe/Berlin goes forward at 02:00 on 29 March 2026 and back at 03:00 on 25 October 2026.
        var schedule = Schedule("30 2 * * *", zone: "Europe/Berlin");

        // 02:30 doesn't exist when the clocks go forward: that day's run is at the first time that does, 03:00 CEST.
        Assert.Equal(Utc(3, 28, 1, 30), schedule.Next(Utc(3, 27, 12)));
        Assert.Equal(Utc(3, 29, 1), schedule.Next(Utc(3, 28, 1, 30)));
        Assert.Equal(Utc(3, 30, 0, 30), schedule.Next(Utc(3, 29, 1)));

        // 02:30 happens twice when they go back: it runs once.
        Assert.Equal(Utc(10, 25, 0, 30), schedule.Next(Utc(10, 24, 0, 30)));
        Assert.Equal(Utc(10, 26, 1, 30), schedule.Next(Utc(10, 25, 0, 30)));

        Assert.Equal(Utc(3, 29, 1), schedule.Previous(Utc(3, 29, 1)));
        Assert.Equal(Utc(3, 28, 1, 30), schedule.Previous(Utc(3, 29, 0, 59)));
    }

    [Theory]
    [InlineData("0,30 2 * * *", 2)]
    [InlineData("30 1,2 * * *", 2)]
    [InlineData("*/30 2 * * *", 4)]
    [InlineData("0 * * * *", 25)]
    [InlineData("30 */2 * * *", 13)]
    [InlineData("30 1-2 * * *", 3)]
    public void Cron_runs_through_the_hour_that_comes_twice_only_if_it_steps(string cron, int runs)
    {
        // Europe/Berlin goes back at 03:00 on 25 October 2026: 02:00 to 03:00 comes twice in that 25-hour day.
        var schedule = Schedule(cron, zone: "Europe/Berlin");
        var count = 0;
        for (var slot = schedule.Next(Utc(10, 24, 22).AddTicks(-1)); slot < Utc(10, 25, 23); slot = schedule.Next(slot!.Value))
        {
            count++;
        }

        Assert.Equal(runs, count);
    }

    [Fact]
    public void A_schedule_is_accepted_or_not_whatever_the_next_clock_change_does_and_keeps_running_across_it()
    {
        // Europe/Berlin goes forward at 02:00 on 29 March 2026: 02:02 is 03:00 that day, two minutes before 03:02. Saved
        // in April that is further off than the spacing check looks; saved in March it isn't.
        foreach (var saved in (DateTimeOffset[])[Utc(4, 2, 12), Utc(3, 20, 12, year: 2027)])
        {
            Assert.NotNull(ReportSchedule.ParseNew("2 2,3 * * *", null, "Europe/Berlin", saved).Schedule);
        }

        var schedule = ReportSchedule.Parse("2 2,3 * * *", null, "Europe/Berlin").Schedule!;
        Assert.Equal(Utc(3, 29, 1), schedule.Next(Utc(3, 29, 0)));
        Assert.Equal(Utc(3, 29, 1, 2), schedule.Next(Utc(3, 29, 1)));
        Assert.Equal(new ReportDue(Utc(3, 29, 1, 2), ReportDueAction.Run), schedule.Due(Utc(3, 29, 1), Utc(3, 29, 1, 2), TimeSpan.Zero));
    }

    [Fact]
    public void A_rare_cron_expression_still_has_a_previous_slot()
    {
        var schedule = Schedule("0 9 29 2 *");
        Assert.Equal(Utc(2, 29, 9, year: 2024), schedule.Previous(Now));
        Assert.Equal(Utc(2, 29, 9, year: 2028), schedule.Next(Now));
    }

    [Fact]
    public void Only_the_latest_slot_that_came_runs_and_a_late_one_is_skipped()
    {
        var schedule = Schedule(null, 60);

        // Never ran: the latest slot is the baseline, not run.
        Assert.Equal(new ReportDue(Utc(12, 18, 13), ReportDueAction.Baseline), schedule.Due(null, Utc(12, 18, 13, 20), TimeSpan.FromHours(12)));

        // Nothing came since the last slot.
        Assert.Null(schedule.Due(Utc(12, 18, 13), Utc(12, 18, 13, 59), TimeSpan.FromHours(12)));

        // Three hours down: the 11:00 and 12:00 runs are passed over, 13:00 runs (20 minutes late).
        Assert.Equal(new ReportDue(Utc(12, 18, 13), ReportDueAction.Run, Missed: 2), schedule.Due(Utc(12, 18, 10), Utc(12, 18, 13, 20), TimeSpan.FromHours(12)));

        // Later than the window: skipped.
        Assert.Equal(new ReportDue(Utc(12, 18, 13), ReportDueAction.Skip, Missed: 2), schedule.Due(Utc(12, 18, 10), Utc(12, 18, 13, 20), TimeSpan.FromMinutes(10)));
    }

    [Theory]
    [InlineData("*/1 * * * *", null, "UTC", "cron", "at least 5 minutes apart")]
    [InlineData("0,2 8 * * *", null, "UTC", "cron", "at least 5 minutes apart")]
    [InlineData("0 8 30 2 *", null, "UTC", "cron", "never runs")]
    [InlineData("0 8 * *", null, "UTC", "cron", "five fields")]
    [InlineData(null, null, "UTC", "cron", "either a cron expression or an interval")]
    [InlineData("0 8 * * *", 60, "UTC", "intervalMinutes", "either a cron expression or an interval")]
    [InlineData(null, 4, "UTC", "intervalMinutes", "interval of 5 to 44640 minutes")]
    [InlineData(null, 44641, "UTC", "intervalMinutes", "interval of 5 to 44640 minutes")]
    [InlineData("0 8 * * *", null, "Mars/Olympus_Mons", "timeZone", "not a time zone")]
    public void Invalid_schedules_say_which_field_is_wrong(string? cron, int? interval, string zone, string field, string message)
    {
        var (schedule, errors) = ReportSchedule.ParseNew(cron, interval, zone, Now);
        Assert.Null(schedule);
        Assert.Contains(message, Assert.Single(errors[field]), StringComparison.Ordinal);
    }

    [Fact]
    public void Time_zones_are_kept_by_their_iana_name()
    {
        Assert.NotNull(ReportSchedule.FindZone("Europe/Berlin", out var iana));
        Assert.Equal("Europe/Berlin", iana);
        Assert.NotNull(ReportSchedule.FindZone("W. Europe Standard Time", out var fromWindows));
        Assert.Equal("Europe/Berlin", fromWindows);
        Assert.Null(ReportSchedule.FindZone("Nowhere/Special", out _));
    }

    [Fact]
    public void Schedules_read_in_words()
    {
        Assert.Equal("every 6 hours", ReportSchedule.Describe(null, 360, "UTC"));
        Assert.Equal("every 90 minutes", ReportSchedule.Describe(null, 90, "UTC"));
        Assert.Equal("every 1 day", ReportSchedule.Describe(null, 1440, "UTC"));
        Assert.Equal("cron 0 8 * * 1-5 (Europe/Berlin)", ReportSchedule.Describe("0 8 * * 1-5", null, "Europe/Berlin"));
        Assert.Equal("2026-03-29 03:00 UTC+2", ReportSchedule.Format(Utc(3, 29, 1), ReportSchedule.FindZone("Europe/Berlin", out _)!));
    }

    [Fact]
    public void Durations_end_at_the_slot()
    {
        var slot = Utc(12, 18, 8);
        Assert.Equal((Utc(12, 17, 8), slot), Range("24h").Resolve(slot, TimeZoneInfo.Utc));
        Assert.Equal((Utc(12, 18, 7, 45), slot), Range("15m").Resolve(slot, TimeZoneInfo.Utc));
        Assert.Equal((Utc(12, 4, 8), slot), Range("2W").Resolve(slot, TimeZoneInfo.Utc));
        Assert.Equal("2w", Range(" 2W ").Text);
    }

    [Fact]
    public void Calendar_periods_are_read_in_the_report_time_zone()
    {
        var berlin = ReportSchedule.FindZone("Europe/Berlin", out _)!;

        // Monday 30 March 2026, 08:00 CEST: the day before was 23 hours long (the clocks went forward).
        var slot = Utc(3, 30, 6);
        Assert.Equal((Utc(3, 28, 23), Utc(3, 29, 22)), Range("previous-day").Resolve(slot, berlin));
        Assert.Equal((Utc(3, 29, 22), slot), Range("today").Resolve(slot, berlin));
        Assert.Equal((Utc(3, 29, 22), slot), Range("this-week").Resolve(slot, berlin));
        Assert.Equal((Utc(3, 22, 23), Utc(3, 29, 22)), Range("previous-week").Resolve(slot, berlin));
        Assert.Equal((Utc(1, 31, 23), Utc(2, 28, 23)), Range("previous-month").Resolve(slot, berlin));
        Assert.Equal((Utc(2, 28, 23), slot), Range("this-month").Resolve(slot, berlin));

        // 23:00 on Monday in New York is Tuesday in UTC: its previous day is Sunday there.
        var newYork = ReportSchedule.FindZone("America/New_York", out _)!;
        Assert.Equal((Utc(3, 29, 4), Utc(3, 30, 4)), Range("previous-day").Resolve(Utc(3, 31, 3), newYork));
    }

    [Fact]
    public void A_period_so_far_is_the_one_that_ended_when_a_run_is_just_as_the_next_starts()
    {
        // Midnight in Berlin as Monday 1 June 2026 starts: a new day, week and month.
        var berlin = ReportSchedule.FindZone("Europe/Berlin", out _)!;
        var slot = Utc(5, 31, 22);
        Assert.Equal((Utc(5, 30, 22), slot), Range("today").Resolve(slot, berlin));
        Assert.Equal((Utc(5, 24, 22), slot), Range("this-week").Resolve(slot, berlin));
        Assert.Equal((Utc(4, 30, 22), slot), Range("this-month").Resolve(slot, berlin));

        // As the ones before are.
        foreach (var (soFar, before) in (ReadOnlySpan<(string, string)>)[("today", "previous-day"), ("this-week", "previous-week"), ("this-month", "previous-month")])
        {
            Assert.Equal(Range(before).Resolve(slot, berlin), Range(soFar).Resolve(slot, berlin));
        }

        // A minute later it is the new one.
        Assert.Equal((slot, slot.AddMinutes(1)), Range("today").Resolve(slot.AddMinutes(1), berlin));
    }

    [Fact]
    public void A_range_knows_how_long_it_gets()
    {
        Assert.Equal(TimeSpan.FromHours(36), Range("36h").Longest);
        Assert.Equal(TimeSpan.FromDays(1), Range("today").Longest);
        Assert.Equal(TimeSpan.FromDays(7), Range("this-week").Longest);
        Assert.Equal(TimeSpan.FromDays(31), Range("previous-month").Longest);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0h")]
    [InlineData("1y")]
    [InlineData("401d")]
    [InlineData("yesterday")]
    public void Invalid_time_ranges_are_refused(string text)
    {
        var (range, error) = ReportTimeRange.Parse(text);
        Assert.Null(range);
        Assert.Contains("previous-day", error, StringComparison.Ordinal);
    }

    private static ReportTimeRange Range(string text) => ReportTimeRange.Parse(text).Range!;
}
