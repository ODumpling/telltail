using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Computed;

namespace TellTail.Alerts;

/// <summary>
/// Evaluates the rules that are due and stores their state and history in the metadata store. Each rule runs in its
/// own scope; the scheduler never starts a rule that is still being evaluated. An outcome is saved only if the metadata
/// wasn't restored on this node since the rule was read (<see cref="MetadataRestoreGate"/>).
/// </summary>
public sealed partial class AlertRunner(
    IServiceScopeFactory scopes,
    IOptions<AlertOptions> options,
    MetadataRestoreGate restores,
    TimeProvider time,
    ILogger<AlertRunner> logger)
{
    /// <summary>History entries kept per rule (oldest deleted first).</summary>
    public const int MaxHistory = 200;

    private readonly SemaphoreSlim _slots = new(Math.Max(1, options.Value.MaxConcurrency));

    // The latest evaluation started per rule; StartDueAsync is called by one loop at a time.
    private readonly ConcurrentDictionary<int, Task> _running = new();

    /// <summary>
    /// Starts evaluating every rule that is due and not already running: never evaluated, or its interval has passed
    /// since the last evaluation (less half a scheduler tick, so ticks that land a moment early still count). Returns
    /// at once; at most <see cref="AlertOptions.MaxConcurrency"/> run together, each at the time it actually starts,
    /// so a slow channel delays only its own rule.
    /// </summary>
    public async Task<int> StartDueAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var slack = options.Value.TickInterval / 2;
        List<(int Id, DateTimeOffset? Last, TimeSpan Interval)> rules;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            rules = (await db.AlertRules.AsNoTracking().Select(r => new { r.Id, r.LastEvaluatedAt, r.Interval }).ToListAsync(cancellationToken))
                .Select(r => (r.Id, r.LastEvaluatedAt, r.Interval))
                .ToList();
        }

        foreach (var (id, task) in _running)
        {
            if (task.IsCompleted)
            {
                _running.TryRemove(id, out _);
            }
        }

        var started = 0;
        foreach (var (id, last, interval) in rules)
        {
            if ((last is not { } at || now - at >= interval - slack) && (!_running.TryGetValue(id, out var running) || running.IsCompleted))
            {
                started++;
                // Off the scheduler loop: queries and notifier retries may block.
                _running[id] = Task.Run(() => RunAsync(id, cancellationToken), CancellationToken.None);
            }
        }

        return started;
    }

    /// <summary>
    /// Completes when every evaluation started by <see cref="StartDueAsync"/> has finished (and saved what it sent):
    /// the scheduler waits for this before it gives up leadership or lets the server stop.
    /// </summary>
    public Task WhenIdleAsync() => Task.WhenAll(_running.Values);

    private async Task RunAsync(int id, CancellationToken cancellationToken)
    {
        try
        {
            await _slots.WaitAsync(cancellationToken);
            try
            {
                await EvaluateAsync(id, time.GetUtcNow(), cancellationToken);
            }
            finally
            {
                _slots.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LogEvaluationFailed(ex, id);
        }
    }

    /// <summary>
    /// Evaluates one rule now, whether due or not; false if it doesn't exist. The outcome is saved even if
    /// <paramref name="cancellationToken"/> fires meanwhile (the server stopping, or this node losing leadership):
    /// a notification that got out must be recorded, or the next leader (or this node after a restart) sends it again.
    /// It isn't saved when the metadata was restored meanwhile: it belongs to rows that were replaced.
    /// </summary>
    public async Task<bool> EvaluateAsync(int ruleId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var generation = restores.Generation;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        // One statement: each channel's settings and its delivery revision are read together.
        var rule = await db.AlertRules.Include(r => r.Channels).Include(r => r.ChannelStates).AsSingleQuery()
            .SingleOrDefaultAsync(r => r.Id == ruleId, cancellationToken);
        if (rule is null)
        {
            return false;
        }

        // The signals narrowing its query, as they are now, and a grouped rule's groups (statements of their own: no rows
        // multiplied by the channels').
        await db.Entry(rule).Collection(r => r.Signals).LoadAsync(cancellationToken);
        await db.Entry(rule).Collection(r => r.Groups).LoadAsync(cancellationToken);

        // An anomaly rule's baselines, as the baseline job last stored them (read only).
        var baselines = rule.Condition == AlertConditionKind.Anomaly
            ? await db.AlertBaselines.AsNoTracking().Where(b => b.RuleId == ruleId).ToListAsync(cancellationToken)
            : null;

        IReadOnlyList<AlertHistoryEntry> entries;
        try
        {
            var computed = await db.LoadComputedFieldsAsync(cancellationToken);
            entries = await scope.ServiceProvider.GetRequiredService<AlertEvaluator>().EvaluateAsync(rule, now, computed, cancellationToken, baselines);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogEvaluationFailed(ex, ruleId);
            return true;
        }

        try
        {
            using var hold = await restores.TryEnterAsync(generation, CancellationToken.None);
            if (hold is null)
            {
                LogRestoredMeanwhile(ruleId);
                return true;
            }

            await SaveAsync(db, rule.Id, entries, CancellationToken.None);
            if (rule.Groups.Count > 0)
            {
                await SummarizeStoredAsync(db, rule, CancellationToken.None);
            }
        }
        catch (DbUpdateException ex)
        {
            // Deleted while it was being evaluated: nothing to keep. Otherwise the outcome is lost (and its notifications
            // may go out again), so say so.
            if (await ExistsAsync(ruleId))
            {
                LogSaveFailed(ex, ruleId);
            }
        }

        return true;
    }

    /// <summary>Sends a test notification for a saved rule and records it; null if the rule doesn't exist.</summary>
    public async Task<AlertHistoryEntry?> TestAsync(int ruleId, CancellationToken cancellationToken = default)
    {
        var generation = restores.Generation;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var rule = await db.AlertRules.AsNoTracking().Include(r => r.Channels).Include(r => r.ChannelStates).Include(r => r.Signals).AsSplitQuery()
            .SingleOrDefaultAsync(r => r.Id == ruleId, cancellationToken);
        if (rule is null)
        {
            return null;
        }

        var computed = await db.LoadComputedFieldsAsync(cancellationToken);
        var entry = await scope.ServiceProvider.GetRequiredService<AlertEvaluator>().TestAsync(rule, time.GetUtcNow(), computed, cancellationToken);
        try
        {
            using var hold = await restores.TryEnterAsync(generation, cancellationToken);
            if (hold is not null)
            {
                await SaveAsync(db, ruleId, [entry], cancellationToken);
            }
        }
        catch (DbUpdateException ex)
        {
            // Deleted meanwhile, or not recorded: the result is still worth returning.
            if (await ExistsAsync(ruleId))
            {
                LogSaveFailed(ex, ruleId);
            }
        }

        return entry;
    }

    // Whether the rule still exists, asked afresh (the failed save's context still holds its changes); true if unknown.
    private async Task<bool> ExistsAsync(int ruleId)
    {
        try
        {
            using var scope = scopes.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AlertRules.AnyAsync(r => r.Id == ruleId);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>
    /// A grouped rule's state again, from the groups stored now: one an Editor removed while it was being evaluated is
    /// gone from the store but was part of the summary just saved (whether or not the evaluation changed it).
    /// </summary>
    private static async Task SummarizeStoredAsync(MetadataDbContext db, AlertRule rule, CancellationToken cancellationToken)
    {
        var stored = await db.AlertGroups.AsNoTracking().Where(g => g.RuleId == rule.Id)
            .Select(g => new { g.Status, g.FiringSince, g.FiringNotified })
            .ToListAsync(cancellationToken);
        var saved = (rule.Status, rule.FiringSince, rule.FiringNotified);
        AlertEvaluator.Summarize(rule, stored.Select(g => (g.Status, g.FiringSince, g.FiringNotified)));
        if ((rule.Status, rule.FiringSince, rule.FiringNotified) != saved)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private static async Task SaveAsync(MetadataDbContext db, int ruleId, IReadOnlyList<AlertHistoryEntry> entries, CancellationToken cancellationToken)
    {
        db.AlertHistory.AddRange(entries);
        while (true)
        {
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                break;
            }
            catch (DbUpdateConcurrencyException ex) when (ex.Entries.Count > 0 && ex.Entries.All(e => e.Entity is AlertRuleChannel or AlertGroupState))
            {
                // A channel was changed or taken off the rule while it was being notified, or a group removed while it
                // was being evaluated: the new state wins.
                foreach (var entry in ex.Entries)
                {
                    entry.State = EntityState.Detached;
                }
            }
        }

        if (entries.Count == 0)
        {
            return;
        }

        var cutoff = await db.AlertHistory.Where(h => h.RuleId == ruleId)
            .OrderByDescending(h => h.Id).Skip(MaxHistory).Select(h => (long?)h.Id).FirstOrDefaultAsync(cancellationToken);
        if (cutoff is { } id)
        {
            await db.AlertHistory.Where(h => h.RuleId == ruleId && h.Id <= id).ExecuteDeleteAsync(cancellationToken);
        }
    }

    [LoggerMessage(LogLevel.Error, "Evaluating alert rule {RuleId} failed")]
    private partial void LogEvaluationFailed(Exception exception, int ruleId);

    [LoggerMessage(LogLevel.Warning, "The metadata was restored while alert rule {RuleId} was being evaluated; the outcome is not saved")]
    private partial void LogRestoredMeanwhile(int ruleId);

    [LoggerMessage(LogLevel.Error, "Saving the evaluation of alert rule {RuleId} failed; its state and history are not updated")]
    private partial void LogSaveFailed(Exception exception, int ruleId);
}
