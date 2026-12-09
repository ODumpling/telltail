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
    /// deleting or rewriting anything. Returns once a pass already running has finished, or (one working through archived
    /// segments in batches) has stopped after its current batch. For a ClickHouse cutover,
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
        var hold = new MaintenanceHold(this);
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

            var (rewrites, paused) = await RemoveExpiredEventsAsync(policy, now, hold, cancellationToken);
            foreach (var rewrite in rewrites)
            {
                result = result with
                {
                    SegmentsDeleted = result.SegmentsDeleted + (rewrite.Output is null ? 1 : 0),
                    SegmentsRewritten = result.SegmentsRewritten + (rewrite.Output is null ? 0 : 1),
                    RowsDeleted = result.RowsDeleted + rewrite.RowsDropped,
                    BytesDeleted = result.BytesDeleted + rewrite.BytesFreed,
                };
            }

            // Stopped part-way by a pause: what it did is counted, and the next pass picks up the rest.
            return result with { Paused = paused };
        }
        finally
        {
            hold.Release();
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
                delete.CommandText = $"DELETE FROM {signal.Catalog} WHERE max_ts < $cutoff RETURNING path, rows, bytes, bloom, archive_key, {(signal.FramesTable is null ? "NULL::VARCHAR" : "frames")}";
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

                    if (!reader.IsDBNull(5))
                    {
                        files.Add(reader.GetString(5));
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

        RetireSegments(files, archived.Select(a => a.Path));
        return expired;
    }

    /// <summary>
    /// Rewrites each event segment holding expired events (by the rules, else the events age) without them. Only
    /// segments older than the shortest age are read, and archived ones only where rows may have expired since they were
    /// last checked. One scan finds the local segments holding expired rows. Archived ones are downloaded and checked in
    /// batches that fit in the cache (<see cref="ArchiveBatches"/>), each released before the next is downloaded, so a
    /// rules change that makes every archived segment a candidate needs at most about the cache's size of disk at once.
    /// Between batches the maintenance lock is let go (<see cref="MaintenanceHold"/>): an archive or compaction pass, or
    /// a cutover's <see cref="PauseRetentionAsync"/>, waits for one batch, not the whole sweep (a pause stops it there:
    /// <c>Paused</c>). The whole sweep applies <paramref name="policy"/> as the pass read it: rules saved meanwhile apply
    /// from the next pass.
    /// </summary>
    private async Task<(List<Rewrite> Rewrites, bool Paused)> RemoveExpiredEventsAsync(
        RetentionPolicy policy, DateTimeOffset now, MaintenanceHold hold, CancellationToken cancellationToken)
    {
        var rewrites = new List<Rewrite>();
        if (!RewritesAllowed())
        {
            return (rewrites, false);
        }

        var ages = policy.EventRules.Select(r => r.Age).Concat(policy.Events is { } age ? [age] : []).ToList();
        var shortest = ages.Min();
        var expiry = Expiry.For(EventSignal, policy, now)!;
        var fingerprint = ExpiryFingerprint(policy);

        List<SegmentInfo> listed;
        await using (var connection = await OpenConnectionAsync(cancellationToken))
        {
            listed = [.. (await ReadSegmentsAsync(connection, EventSignal, id: null, cancellationToken))
                .Where(s => s.MinTimestamp < now - shortest && (s.ArchiveKey is null || MayHoldNewlyExpired(s, fingerprint, ages, now)))];
        }

        var local = listed.Where(s => s.ArchiveKey is null).ToList();
        if (local.Count > 0 && !await RemoveExpiredFromAsync(local, expiry, fingerprint, now, rewrites, cancellationToken))
        {
            return (rewrites, false);
        }

        var budget = _archiveCache?.Capacity ?? long.MaxValue;
        foreach (var batch in ArchiveBatches(listed.Where(s => s.ArchiveKey is not null).OrderBy(s => s.MaxTimestamp).ThenBy(s => s.Id), budget))
        {
            if (!await hold.YieldAsync(cancellationToken))
            {
                return (rewrites, true);
            }

            if (!await RemoveExpiredFromAsync(batch, expiry, fingerprint, now, rewrites, cancellationToken))
            {
                break;
            }
        }

        return (rewrites, false);
    }

    /// <summary>
    /// Archived segments in batches of at most <paramref name="budget"/> bytes, in order; one bigger than that goes alone.
    /// </summary>
    internal static IEnumerable<IReadOnlyList<SegmentInfo>> ArchiveBatches(IEnumerable<SegmentInfo> segments, long budget)
    {
        var batch = new List<SegmentInfo>();
        long bytes = 0;
        foreach (var segment in segments)
        {
            if (batch.Count > 0 && bytes + segment.Bytes > budget)
            {
                yield return batch;
                (batch, bytes) = ([], 0);
            }

            batch.Add(segment);
            bytes += segment.Bytes;
        }

        if (batch.Count > 0)
        {
            yield return batch;
        }
    }

    /// <summary>
    /// Finds which of <paramref name="segments"/> (those still cataloged) hold events <paramref name="expiry"/> matches in
    /// one scan, records the archived ones holding none as checked, and rewrites the others, adding to
    /// <paramref name="rewrites"/>. Archived segments stay downloaded (pinned) until it returns, so their rewrites read
    /// them from the cache. <c>false</c> when a rewrite was skipped (rewrites no longer allowed): the pass stops.
    /// </summary>
    private async Task<bool> RemoveExpiredFromAsync(
        IReadOnlyList<SegmentInfo> segments, Expiry expiry, string fingerprint, DateTimeOffset now, List<Rewrite> rewrites,
        CancellationToken cancellationToken)
    {
        using var lease = EnterMaintenance();
        await using var connection = await OpenConnectionAsync(cancellationToken);

        // Read again under the lease: with the maintenance lock let go between batches, another pass may have replaced one.
        var listed = segments.ToDictionary(s => s.Id);
        var current = (await ReadSegmentsAsync(connection, EventSignal, id: null, cancellationToken))
            .Where(s => listed.TryGetValue(s.Id, out var l) && l.ArchiveKey == s.ArchiveKey)
            .ToList();
        if (current.Count == 0)
        {
            return true;
        }

        var paths = await ReadPathsAsync([.. current.Select(s => s.Path)], cancellationToken);
        var candidates = current.Select((s, i) => (Path: FullPath(paths[i]), Segment: s)).ToDictionary(c => c.Path, c => c.Segment);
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

        await MarkExpiryCheckedAsync(connection, current.Where(s => s.ArchiveKey is not null).Except(holdingExpired), fingerprint, now, cancellationToken);

        foreach (var segment in holdingExpired.OrderBy(s => s.MaxTimestamp))
        {
            if (await RewriteAsync(EventSignal, [segment], expiry, cancellationToken) is not { } rewrite)
            {
                return false;
            }

            rewrites.Add(rewrite);
        }

        return true;
    }

    /// <summary>
    /// The maintenance lock as a retention pass holds it: <see cref="YieldAsync"/> lets it go and takes it back, so
    /// passes waiting for it (archiving, compaction, a pause's barrier) run in between.
    /// </summary>
    private sealed class MaintenanceHold(DuckDbEventStore store)
    {
        private bool _held = true;

        /// <summary>Lets the lock go and takes it back; <c>false</c> if retention was paused meanwhile (stop the pass).</summary>
        public async Task<bool> YieldAsync(CancellationToken cancellationToken)
        {
            Release();
            await store._maintenanceLock.WaitAsync(cancellationToken);
            _held = true;
            return Volatile.Read(ref store._retentionPauses) == 0;
        }

        public void Release()
        {
            if (_held)
            {
                _held = false;
                store._maintenanceLock.Release();
            }
        }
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
