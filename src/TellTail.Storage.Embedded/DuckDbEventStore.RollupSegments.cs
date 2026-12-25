using System.Collections.Concurrent;
using System.Globalization;
using DuckDB.NET.Data;
using TellTail.Core.Rollups;
using TellTail.Query.Rollups;

namespace TellTail.Storage.Embedded;

// Rollup segments: a rollup's old buckets sealed out of the hot database into Parquet files, one UTC day (or, once
// compacted, a run of days in one UTC month) a file, so a long-kept rollup doesn't grow hot.duckdb (#356).
//
// A bucket of a rollup lives in exactly one place: the hot table (rollup_rows) or one cataloged file (rollup_segments,
// whose [from_ts, to_ts) is whole UTC days). Every change to either runs under _rollupLock (write, expire, delete, start,
// seal, compact, and the unseal a write does), and each is one transaction:
//   seal:    the day's hot rows copied to a file (published under its final name before the commit, deleted if it fails),
//            deleted from hot, and the file cataloged;
//   unseal:  a write of a range a file overlaps first loads the file's rows back into hot and drops its catalog row, in
//            the write's own transaction (so a late event or a rebuild replaces a range just as it did all-hot);
//   compact: files of one key and month merged into one, the inputs' catalog rows swapped for the output's.
// Files whose catalog rows are gone are retired through SegmentFileReaper (after the commit), so a read that listed them
// (under its query lease) still has them; a crash leaves uncataloged files, which the next open deletes. Reads list the
// files in the same transaction they read the hot rows in, so a seal or unseal committing meanwhile neither hides nor
// doubles a bucket. Rollup files are never archived to object storage, and aren't signals: no shredding, no blooms.
// AdvanceRollupAsync isn't under _rollupLock: it only moves a watermark forward, changing no rows or files.
public sealed partial class DuckDbEventStore
{
    /// <summary>Where rollup segment files are: <c>segments/rollups/&lt;data key&gt;/seg-&lt;uuidv7&gt;.parquet</c>.</summary>
    public const string RollupSegmentsFolder = "segments/rollups";

    /// <summary>How old a day's buckets must be (and before the rollup's watermark) before a seal pass moves them to a file.</summary>
    public static readonly TimeSpan RollupSealAge = TimeSpan.FromDays(7);

    /// <summary>A day unsealed (a write replaced part of it) this recently isn't sealed again: late events often come in bursts.</summary>
    public static readonly TimeSpan RollupResealAfter = TimeSpan.FromHours(24);

    /// <summary>A day that failed to seal, or a rollup's files that failed to merge, are tried again this much later.</summary>
    public static readonly TimeSpan RollupRetryFailedAfter = TimeSpan.FromHours(1);

    /// <summary>The most files a seal pass writes (seals and merges together) before it checkpoints and returns.</summary>
    public const int RollupFilesPerPass = 64;

    /// <summary>Compaction merges a key's files of one UTC month while their rows add up to at most this.</summary>
    public const long RollupCompactedRows = 1_000_000;

    /// <summary>The bytes a hot row is taken to use when its rollup has no sealed rows to tell (<see cref="RollupSizesAsync"/>).</summary>
    public const long RollupHotRowBytes = 64;


    private const string RollupSegmentSchema =
        """
        CREATE TABLE IF NOT EXISTS rollup_segments (
            id        UUID PRIMARY KEY,
            key       UUID NOT NULL,
            path      VARCHAR NOT NULL,
            from_ts   TIMESTAMPTZ NOT NULL,
            to_ts     TIMESTAMPTZ NOT NULL,
            rows      BIGINT NOT NULL,
            bytes     BIGINT NOT NULL,
            sealed_at TIMESTAMPTZ NOT NULL
        );
        """;

    // The UTC day (number since 1970-01-01, floored) of a bucket, without the session's time zone.
    private const string BucketDay = "(CASE WHEN epoch_us(bucket) >= 0 THEN epoch_us(bucket) // 86400000000 ELSE -((-epoch_us(bucket) - 1) // 86400000000) - 1 END)";

    // Serializes everything that changes a rollup's rows or files (see the file comment).
    private readonly SemaphoreSlim _rollupLock = new(1, 1);

    // When a write last unsealed each (key, UTC day), by RollupClock: not sealed again until RollupResealAfter later. Lost on
    // restart: harmless.
    private readonly ConcurrentDictionary<(Guid Key, DateTimeOffset Day), DateTimeOffset> _rollupUnsealed = new();

