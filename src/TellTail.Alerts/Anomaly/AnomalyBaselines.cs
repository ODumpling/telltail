using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TellTail.Core;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Storage;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Computed;
using TellTail.Query;

namespace TellTail.Alerts.Anomaly;

/// <summary>
/// One series a baseline was learned for: its history, slots, how many values they came from and from when
/// (<see cref="LearnedFrom"/>: later than its history's start where older history was left out, <see cref="Shortened"/>).
/// </summary>
public sealed record LearnedSeries(SeriesHistory History, BaselineSlots Slots, int Samples, DateTimeOffset LearnedFrom, bool Shortened);

/// <summary>What <see cref="AnomalyBaselines.LearnAsync"/> learned, and from what (<see cref="Read"/>).</summary>
/// <param name="Capped">More groups had history than a rule keeps baselines for (<c>Alerts:MaxGroupsPerRule</c>).</param>
public sealed record Learned(IReadOnlyList<LearnedSeries> Series, HistoryRead Read, bool Capped);

/// <summary>
/// Learns anomaly rules' baselines from their queries' history (<see cref="AnomalyModel"/>, <see cref="AnomalyHistory"/>)
/// and stores them (<see cref="AlertBaseline"/>). <see cref="RefreshAsync"/> is the baseline job's step for one rule.
/// </summary>
public sealed partial class AnomalyBaselines(
    MetadataDbContext db,
    AlertReads reads,
    MetadataRestoreGate restores,
    IOptions<AlertOptions> options,
    IOptions<QueryLimitOptions> limits,
    IOptions<StorageOptions> storage,
    FailureText failures,
    ILogger<AnomalyBaselines> logger)
{
    /// <summary>
    /// What a rule's baselines are learned from, as 32 hex digits: its query, window, the scope it reads through
    /// (<see cref="AlertRule.RunScopeKey"/>), signals (their filters and groups)
    /// and the definitions of the computed fields those use (<paramref name="computed"/>, as they are now). Baselines of
    /// another basis are stale (the rule, or a computed field it uses, changed) and aren't used. Needs the rule's signals.
    /// </summary>
    public static string Basis(AlertRule rule, ComputedFields computed)
    {
        var text = new StringBuilder(rule.Query).Append('\n').Append(rule.Window.Ticks.ToString(CultureInfo.InvariantCulture));
        if (rule.RunScopeKey is { } scope)
        {
            // Read through another scope, it reads other rows.
            text.Append("\nscope ").Append(scope);
        }

        foreach (var signal in rule.Signals.OrderBy(s => s.Id))
        {
            text.Append('\n').Append(signal.Id.ToString(CultureInfo.InvariantCulture)).Append('\u001f').Append(signal.Filter).Append('\u001f').Append(signal.Group);
        }

        var names = rule.Signals.Select(s => s.Filter).Prepend(rule.Query)
            .SelectMany(TqlParser.ComputedFieldReferences)
            .Select(n => n.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal);
        foreach (var name in names)
        {
            // An unknown one as \u0000, so defining it later relearns too.
            text.Append('\n').Append('$').Append(name).Append('\u001f').Append(computed.Text(name) ?? "\u0000");
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..AlertBaseline.BasisLength];
    }

    /// <summary>How far back baselines learn: <c>Alerts:Anomaly:Lookback</c>, no wider than <c>Query:MaxRange</c>.</summary>
    public static TimeSpan Lookback(AlertOptions options, QueryLimitOptions limits) =>
        limits.MaxRange is { } max && max > TimeSpan.Zero && max < options.Anomaly.LookbackLimit ? max : options.Anomaly.LookbackLimit;

    /// <summary>This server's <see cref="Lookback(AlertOptions, QueryLimitOptions)"/>.</summary>
    public TimeSpan Lookback() => Lookback(options.Value, limits.Value);

    /// <summary>
    /// How far back baselines learn for a rule read through a <paramref name="restricted"/> scope: the
    /// <see cref="Lookback(AlertOptions, QueryLimitOptions)"/>, but no further back than such reads see
    /// (<see cref="StorageOptions.RestrictedHistory"/>: they leave archived segments out, #430). So a rule's least history
    /// counts for at most a day less than that (<see cref="MinHistory"/>), and its baselines get ready.
    /// </summary>
    public static TimeSpan Lookback(AlertOptions options, QueryLimitOptions limits, StorageOptions storage, bool restricted) =>
        Lookback(options, limits) is var lookback && restricted && storage.RestrictedHistory() is { } local && local < lookback ? local : lookback;

    /// <summary>This server's <see cref="Lookback(AlertOptions, QueryLimitOptions, StorageOptions, bool)"/>.</summary>
    public TimeSpan Lookback(bool restricted) => Lookback(options.Value, limits.Value, storage.Value, restricted);

    /// <summary>How <see cref="RestrictedUnusableError(bool)"/> starts: a rule whose last refresh failed with it is due again once it no longer holds.</summary>
    public const string RestrictedUnusable = "Anomaly rules learn from at least 2 days of history, but rules read under access policies read only ";

    /// <summary>
    /// Why a rule read through <paramref name="scope"/> can't learn: restricted, it reads less than 2 days of history
    /// (<see cref="Usable"/>), as <c>Storage:Archive:After</c> keeps no more local (#430). Null when it can (or when only
    /// <c>Query:MaxRange</c> is too short: a rule isn't saved then).
    /// </summary>
    public string? RestrictedUnusableError(AccessScope scope) => RestrictedUnusableError(scope.IsRestricted);

    /// <summary><see cref="RestrictedUnusableError(AccessScope)"/> for a rule read through a scope that is <paramref name="restricted"/> or not.</summary>
    public string? RestrictedUnusableError(bool restricted) =>
        restricted && Lookback(restricted: true) is var lookback && !Usable(lookback) && Usable(Lookback())
            ? RestrictedUnusable + $"{AlertDuration.Format(lookback)} "
                + "(Storage:Archive:After: older data is archived, and left out of their reads). An Admin can turn on Storage:Archive:RestrictedReads, or archive later."
            : null;

    /// <summary>
    /// Whether anomaly rules can learn anything with this lookback: at least 2 days (<see cref="AnomalyOptions.MinLookback"/>;
    /// the model expects a value only from 2 days of history). Only a <c>Query:MaxRange</c> under 2 days makes it shorter.
    /// </summary>
    public static bool Usable(TimeSpan lookback) => lookback >= AnomalyOptions.MinLookback;

    /// <summary>Why anomaly rules can't be used with <paramref name="lookback"/> (see <see cref="Usable"/>).</summary>
    public static string UnusableError(TimeSpan lookback) =>
        $"Anomaly rules learn from at least 2 days of history, but Query:MaxRange allows only {AlertDuration.Format(lookback)}.";

    /// <summary>
    /// Most <see cref="AlertRule.AnomalyMinHistory"/> can be: a day less than the lookback, so a series that first reports
    /// in the lookback's first day (and one whose older history was left out, see <see cref="LearnAsync"/>) gets there.
    /// </summary>
    public static TimeSpan MaxMinHistory(TimeSpan lookback) => lookback - TimeSpan.FromDays(1);

    /// <summary>
    /// The least history a rule's baselines need to be ready: its <paramref name="minHistory"/>, but no more than
    /// <see cref="MaxMinHistory"/> (the lookback may have been shortened since the rule was saved).
    /// </summary>
    public static TimeSpan MinHistory(TimeSpan minHistory, TimeSpan lookback) =>
        MaxMinHistory(lookback) is var max && minHistory > max ? (max > TimeSpan.Zero ? max : TimeSpan.Zero) : minHistory;

    /// <summary>
    /// History a series needs to count as reaching back the whole lookback when older history was left out: two weeks,
    /// so every hour of the week is learned from two (see <see cref="LearnAsync"/>).
    /// </summary>
    public static readonly TimeSpan FullHistory = TimeSpan.FromDays(14);

    /// <summary>
    /// A count series of a cut-short read whose first row is this close to the read's start was there before it too
    /// (its windows without events have no row), and counts as cut short: learned with 0 from the read's start.
    /// </summary>
    public static readonly TimeSpan QuietStart = TimeSpan.FromDays(1);

    /// <summary>A refresh that takes this long is logged (with how many series it learned).</summary>
    public static readonly TimeSpan SlowRefresh = TimeSpan.FromSeconds(30);

    /// <summary>
    /// <see cref="AnomalyHistory.ReadAsync"/> under this server's limits, as <paramref name="scope"/> reads: <c>Alerts:Anomaly:MaxRows</c> per series, for up
    /// to <c>Alerts:MaxGroupsPerRule</c> series, and <c>Alerts:Anomaly:MaxReadRows</c> in all (<paramref name="preview"/>: a
    /// preview's share of it, <see cref="AnomalyOptions.PreviewRowLimit"/>).
    /// </summary>
    public Task<HistoryRead> ReadAsync(
        AnomalyQuery query, AccessScope scope, TimeSpan window, DateTimeOffset from, DateTimeOffset to, DateTimeOffset now, int groupsHint, CancellationToken cancellationToken,
        bool preview = false) =>
        AnomalyHistory.ReadAsync(
            reads.Store.EventsFor(scope), reads.Store.MetricsFor(scope), query, window, from, to, now, Math.Clamp(limits.Value.MaxRows, 1, EventAggregation.MaxLimit), options.Value.Anomaly.RowLimit,
            options.Value.GroupCap, preview ? options.Value.Anomaly.PreviewRowLimit : options.Value.Anomaly.ReadRowLimit, limits.Value.Timeout, groupsHint,
            cancellationToken);

    /// <summary>
    /// Learns <paramref name="query"/>'s baselines from its history (as <paramref name="scope"/> reads it: the rule's user's, <see cref="AlertReads"/>) up to <paramref name="now"/>: one per series, for
    /// at most <paramref name="groupCap"/> groups (the ones with the most history, then the largest values).
    /// <paramref name="groupsHint"/>: how many groups it had before, to size the reads. <paramref name="preview"/>: read
    /// a preview's share of the rows.
    /// </summary>
    public async Task<Learned> LearnAsync(
        AnomalyQuery query, AccessScope scope, TimeSpan window, DateTimeOffset now, int groupCap, int groupsHint, CancellationToken cancellationToken, bool preview = false)
    {
        var limit = limits.Value;
        var lookback = Lookback(options.Value, limit, storage.Value, scope.IsRestricted);
        var read = await ReadAsync(query, scope, window, now - lookback, now, now, groupsHint, cancellationToken, preview);

        // An ungrouped count is 0 (not unknown) from when the store has events: its history starts then, not at its first.
        if (query.Counts && !query.Grouped && query.Events is not null && !read.Shortened)
        {
            var start = await AnomalyHistory.EventsStartAsync(reads.Store.EventsFor(scope), read.From, read.To, now, limit.Timeout, cancellationToken);
            var series = read.Series.FirstOrDefault() ?? new SeriesHistory(null, read.From, window);
            if (start is { } first)
            {
                series.HistoryFrom = first < series.HistoryFrom ? first : series.HistoryFrom;
                read = read with { Series = [series] };
            }
        }

        var learned = new List<LearnedSeries>();
        var ranked = read.Series
            .OrderByDescending(s => s.Count)
            .ThenByDescending(s => s.Size)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToList();
        foreach (var series in ranked.Take(groupCap))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Present from the start of what was read, with older history left out (a count, whose windows without a row
            // are 0: with a row in the read's first day, as a quiet one may not have in its first windows).
            var shortened = read.Shortened && series.HistoryFrom < read.From + (query.Counts ? QuietStart : window);
            var learnedFrom = shortened || series.HistoryFrom < read.From ? read.From : series.HistoryFrom;
            if (shortened)
            {
                // For being ready, it goes back the lookback if at least two weeks were read (every hour of the week learned
                // from two; its values before the read's start are still not learned from), else only as far as was read.
                series.HistoryFrom = read.To - read.From >= FullHistory ? AnomalyHistory.Floor(now - lookback, window) : read.From;
            }

            // Learned only from what was read (a count is 0 in its buckets without a row from its start, but no earlier
            // than the read's).
            var samples = AnomalyHistory.Samples(series, window, read.From, read.To, query.Counts).ToList();
            learned.Add(new LearnedSeries(series, AnomalyModel.Learn(samples, window, query.Counts), samples.Count, learnedFrom, shortened));
        }

        return new Learned(learned, read, ranked.Count > groupCap);
    }

    /// <summary>
    /// Learns an anomaly rule's baselines afresh and replaces its stored ones, recording when, from what
    /// (<see cref="AlertRule.BaselineBasis"/>) and any error (the stored ones are then kept). False if the rule doesn't
    /// exist or isn't an anomaly rule, or reads through another access scope now than its state was read through: it is
    /// learned once its next evaluation has read through that one. Not saved when the metadata was restored meanwhile.
    /// </summary>
    public async Task<bool> RefreshAsync(int ruleId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var generation = restores.Generation;
        var rule = await db.AlertRules.AsNoTracking().Include(r => r.Signals).SingleOrDefaultAsync(r => r.Id == ruleId, cancellationToken);
        if (rule is not { Condition: AlertConditionKind.Anomaly })
        {
            return false;
        }

        var computed = await db.LoadComputedFieldsAsync(cancellationToken);
        var basis = Basis(rule, computed);
        List<AlertBaseline>? rows = null;
        var timeout = options.Value.Anomaly.RefreshLimit;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var started = Stopwatch.GetTimestamp();
        string? error = null;
        var kept = false;
        try
        {
            var query = AnomalyQuery.Resolve(rule.Query, rule.Signals, computed);
            var hint = await db.AlertBaselines.CountAsync(b => b.RuleId == ruleId, deadline.Token);
            kept = await db.AlertBaselines.AnyAsync(b => b.RuleId == ruleId && b.Basis == basis, deadline.Token);
            var scope = await reads.ScopeAsync(rule, deadline.Token);
            if (await reads.KeyAsync(scope, deadline.Token) != rule.RunScopeKey)
            {
                return false;
            }

            if (RestrictedUnusableError(scope) is { } unusable)
            {
                // Nothing to learn from: no baselines, and the rule says why (else it would be ready with none of the
                // history the model needs, and never fire).
                error = unusable;
                rows = [];
            }
            else
            {
                var learned = await LearnAsync(query, scope, rule.Window, now, options.Value.GroupCap, hint, deadline.Token);
                rows = [.. learned.Series.Select(s => new AlertBaseline
                {
                    RuleId = ruleId,
                    SeriesId = s.History.Id,
                    Name = s.History.Key?.Name,
                    Values = s.History.Key?.Values,
                    Basis = basis,
                    ComputedAt = learned.Read.To,
                    HistoryFrom = s.History.HistoryFrom == DateTimeOffset.MaxValue ? learned.Read.To : s.History.HistoryFrom,
                    LearnedFrom = s.LearnedFrom == DateTimeOffset.MaxValue ? learned.Read.To : s.LearnedFrom,
                    Shortened = s.Shortened,
                    Samples = s.Samples,
                    Slots = s.Slots,
                })];
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            error = Truncate(
                ex is Query.TqlException ? $"Invalid query: {ex.Message}"
                : deadline.IsCancellationRequested
                    ? $"Learning took longer than Alerts:Anomaly:RefreshTimeout ({AlertDuration.Format(timeout)}): " + (kept
                        ? "the baselines learned before are kept."
                        : "it has no baselines for the rule as it is now yet (never learned, or not since it changed), so its series aren't judged until a refresh finishes.")
                : failures.Of(ex));
            LogRefreshFailed(ex, ruleId);
        }

        var elapsed = Stopwatch.GetElapsedTime(started);
        if (elapsed >= SlowRefresh)
        {
            LogSlowRefresh(ruleId, (long)elapsed.TotalMilliseconds, rows?.Count ?? 0);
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

    [LoggerMessage(LogLevel.Warning, "Learning the baselines of alert rule {RuleId} took {ElapsedMs} ms ({Series} series learned)")]
    private partial void LogSlowRefresh(int ruleId, long elapsedMs, int series);
}
