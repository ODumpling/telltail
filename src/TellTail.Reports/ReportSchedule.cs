using System.Globalization;
using Cronos;

namespace TellTail.Reports;

/// <summary>What the scheduler does about a report at a given moment (<see cref="ReportSchedule.Due"/>).</summary>
public enum ReportDueAction
{
    /// <summary>Run the slot.</summary>
    Run,

    /// <summary>The slot is later than the missed-run window allows: record it as skipped, don't run it.</summary>
    Skip,

    /// <summary>The report has no last slot yet: take this one as it, without running it (slots before don't count).</summary>
    Baseline,
}

/// <param name="Slot">The slot's time: the latest one due.</param>
/// <param name="Missed">Earlier slots that were due too and are passed over (only the latest one due is ever run).</param>
public sealed record ReportDue(DateTimeOffset Slot, ReportDueAction Action, int Missed = 0);

/// <summary>
/// When a report runs: a five-field cron expression read in a time zone (daylight saving time as the zone has it: a time
/// that doesn't exist on the day the clocks go forward runs at the first one that does; a time that comes twice when they
/// go back runs once, or both times if the expression steps through the minutes or hours: <c>0 * * * *</c> goes hourly), or every <see cref="Interval"/> counted from the Unix epoch (UTC, so a 6-hour interval runs
/// at 00:00, 06:00, 12:00 and 18:00 UTC). A run's time is its slot; slots are whole minutes.
/// </summary>
public sealed class ReportSchedule
{
    /// <summary>
    /// The shortest time between two slots, checked when a schedule is saved (<see cref="ParseNew"/>). On the day the
    /// clocks go forward a cron expression's slots can be closer (02:02 moves to 03:00, next to 03:02): they run as they come.
    /// </summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(5);

    /// <summary>The longest interval (31 days); a cron expression may be further apart (a yearly one).</summary>
    public const int MaxIntervalMinutes = 31 * 24 * 60;

    // Slots looked at to check a cron expression's spacing.
    private const int SpacingSample = 500;

    private readonly CronExpression? _cron;

    private ReportSchedule(CronExpression? cron, TimeSpan? interval, TimeZoneInfo zone)
    {
        _cron = cron;
        Interval = interval;
        Zone = zone;
    }

    /// <summary>Null for a cron schedule.</summary>
    public TimeSpan? Interval { get; }

    public TimeZoneInfo Zone { get; }

    /// <summary>
    /// The schedule, or why it can't be one, keyed by the field at fault (<c>cron</c>, <c>intervalMinutes</c>,
    /// <c>timeZone</c>): exactly one of <paramref name="cron"/> and <paramref name="intervalMinutes"/>, and a known time
    /// zone (<see cref="FindZone"/>). A saved schedule is read with this; a new one also needs <see cref="ParseNew"/>'s checks.
    /// </summary>
    public static (ReportSchedule? Schedule, Dictionary<string, string[]> Errors) Parse(string? cron, int? intervalMinutes, string? timeZone)
    {
        var errors = new Dictionary<string, string[]>();
        var zone = FindZone(timeZone, out _);
        if (zone is null)
        {
            errors["timeZone"] = [$"“{timeZone}” is not a time zone this server knows; use an IANA name such as Europe/Berlin or UTC."];
        }

        cron = string.IsNullOrWhiteSpace(cron) ? null : cron.Trim();
        if ((cron is null) == (intervalMinutes is null))
        {
            errors[cron is null ? "cron" : "intervalMinutes"] = ["Give either a cron expression or an interval in minutes."];
            return (null, errors);
        }

        if (intervalMinutes is { } minutes)
        {
            if (minutes < MinInterval.TotalMinutes || minutes > MaxIntervalMinutes)
            {
                errors["intervalMinutes"] = [$"Use an interval of {MinInterval.TotalMinutes:0} to {MaxIntervalMinutes} minutes (31 days)."];
            }

            return errors.Count > 0 ? (null, errors) : (new ReportSchedule(null, TimeSpan.FromMinutes(minutes), zone!), errors);
        }

        CronExpression expression;
        try
        {
            expression = cron!.Length > 100 || cron.Contains('\0')
                ? throw new CronFormatException("too long")
                : CronExpression.Parse(cron, CronFormat.Standard);
        }
        catch (CronFormatException)
        {
            errors["cron"] = ["Enter a cron expression of five fields: minute hour day-of-month month day-of-week, such as 0 8 * * 1-5."];
            return (null, errors);
        }

        return zone is null ? (null, errors) : (new ReportSchedule(expression, null, zone), errors);
    }

    /// <summary>
    /// <see cref="Parse"/> for a schedule being saved: a cron expression must also run some time, and its slots be at
    /// least <see cref="MinInterval"/> apart, checked over its next 500 after <paramref name="now"/> as written (in UTC,
    /// so what is accepted doesn't depend on how near the time zone's next clock change is).
    /// </summary>
    public static (ReportSchedule? Schedule, Dictionary<string, string[]> Errors) ParseNew(string? cron, int? intervalMinutes, string? timeZone, DateTimeOffset now)
    {
        var (schedule, errors) = Parse(cron, intervalMinutes, timeZone);
        if (schedule?._cron is not { } expression)
        {
            return (schedule, errors);
        }

        var previous = expression.GetNextOccurrence(now, TimeZoneInfo.Utc);
        if (previous is null)
        {
            errors["cron"] = ["This cron expression never runs."];
            return (null, errors);
        }

        for (var i = 0; i < SpacingSample && expression.GetNextOccurrence(previous.Value, TimeZoneInfo.Utc) is { } next; i++)
        {
            if (next - previous.Value < MinInterval)
            {
                errors["cron"] = [string.Create(CultureInfo.InvariantCulture, $"Runs must be at least {MinInterval.TotalMinutes:0} minutes apart; this expression runs at {previous:HH:mm} and again at {next:HH:mm}.")];
                return (null, errors);
            }

            previous = next;
        }

        return (schedule, errors);
    }

