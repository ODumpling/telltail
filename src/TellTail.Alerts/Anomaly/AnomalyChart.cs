using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TellTail.Core.Access;
using TellTail.Data.Alerts;
using TellTail.Query;

namespace TellTail.Alerts.Anomaly;

/// <summary>An anomaly rule's settings, as judged by: N, direction, least history and least deviation.</summary>
public sealed record AnomalySettings(double Sensitivity, AnomalyDirection Direction, TimeSpan MinHistory, double MinDeviation)
{
    public static AnomalySettings Of(AlertRule rule) => new(rule.AnomalySensitivity, rule.AnomalyDirection, rule.AnomalyMinHistory, rule.AnomalyMinDeviation);
}

/// <summary>A series a chart can show: a group's id and name (empty and null for an ungrouped query).</summary>
public sealed record AnomalySeriesOption(string Id, string? Name);

/// <summary>
/// A series over a range with its baseline: per window-wide bucket (by its start, Unix milliseconds) the value, what was
/// expected and the band (null where nothing was expected), and whether it deviates (never while learning).
/// </summary>
public sealed record AnomalyChartPoints(long[] Times, double?[] Values, double?[] Expected, double?[] Lower, double?[] Upper, bool[] Anomalies);

/// <summary>
/// An anomaly chart (<c>GET /api/alerts/{id}/anomaly</c>, <c>POST /api/alerts/preview</c>).
/// </summary>
/// <param name="Status">
/// <c>ready</c>; <c>learning</c> (too little history yet: <see cref="ReadyAt"/> says when there will be enough);
/// <c>pending</c> (not learned yet, or learned for the rule before it changed); <c>none</c> (no history at all);
/// <c>error</c> (the last refresh failed: <see cref="Message"/>).
/// </param>
/// <param name="Groups">The series to choose from (a grouped query's groups with a baseline); one with an empty id if ungrouped.</param>
/// <param name="Group">The series shown (<see cref="AnomalySeriesOption.Id"/>); null if none.</param>
/// <param name="LearnedFrom">
/// Where the series' baseline was learned from: its history's start, or later where older history was left out
/// (<see cref="Shortened"/>).
/// </param>
/// <param name="Shortened">The series' history was longer than <c>Alerts:Anomaly:MaxRows</c> rows: the oldest was left out.</param>
/// <param name="Capped">More groups than <c>Alerts:MaxGroupsPerRule</c>: only those with the most history are learned.</param>
public sealed record AnomalyChart(
    string Window,
    double Sensitivity,
    string Direction,
    double MinDeviation,
    string Status,
    string? Message,
    DateTimeOffset? HistoryFrom,
    DateTimeOffset? ReadyAt,
    DateTimeOffset? LearnedAt,
    IReadOnlyList<AnomalySeriesOption> Groups,
    string? Group,
    AnomalyChartPoints? Points,
    DateTimeOffset? LearnedFrom = null,
    bool Shortened = false,
    bool Capped = false);

/// <summary>Charts of anomaly rules (stored baselines) and previews (learned on the fly).</summary>
public static class AnomalyCharts
{
    /// <summary>Most days a chart shows.</summary>
    public const int MaxDays = 7;

    public const int DefaultDays = 3;