    // When a day last failed to seal, or a key's files to merge, by RollupClock: not tried again until RollupRetryFailedAfter
    // later, so one bad day or file neither holds the other rollups back nor fails every pass. A failed day is remembered
    // for RollupResealAfter, and tried after its key's other days (a bad day fails behind the good ones, which go). Lost on
    // restart: tried again.
    private readonly ConcurrentDictionary<(Guid Key, DateTimeOffset Day), DateTimeOffset> _rollupSealFailed = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _rollupMergeFailed = new();

    // Keys whose second day failed to seal within RollupRetryFailedAfter of another (the trouble isn't one day's: a full disk,
    // the key's folder unwritable): none of their days are tried until RollupRetryFailedAfter later. One failed day alone
    // doesn't hold the key's other days back (they'd fail behind it every hour when only it is bad).
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _rollupKeyFailed = new();

    /// <summary>
    /// Seals old rollup buckets out of the hot database: per rollup, each whole UTC day with hot rows that ends at or
    /// before both its watermark and <paramref name="now"/> − <see cref="RollupSealAge"/> (and wasn't unsealed in the last
    /// <see cref="RollupResealAfter"/>) goes to a file of its own; then each rollup's files of one UTC month are merged while
    /// their rows add up to at most <see cref="RollupCompactedRows"/>. At most <see cref="RollupFilesPerPass"/> files a pass
    /// (<see cref="RollupSealResult.More"/>: call again), then a checkpoint, so the room the rows took counts as free.
    /// </summary>
    public Task<RollupSealResult> SealRollupsAsync(DateTimeOffset now, CancellationToken cancellationToken = default) =>
        SealRollupsAsync(now, RollupSealing.Default, cancellationToken);

    /// <summary><see cref="SealRollupsAsync(DateTimeOffset, CancellationToken)"/> by <paramref name="sealing"/> (tests seal younger days).</summary>
    internal async Task<RollupSealResult> SealRollupsAsync(DateTimeOffset now, RollupSealing sealing, CancellationToken cancellationToken = default)
    {
        await _rollupLock.WaitAsync(cancellationToken);
        try
        {
            // Nothing failing here holds the rest back: the pass goes on, and then fails with the errors (to be logged).
            var failures = new List<Exception>();
            try
            {
                await RetryScanRaceAsync(() => DropOrphanRollupSegmentsAsync(cancellationToken), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add(new InvalidOperationException($"The files of deleted rollups couldn't be dropped: {ex.Message}", ex));
            }

            var days = await RetryScanRaceAsync(() => SealableRollupDaysAsync(now, sealing, cancellationToken), cancellationToken);
            var budget = RollupFilesPerPass;
            int sealedFiles = 0, merged = 0;
            long rows = 0;

            // A day that fails to seal doesn't hold the others back: its key's other days are skipped for the rest of the
            // pass (taking no room in it), the day isn't tried again for a while, the rest are sealed and compacted.
            var failedKeys = new HashSet<Guid>();
            var more = false;
            foreach (var (key, day) in days)
            {
                if (failedKeys.Contains(key))
                {
                    continue;
                }

                if (budget == 0)
                {
                    more = true;
                    break;
                }

                budget--;
                try
                {
                    var written = await RetryScanRaceAsync(() => SealRollupDayAsync(key, day, cancellationToken), cancellationToken);
                    if (written > 0)
                    {
                        sealedFiles++;
                        rows += written;
                    }

                    _rollupSealFailed.TryRemove((key, day), out _);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failedKeys.Add(key);
                    var failedAt = RollupClock();
                    if (_rollupSealFailed.Any(f => f.Key.Key == key && f.Key.Day != day && f.Value > failedAt - RollupRetryFailedAfter))
                    {
                        _rollupKeyFailed[key] = failedAt;
                    }

                    _rollupSealFailed[(key, day)] = failedAt;
                    failures.Add(new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Rollup {key}'s day {day:yyyy-MM-dd} couldn't be sealed: {ex.Message}"), ex));
                }
            }

            // The files sealed took the whole pass: their merges (if any) are the next pass's.
            if (budget == 0)
            {
                more = true;
            }
            else
            {
                try
                {
                    merged = await CompactRollupsAsync(budget, failures, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures.Add(ex);
                }

                more |= merged >= budget;
            }

            if (sealedFiles + merged > 0)
            {
                await CheckpointAsync(cancellationToken);
            }

            if (failures.Count > 0)
            {
                throw failures.Count == 1 ? failures[0] : new AggregateException("Rollups couldn't all be sealed and merged.", failures);
            }

            return new RollupSealResult(sealedFiles, merged, rows, More: more);
        }
        finally
        {
            _rollupLock.Release();
        }
    }

    // Drops the catalog rows of files whose rollup has no progress left (deleted by a version that predates rollup files,
    // which knew nothing of them), and retires the files.
    private async Task DropOrphanRollupSegmentsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        const string Orphans = "FROM rollup_segments WHERE key NOT IN (SELECT key FROM rollup_state)";
        var paths = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT path " + Orphans;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                paths.Add(reader.GetString(0));
            }
        }

        if (paths.Count == 0)
        {
            return;
        }

        await ExecuteAsync(connection, "DELETE " + Orphans, cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);
        _reaper.Retire(paths);
    }

