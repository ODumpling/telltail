using System.Globalization;
using System.Text.RegularExpressions;

namespace TellTail.Reports;

/// <summary>
/// The range a report's run reads, relative to its slot: a duration ending at the slot (<c>15m</c>, <c>24h</c>,
/// <c>7d</c>, <c>2w</c>), or a calendar period in the report's time zone: the one before the slot's
/// (<c>previous-day</c>, <c>previous-week</c> Monday to Monday, <c>previous-month</c>) or the one the slot is in, up to
/// the slot (<c>today</c>, <c>this-week</c>, <c>this-month</c>).
/// </summary>
public sealed partial class ReportTimeRange
{
    /// <summary>The longest duration.</summary>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromDays(400);

    /// <summary>The calendar periods, as written.</summary>
    public static readonly string[] Periods = ["today", "previous-day", "this-week", "previous-week", "this-month", "previous-month"];

    private readonly TimeSpan? _duration;
    private readonly string? _period;

    private ReportTimeRange(string text, TimeSpan? duration, string? period)
    {
        Text = text;
        _duration = duration;
        _period = period;
    }

    /// <summary>As saved: lower case, no spaces.</summary>
    public string Text { get; }

    [GeneratedRegex("^([1-9][0-9]{0,5})([mhdw])$")]
    private static partial Regex DurationPattern();

    /// <summary>The range, or why <paramref name="text"/> isn't one.</summary>
    public static (ReportTimeRange? Range, string? Error) Parse(string? text)
    {
        var value = text?.Trim().ToLowerInvariant() ?? "";
        if (Periods.Contains(value))
        {
            return (new ReportTimeRange(value, null, value), null);
        }

        var match = DurationPattern().Match(value);
        if (match.Success)
        {
            var count = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var duration = match.Groups[2].Value switch
            {
                "m" => TimeSpan.FromMinutes(count),
                "h" => TimeSpan.FromHours(count),
                "d" => TimeSpan.FromDays(count),
                _ => TimeSpan.FromDays(count * 7.0),
            };
            if (duration <= MaxDuration)
            {
                return (new ReportTimeRange(value, duration, null), null);
            }
        }

        return (null, $"Use a duration such as 15m, 24h, 7d or 2w (at most {MaxDuration.TotalDays:0}d), or one of {string.Join(", ", Periods)}.");
    }

    /// <summary>From (inclusive) and to (exclusive) for a run at <paramref name="slot"/>, calendar periods read in <paramref name="zone"/>.</summary>
    public (DateTimeOffset From, DateTimeOffset To) Resolve(DateTimeOffset slot, TimeZoneInfo zone)
    {
        if (_duration is { } duration)
        {
            return (slot - duration, slot);
        }

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(slot, zone).DateTime);
        var week = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var month = new DateOnly(today.Year, today.Month, 1);
        return _period switch
        {
            "today" => (Start(today, zone), slot),
            "previous-day" => (Start(today.AddDays(-1), zone), Start(today, zone)),
            "this-week" => (Start(week, zone), slot),
            "previous-week" => (Start(week.AddDays(-7), zone), Start(week, zone)),
            "this-month" => (Start(month, zone), slot),
            _ => (Start(month.AddMonths(-1), zone), Start(month, zone)),
        };
    }

    /// <summary>
    /// The instant <paramref name="date"/> starts in <paramref name="zone"/>: its midnight, or where the clocks skip
    /// midnight (going forward at 00:00), the first minute that exists; where midnight happens twice, the first.
    /// </summary>
    public static DateTimeOffset Start(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        for (var i = 0; i < 24 * 4 && zone.IsInvalidTime(local); i++)
        {
            local = local.AddMinutes(15);
        }

        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }
}
