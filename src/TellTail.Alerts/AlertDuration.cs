using System.Globalization;
using System.Text.RegularExpressions;

namespace TellTail.Alerts;

/// <summary>Durations as rules show them: a whole number and a unit, <c>30s</c>, <c>5m</c>, <c>2h</c>, <c>1d</c>.</summary>
public static partial class AlertDuration
{
    public static bool TryParse(string? text, out TimeSpan duration)
    {
        duration = default;
        var match = Pattern().Match(text?.Trim() ?? "");
        if (!match.Success || !long.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var amount) || amount > 100_000)
        {
            return false;
        }

        duration = match.Groups[2].Value.ToLowerInvariant() switch
        {
            "s" => TimeSpan.FromSeconds(amount),
            "m" => TimeSpan.FromMinutes(amount),
            "h" => TimeSpan.FromHours(amount),
            _ => TimeSpan.FromDays(amount),
        };
        return true;
    }

    /// <summary>The largest unit that divides the duration exactly (<c>90s</c>, <c>5m</c>, <c>0s</c>).</summary>
    public static string Format(TimeSpan duration) =>
        duration.Ticks % TimeSpan.TicksPerSecond != 0 ? $"{(long)duration.TotalMilliseconds}ms"
        : duration == TimeSpan.Zero ? "0s"
        : duration.Ticks % TimeSpan.TicksPerDay == 0 ? $"{(long)duration.TotalDays}d"
        : duration.Ticks % TimeSpan.TicksPerHour == 0 ? $"{(long)duration.TotalHours}h"
        : duration.Ticks % TimeSpan.TicksPerMinute == 0 ? $"{(long)duration.TotalMinutes}m"
        : $"{(long)duration.TotalSeconds}s";

    [GeneratedRegex(@"^(\d{1,6})\s*([smhd])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