    // Each (key, UTC day start) with hot rows the seal may take, oldest day first, days that failed to seal before last.
    private async Task<List<(Guid Key, DateTimeOffset Day)>> SealableRollupDaysAsync(DateTimeOffset now, RollupSealing sealing, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var cutoff = now - sealing.Age;

        // Unseals are stamped by RollupClock (a write has no `now` of its own), so the reseal guard reads it too.
        var wallClock = RollupClock();
        command.CommandText =
            $"SELECT r.key, {BucketDay} AS day, any_value(s.watermark) FROM rollup_rows r JOIN rollup_state s ON s.key = r.key "
            + "WHERE bucket < $cutoff" + (sealing.ToWatermark ? " AND bucket < s.watermark" : "") + " GROUP BY ALL ORDER BY day, r.key";
        command.Parameters.Add(new DuckDBParameter("cutoff", cutoff));
        var days = new List<(Guid, DateTimeOffset)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = reader.GetGuid(0);
            var start = DateTimeOffset.UnixEpoch.AddDays(reader.GetInt64(1));
            var end = start.AddDays(1);
            if (end > cutoff || (sealing.ToWatermark && end > reader.GetFieldValue<DateTimeOffset>(2)))
            {
                continue;
            }

            if (sealing.Reseal is { } reseal && _rollupUnsealed.TryGetValue((key, start), out var unsealed) && unsealed > wallClock - reseal)
            {
                continue;
            }

            if ((_rollupSealFailed.TryGetValue((key, start), out var failed) && failed > wallClock - RollupRetryFailedAfter)
                || (_rollupKeyFailed.TryGetValue(key, out var keyFailed) && keyFailed > wallClock - RollupRetryFailedAfter))
            {
                continue;
            }

            days.Add((key, start));
        }

        // Days that failed before go last: a key's good days are sealed before its bad ones fail (and back the key off).
        days = [.. days.OrderBy(d => _rollupSealFailed.ContainsKey(d)).ThenBy(d => d.Item2).ThenBy(d => d.Item1)];

        // Forget unseals long past (they no longer hold anything back).
        foreach (var entry in _rollupUnsealed.Where(e => e.Value <= wallClock - RollupResealAfter))
        {
            _rollupUnsealed.TryRemove(entry);
        }

        foreach (var entry in _rollupSealFailed.Where(e => e.Value <= wallClock - RollupResealAfter))
        {
            _rollupSealFailed.TryRemove(entry);
        }

        foreach (var entry in _rollupKeyFailed.Where(e => e.Value <= wallClock - RollupRetryFailedAfter))
        {
            _rollupKeyFailed.TryRemove(entry);
        }

