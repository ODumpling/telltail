using DuckDB.NET.Data;
using TellTail.Core.Storage;

namespace TellTail.Storage.Embedded;

// Retention: drop whole segments whose newest row is older than their signal's cutoff (events and spans
// each have their own catalog and cutoff; both are deleted in one transaction).
//
// Catalog first, file second. Deleting the catalog rows is the switch point: queries that start after
// it never list the files; queries that already listed them keep reading them, because the files are
// only deleted once those queries finish (SegmentFileReaper). A crash in between leaves uncataloged
// files, which the next Open deletes. Hot rows older than the cutoff are left alone: the next seal
// moves them into a segment that expires on a later pass.
public sealed partial class DuckDbEventStore
{
    /// <summary>Retired segment files whose delete is still waiting for a query or kept failing.</summary>
    internal int PendingSegmentDeletes => _reaper.PendingCount;

    /// <summary>
    /// Deletes every event segment whose newest event is older than <c>now - policy.Events</c>, and every
    /// span segment whose newest span started before <c>now - policy.Spans</c>, catalog row and file.
    /// A segment holding any newer row is kept whole.
    /// </summary>
    public async Task<RetentionResult> ApplyRetentionAsync(
        RetentionPolicy policy, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        _reaper.DeleteUnreferenced();
        DateTimeOffset? eventsCutoff = policy.Events is { } eventsAge ? now - eventsAge : null;
        DateTimeOffset? spansCutoff = policy.Spans is { } spansAge ? now - spansAge : null;
        if (eventsCutoff is null && spansCutoff is null)
        {
            return RetentionResult.Nothing;
        }

        var expired = new List<(string Path, long Rows, long Bytes)>();

        // Serialized with seals so the catalog has one writer at a time.
        await _sealLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            foreach (var (signal, cutoff) in new[] { (EventSignal, eventsCutoff), (SpanSignal, spansCutoff) })
            {
                if (cutoff is null)
                {
                    continue;
                }

                await using var delete = connection.CreateCommand();
                delete.CommandText = $"DELETE FROM {signal.Catalog} WHERE max_ts < $cutoff RETURNING path, rows, bytes";
                delete.Parameters.Add(new DuckDBParameter("cutoff", cutoff.Value));
                await using var reader = await delete.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    expired.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
                }
            }

            if (expired.Count == 0)
            {
                return new RetentionResult(eventsCutoff, 0, 0, 0, spansCutoff);
            }

            await transaction.CommitAsync(CancellationToken.None);
        }
        finally
        {
            _sealLock.Release();
        }

        _reaper.Retire(expired.Select(s => s.Path));
        return new RetentionResult(eventsCutoff, expired.Count, expired.Sum(s => s.Rows), expired.Sum(s => s.Bytes), spansCutoff);
    }
}