    /// <summary>
    /// A preview: <paramref name="query"/>'s baselines learned now from its history (as <paramref name="scope"/> reads it), and the chosen series (by group
    /// id; else the one with the most history) over the last <paramref name="days"/> days, judged by
    /// <paramref name="settings"/>. The history shown is part of what it learned from, so it is a little more forgiving
    /// than live evaluation (the median and its spread barely move for a few outliers).
    /// </summary>
    public static async Task<AnomalyChart> PreviewAsync(
        this AnomalyBaselines baselines, AnomalyQuery query, AccessScope scope, TimeSpan window, AnomalySettings settings, string? group, int days, DateTimeOffset now,
        int groupCap, CancellationToken cancellationToken)
    {
        if (baselines.RestrictedUnusableError(scope) is { } unusable)
        {
            return Empty(window, settings, "error", unusable);
        }

        var learned = await baselines.LearnAsync(query, scope, window, now, groupCap, 1, cancellationToken, preview: true);
        var options = learned.Series.Select(s => new AnomalySeriesOption(s.History.Id, s.History.Key?.Name)).ToList();
        var chosen = learned.Series.FirstOrDefault(s => s.History.Id == group) ?? learned.Series.FirstOrDefault();
        if (chosen is null)
        {
            return Empty(window, settings, "none", "The query has no history to learn from in the lookback.", learned.Read.Shortened, learned.Capped);
        }

        var historyFrom = chosen.History.HistoryFrom;
        var minHistory = AnomalyBaselines.MinHistory(settings.MinHistory, baselines.Lookback(scope.IsRestricted));
        var ready = learned.Read.To - historyFrom >= minHistory;
        var points = Points(chosen.History, chosen.Slots, window, learned.Read.To, learned.Read.From, days, query.Counts, settings, ready);
        return new AnomalyChart(
            AlertDuration.Format(window), settings.Sensitivity, AlertCondition.Name(settings.Direction), settings.MinDeviation,
            ready ? "ready" : "learning", ready ? null : Learning(historyFrom + minHistory, chosen.Shortened, learned.Read.To - chosen.LearnedFrom, minHistory), historyFrom,
            historyFrom + minHistory, learned.Read.To,
            [.. options.OrderBy(o => o.Name, StringComparer.Ordinal)], chosen.History.Id, points, chosen.LearnedFrom, chosen.Shortened, learned.Capped);
    }

    /// <summary>
    /// A rule's chart: its stored baselines (those of its current basis) and the chosen series (by group id; else the
    /// first by name) over the last <paramref name="days"/> days, read now as <paramref name="scope"/> (the rule's user's): a grouped query narrowed to that group's key
    /// values (<paramref name="computed"/>: the computed fields they may use).
    /// </summary>
    public static async Task<AnomalyChart> ChartAsync(
        this AnomalyBaselines baselines, Data.MetadataDbContext db, AlertRule rule, AnomalyQuery query, AccessScope scope, ComputedFields computed, string? group, int days,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settings = AnomalySettings.Of(rule);
        var basis = AnomalyBaselines.Basis(rule, computed);
        var stored = (await db.AlertBaselines.AsNoTracking().Where(b => b.RuleId == rule.Id).ToListAsync(cancellationToken))
            .Where(b => b.Basis == basis)
            .OrderBy(b => b.Name, StringComparer.Ordinal).ThenBy(b => b.SeriesId, StringComparer.Ordinal)
            .ToList();
        var chosen = stored.FirstOrDefault(b => b.SeriesId == group) ?? stored.FirstOrDefault();

        // The last refresh's error, if it was for the rule as it is now (not before an edit).
        var error = rule.BaselineBasis == basis ? rule.BaselineError : null;
        if (chosen is null)
        {
            return error is not null
                ? Empty(rule.Window, settings, "error", error)
                : Empty(rule.Window, settings, rule.BaselineRefreshedAt is null || rule.BaselineBasis != basis ? "pending" : "none",
                    rule.BaselineRefreshedAt is null || rule.BaselineBasis != basis
                        ? "The baseline hasn't been learned yet: the leader learns it within a minute or so."
                        : "The query had no history to learn from in the lookback.");
        }

        var end = AnomalyHistory.Floor(now, rule.Window);
        var from = end - TimeSpan.FromDays(Days(days));

        // Only the chosen group's rows, where its key can be written as a filter. If that finds other groups' rows but none
        // of its own (a key the filter doesn't match the way grouping does), all groups' rows; none at all is a quiet group.
        var narrowed = query.Grouped && chosen.Values is { } values ? query.Narrow(Key(chosen, values), computed) : null;
        var read = await baselines.ReadAsync(narrowed ?? query, scope, rule.Window, from, end, now, narrowed is null ? stored.Count : 1, cancellationToken);
        if (narrowed is not null && read.Series.Count > 0 && read.Series.All(s => s.Id != chosen.SeriesId))
        {
            read = await baselines.ReadAsync(query, scope, rule.Window, from, end, now, stored.Count, cancellationToken);
        }

        var series = read.Series.FirstOrDefault(s => s.Id == chosen.SeriesId);
        if (series is not null)
        {
            // Counts are 0, not unknown, from where the baseline's history starts.
            series.HistoryFrom = chosen.HistoryFrom;
        }
        else if (query.Counts)
        {
            series = new SeriesHistory(null, read.From, rule.Window) { HistoryFrom = chosen.HistoryFrom };
        }

        var minHistory = AnomalyBaselines.MinHistory(settings.MinHistory, baselines.Lookback(scope.IsRestricted));
        var ready = AnomalyModel.Ready(chosen, minHistory);
        var readyAt = AnomalyModel.ReadyAt(chosen, minHistory);
        var points = Points(series, chosen.Slots, rule.Window, end, read.From, days, query.Counts, settings, ready);
        return new AnomalyChart(
            AlertDuration.Format(rule.Window), settings.Sensitivity, AlertCondition.Name(settings.Direction), settings.MinDeviation,
            ready ? "ready" : "learning", error ?? (ready ? null : Learning(readyAt, chosen.Shortened, chosen.ComputedAt - chosen.LearnedFrom, minHistory)),
            chosen.HistoryFrom, readyAt, chosen.ComputedAt,
            [.. stored.Select(b => new AnomalySeriesOption(b.SeriesId, b.Name))], chosen.SeriesId, points, chosen.LearnedFrom, chosen.Shortened || read.Shortened);
    }