        return days;
    }

    // One day of one rollup's hot rows into a file, in one transaction; its rows (0: none were left).
    private async Task<long> SealRollupDayAsync(Guid key, DateTimeOffset day, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var to = day.AddDays(1);
        var range = $"key = {UuidLiteral(key)} AND bucket >= {TimestampLiteral(day)} AND bucket < {TimestampLiteral(to)}";
        RollupFileLayout layout;
        await using (var count = connection.CreateCommand())
        {
            // The lists' lengths: the shape's, the same in every row of a key (a file's columns hold them flat).
            count.CommandText = "SELECT count(*), min(len(texts)), max(len(texts)), min(len(numbers)), max(len(numbers)), min(len(vals)), max(len(vals)) "
                + $"FROM rollup_rows WHERE {range}";
            await using var reader = await count.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (reader.GetInt64(0) == 0)
            {
                return 0;
            }

            if (reader.GetInt64(1) != reader.GetInt64(2) || reader.GetInt64(3) != reader.GetInt64(4) || reader.GetInt64(5) != reader.GetInt64(6))
            {
                throw new InvalidDataException($"Rollup {key}'s rows of {day:yyyy-MM-dd} differ in their lists' lengths.");
            }

            layout = new RollupFileLayout((int)reader.GetInt64(1), (int)reader.GetInt64(3), (int)reader.GetInt64(5));
        }

        var sealedAt = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7(sealedAt);
        RollupSegmentFile? written = null;
        var commitStarted = false;
        try
        {
            written = await WriteRollupSegmentFileAsync(connection, key, id, $"SELECT {layout.FromLists} FROM rollup_rows WHERE {range}", cancellationToken);
            await ExecuteAsync(connection, $"DELETE FROM rollup_rows WHERE {range}", cancellationToken);
            await RegisterRollupSegmentAsync(connection, id, key, written, day, to, sealedAt, cancellationToken);
            RollupSealStep?.Invoke("registered");
            commitStarted = true;
            await transaction.CommitAsync(CancellationToken.None);
            return written.Rows;
        }
        catch when (!commitStarted && written is not null)
        {
            TryDelete(FullPath(written.Path));
            throw;
        }
    }

    /// <summary>For tests: a read's hold on segment files (<see cref="SegmentFileReaper.Enter"/>), as a query takes.</summary>
    internal IDisposable EnterReaderForTests() => _reaper.Enter();

    /// <summary>The clock unseals are stamped and the reseal guard read by (the wall clock; tests move it).</summary>
    internal Func<DateTimeOffset> RollupClock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>For tests: called with each step's name as a rollup seal reaches it (<c>published</c>: the file has its final name, uncataloged; <c>registered</c>: cataloged, not committed); throwing stops it there.</summary>
    internal Action<string>? RollupSealStep { get; set; }

    // Merges each key's files of one UTC month, a run of them at a time (in time order, with no hot rows of the key between
    // them) while their rows add up to at most RollupCompactedRows; at most `budget` outputs. Returns the files written. A
    // run that fails to merge adds its error to `failures`, and its key's files aren't merged again for a while.
    private async Task<int> CompactRollupsAsync(int budget, List<Exception> failures, CancellationToken cancellationToken)
    {
        var files = await RetryScanRaceAsync(() => ListRollupSegmentsAsync(null, cancellationToken), cancellationToken);
        var hotDays = await RetryScanRaceAsync(() => HotRollupDaysAsync(cancellationToken), cancellationToken);
        var clock = RollupClock();
        foreach (var entry in _rollupMergeFailed.Where(e => e.Value <= clock - RollupRetryFailedAfter))
        {
            _rollupMergeFailed.TryRemove(entry);
        }

        var written = 0;
        foreach (var run in files
            .Where(f => !_rollupMergeFailed.ContainsKey(f.Key))
            .GroupBy(f => (f.Key, f.From.UtcDateTime.Year, f.From.UtcDateTime.Month))
            .SelectMany(g => MergeRuns([.. g.OrderBy(f => f.From)], hotDays.GetValueOrDefault(g.Key.Key) ?? [])))
        {
            if (written >= budget)
            {
                break;
            }

            if (_rollupMergeFailed.ContainsKey(run[0].Key))
            {
                continue;
            }

            try
            {
                await RetryScanRaceAsync(() => MergeRollupSegmentsAsync(run, cancellationToken), cancellationToken);
                written++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _rollupMergeFailed[run[0].Key] = RollupClock();
                failures.Add(new InvalidOperationException(
                    string.Create(CultureInfo.InvariantCulture, $"Rollup {run[0].Key}'s files from {run[0].From:yyyy-MM-dd} to {run[^1].To:yyyy-MM-dd} couldn't be merged: {ex.Message}"), ex));
            }
        }

        return written;
    }

    // Runs of at least two files to merge: consecutive, rows within the limit, no hot day of the key between them.
    internal static IEnumerable<List<RollupSegment>> MergeRuns(List<RollupSegment> files, IReadOnlyCollection<DateTimeOffset> hotDays)
    {
        var run = new List<RollupSegment>();
        long rows = 0;
        foreach (var file in files)
        {
            var joins = run.Count > 0 && rows + file.Rows <= RollupCompactedRows
                && !hotDays.Any(d => d >= run[^1].To && d < file.From);
            if (!joins)
            {
                if (run.Count > 1)
                {
                    yield return run;
                }

                (run, rows) = ([], 0);
            }

            run.Add(file);
            rows += file.Rows;
        }

        if (run.Count > 1)
        {
            yield return run;
        }
    }

    // Each key's UTC days with hot rows.
    private async Task<Dictionary<Guid, List<DateTimeOffset>>> HotRollupDaysAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT DISTINCT key, {BucketDay} FROM rollup_rows";
        var days = new Dictionary<Guid, List<DateTimeOffset>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = reader.GetGuid(0);
            if (!days.TryGetValue(key, out var list))
            {
                days[key] = list = [];
            }

            list.Add(DateTimeOffset.UnixEpoch.AddDays(reader.GetInt64(1)));
        }

        return days;
    }

    // Writes the run's rows to one new file, then swaps the catalog rows in one transaction; the inputs are retired after.
    private async Task MergeRollupSegmentsAsync(List<RollupSegment> run, CancellationToken cancellationToken)
    {
        // Entered before the inputs are read: their files stay while this reads them.
        using var reader = _reaper.Enter();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var key = run[0].Key;
        var sealedAt = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7(sealedAt);
        RollupSegmentFile? written = null;
        var commitStarted = false;
        try
        {
            written = await WriteRollupSegmentFileAsync(
                connection, key, id, $"SELECT * FROM read_parquet([{string.Join(", ", run.Select(f => Literal(FullPath(f.Path))))}])",
                cancellationToken);
            if (written.Rows != run.Sum(f => f.Rows))
            {
                throw new InvalidDataException($"Rollup {key}'s files hold {written.Rows} rows; the catalog says {run.Sum(f => f.Rows)}.");
            }

            await using (var delete = connection.CreateCommand())
            {
                delete.CommandText = $"DELETE FROM rollup_segments WHERE id IN ({string.Join(", ", run.Select(f => UuidLiteral(f.Id)))})";
                if (await delete.ExecuteNonQueryAsync(cancellationToken) != run.Count)
                {
                    throw new InvalidOperationException($"Rollup {key}'s files changed while they were merged.");
                }
            }

            await RegisterRollupSegmentAsync(connection, id, key, written, run[0].From, run[^1].To, sealedAt, cancellationToken);
            commitStarted = true;
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch when (!commitStarted && written is not null)
        {
            TryDelete(FullPath(written.Path));
            throw;
        }

        _reaper.Retire(run.Select(f => f.Path));
    }

    /// <summary>
    /// Writes a rollup segment file: <paramref name="rows"/> (columns <c>bucket</c>, then the lists' items flat:
    /// <see cref="RollupFileLayout"/>), sorted, zstd Parquet, to a temp file that is flushed to disk and then given its
    /// final name (<c>segments/rollups/&lt;key&gt;/seg-&lt;id&gt;.parquet</c>). The only writer of rollup segment files;
    /// uncataloged until the caller registers it, so a crash leaves it for the next open to delete.
    /// </summary>
    private async Task<RollupSegmentFile> WriteRollupSegmentFileAsync(
        DuckDBConnection connection, Guid key, Guid id, string rows, CancellationToken cancellationToken)
    {
        var relativePath = string.Create(CultureInfo.InvariantCulture, $"{RollupSegmentsFolder}/{key:D}/seg-{id}.parquet");
        var path = FullPath(relativePath);
        var tempPath = path + TempSuffix;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            long count;
            await using (var copy = connection.CreateCommand())
            {
                copy.CommandText = $"COPY ({rows} ORDER BY ALL) TO {Literal(tempPath)} (FORMAT parquet, COMPRESSION zstd)";
                await copy.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var counted = connection.CreateCommand())
            {
                counted.CommandText = $"SELECT count(*) FROM read_parquet({Literal(tempPath)})";
                count = Convert.ToInt64(await counted.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            }

            using (var file = new FileStream(tempPath, FileMode.Open, FileAccess.ReadWrite))
            {
                file.Flush(flushToDisk: true);
            }

            File.Move(tempPath, path);
            RollupSealStep?.Invoke("published");
            return new RollupSegmentFile(relativePath, count, new FileInfo(path).Length);
        }
        catch
        {
            TryDelete(tempPath);
            TryDelete(path);
            throw;
        }
    }

    private static async Task RegisterRollupSegmentAsync(
        DuckDBConnection connection, Guid id, Guid key, RollupSegmentFile file, DateTimeOffset from, DateTimeOffset to, DateTimeOffset sealedAt,
        CancellationToken cancellationToken) =>
        await RollupCommandAsync(
            connection,
            "INSERT INTO rollup_segments (id, key, path, from_ts, to_ts, rows, bytes, sealed_at) VALUES ($id, $key, $path, $from, $to, $rows, $bytes, $sealed_at)",
            cancellationToken, ("id", id), ("key", key), ("path", file.Path), ("from", from), ("to", to), ("rows", file.Rows), ("bytes", file.Bytes),
            ("sealed_at", sealedAt));

    /// <summary>The cataloged rollup segments (of <paramref name="key"/>, or all), oldest first.</summary>
    internal Task<IReadOnlyList<RollupSegment>> ListRollupSegmentsAsync(Guid? key, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(async () =>
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            return await RollupSegmentsAsync(connection, key, from: null, to: null, cancellationToken);
        }, cancellationToken);

    // The files of `key` (or all) overlapping [from, to) (either end open when null), in the connection's snapshot.
    private static async Task<IReadOnlyList<RollupSegment>> RollupSegmentsAsync(
        DuckDBConnection connection, Guid? key, DateTimeOffset? from, DateTimeOffset? to, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        var where = new List<string>(3);
        if (key is { } k)
        {
            where.Add("key = $key");
            command.Parameters.Add(new DuckDBParameter("key", k));
        }

        if (from is { } f)
        {
            where.Add("to_ts > $from");
            command.Parameters.Add(new DuckDBParameter("from", f));
        }

        if (to is { } t)
        {
            where.Add("from_ts < $to");
            command.Parameters.Add(new DuckDBParameter("to", t));
        }

        command.CommandText = "SELECT id, key, path, from_ts, to_ts, rows, bytes FROM rollup_segments"
            + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "") + " ORDER BY key, from_ts";
        var segments = new List<RollupSegment>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            segments.Add(new RollupSegment(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3), reader.GetFieldValue<DateTimeOffset>(4),
                reader.GetInt64(5), reader.GetInt64(6)));
        }

        return segments;
    }

    /// <summary>
    /// For a write of [<paramref name="from"/>, <paramref name="to"/>) of <paramref name="key"/>, in its transaction:
    /// loads the rows of every file of the key overlapping it back into the hot table (those not before
    /// <paramref name="floor"/>: expired) and drops their catalog rows. The caller retires the files it returns after it
    /// commits (<see cref="RetireUnsealed"/>).
    /// </summary>
    private async Task<IReadOnlyList<RollupSegment>> UnsealRollupAsync(
        DuckDBConnection connection, Guid key, DateTimeOffset from, DateTimeOffset to, DateTimeOffset? floor, CancellationToken cancellationToken)
    {
        var files = await RollupSegmentsAsync(connection, key, from, to, cancellationToken);
        if (files.Count == 0)
        {
            return files;
        }

        var layout = await RollupFileLayoutAsync(connection, files[0], cancellationToken);
        await RollupCommandAsync(
            connection,
            $"INSERT INTO rollup_rows (key, bucket, texts, numbers, vals) SELECT $key, {layout.Lists} "
            + $"FROM read_parquet([{string.Join(", ", files.Select(f => Literal(FullPath(f.Path))))}])"
            + (floor is null ? "" : " WHERE bucket >= $floor"),
            cancellationToken, floor is { } fl ? [("key", key), ("floor", fl)] : [("key", key)]);
        await ExecuteAsync(connection, $"DELETE FROM rollup_segments WHERE id IN ({string.Join(", ", files.Select(f => UuidLiteral(f.Id)))})", cancellationToken);
        return files;
    }

    // After the unsealing write committed: the files go, and their days aren't sealed again for a while.
    private void RetireUnsealed(IReadOnlyList<RollupSegment> files)
    {
        if (files.Count == 0)
        {
            return;
        }

        var now = RollupClock();
        foreach (var file in files)
        {
            for (var day = file.From; day < file.To; day = day.AddDays(1))
            {
                _rollupUnsealed[(file.Key, day)] = now;
            }
        }

        _reaper.Retire(files.Select(f => f.Path));
    }

    // Drops the catalog rows of `key`'s files (all, or those wholly before `before`), in the caller's transaction; the
    // caller retires the paths returned once it commits.
    private static async Task<IReadOnlyList<string>> DropRollupSegmentsAsync(
        DuckDBConnection connection, Guid key, DateTimeOffset? before, CancellationToken cancellationToken)
    {
        var paths = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT path FROM rollup_segments WHERE key = $key" + (before is null ? "" : " AND to_ts <= $before");
            command.Parameters.Add(new DuckDBParameter("key", key));
            if (before is { } b)
            {
                command.Parameters.Add(new DuckDBParameter("before", b));
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                paths.Add(reader.GetString(0));
            }
        }

        if (paths.Count > 0)
        {
            await RollupCommandAsync(
                connection, "DELETE FROM rollup_segments WHERE key = $key" + (before is null ? "" : " AND to_ts <= $before"), cancellationToken,
                before is { } bf ? [("key", key), ("before", bf)] : [("key", key)]);
        }

        return paths;
    }

    /// <summary>
    /// The rows of a rollup of <paramref name="shape"/> stored in the hot table (those of key
    /// <c>$<paramref name="keyParameter"/></c>) and in <paramref name="files"/> (full paths) that meet
    /// <paramref name="condition"/> (on <c>bucket</c>), as one query of the shape's columns (<see cref="RollupShape.Columns"/>).
    /// The files' columns are read as they are: a list read from Parquet costs several times the same values in columns.
    /// </summary>
    private static string RollupStoredRows(RollupShape shape, string keyParameter, IReadOnlyList<string> files, string condition) =>
        $"SELECT {shape.StoredColumns("bucket", "texts", "numbers", "vals")} FROM rollup_rows WHERE key = ${keyParameter} AND {condition}"
        + (files.Count == 0 ? "" : $" UNION ALL SELECT {string.Join(", ", shape.Columns)} FROM read_parquet([{string.Join(", ", files.Select(Literal))}]) WHERE {condition}");

    // The layout of a rollup's files, from one of them (each of a key's has its shape's).
    private async Task<RollupFileLayout> RollupFileLayoutAsync(DuckDBConnection connection, RollupSegment file, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FILTER (WHERE regexp_full_match(name, 't[0-9]+')), count(*) FILTER (WHERE regexp_full_match(name, 'n[0-9]+')), "
            + $"count(*) FILTER (WHERE regexp_full_match(name, 'v[0-9]+')) FROM parquet_schema({Literal(FullPath(file.Path))})";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new RollupFileLayout((int)reader.GetInt64(0), (int)reader.GetInt64(1), (int)reader.GetInt64(2));
    }

    /// <inheritdoc />
    /// <remarks>
    /// Rows exactly (hot and sealed); bytes are the sealed files' sizes plus the hot rows at the rollup's own sealed bytes
    /// per row (<see cref="RollupHotRowBytes"/> when it has none sealed).
    /// </remarks>
    public Task<IReadOnlyDictionary<Guid, RollupSize>> RollupSizesAsync(CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => RollupSizesOnceAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyDictionary<Guid, RollupSize>> RollupSizesOnceAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT s.key, coalesce(h.rows, 0), coalesce(f.rows, 0), coalesce(f.bytes, 0) FROM rollup_state s "
            + "LEFT JOIN (SELECT key, count(*) AS rows FROM rollup_rows GROUP BY key) h ON h.key = s.key "
            + "LEFT JOIN (SELECT key, sum(rows)::BIGINT AS rows, sum(bytes)::BIGINT AS bytes FROM rollup_segments GROUP BY key) f ON f.key = s.key";
        var sizes = new Dictionary<Guid, RollupSize>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var (hot, sealedRows, sealedBytes) = (reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
            var perRow = sealedRows > 0 ? (double)sealedBytes / sealedRows : RollupHotRowBytes;
            sizes[reader.GetGuid(0)] = new RollupSize(hot + sealedRows, sealedBytes + (long)Math.Round(hot * perRow));
        }

        return sizes;
    }

    /// <summary>
    /// Deletes rollup segment files left by a seal or merge that never committed (temp files, and files no catalog row
    /// names). Runs on open, before any seal can start.
    /// </summary>
    private static void RemoveUncommittedRollupFiles(DuckDBConnection connection, string dataPath)
    {
        var folder = Path.Combine(dataPath, RollupSegmentsFolder);
        if (!Directory.Exists(folder))
        {
            return;
        }

        var cataloged = new HashSet<string>(StringComparer.Ordinal);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT path FROM rollup_segments";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cataloged.Add(reader.GetString(0));
            }
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(dataPath, file).Replace('\\', '/');
            if (file.EndsWith(TempSuffix, StringComparison.Ordinal) || (file.EndsWith(".parquet", StringComparison.Ordinal) && !cataloged.Contains(relative)))
            {
                TryDelete(file);
            }
        }

        // A key's folder left empty (its files deleted, a rebuild having moved on to a new data key).
        foreach (var keyFolder in Directory.EnumerateDirectories(folder))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(keyFolder).Any())
                {
                    Directory.Delete(keyFolder);
                }
            }
            catch (IOException)
            {
                // Left for the next open.
            }
        }
    }

    /// <summary>For benchmarks and tests: runs <paramref name="sql"/> on the store's database and returns the first value it gives.</summary>
    internal async Task<object?> RunSqlForBenchmarksAsync(string sql, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private static string UuidLiteral(Guid id) => $"'{id:D}'::UUID";

    private static string TimestampLiteral(DateTimeOffset at) =>
        string.Create(CultureInfo.InvariantCulture, $"'{at.UtcDateTime:yyyy-MM-dd HH:mm:ss.ffffff}+00'::TIMESTAMPTZ");

    /// <summary>A rollup segment file written (<see cref="WriteRollupSegmentFileAsync"/>), not cataloged yet.</summary>
    private sealed record RollupSegmentFile(string Path, long Rows, long Bytes);
}

