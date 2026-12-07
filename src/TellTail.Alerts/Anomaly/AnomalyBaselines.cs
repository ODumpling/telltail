using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Computed;

namespace TellTail.Alerts.Anomaly;

/// <summary>One series a baseline was learned for: its history, slots and how many values they came from.</summary>
public sealed record LearnedSeries(SeriesHistory History, BaselineSlots Slots, int Samples);

/// <summary>What <see cref="AnomalyBaselines.LearnAsync"/> learned, and from what (<see cref="Read"/>).</summary>
/// <param name="Capped">More groups had history than a rule keeps baselines for (<c>Alerts:MaxGroupsPerRule</c>).</param>
public sealed record Learned(IReadOnlyList<LearnedSeries> Series, HistoryRead Read, bool Capped);

/// <summary>
/// Learns anomaly rules' baselines from their queries' history (<see cref="AnomalyModel"/>, <see cref="AnomalyHistory"/>)
/// and stores them (<see cref="AlertBaseline"/>). <see cref="RefreshAsync"/> is the baseline job's step for one rule.
/// </summary>
public sealed partial class AnomalyBaselines(
    MetadataDbContext db,
    IEventQuery events,
    IMetricQuery metrics,
    MetadataRestoreGate restores,
    IOptions<AlertOptions> options,
    IOptions<QueryLimitOptions> limits,
    ILogger<AnomalyBaselines> logger)
{
    /// <summary>
    /// What a rule's baselines are learned from, as 32 hex digits: its query, window and signals (their filters and
    /// groups). Baselines of another basis are stale (the rule changed) and aren't used. Needs the rule's signals.
    /// </summary>
    public static string Basis(AlertRule rule)
    {
        var text = new StringBuilder(rule.Query).Append('\n').Append(rule.Window.Ticks.ToString(CultureInfo.InvariantCulture));
        foreach (var signal in rule.Signals.OrderBy(s => s.Id))
        {
            text.Append('\n').Append(signal.Id.ToString(CultureInfo.InvariantCulture)).Append('\u001f').Append(signal.Filter).Append('\u001f').Append(signal.Group);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..AlertBaseline.BasisLength];
    }

    /// <summary>How far back baselines learn: <c>Alerts:Anomaly:Lookback</c>, no wider than <c>Query:MaxRange</c>.</summary>
    public static TimeSpan Lookback(AlertOptions options, QueryLimitOptions limits) =>
        limits.MaxRange is { } max && max > TimeSpan.Zero && max < options.Anomaly.LookbackLimit ? max : options.Anomaly.LookbackLimit;

    /// <summary><see cref="AnomalyHistory.ReadAsync"/> under this server's limits.</summary>
    public Task<HistoryRead> ReadAsync(
        AnomalyQuery query, TimeSpan window, DateTimeOffset from, DateTimeOffset to, DateTimeOffset now, int groupsHint, CancellationToken cancellationToken) =>
        AnomalyHistory.ReadAsync(
            events, metrics, query, window, from, to, now, Math.Clamp(limits.Value.MaxRows, 1, EventAggregation.MaxLimit), options.Value.Anomaly.RowLimit,
            limits.Value.Timeout, groupsHint, cancellationToken);

    /// <summary>
    /// Learns <paramref name="query"/>'s baselines from its history up to <paramref name="now"/>: one per series, for
    /// at most <paramref name="groupCap"/> groups (the ones with the most history, then the largest values).
    /// <paramref name="groupsHint"/>: how many groups it had before, to size the reads.
    /// </summary>
    public async Task<Learned> LearnAsync(
        AnomalyQuery query, TimeSpan window, DateTimeOffset now, int groupCap, int groupsHint, CancellationToken cancellationToken)
    {
        var limit = limits.Value;
        var lookback = Lookback(options.Value, limit);
        var read = await ReadAsync(query, window, now - lookback, now, now, groupsHint, cancellationToken);

        // An ungrouped count is 0 (not unknown) from when the store has events: its history starts then, not at its first.
        if (query.Counts && !query.Grouped && query.Events is not null && !read.Shortened)
        {
            var start = await AnomalyHistory.EventsStartAsync(events, read.From, read.To, now, limit.Timeout, cancellationToken);
            var series = read.Series.FirstOrDefault() ?? new SeriesHistory(null);
            if (start is { } first)
            {
                series.HistoryFrom = first < series.HistoryFrom ? first : series.HistoryFrom;
                read = read with { Series = [series] };
            }
        }

        var learned = new List<LearnedSeries>();
        var ranked = read.Series
            .OrderByDescending(s => s.Buckets.Count(b => b.Value is not null))
            .ThenByDescending(s => s.Buckets.Values.Sum(v => Math.Abs(v ?? 0)))
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToList();
        foreach (var series in ranked.Take(groupCap))
        {
            if (read.Shortened && series.HistoryFrom < read.From + window)
            {
                // Present from the start of what was read, with older history left out: it goes back at least the lookback.
                series.HistoryFrom = now - lookback;
            }

            var samples = AnomalyHistory.Samples(series, window, read.To, query.Counts).ToList();
            learned.Add(new LearnedSeries(series, AnomalyModel.Learn(samples, window, query.Counts), samples.Count));
        }

        return new Learned(learned, read, ranked.Count > groupCap);
    }

    /// <summary>
    /// Learns an anomaly rule's baselines afresh and replaces its stored ones, recording when, from what
    /// (<see cref="AlertRule.BaselineBasis"/>) and any error (the stored ones are then kept). False if the rule doesn't
    /// exist or isn't an anomaly rule. Not saved when the metadata was restored meanwhile.
    /// </summary>
    public async Task<bool> RefreshAsync(int ruleId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var generation = restores.Generation;
        var rule = await db.AlertRules.AsNoTracking().Include(r => r.Signals).SingleOrDefaultAsync(r => r.Id == ruleId, cancellationToken);
        if (rule is not { Condition: AlertConditionKind.Anomaly })
        {
            return false;
        }

        var basis = Basis(rule);
        List<AlertBaseline>? rows = null;
        string? error = null;
        try
        {
            var query = AnomalyQuery.Resolve(rule.Query, rule.Signals, await db.LoadComputedFieldsAsync(cancellationToken));
            var hint = await db.AlertBaselines.CountAsync(b => b.RuleId == ruleId, cancellationToken);
            var learned = await LearnAsync(query, rule.Window, now, options.Value.GroupCap, hint, cancellationToken);
            rows = [.. learned.Series.Select(s => new AlertBaseline
            {
                RuleId = ruleId,
                SeriesId = s.History.Id,
                Name = s.History.Key?.Name,
                Values = s.History.Key?.Values,
                Basis = basis,
                ComputedAt = learned.Read.To,
                HistoryFrom = s.History.HistoryFrom == DateTimeOffset.MaxValue ? learned.Read.To : s.History.HistoryFrom,
                Samples = s.Samples,
                Slots = s.Slots,
            })];
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            error = Truncate(ex is Query.TqlException ? $"Invalid query: {ex.Message}" : ex.Message);
            LogRefreshFailed(ex, ruleId);
        }

        using var hold = await restores.TryEnterAsync(generation, cancellationToken);
        if (hold is null)
        {
            return true;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var updated = await db.AlertRules.Where(r => r.Id == ruleId && r.Condition == AlertConditionKind.Anomaly).ExecuteUpdateAsync(
            set => set.SetProperty(r => r.BaselineRefreshedAt, now).SetProperty(r => r.BaselineBasis, basis).SetProperty(r => r.BaselineError, error),
            cancellationToken);
        if (updated == 0)
        {
            // Deleted, or no longer an anomaly rule, meanwhile.
            return true;
        }

        if (rows is not null)
        {
            await db.AlertBaselines.Where(b => b.RuleId == ruleId).ExecuteDeleteAsync(cancellationToken);
            db.AlertBaselines.AddRange(rows);
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static string Truncate(string text) => text.Length > AlertRule.MaxErrorLength ? text[..AlertRule.MaxErrorLength] : text;

    [LoggerMessage(LogLevel.Warning, "Learning the baselines of alert rule {RuleId} failed")]
    private partial void LogRefreshFailed(Exception exception, int ruleId);
}
