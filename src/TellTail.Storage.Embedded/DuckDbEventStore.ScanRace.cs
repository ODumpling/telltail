using DuckDB.NET.Data;

namespace TellTail.Storage.Embedded;

public sealed partial class DuckDbEventStore
{
    /// <summary>The bounds check DuckDB's list-scan race trips (<see cref="RetryScanRaceAsync{T}"/>).</summary>
    internal const string ScanRaceMessage = "array count extends past the end of the segment";

    /// <summary>How many times <see cref="RetryScanRaceAsync{T}"/> runs a read before letting the error through.</summary>
    internal const int ScanRaceAttempts = 3;

    /// <summary>
    /// Runs <paramref name="read"/> (which opens its own connection and snapshot) again when DuckDB fails it with
    /// "Corrupted fixed-size segment: array count extends past the end of the segment", up to
    /// <see cref="ScanRaceAttempts"/> times, a few milliseconds apart (so the append it ran into can commit).
    /// </summary>
    /// <remarks>
    /// A DuckDB 2.0.1 race, not corruption (https://github.com/duckdb/duckdb/issues/30753): a scan of a table with a LIST
    /// or MAP column (every hot table has one, and so do the catalogs and <c>rollup_rows</c>) that meets a vector with no
    /// rows visible to it, here rows a seal deleted, skips that vector by reading 2048 list offsets rather than the
    /// vector's own rows; when those run into rows an append is adding at that moment, it can step into the in-memory
    /// segment the append just started at a negative offset, and the bounds check throws. The data is intact: the same
    /// read in a new snapshot succeeds. Remove this once a DuckDB release with the fix ships.
    /// </remarks>
    internal static async Task<T> RetryScanRaceAsync<T>(Func<Task<T>> read, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await read();
            }
            catch (DuckDBException e) when (attempt < ScanRaceAttempts && IsScanRace(e) && !cancellationToken.IsCancellationRequested)
            {
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10 * attempt), cancellationToken);
        }
    }

    /// <summary><see cref="RetryScanRaceAsync{T}"/> for a <paramref name="read"/> with no result.</summary>
    internal static Task RetryScanRaceAsync(Func<Task> read, CancellationToken cancellationToken) =>
        RetryScanRaceAsync(async () =>
        {
            await read();
            return true;
        }, cancellationToken);

    /// <summary>Whether <paramref name="e"/> is the error <see cref="RetryScanRaceAsync{T}"/> retries.</summary>
    internal static bool IsScanRace(DuckDBException e) => e.Message.Contains(ScanRaceMessage, StringComparison.Ordinal);
}