/// <summary>A cataloged rollup segment: its rollup's buckets from <paramref name="From"/> to <paramref name="To"/> (whole UTC days).</summary>
internal sealed record RollupSegment(Guid Id, Guid Key, string Path, DateTimeOffset From, DateTimeOffset To, long Rows, long Bytes);

/// <summary>
/// Which days a rollup seal pass takes: those ending <paramref name="Age"/> before now or earlier, only before the
/// watermark when <paramref name="ToWatermark"/>, skipping days unsealed within <paramref name="Reseal"/> (null: none
/// skipped).
/// </summary>
internal sealed record RollupSealing(TimeSpan Age, TimeSpan? Reseal, bool ToWatermark = true)
{
    public static RollupSealing Default { get; } = new(DuckDbEventStore.RollupSealAge, DuckDbEventStore.RollupResealAfter);

    /// <summary>Every day with hot rows that ended by now, wherever the watermark is (tests: reads come from files).</summary>
    public static RollupSealing All { get; } = new(TimeSpan.Zero, null, ToWatermark: false);
}

/// <summary>What a rollup seal pass did: days sealed, merged files written, rows sealed; whether more is waiting (<paramref name="More"/>).</summary>
public sealed record RollupSealResult(int Sealed, int Merged, long Rows, bool More);

