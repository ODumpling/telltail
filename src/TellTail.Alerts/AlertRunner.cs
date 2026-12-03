using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.Alerts;

namespace TellTail.Alerts;

/// <summary>
/// Evaluates the rules that are due and stores their state and history in the metadata store. Each rule runs in its
/// own scope; the scheduler never starts a rule that is still being evaluated.
/// </summary>
public sealed partial class AlertRunner(
    IServiceScopeFactory scopes, IOptions<AlertOptions> options, TimeProvider time, ILogger<AlertRunner> logger)
{
    /// <summary>History entries kept per rule (oldest deleted first).</summary>
    public const int MaxHistory = 200;

    private readonly SemaphoreSlim _slots = new(Math.Max(1, options.Value.MaxConcurrency));
    private readonly ConcurrentDictionary<int, byte> _running = new();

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

        var started = 0;
        foreach (var (id, last, interval) in rules)
        {
            if ((last is not { } at || now - at >= interval - slack) && _running.TryAdd(id, 0))
            {
                started++;
                // Off the scheduler loop: queries and notifier retries may block.
                _ = Task.Run(() => RunAsync(id, cancellationToken), CancellationToken.None);
            }
        }

        return started;
    }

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
        finally
        {
            _running.TryRemove(id, out _);
        }
    }

    /// <summary>Evaluates one rule now, whether due or not; false if it doesn't exist.</summary>
    public async Task<bool> EvaluateAsync(int ruleId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var rule = await db.AlertRules.Include(r => r.Channels).SingleOrDefaultAsync(r => r.Id == ruleId, cancellationToken);
        if (rule is null)
        {
            return false;
        }

        try
        {
            var entries = await scope.ServiceProvider.GetRequiredService<AlertEvaluator>().EvaluateAsync(rule, now, cancellationToken);
            await SaveAsync(db, rule.Id, entries, cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Deleted while it was being evaluated.
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogEvaluationFailed(ex, ruleId);
        }

        return true;
    }

    /// <summary>Sends a test notification for a saved rule and records it; null if the rule doesn't exist.</summary>
    public async Task<AlertHistoryEntry?> TestAsync(int ruleId, CancellationToken cancellationToken = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var rule = await db.AlertRules.AsNoTracking().Include(r => r.Channels).SingleOrDefaultAsync(r => r.Id == ruleId, cancellationToken);
        if (rule is null)
        {
            return null;
        }

        var entry = await scope.ServiceProvider.GetRequiredService<AlertEvaluator>().TestAsync(rule, time.GetUtcNow(), cancellationToken);
        try
        {
            await SaveAsync(db, ruleId, [entry], cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Deleted meanwhile; the result is still worth returning.
        }

        return entry;
    }

    private static async Task SaveAsync(MetadataDbContext db, int ruleId, IReadOnlyList<AlertHistoryEntry> entries, CancellationToken cancellationToken)
    {
        db.AlertHistory.AddRange(entries);
        await db.SaveChangesAsync(cancellationToken);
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
}
