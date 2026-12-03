using DuckDB.NET.Data;
using TellTail.Core.Storage;

namespace TellTail.Storage.Embedded;

// Retention: drop whole segments whose newest event is older than the cutoff.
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
    /// Deletes every segment whose newest event is older than <c>now - policy.Events</c>, catalog row
    /// and file. A segment holding any newer event is kept whole. Spans are not stored here yet.
    /// </summary>
    public async Task<RetentionResult> ApplyRetentionAsync(
        RetentionPolicy policy, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        _reaper.DeleteUnreferenced();
        if (policy.Events is not { } maxAge)
        {
            return RetentionResult.Nothing;
        }

        var cutoff = now - maxAge;
        var expired = new List<(string Path, long Rows, long Bytes)>();

        // Serialized with seals so the catalog has one writer at a time.
        await _sealLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var delete = connection.CreateCommand())
            {
                delete.CommandText = "DELETE FROM segments WHERE max_ts < $cutoff RETURNING path, rows, bytes";
                delete.Parameters.Add(new DuckDBParameter("cutoff", cutoff));
                await using var reader = await delete.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    expired.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
                }
            }

            if (expired.Count == 0)
            {
                return new RetentionResult(cutoff, 0, 0, 0);
            }

            await transaction.CommitAsync(CancellationToken.None);
        }
        finally
        {
            _sealLock.Release();
        }

        _reaper.Retire(expired.Select(s => s.Path));
        return new RetentionResult(cutoff, expired.Count, expired.Sum(s => s.Rows), expired.Sum(s => s.Bytes));
    }
}