/// <summary>
/// A rollup segment file's columns: <c>bucket</c>, then the rows' lists flat, the shape's own columns
/// (<see cref="TellTail.Query.Rollups.RollupShape.Columns"/>): <paramref name="Texts"/> text keys <c>t0</c>..,
/// <paramref name="Numbers"/> number keys <c>n0</c>.. and <paramref name="States"/> states <c>v0</c>...
/// </summary>
internal sealed record RollupFileLayout(int Texts, int Numbers, int States)
{
    /// <summary>A hot row's columns as a file's: <c>bucket, texts[1] AS t0, ...</c>.</summary>
    public string FromLists => string.Join(
        ", ",
        [
            "bucket",
            .. Enumerable.Range(0, Texts).Select(i => string.Create(CultureInfo.InvariantCulture, $"texts[{i + 1}] AS t{i}")),
            .. Enumerable.Range(0, Numbers).Select(i => string.Create(CultureInfo.InvariantCulture, $"numbers[{i + 1}] AS n{i}")),
            .. Enumerable.Range(0, States).Select(i => string.Create(CultureInfo.InvariantCulture, $"vals[{i + 1}] AS v{i}")),
        ]);

    /// <summary>A file's columns as a hot row's: <c>bucket, [t0, ...]::VARCHAR[] AS texts, ...</c>.</summary>
    public string Lists => $"bucket, {List("t", Texts)}::VARCHAR[] AS texts, {List("n", Numbers)}::DOUBLE[] AS numbers, {List("v", States)}::DOUBLE[] AS vals";

    private static string List(string prefix, int count) =>
        "[" + string.Join(", ", Enumerable.Range(0, count).Select(i => prefix + i.ToString(CultureInfo.InvariantCulture))) + "]";
}
