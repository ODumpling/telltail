using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using TellTail.Core;
using TellTail.Core.Cluster;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Retention;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>One retention pass: when it ran and what it removed (segments, audit log entries), or why it failed.</summary>
/// <param name="RowsDeleted">Events, spans, metric data points and profile samples; <paramref name="SpansDeleted"/> of them were spans and <paramref name="MetricPointsDeleted"/> metric data points and <paramref name="ProfileSamplesDeleted"/> profile samples.</param>
/// <param name="Paused">
/// The store skipped the pass (a ClickHouse cutover was running; the audit log was still pruned), or stopped it part-way
/// (per-filter rules working through archived segments when a migration paused retention): the counts are what it
/// removed before then, and the next pass picks up the rest.
/// </param>
public sealed record RetentionRun(
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    DateTimeOffset? EventsCutoff,
    int SegmentsDeleted,
    long RowsDeleted,
    long BytesDeleted,
    int AuditEntriesDeleted,
    string? Error,
    int SegmentsRewritten = 0,
    long SpansDeleted = 0,
    bool Paused = false,
    long MetricPointsDeleted = 0,
    long ProfileSamplesDeleted = 0);

/// <summary>
/// Applies the saved retention policy to the event store and the audit log, one pass at a time, and remembers the
/// last pass (in memory; a pass runs at startup). With Postgres metadata, one pass at a time across nodes too (a
/// manual run isn't limited to the leader): ClickHouse TTL changes stop TTL merges, and a pass that restarts them
/// must not run in the middle of another node's change.
/// </summary>
public sealed partial class RetentionRunner(
    IEventStore store, IServiceScopeFactory scopes, FailureText failures, TimeProvider time, ILogger<RetentionRunner> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile RetentionRun? _lastRun;

    public RetentionRun? LastRun => _lastRun;

    public async Task<RetentionRun> RunAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var startedAt = time.GetUtcNow();
            RetentionRun run;
            try
            {
                using var lockScope = scopes.CreateScope();
                await using var crossNode = await LockAcrossNodesAsync(lockScope.ServiceProvider.GetRequiredService<MetadataDbContext>(), cancellationToken);
                RetentionSettings settings;
                var auditDeleted = 0;
                using (var scope = scopes.CreateScope())
                {
                    settings = await scope.ServiceProvider.GetRequiredService<RetentionSettingsService>().GetAsync(cancellationToken);
                    if (settings.AuditDays is { } auditDays)
                    {
                        auditDeleted = await scope.ServiceProvider.GetRequiredService<AuditLogStore>()
                            .PruneAsync(startedAt - TimeSpan.FromDays(auditDays), cancellationToken);
                    }
                }

                RetentionResult result;
                try
                {
                    result = await store.ApplyRetentionAsync(ToPolicy(settings), startedAt, cancellationToken);
                }
                catch (RetentionIncompleteException)
                {
                    // Another table's step failed (one that keeps failing would otherwise hold the boundaries open for
                    // good), but the events' policy is in force.
                    await SettleAsync(settings, cancellationToken);
                    throw;
                }

                if (!result.Paused)
                {
                    await SettleAsync(settings, cancellationToken);
                }

                run = new RetentionRun(
                    startedAt, time.GetUtcNow(), result.EventsCutoff, result.SegmentsDeleted, result.RowsDeleted, result.BytesDeleted, auditDeleted,
                    null, result.SegmentsRewritten, result.SpansDeleted, result.Paused, result.MetricPointsDeleted, result.ProfileSamplesDeleted);
                var removed = result.SegmentsDeleted > 0 || result.SegmentsRewritten > 0;
                if (result.Paused)
                {
                    // Skipped, or (per-filter rules working through archived segments) stopped part-way.
                    if (removed)
                    {
                        LogStoppedPartWay();
                    }
                    else
                    {
                        LogPaused();
                    }
                }

                if (removed)
                {
                    LogDeleted(
                        result.SegmentsDeleted, result.SegmentsRewritten, result.EventsDeleted, result.SpansDeleted, result.MetricPointsDeleted, result.ProfileSamplesDeleted,
                        result.BytesDeleted, result.EventsCutoff, result.SpansCutoff, result.MetricsCutoff, result.ProfilesCutoff);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                LogFailed(ex);
                run = new RetentionRun(startedAt, time.GetUtcNow(), null, 0, 0, 0, 0, failures.Of(ex));
            }

            _lastRun = run;
            return run;
        }
        finally
        {
            _gate.Release();
        }
    }

    // The policy applied in full (still holding the lock across nodes, before any later pass): the boundaries of those it
    // replaced are settled, so rollups started from now on build late events in before them again (RollupRunner.Horizon).
    // Left unsettled if this fails: they then hold back rollups longer, and the next pass tries again.
    private async Task SettleAsync(RetentionSettings applied, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<RetentionSettingsService>().SettleAsync(applied, time.GetUtcNow(), cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogSettleFailed(ex);
        }
    }

    // A session advisory lock on a connection of its own (unpooled: it doesn't take one of the pass's), held until the
    // connection is closed. Waits as long as the other pass takes (a TTL change on a large table can take minutes).
    private static async Task<IAsyncDisposable?> LockAcrossNodesAsync(MetadataDbContext db, CancellationToken cancellationToken)
    {
        if (!db.Database.IsNpgsql())
        {
            return null;
        }

        var connection = new NpgsqlConnection(PostgresLeaderElection.Dedicated(db.Database.GetConnectionString()!));
        try
        {
            await connection.OpenAsync(cancellationToken);
            // No server-side limit on the wait either (a role's statement or lock timeout would fail it).
            await using (var unlimited = new NpgsqlCommand("SET statement_timeout = 0; SET lock_timeout = 0", connection))
            {
                await unlimited.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var keep = new NpgsqlCommand("SET idle_session_timeout = 0", connection))
            {
                try
                {
                    // Idle for the whole pass: a server-wide idle timeout would end the session and free the lock.
                    await keep.ExecuteNonQueryAsync(cancellationToken);
                }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedObject)
                {
                    // Before Postgres 14 there is no such timeout.
                }
            }

            await using var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", connection) { CommandTimeout = 0 };
            command.Parameters.AddWithValue("key", Cluster.RetentionLockKey);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>The policy the settings describe; event rules are TQL filters, validated when saved.</summary>
    public static RetentionPolicy ToPolicy(RetentionSettings settings) =>
        new(Days(settings.EventsDays), Days(settings.SpansDays))
        {
            Metrics = Days(settings.MetricsDays),
            Profiles = Days(settings.ProfilesDays),
            EventRules = [.. settings.EventRules.Select(r => new RetentionRule(TqlParser.Parse(r.Filter), TimeSpan.FromDays(r.Days)))],
        };

    private static TimeSpan? Days(int? days) => days is { } d ? TimeSpan.FromDays(d) : null;

    [LoggerMessage(LogLevel.Information, "Retention deleted {Segments} segments and rewrote {Rewritten} ({Events} events, {Spans} spans, {MetricPoints} metric points, {ProfileSamples} profile samples, {Bytes} bytes); events cutoff {EventsCutoff}, spans cutoff {SpansCutoff}, metrics cutoff {MetricsCutoff}, profiles cutoff {ProfilesCutoff}")]
    private partial void LogDeleted(
        int segments, int rewritten, long events, long spans, long metricPoints, long profileSamples, long bytes,
        DateTimeOffset? eventsCutoff, DateTimeOffset? spansCutoff, DateTimeOffset? metricsCutoff, DateTimeOffset? profilesCutoff);

    [LoggerMessage(LogLevel.Information, "Retention skipped this pass: a ClickHouse cutover is running")]
    private partial void LogPaused();

    [LoggerMessage(LogLevel.Information, "Retention stopped part-way through archived segments: a ClickHouse migration paused it; the next pass picks up the rest")]
    private partial void LogStoppedPartWay();

    [LoggerMessage(LogLevel.Error, "Retention pass failed")]
    private partial void LogFailed(Exception exception);

    [LoggerMessage(LogLevel.Warning, "Couldn't record that retention applied the policy; the next pass tries again")]
    private partial void LogSettleFailed(Exception exception);
}

/// <summary>
/// Runs <see cref="RetentionRunner"/> at startup and every <see cref="RetentionOptions.Interval"/>; in scaled mode only
/// on the leader (from when it takes over), and a node that loses leadership stops mid-pass.
/// </summary>
public sealed class RetentionJob(RetentionRunner runner, ILeaderElection leadership, IOptions<StorageOptions> options, TimeProvider time) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => leadership.RunWhileLeaderAsync(RunTermAsync, stoppingToken);

    private async Task RunTermAsync(CancellationToken cancellationToken)
    {
        var interval = options.Value.Retention.Interval;
        using var timer = new PeriodicTimer(interval > TimeSpan.Zero ? interval : TimeSpan.FromHours(1), time);
        do
        {
            await runner.RunAsync(cancellationToken);
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }
}
