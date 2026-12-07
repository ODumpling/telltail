using DuckDB.NET.Data;
using TellTail.Core.Storage;

namespace TellTail.Storage.Embedded;

// Retention: drop whole segments whose newest row is older than their signal's cutoff (events, spans, metric data
// points and profile samples each have their own catalog and cutoff; all are deleted in one transaction). Per-filter event rules rewrite the
// segments holding expired events instead (DuckDbEventStore.Rewrite.cs).
//
// Catalog first, file second. Deleting the catalog rows is the switch point: queries that start after
// it never list the files; queries that already listed them keep reading them, because the files are
// only deleted once those queries finish (SegmentFileReaper). A crash in between leaves uncataloged
// files, which the next Open deletes. Hot rows older than the cutoff are left alone: the next seal
// moves them into a segment that expires on a later pass.
public sealed partial class DuckDbEventStore
{
    private int _retentionPauses;

    /// <summary>Retired segment files whose delete is still waiting for a query or kept failing.</summary>
    internal int PendingSegmentDeletes => _reaper.PendingCount;

    /// <summary>
    /// Pauses retention until the result is disposed: passes return <see cref="RetentionResult.PausedResult"/> without
    /// deleting or rewriting anything. Returns once a pass already running has finished. For a ClickHouse cutover,
    /// which copies and verifies the cataloged segments: retention deleting one midway would fail it.
    /// </summary>
    public async Task<IDisposable> PauseRetentionAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _retentionPauses);
        try
        {
            // A barrier: a pass holding the lock finishes first; any later one sees the pause.
            await _maintenanceLock.WaitAsync(cancellationToken);
            _maintenanceLock.Release();
        }
        catch
        {
            Interlocked.Decrement(ref _retentionPauses);
            throw;
        }

        return new RetentionPause(this);
    }

    /// <summary>
    /// Deletes every event segment whose newest event is older than every age the policy could keep it for (the events
    /// age and each rule's), every span segment whose newest span started before <c>now - policy.Spans</c>, every
    /// metric segment whose newest data point is older than <c>now - policy.Metrics</c>, and every
    /// profile segment whose newest profile started before <c>now - policy.Profiles</c>,
    /// catalog row and file. A segment holding any newer row is kept whole, unless the policy has event rules: then each
    /// segment holding events a rule (or the events age) has expired is rewritten without them.
    /// </summary>
    public async Task<RetentionResult> ApplyRetentionAsync(
        RetentionPolicy policy, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        _reaper.DeleteUnreferenced();
        DateTimeOffset? eventsCutoff = policy.Events is { } eventsAge ? now - eventsAge : null;
        DateTimeOffset? eventsDropBefore = policy.LongestEventAge is { } longest ? now - longest : null;
        DateTimeOffset? spansCutoff = policy.Spans is { } spansAge ? now - spansAge : null;
        DateTimeOffset? metricsCutoff = policy.Metrics is { } metricsAge ? now - metricsAge : null;
        DateTimeOffset? profilesCutoff = policy.Profiles is { } profilesAge ? now - profilesAge : null;
        if (eventsDropBefore is null && spansCutoff is null && metricsCutoff is null && profilesCutoff is null && policy.EventRules.Count == 0)
        {
            return RetentionResult.Nothing;
        }

        await _maintenanceLock.WaitAsync(cancellationToken);
        try
        {
            if (Volatile.Read(ref _retentionPauses) > 0)
            {
                return RetentionResult.PausedResult;
            }

            var expired = await DeleteExpiredSegmentsAsync(eventsDropBefore, spansCutoff, metricsCutoff, profilesCutoff, cancellationToken);
            var result = new RetentionResult(
                eventsCutoff, expired.Count, expired.Sum(s => s.Rows), expired.Sum(s => s.Bytes), spansCutoff)
            {
                SpansDeleted = expired.Where(s => s.Signal == SpanSignal).Sum(s => s.Rows),
                MetricPointsDeleted = expired.Where(s => s.Signal == MetricSignal).Sum(s => s.Rows),
                MetricsCutoff = metricsCutoff,
                ProfileSamplesDeleted = expired.Where(s => s.Signal == ProfileSignal).Sum(s => s.Rows),
                ProfilesCutoff = profilesCutoff,
            };
            if (policy.EventRules.Count == 0)
            {
                return result;
            }

            foreach (var rewrite in await RemoveExpiredEventsAsync(policy, now, cancellationToken))
            {
                result = result with
                {
                    SegmentsDeleted = result.SegmentsDeleted + (rewrite.Output is null ? 1 : 0),
                    SegmentsRewritten = result.SegmentsRewritten + (rewrite.Output is null ? 0 : 1),
                    RowsDeleted = result.RowsDeleted + rewrite.RowsDropped,
                    BytesDeleted = result.BytesDeleted + rewrite.BytesFreed,
                };
            }

            return result;
        }
        finally
        {
            _maintenanceLock.Release();
        }
    }

    private async Task<List<(Signal Signal, long Rows, long Bytes)>> DeleteExpiredSegmentsAsync(
        DateTimeOffset? eventsCutoff, DateTimeOffset? spansCutoff, DateTimeOffset? metricsCutoff, DateTimeOffset? profilesCutoff,
        CancellationToken cancellationToken)
    {
        var expired = new List<(Signal Signal, long Rows, long Bytes)>();
        var files = new List<string>();
        var archived = new List<(string Path, string Key)>();

        // Serialized with seals so the catalog has one writer at a time.
        await _sealLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            foreach (var (signal, cutoff) in new[] { (EventSignal, eventsCutoff), (SpanSignal, spansCutoff), (MetricSignal, metricsCutoff), (ProfileSignal, profilesCutoff) })
            {
                if (cutoff is null)
                {
                    continue;
                }

                await using var delete = connection.CreateCommand();
                delete.CommandText = $"DELETE FROM {signal.Catalog} WHERE max_ts < $cutoff RETURNING path, rows, bytes, bloom, archive_key";
                delete.Parameters.Add(new DuckDBParameter("cutoff", cutoff.Value));
                await using var reader = await delete.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    expired.Add((signal, reader.GetInt64(1), reader.GetInt64(2)));
                    if (GetNullableString(reader, 4) is { } key)
                    {
                        archived.Add((reader.GetString(0), key));
                    }
                    else
                    {
                        files.Add(reader.GetString(0));
                    }

                    if (!reader.IsDBNull(3))
                    {
                        files.Add(reader.GetString(3));
                    }
                }
            }

            if (expired.Count == 0)
            {
                return expired;
            }

            // Archived ones' objects: deleted by the archive job once no query can be reading them.
            await RecordArchiveDeletesAsync(connection, archived.Select(a => a.Key), DateTimeOffset.UtcNow, cancellationToken);

            await transaction.CommitAsync(CancellationToken.None);
        }
        finally
        {
            _sealLock.Release();
        }

        _reaper.Retire(files, archived.Select(a => a.Path));
        return expired;
    }

    /// <summary>
    /// Rewrites each event segment holding expired events (by the rules, else the events age) without them. Only
    /// segments older than the shortest age are read; one scan counts the expired rows of all of them.
    /// </summary>
    private async Task<List<Rewrite>> RemoveExpiredEventsAsync(RetentionPolicy policy, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rewrites = new List<Rewrite>();
        if (!RewritesAllowed())
        {
            return rewrites;
        }

        var ages = policy.EventRules.Select(r => r.Age).Concat(policy.Events is { } age ? [age] : []).ToList();
        var shortest = ages.Min();
        var expiry = Expiry.For(EventSignal, policy, now)!;
        var fingerprint = ExpiryFingerprint(policy);

        // Archived segments (downloaded to be read) only where rows may have expired since they were last checked.
        using var query = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var listed = (await ReadSegmentsAsync(connection, EventSignal, id: null, cancellationToken))
            .Where(s => s.MinTimestamp < now - shortest && (s.ArchiveKey is null || MayHoldNewlyExpired(s, fingerprint, ages, now)))
            .ToList();
        if (listed.Count == 0)
        {
            return rewrites;
        }

        var paths = await ReadPathsAsync([.. listed.Select(s => s.Path)], cancellationToken);
        var candidates = listed.Select((s, i) => (Path: FullPath(paths[i]), Segment: s)).ToDictionary(c => c.Path, c => c.Segment);
        var holdingExpired = new List<SegmentInfo>();
        await using (var count = connection.CreateCommand())
        {
            count.CommandText =
                $"SELECT DISTINCT filename FROM {SegmentRows(EventSignal, candidates.Select(c => (c.Key, c.Value.Format)), filename: true)} WHERE {expiry.Sql}";
            foreach (var parameter in expiry.Parameters)
            {
                count.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
            }

            await using var reader = await count.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                holdingExpired.Add(candidates[reader.GetString(0)]);
            }
        }

        await MarkExpiryCheckedAsync(connection, listed.Where(s => s.ArchiveKey is not null).Except(holdingExpired), fingerprint, now, cancellationToken);

        foreach (var segment in holdingExpired.OrderBy(s => s.MaxTimestamp))
        {
            if (await RewriteAsync(EventSignal, [segment], expiry, cancellationToken) is not { } rewrite)
            {
                break;
            }

            rewrites.Add(rewrite);
        }

        return rewrites;
    }

    private sealed class RetentionPause(DuckDbEventStore store) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref store._retentionPauses);
            }
        }
    }
}