    /// <summary>
    /// The time zone named <paramref name="id"/> (an IANA name, or a Windows one), with its IANA name as
    /// <paramref name="normalized"/> so it reads the same on every node; null if this server doesn't know it.
    /// </summary>
    public static TimeZoneInfo? FindZone(string? id, out string normalized)
    {
        normalized = "";
        id = id?.Trim();
        if (string.IsNullOrEmpty(id) || id.Length > 64 || id.Contains('\0') || !TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone))
        {
            return null;
        }

        normalized = zone.HasIanaId ? zone.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : zone.Id;
        return zone;
    }

    /// <summary>The first slot after <paramref name="after"/>; null if there is none (a cron expression that never runs again).</summary>
    public DateTimeOffset? Next(DateTimeOffset after)
    {
        if (Interval is { } interval)
        {
            return Previous(after)!.Value + interval;
        }

        return _cron!.GetNextOccurrence(after, Zone, inclusive: false);
    }

    /// <summary>The latest slot at or before <paramref name="at"/>; null if there is none in the last eight years.</summary>
    public DateTimeOffset? Previous(DateTimeOffset at)
    {
        if (Interval is { } interval)
        {
            var ticks = at.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
            var start = ticks - (((ticks % interval.Ticks) + interval.Ticks) % interval.Ticks);
            return new DateTimeOffset(DateTimeOffset.UnixEpoch.UtcTicks + start, TimeSpan.Zero);
        }

        // Cron has no "previous": look back further each time, so a frequent expression reads a day of slots and a yearly
        // one (29 February) up to eight years.
        foreach (var days in (int[])[1, 32, 367, 8 * 366])
        {
            var from = at.AddDays(-days);
            if (from < DateTimeOffset.UnixEpoch)
            {
                from = DateTimeOffset.UnixEpoch;
            }

            DateTimeOffset? last = null;
            foreach (var slot in _cron!.GetOccurrences(from, at, Zone, fromInclusive: true, toInclusive: true))
            {
                last = slot;
            }

            if (last is not null)
            {
                return last;
            }
        }

        return null;
    }

    /// <summary>
    /// What to do at <paramref name="now"/> for a report whose last slot was <paramref name="lastSlot"/>: null when no
    /// slot has come since. Only the latest slot that has come is considered (any before it are passed over, counted in
    /// <see cref="ReportDue.Missed"/>): it runs, unless it is more than <paramref name="allowed"/> late (no node ran
    /// reports then), when it is skipped. Without a last slot, the latest one is the baseline.
    /// </summary>
    public ReportDue? Due(DateTimeOffset? lastSlot, DateTimeOffset now, TimeSpan allowed)
    {
        var latest = Previous(now);
        if (latest is null)
        {
            return null;
        }

        if (lastSlot is null)
        {
            return new ReportDue(latest.Value, ReportDueAction.Baseline);
        }

        if (latest.Value <= lastSlot.Value)
        {
            return null;
        }

        var missed = 0;
        for (var slot = Next(lastSlot.Value); slot is { } s && s < latest.Value && missed < 1000; slot = Next(s))
        {
            missed++;
        }

        return new ReportDue(latest.Value, now - latest.Value > allowed ? ReportDueAction.Skip : ReportDueAction.Run, missed);
    }

    /// <summary>A time as <c>2026-03-29 02:30 CEST</c>-like text in <paramref name="zone"/>: <c>yyyy-MM-dd HH:mm</c> and its UTC offset.</summary>
    public static string Format(DateTimeOffset time, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(time, zone);
        return local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " " + Offset(local.Offset);
    }

    /// <summary><c>UTC</c>, <c>UTC+2</c>, <c>UTC-3:30</c>.</summary>
    public static string Offset(TimeSpan offset)
    {
        if (offset == TimeSpan.Zero)
        {
            return "UTC";
        }

        var sign = offset < TimeSpan.Zero ? "-" : "+";
        var abs = offset.Duration();
        return abs.Minutes == 0
            ? string.Create(CultureInfo.InvariantCulture, $"UTC{sign}{abs.Hours}")
            : string.Create(CultureInfo.InvariantCulture, $"UTC{sign}{abs.Hours}:{abs.Minutes:00}");
    }

    /// <summary>How the schedule reads: <c>every 6 hours</c>, <c>cron 0 8 * * 1-5 (Europe/Berlin)</c>.</summary>
    public static string Describe(string? cron, int? intervalMinutes, string timeZone) => intervalMinutes is { } minutes
        ? "every " + DescribeMinutes(minutes)
        : $"cron {cron} ({timeZone})";

    /// <summary><c>5 minutes</c>, <c>1 hour</c>, <c>90 minutes</c>, <c>2 days</c>.</summary>
    public static string DescribeMinutes(int minutes) => minutes switch
    {
        _ when minutes % 1440 == 0 => Plural(minutes / 1440, "day"),
        _ when minutes % 60 == 0 => Plural(minutes / 60, "hour"),
        _ => Plural(minutes, "minute"),
    };

    private static string Plural(int count, string unit) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {unit}{(count == 1 ? "" : "s")}");
}