    // Why a series is learning: too little history yet, or (shortened) more rows than a refresh reads for the least
    // history, so it won't get there by waiting.
    private static string Learning(DateTimeOffset readyAt, bool shortened, TimeSpan learned, TimeSpan minHistory) => shortened
        ? $"Learning: only the last {AlertDuration.Format(WholeDays(learned))} of the series' history fit in Alerts:Anomaly:MaxRows rows, short of the "
            + $"{AlertDuration.Format(minHistory)} it needs. Raise Alerts:Anomaly:MaxRows, widen the window or lower the least history."
        : $"Learning: the baseline needs more history, and alerts from {AlertMessage.Time(readyAt)} if the series keeps reporting.";

    // A span rounded down to whole days (at least a day), or to hours under a day.
    private static TimeSpan WholeDays(TimeSpan span) => span >= TimeSpan.FromDays(1)
        ? TimeSpan.FromDays(Math.Floor(span.TotalDays))
        : TimeSpan.FromHours(Math.Max(1, Math.Floor(span.TotalHours)));

    private static AnomalyChart Empty(TimeSpan window, AnomalySettings settings, string status, string message, bool shortened = false, bool capped = false) =>
        new(AlertDuration.Format(window), settings.Sensitivity, AlertCondition.Name(settings.Direction), settings.MinDeviation,
            status, message, null, null, null, [], null, null, Shortened: shortened, Capped: capped);

    private static int Days(int days) => Math.Clamp(days, 1, MaxDays);

    // A stored baseline's group. Its values don't say which were shortened (for the stored column): a string ending in
    // "…" may have been, and isn't filtered on.
    private static AlertGroupKey Key(AlertBaseline baseline, string values)
    {
        var shortened = new List<string>();
        try
        {
            using var json = JsonDocument.Parse(values);
            foreach (var key in json.RootElement.EnumerateObject())
            {
                if (key.Value.ValueKind == JsonValueKind.String && key.Value.GetString()!.EndsWith('…'))
                {
                    shortened.Add(key.Name);
                }
            }
        }
        catch (JsonException)
        {
            // Filter() writes nothing for it.
        }

        return new AlertGroupKey(baseline.SeriesId, baseline.Name ?? "", values, shortened);
    }

    private static AnomalyChartPoints Points(
        SeriesHistory? series, BaselineSlots slots, TimeSpan window, DateTimeOffset end, DateTimeOffset readFrom, int days, bool counts,
        AnomalySettings settings, bool ready)
    {
        var points = AnomalyHistory.Points(
            series, slots, window, end - TimeSpan.FromDays(Days(days)), end, readFrom, counts, settings.Sensitivity, settings.Direction,
            settings.MinDeviation, ready);
        return new AnomalyChartPoints(
            [.. points.Times.Select(t => t.ToUnixTimeMilliseconds())], [.. points.Values], [.. points.Expected], [.. points.Lower], [.. points.Upper],
            [.. points.Anomalies]);
    }
}
