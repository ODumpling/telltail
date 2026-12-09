using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using DuckDB.NET.Data;
using DuckDB.NET.Data.DataChunk.Reader;
using DuckDB.NET.Data.DataChunk.Writer;
using TellTail.Core.Profiles;
using TellTail.Core.Storage;
using TellTail.Query.Sql;

namespace TellTail.Storage.Embedded;

// Rewriting segments: compaction (the segments of one finished hour or day -> one) and per-filter retention (one
// segment -> its rows minus the expired ones) both go through RewriteAsync, and every segment file, sealed or
// rewritten, is written by WriteSegmentFileAsync. Those two are the seams for per-segment extras.
//
// The output file is written and published under its final name first. Until the swap it is uncataloged, so queries
// ignore it and a crash leaves it for the next Open to delete. The swap is one transaction under the seal lock:
// delete the inputs' catalog rows, insert the output's. Queries read the catalog in a snapshot, so each sees either
// the inputs or the output, never both or neither; the rows (and so keyset cursors) are the same apart from expired
// ones. Input files are deleted by the reaper once no query that may have listed them is still running.
public sealed partial class DuckDbEventStore
{
    // Serializes the passes that replace or delete segments (retention, compaction); seals don't wait for them.
    private readonly SemaphoreSlim _maintenanceLock = new(1, 1);

    /// <summary>For tests: held while a retention pass (or compaction) runs.</summary>
    internal bool MaintenanceRunning => _maintenanceLock.CurrentCount == 0;

    /// <summary>
    /// Asked before a pass rewrites segments and again right before each rewrite commits; <c>false</c> skips rewrites
    /// (compaction and per-filter retention; whole expired segments are still deleted). The server says <c>false</c>
    /// while an event migration is copying segments, so the segment set it snapshotted only shrinks, as it expects.
    /// </summary>
    public Func<bool> RewritesAllowed { get; set; } = () => true;

    /// <summary>
    /// For tests: the format segment files are written in from now on (<see cref="SegmentInfo.Format"/>); an older one
    /// stands in for files written before a column existed.
    /// </summary>
    internal int WriteFormat { get; set; } = SegmentInfo.CurrentFormat;

    /// <summary>
    /// <see cref="CompactAsync(RetentionPolicy, DateTimeOffset, long, long, CancellationToken)"/> with the default limit on
    /// profile segments' stack bytes (<see cref="CompactionOptions.DefaultMaxProfileStackBytes"/>).
    /// </summary>
    public Task<CompactionResult> CompactAsync(
        RetentionPolicy policy, DateTimeOffset now, long maxRows, CancellationToken cancellationToken = default) =>
        CompactAsync(policy, now, maxRows, CompactionOptions.DefaultMaxProfileStackBytes, cancellationToken);

    /// <summary>
    /// Merges small segments: those whose newest row falls in the same finished UTC hour (while its day is still
    /// running), or the same finished UTC day, become one segment per group, holding at most <paramref name="maxRows"/>
    /// rows; segments with at least half that many are left alone. Profile segments likewise hold at most
    /// <paramref name="maxProfileStackBytes"/> of stacks (<see cref="SegmentInfo.StackBytes"/>), as a merge sorts all its
    /// rows: one with at least half that is left alone, and so is one whose total can't be read from its file, or whose
    /// frames file is missing (<see cref="CompactionResult.Unreadable"/>); at 0 or less, profile segments aren't merged. Rows
    /// <paramref name="policy"/> has expired as of <paramref name="now"/> are dropped on the way. Events, spans, metric
    /// data points and profile samples alike.
    /// </summary>
    public async Task<CompactionResult> CompactAsync(
        RetentionPolicy policy, DateTimeOffset now, long maxRows, long maxProfileStackBytes, CancellationToken cancellationToken = default)
    {
        await _maintenanceLock.WaitAsync(cancellationToken);
        try
        {
            var result = CompactionResult.None;
            foreach (var signal in Signals)
            {
                if (!RewritesAllowed())
                {
                    return result with { Paused = true };
                }

                IReadOnlyList<SegmentInfo> segments;
                await using (var connection = await OpenConnectionAsync(cancellationToken))
                {
                    segments = await ReadSegmentsAsync(connection, signal, id: null, cancellationToken);
                }

                var maxStackBytes = signal.StackBytes is null ? long.MaxValue : maxProfileStackBytes;
                if (maxStackBytes <= 0)
                {
                    continue;
                }

                if (signal.FramesTable is not null)
                {
                    // A profile segment whose frames file is gone (deleted by hand) is left as it is, rather than fail
                    // every pass or bake the loss into a merged segment: restoring the file makes it whole again.
                    var lost = segments.Where(s => s.Frames is not null && Plannable(s, now, maxRows) && !File.Exists(FullPath(s.Frames))).ToList();
                    if (lost.Count > 0)
                    {
                        segments = [.. segments.Except(lost)];
                        result = result with { Unreadable = [.. result.Unreadable, .. lost.Select(s => new UnreadableSegment(s.Path, $"its frames file {s.Frames} is missing"))] };
                    }
                }

                if (maxStackBytes != long.MaxValue)
                {
                    var (filled, unreadable) = await BackfillStackBytesAsync(signal, segments, s => Plannable(s, now, maxRows), cancellationToken);
                    segments = filled;
                    result = result with { Unreadable = [.. result.Unreadable, .. unreadable] };
                }

                var expiry = Expiry.For(signal, policy, now);
                foreach (var group in PlanCompaction(segments, now, maxRows, maxStackBytes))
                {
                    if (await RewriteAsync(signal, group, expiry, cancellationToken) is not { } rewrite)
                    {
                        return result with { Paused = true };
                    }

                    result = result with
                    {
                        SegmentsMerged = result.SegmentsMerged + rewrite.Inputs.Count,
                        SegmentsWritten = result.SegmentsWritten + (rewrite.Output is null ? 0 : 1),
                        RowsDropped = result.RowsDropped + rewrite.RowsDropped,
                        BytesBefore = result.BytesBefore + rewrite.Inputs.Sum(i => i.Bytes),
                        BytesAfter = result.BytesAfter + (rewrite.Output?.Bytes ?? 0),
                    };
                }
            }

            return result;
        }
        finally
        {
            _maintenanceLock.Release();
        }
    }

    /// <summary>
    /// The groups <see cref="CompactAsync(RetentionPolicy, DateTimeOffset, long, long, CancellationToken)"/> merges, oldest
    /// first; each has at least two segments, at most <paramref name="maxRows"/> rows and at most
    /// <paramref name="maxStackBytes"/> stack bytes. A segment with half either limit or more is left alone, so one past
    /// a limit never stops other groups. Under a finite <paramref name="maxStackBytes"/> (profile samples) so is one whose
    /// <see cref="SegmentInfo.StackBytes"/> is unknown, and at 0 or less every one; with <see cref="long.MaxValue"/>
    /// (other signals) it is ignored.
    /// </summary>
    internal static IEnumerable<IReadOnlyList<SegmentInfo>> PlanCompaction(
        IEnumerable<SegmentInfo> segments, DateTimeOffset now, long maxRows, long maxStackBytes = long.MaxValue)
    {
        var buckets = segments
            .Where(s => Plannable(s, now, maxRows)
                && (maxStackBytes == long.MaxValue || (maxStackBytes > 0 && s.StackBytes < maxStackBytes - maxStackBytes / 2)))
            .GroupBy(s => Bucket(s.MaxTimestamp, now)!.Value)
            .OrderBy(g => g.Key.Start);

        foreach (var bucket in buckets)
        {
            var group = new List<SegmentInfo>();
            long rows = 0, stackBytes = 0;
            foreach (var segment in bucket.OrderBy(s => s.MinTimestamp).ThenBy(s => s.Id))
            {
                var segmentStackBytes = segment.StackBytes ?? 0;
                if (rows + segment.Rows > maxRows || segmentStackBytes > maxStackBytes - stackBytes)
                {
                    if (group.Count > 1)
                    {
                        yield return group;
                    }

                    (group, rows, stackBytes) = ([], 0, 0);
                }

                group.Add(segment);
                rows += segment.Rows;
                stackBytes += segmentStackBytes;
            }

            if (group.Count > 1)
            {
                yield return group;
            }
        }
    }

    /// <summary>Local, in a finished hour or day, and under half <paramref name="maxRows"/>: a segment compaction may merge.</summary>
    private static bool Plannable(SegmentInfo segment, DateTimeOffset now, long maxRows) =>
        segment.ArchiveKey is null && segment.Rows * 2 < maxRows && Bucket(segment.MaxTimestamp, now) is not null;

    /// <summary>
    /// <paramref name="segments"/> with the <see cref="SegmentInfo.StackBytes"/> of those cataloged before the catalog
    /// recorded it read from their files (one column) and recorded in one catalog update at the end, so later passes
    /// needn't read them again (a pass cancelled before that update reads them again next time). Only segments
    /// <paramref name="wanted"/> are read (compaction: those <see cref="PlanCompaction"/> could merge, <see cref="Plannable"/>);
    /// the others stay unknown. A file that can't be read (missing, say) leaves its segment unknown, which the planner and
    /// the profile upgrade leave alone, and is returned with the error: it never stops the others. Runs under the
    /// maintenance lock, as archiving (the other catalog update) does.
    /// </summary>
    private async Task<(IReadOnlyList<SegmentInfo> Segments, IReadOnlyList<UnreadableSegment> Unreadable)> BackfillStackBytesAsync(
        Signal signal, IReadOnlyList<SegmentInfo> segments, Func<SegmentInfo, bool> wanted, CancellationToken cancellationToken)
    {
        if (signal.StackBytes is null || !segments.Any(s => s.StackBytes is null && wanted(s)))
        {
            return (segments, []);
        }

        using var query = EnterMaintenance();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var filled = new List<SegmentInfo>(segments.Count);
        var read = new List<SegmentInfo>();
        var unreadable = new List<UnreadableSegment>();
        foreach (var segment in segments)
        {
            if (segment.StackBytes is not null || !wanted(segment))
            {
                filled.Add(segment);
                continue;
            }

            try
            {
                await using var sum = connection.CreateCommand();
                sum.CommandText = $"SELECT {signal.StackBytes} FROM {SegmentRows(signal, [(segment.Path, segment.Format)])}";
                var stackBytes = Convert.ToInt64(await sum.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
                read.Add(segment with { StackBytes = stackBytes });
                filled.Add(read[^1]);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                unreadable.Add(new UnreadableSegment(segment.Path, $"its stacks' sizes couldn't be read from the file ({ex.Message})"));
                filled.Add(segment);
            }
        }

        if (read.Count > 0)
        {
            await _sealLock.WaitAsync(cancellationToken);
            try
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                foreach (var segment in read)
                {
                    await using var update = connection.CreateCommand();
                    update.CommandText = $"UPDATE {signal.Catalog} SET stack_bytes = $stack_bytes WHERE id = $id AND stack_bytes IS NULL";
                    update.Parameters.Add(new DuckDBParameter("stack_bytes", segment.StackBytes));
                    update.Parameters.Add(new DuckDBParameter("id", segment.Id));
                    await update.ExecuteNonQueryAsync(cancellationToken);
                }

                await transaction.CommitAsync(CancellationToken.None);
            }
            finally
            {
                _sealLock.Release();
            }
        }

        return (filled, unreadable);
    }

    /// <summary>The finished day (or, within today, finished hour) a segment's newest row falls in; <c>null</c> while open.</summary>
    private static (DateTime Start, bool Day)? Bucket(DateTimeOffset newest, DateTimeOffset now)
    {
        var at = newest.UtcDateTime;
        var day = at.Date;
        if (day.AddDays(1) <= now.UtcDateTime)
        {
            return (day, true);
        }

        var hour = day.AddHours(at.Hour);
        return hour.AddHours(1) <= now.UtcDateTime ? (hour, false) : null;
    }

    /// <summary>
    /// Replaces <paramref name="inputs"/> with one segment holding their rows minus those <paramref name="expiry"/>
    /// matches (none if every row expired). <c>null</c> when skipped: rewrites not allowed, or an input is no longer cataloged.
    /// </summary>
    private async Task<Rewrite?> RewriteAsync(Signal signal, IReadOnlyList<SegmentInfo> inputs, Expiry? expiry, CancellationToken cancellationToken)
    {
        if (!RewritesAllowed())
        {
            return null;
        }

        // Archived inputs (per-filter retention, which bounds what it downloads) are downloaded to be read; the output is local.
        using var query = EnterMaintenance();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var writtenAt = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7(writtenAt);
        var paths = await ReadPathsAsync([.. inputs.Select(s => s.Path)], cancellationToken);
        var source = SegmentRows(signal, inputs.Select((s, i) => (paths[i], s.Format))) + " AS s";
        var written = await WriteSegmentFileAsync(
            connection, signal, source, expiry is null ? null : $"NOT ({expiry.Sql})", expiry?.Parameters ?? [], id, writtenAt, cancellationToken,
            signal.FramesTable is null ? null : SegmentFrames(inputs.Select((s, i) => (paths[i], s.Format, s.Frames))),
            signal.FramesTable is null
                ? null
                : (SegmentFrameCounts(signal, inputs.Select((s, i) => (paths[i], s.Format))),
                    () => SegmentDistinctFramesAsync(connection, [.. inputs.Select((s, i) => (paths[i], s.Format, s.Frames))], cancellationToken)));
        var output = $"read_parquet({Literal(FullPath(written.RelativePath))})";

        var commitStarted = false;
        long rows = 0;
        try
        {
            await using (var count = connection.CreateCommand())
            {
                count.CommandText = $"SELECT count(*) FROM {output}";
                rows = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            }

            await _sealLock.WaitAsync(cancellationToken);
            try
            {
                if (!RewritesAllowed())
                {
                    return null;
                }

                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await using (var delete = connection.CreateCommand())
                {
                    delete.CommandText = $"DELETE FROM {signal.Catalog} WHERE id IN ({string.Join(", ", inputs.Select(s => Literal(s.Id.ToString())))}) RETURNING id";
                    var deleted = 0;
                    await using var reader = await delete.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        deleted++;
                    }

                    if (deleted != inputs.Count)
                    {
                        return null;
                    }
                }

                await RecordArchiveDeletesAsync(connection, inputs.Where(s => s.ArchiveKey is not null).Select(s => s.ArchiveKey!), writtenAt, cancellationToken);

                if (rows > 0)
                {
                    await using var register = connection.CreateCommand();
                    register.CommandText = RegisterSegmentSql(signal, output);
                    AddRegisterParameters(register, signal, id, written, writtenAt);
                    await register.ExecuteNonQueryAsync(cancellationToken);
                }

                commitStarted = true;
                await transaction.CommitAsync(CancellationToken.None);
            }
            finally
            {
                _sealLock.Release();
            }

            RetireSegments(inputs.SelectMany(SegmentFiles), inputs.Where(s => s.ArchiveKey is not null).Select(s => s.Path));
            return rows == 0
                ? new Rewrite(inputs, null)
                : new Rewrite(inputs, (await ReadSegmentsAsync(connection, signal, id, CancellationToken.None)).Single());
        }
        finally
        {
            // Never cataloged (skipped, failed, or no row kept): no query can have listed it.
            if (!commitStarted || rows == 0)
            {
                foreach (var file in written.Files)
                {
                    TryDelete(FullPath(file));
                }
            }
        }
    }

    /// <summary>
    /// Writes the rows of <paramref name="source"/> (a table or <c>read_parquet</c>) matching <paramref name="where"/> as a
    /// segment file: <c>&lt;folder&gt;/yyyy/MM/dd/seg-&lt;id&gt;.parquet</c>, zstd, sorted by the signal's sort key, flushed to
    /// disk before it gets its final name, with the attributes it shreds (DuckDbEventStore.Shredding.cs), then its token
    /// bloom sidecar (DuckDbEventStore.Blooms.cs). A profile segment's frame names file (<see cref="WriteFramesAsync"/>),
    /// whose names come from <paramref name="frames"/>, is published before the segment file. Uncataloged: the caller
    /// registers them (or deletes them), with the format written (<see cref="WriteFormat"/>). The only writer of segment
    /// files, for seals and rewrites alike.
    /// </summary>
    /// <param name="frames">
    /// Profile samples: a relation of <c>frame_id</c> and <c>name</c> holding at least the names of the frames the rows'
    /// stacks refer to (rows may repeat).
    /// </param>
    /// <param name="frameCounts">
    /// Profile samples, for the row group size (<see cref="ProfileRowGroupFramesAsync"/>): the rows of <paramref name="source"/>
    /// as a relation of the sort key's columns and <c>p_frames</c> (each stack's length, at least 1), which
    /// <paramref name="where"/> can filter, read without converting the stacks (<see cref="SegmentFrameCounts"/>), and a
    /// count, made only if needed, of how many distinct frames they hold, at least, up to one past
    /// <see cref="ProfileDictionaryLimit"/> (<c>null</c>: unknown). <c>null</c> (a seal): both counted from
    /// <paramref name="source"/> and <paramref name="frames"/>, cheap in the hot tables.
    /// </param>
    private async Task<WrittenSegment> WriteSegmentFileAsync(
        DuckDBConnection connection, Signal signal, string source, string? where, IReadOnlyList<SqlParameter> parameters,
        Guid id, DateTimeOffset writtenAt, CancellationToken cancellationToken, string? frames = null,
        (string Rows, Func<Task<long?>> Distinct)? frameCounts = null)
    {
        var relativePath = string.Create(
            CultureInfo.InvariantCulture, $"{signal.Folder}/{writtenAt:yyyy}/{writtenAt:MM}/{writtenAt:dd}/seg-{id}.parquet");
        var path = FullPath(relativePath);
        var tempPath = path + TempSuffix;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var format = WriteFormat;
        var framesPath = signal.FramesTable is not null && format >= SegmentInfo.FrameIdsFormat ? Path.ChangeExtension(relativePath, FramesExtension) : null;
        if (signal.FramesTable is not null)
        {
            ArgumentNullException.ThrowIfNull(frames);
        }

        try
        {
            // Sized for frame ids only: a file of an older format (tests) is written as such files were.
            long? rowGroupFrames = null;
            if (framesPath is not null)
            {
                var (counts, distinct) = frameCounts ??
                    ($"(SELECT {signal.SortKey}, {FramesSql} AS p_frames FROM {source})",
                        async () => await CountDistinctFramesAsync(connection, frames!, cancellationToken));
                rowGroupFrames = await ProfileRowGroupFramesAsync(connection, signal, counts, distinct, RowGroupIdBytes, where, parameters, cancellationToken);
            }

            if (signal.FramesTable is not null && framesPath is null)
            {
                // An older format (tests): its stacks hold the names themselves.
                source = $"(SELECT * REPLACE ({OlderStackSql("src.stack", frames!, relativePath)} AS stack) FROM (SELECT * FROM {source}) AS src) AS s";
            }

            var shredded = await ChooseShreddedAsync(connection, signal, source, where, parameters, cancellationToken);

            // DuckDB (1.5) marks every column OPTIONAL in the Parquet schema, NOT NULL ones too, and has no option to
            // mark them REQUIRED. Readers here (DuckDB, the ClickHouse migration's typed staging table) don't depend on it.
            var shredColumns = ShredColumns(shredded);
            var select = $"SELECT {signal.FileColumns(format)}{shredColumns.Sql}";
            var filter = where is null ? "" : " WHERE " + where;
            var options = $"FORMAT parquet, COMPRESSION zstd{(framesPath is null ? "" : $", DICTIONARY_SIZE_LIMIT {ProfileDictionaryLimit}")}";
            IEnumerable<DuckDBParameter> Parameters() =>
                parameters.Select(p => new DuckDBParameter(p.Name, p.Value)).Concat(shredColumns.Parameters);
            if (rowGroupFrames is { } groupFrames)
            {
                await WriteProfileRowGroupsAsync(
                    connection, $"{select}, row_number() OVER (ORDER BY {signal.SortKey}) AS p_row FROM {source}{filter}", [.. Parameters()],
                    groupFrames, options, tempPath, id, cancellationToken);
            }
            else
            {
                await using var copy = connection.CreateCommand();
                copy.CommandText = $"COPY ({select} FROM {source}{filter} ORDER BY {signal.SortKey}) TO {Literal(tempPath)} ({options})";
                foreach (var parameter in Parameters())
                {
                    copy.Parameters.Add(parameter);
                }

                await copy.ExecuteNonQueryAsync(cancellationToken);
            }

            // Durable contents before the name is published.
            using (var file = new FileStream(tempPath, FileMode.Open, FileAccess.ReadWrite))
            {
                file.Flush(flushToDisk: true);
            }

            // The frames file first: a segment file is never published without its names, so a migration snapshotting
            // segment files (or a crash) never finds one alone. A crash here leaves the temp file and an uncataloged
            // frames file, both deleted on open (RemoveUncommittedSegmentFiles).
            if (framesPath is not null)
            {
                await WriteFramesAsync(connection, tempPath, framesPath, frames!, cancellationToken);
                SegmentWriteStep?.Invoke("frames");
            }

            File.Move(tempPath, path);
            var bytes = new FileInfo(path).Length;
            return new WrittenSegment(relativePath, bytes, shredded, await WriteBloomAsync(connection, signal, relativePath, cancellationToken), format, framesPath);
        }
        catch
        {
            TryDelete(tempPath);
            TryDelete(path);
            if (framesPath is not null)
            {
                TryDelete(FullPath(framesPath) + TempSuffix);
                TryDelete(FullPath(framesPath));
            }

            throw;
        }
    }

    /// <summary>
    /// For tests: called with each step's name as <see cref="WriteSegmentFileAsync"/> reaches it (<c>row groups</c>: a
    /// profile segment's row groups written, each a file of its own, not yet joined, <see cref="WriteProfileRowGroupsAsync"/>;
    /// <c>frames</c>: a profile segment's frames file published, its segment file not yet); throwing stops the write there.
    /// </summary>
    internal Action<string>? SegmentWriteStep { get; set; }

    /// <summary>
    /// Writes the frame names file of the profile segment file at <paramref name="segmentFile"/> (a full path, the
    /// unpublished temp file) as <paramref name="framesPath"/> (relative): one row of
    /// <c>frame_id</c> and <c>name</c> for each frame its stacks refer to, sorted by id, from <paramref name="frames"/>;
    /// zstd Parquet, flushed before it gets its final name. A read of the segment looks up only the names of the stacks
    /// it picks here, so it never holds a whole chunk of rows' frame names (#280).
    /// </summary>
    private async Task WriteFramesAsync(
        DuckDBConnection connection, string segmentFile, string framesPath, string frames, CancellationToken cancellationToken)
    {
        var path = FullPath(framesPath);
        var tempPath = path + TempSuffix;
        await using (var copy = connection.CreateCommand())
        {
            copy.CommandText =
                $"""
                COPY (
                    SELECT frame_id, any_value(name) AS name FROM ({frames})
                    WHERE frame_id IN (SELECT DISTINCT unnest(stack) FROM read_parquet({Literal(segmentFile)}))
                    GROUP BY frame_id ORDER BY frame_id
                ) TO {Literal(tempPath)} (FORMAT parquet, COMPRESSION zstd)
                """;
            await copy.ExecuteNonQueryAsync(cancellationToken);
        }

        using (var file = new FileStream(tempPath, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Flush(flushToDisk: true);
        }

        File.Move(tempPath, path);
    }

    /// <summary>
    /// The frame names of profile segment files (full paths, each with its format and its <see cref="SegmentInfo.Frames"/>
    /// file, relative) as one relation of <c>frame_id</c> and <c>name</c>: their frames files, and the names in the stacks
    /// of files of an older format, hashed to their ids. Rows may repeat.
    /// </summary>
    private string SegmentFrames(IEnumerable<(string Path, int Format, string? Frames)> files)
    {
        var all = files.ToList();
        var older = all.Where(f => f.Format < SegmentInfo.FrameIdsFormat).Select(f => Literal(f.Path)).ToList();
        var framesFiles = all.Where(f => f.Format >= SegmentInfo.FrameIdsFormat)
            .Select(f => Literal(FullPath(f.Frames ?? throw new InvalidOperationException($"The profile segment {f.Path} has no frames file."))))
            .ToList();
        var parts = new List<string> { "SELECT NULL::UBIGINT AS frame_id, NULL::VARCHAR AS name WHERE false" };
        if (framesFiles.Count > 0)
        {
            parts.Add($"SELECT frame_id, name FROM read_parquet([{string.Join(", ", framesFiles)}])");
        }

        if (older.Count > 0)
        {
            parts.Add($"SELECT {FrameIdSql("name")} AS frame_id, name FROM (SELECT DISTINCT unnest(stack) AS name FROM read_parquet([{string.Join(", ", older)}]))");
        }

        return string.Join(" UNION ALL ", parts);
    }

    /// <summary>
    /// About the most bytes one row group of a profile segment file holds in its stacks' column (#303): frame ids, the
    /// levels placing them in their lists, and the dictionary page. DuckDB writes a column chunk's values as one page,
    /// which a reader decompresses whole into a buffer rounded up to a power of two, beside the 2,048 rows' lists it
    /// decodes them into: 8,192 rows of 1,024-frame stacks, written plain, took a 128 MiB buffer per reading thread, too
    /// much for a 64 MB <c>memory_limit</c>. Under 16 MiB, a page takes a 16 MiB buffer. Only a single stack over this
    /// (about 1.9 million frames, written plain) makes a row group that is too.
    /// </summary>
    internal const long MaxRowGroupIdBytes = 16_000_000;

    /// <summary>
    /// Profile segments' <c>DICTIONARY_SIZE_LIMIT</c>: a column chunk with at most this many distinct values is written
    /// as a dictionary and indices of a few bits each, not plain 8-byte values. DuckDB's default (a fraction of the rows
    /// per row group) wrote plain the ids of a segment of a few thousand distinct deep frames. The writer's memory grows
    /// with it (a million took gigabytes), so it stays small.
    /// </summary>
    internal const int ProfileDictionaryLimit = 16_384;

    /// <summary>The bytes a profile segment's row group holds in its stacks' column at most: <see cref="MaxRowGroupIdBytes"/>, less in tests.</summary>
    internal long RowGroupIdBytes { get; set; } = MaxRowGroupIdBytes;

    // Bits budgeted per frame beyond its id or index, for the repetition and definition levels placing it in its row's
    // list: DuckDB 1.5 wrote up to about 1.1 (stacks of a few frames, whose levels change every few values).
    private const int LevelBits = 2;

    // DuckDB's default rows per row group: the most a profile segment's row group holds, written in one COPY or not.
    private const int DefaultRowGroupRows = 122_880;

    // DuckDB writes row groups in whole vectors of 2,048 rows (a smaller ROW_GROUP_SIZE is rounded up).
    private const int RowGroupGranularity = 2_048;

    // A row's frames as counted for the row group size: an empty stack still takes levels, as a frame does.
    private const string FramesSql = "greatest(len(stack), 1)";

    /// <summary>
    /// The rows of profile segment files (full paths, each with its format) as a relation of the sort key's columns and
    /// <c>p_frames</c>, each stack's length (at least 1), for <see cref="ProfileRowGroupFramesAsync"/>: files of an older
    /// format are read apart, their stacks (names) counted as they are, not converted to ids.
    /// </summary>
    private static string SegmentFrameCounts(Signal signal, IEnumerable<(string Path, int Format)> files) =>
        "(" + string.Join(" UNION ALL ", files
            .GroupBy(f => f.Format >= SegmentInfo.FrameIdsFormat)
            .Select(g => $"SELECT {signal.SortKey}, {FramesSql} AS p_frames FROM read_parquet([{string.Join(", ", g.Select(f => Literal(f.Path)))}])")) + ")";

    /// <summary>
    /// How many distinct frames profile segment files (full paths, each with its format and frames file) hold together,
    /// up to one past <see cref="ProfileDictionaryLimit"/>: the ids in their frames files, and the frames in the stacks
    /// themselves of files of an older format (one more pass over those, which their rewrite reads twice already), as
    /// names when all are of an older format, else hashed to ids so that a frame in files of both kinds counts once. A
    /// frames file may hold frames of rows since expired, so this can be more than the output holds, never less.
    /// <c>null</c> (unknown) when a file of the current format has no frames file.
    /// </summary>
    private async Task<long?> SegmentDistinctFramesAsync(
        DuckDBConnection connection, IReadOnlyList<(string Path, int Format, string? Frames)> files, CancellationToken cancellationToken)
    {
        var current = files.Where(f => f.Format >= SegmentInfo.FrameIdsFormat).ToList();
        if (current.Any(f => f.Frames is null))
        {
            return null;
        }

        var older = files.Where(f => f.Format < SegmentInfo.FrameIdsFormat).ToList();
        var olderNames = $"SELECT unnest(stack) AS name FROM read_parquet([{string.Join(", ", older.Select(f => Literal(f.Path)))}])";
        if (current.Count == 0)
        {
            return older.Count == 0 ? 0 : await CountDistinctAsync(connection, "name", olderNames, cancellationToken);
        }

        var ids = $"SELECT frame_id FROM read_parquet([{string.Join(", ", current.Select(f => Literal(FullPath(f.Frames!))))}])";
        if (older.Count > 0)
        {
            ids += $" UNION ALL SELECT {FrameIdSql("name")} AS frame_id FROM ({olderNames})";
        }

        return await CountDistinctAsync(connection, "frame_id", ids, cancellationToken);
    }

    /// <summary>
    /// The distinct frame ids of <paramref name="frames"/> (a relation of <c>frame_id</c> and <c>name</c>), up to one past
    /// <see cref="ProfileDictionaryLimit"/>.
    /// </summary>
    private static Task<long> CountDistinctFramesAsync(DuckDBConnection connection, string frames, CancellationToken cancellationToken) =>
        CountDistinctAsync(connection, "frame_id", frames, cancellationToken);

    // The LIMIT bounds the result, not the work: DuckDB finds every distinct value first.
    private static async Task<long> CountDistinctAsync(DuckDBConnection connection, string column, string relation, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM (SELECT DISTINCT {column} FROM ({relation}) LIMIT {ProfileDictionaryLimit + 1})";
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// How many frames a row group of a profile segment of <paramref name="distinctFrames"/> distinct frames (<c>null</c>:
    /// unknown) holds in <paramref name="budget"/> bytes. With at most <see cref="ProfileDictionaryLimit"/> they're written
    /// as a dictionary (its page counted in the budget) and an index of as many bits as the count takes, DuckDB's width
    /// (15 for 16,384, 2 for 2); else as plain 8-byte ids. Each with <see cref="LevelBits"/> more.
    /// </summary>
    internal static long RowGroupFrames(long? distinctFrames, long budget)
    {
        if (distinctFrames is { } distinct && distinct <= ProfileDictionaryLimit)
        {
            var indexBits = 64 - BitOperations.LeadingZeroCount((ulong)Math.Max(1, distinct));
            return Math.Max(0, budget - (distinct * sizeof(ulong))) * 8 / (indexBits + LevelBits);
        }

        return budget * 8 / ((sizeof(ulong) * 8) + LevelBits);
    }

    /// <summary>
    /// The most frames a row group of a profile segment of the rows of <paramref name="frameCounts"/> (see
    /// <see cref="WriteSegmentFileAsync"/>) matching <paramref name="where"/> holds, so that none holds more than about
    /// <paramref name="budget"/> bytes of stacks (<see cref="RowGroupFrames"/> frames, as many as
    /// <paramref name="distinctFrames"/> allow, counted only when the segment's frames might not fit at some count, not when
    /// they fit whatever it is), when its rows are written a row group at a time (<see cref="WriteProfileRowGroupsAsync"/>).
    /// <c>null</c>, written in one <c>COPY</c> in DuckDB's default row groups, when those fit: when the whole segment holds no
    /// more, as most do, or when its densest run of 2,048 rows in the file's order (exact, ties in that order having the
    /// same stack, <see cref="ProfileSignal"/>'s sort key) fits as many times as a default row group holds runs.
    /// </summary>
    private static async Task<long?> ProfileRowGroupFramesAsync(
        DuckDBConnection connection, Signal signal, string frameCounts, Func<Task<long?>> distinctFrames, long budget, string? where,
        IReadOnlyList<SqlParameter> parameters, CancellationToken cancellationToken)
    {
        var rows = $"{frameCounts} AS c{(where is null ? "" : " WHERE " + where)}";
        await using var command = connection.CreateCommand();
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
        }

        command.CommandText = $"SELECT coalesce(sum(p_frames), 0)::BIGINT FROM {rows}";
        var total = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);

        // The fewest a group holds: plain ids, or a dictionary of as many as it takes (less in a budget of under 200 kB).
        if (total <= Math.Min(RowGroupFrames(null, budget), RowGroupFrames(ProfileDictionaryLimit, budget)))
        {
            return null;
        }

        var maxFrames = RowGroupFrames(await distinctFrames(), budget);
        if (total <= maxFrames)
        {
            return null;
        }

        command.CommandText =
            $"SELECT coalesce(max(p_run), 0)::BIGINT FROM (SELECT sum(p_frames) OVER (ORDER BY {signal.SortKey} ROWS BETWEEN {RowGroupGranularity - 1} PRECEDING AND CURRENT ROW) AS p_run FROM {rows})";
        var densest = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        return maxFrames / Math.Max(1, densest) >= DefaultRowGroupRows / RowGroupGranularity ? null : maxFrames;
    }

    /// <summary>
    /// Writes the rows of <paramref name="numbered"/> (a query of a profile segment file's columns and <c>p_row</c>, each
    /// row's number in the sort key's order, from 1; <paramref name="parameters"/> its parameters) as the Parquet file
    /// <paramref name="path"/> (<paramref name="options"/> its <c>COPY</c> options), in row groups of as many rows in that
    /// order as hold <paramref name="maxFrames"/> frames at most (a single row holding more makes a group of its own) and
    /// <see cref="DefaultRowGroupRows"/> rows, each written by a <c>COPY</c> of its own, a file of one row group, and then
    /// joined (<see cref="ParquetConcat"/>, #312). DuckDB's <c>COPY</c> takes one <c>ROW_GROUP_SIZE</c> for a whole file and
    /// cuts every part of it so, wherever the rows' stacks are deep: written so, a segment of a few deep stacks among many
    /// shallow ones was cut small all through, 2 to 3 times the size. DuckDB writes a row group once it has
    /// <c>ROW_GROUP_SIZE</c> rows or more, so a <c>COPY</c> of no more rows than that writes them as one, however its threads
    /// batch them (#315's sizes and splits, which depended on those batches, are gone). The rows are numbered by one sort
    /// into a temp table, which every group's <c>COPY</c> reads a range of, so a row tied with others on the sort key is in
    /// exactly one group. Each group is written on one thread, so this takes longer than one <c>COPY</c> (1.4 to 2 times,
    /// measured).
    /// </summary>
    private async Task WriteProfileRowGroupsAsync(
        DuckDBConnection connection, string numbered, IReadOnlyList<DuckDBParameter> parameters, long maxFrames, string options,
        string path, Guid id, CancellationToken cancellationToken)
    {
        var table = $"p_rows_{id:N}";
        var pieces = new List<string>();
        try
        {
            await using (var create = connection.CreateCommand())
            {
                create.CommandText = $"CREATE TEMP TABLE {table} AS {numbered} ORDER BY p_row";
                foreach (var parameter in parameters)
                {
                    create.Parameters.Add(parameter);
                }

                await create.ExecuteNonQueryAsync(cancellationToken);
            }

            // Each group's last row (p_row), in order, planned a run of rows at a time.
            var planner = new ProfileRowGroupPlanner(maxFrames);
            await using (var plan = connection.CreateCommand())
            {
                plan.CommandText = $"SELECT {FramesSql}::BIGINT FROM {table} ORDER BY p_row";
                await using var reader = await plan.ExecuteReaderAsync(cancellationToken);
                var run = new List<long>(RowGroupGranularity);
                while (await reader.ReadAsync(cancellationToken))
                {
                    run.Add(reader.GetInt64(0));
                    if (run.Count == RowGroupGranularity)
                    {
                        planner.Add(run);
                        run.Clear();
                    }
                }

                planner.Add(run);
            }

            long first = 0;
            foreach (var last in planner.Ends())
            {
                var piece = string.Create(CultureInfo.InvariantCulture, $"{path}.{pieces.Count}{TempSuffix}");
                pieces.Add(piece);
                await using var copy = connection.CreateCommand();
                copy.CommandText =
                    $"COPY (SELECT * EXCLUDE (p_row) FROM {table} WHERE p_row > {first} AND p_row <= {last} ORDER BY p_row) " +
                    $"TO {Literal(piece)} ({options}, ROW_GROUP_SIZE {DefaultRowGroupRows})";
                await copy.ExecuteNonQueryAsync(cancellationToken);
                first = last;
            }

            SegmentWriteStep?.Invoke("row groups");
            await ParquetConcat.ConcatAsync(pieces, path, cancellationToken);
        }
        finally
        {
            foreach (var piece in pieces)
            {
                TryDelete(piece);
            }

            try
            {
                await using var drop = connection.CreateCommand();
                drop.CommandText = $"DROP TABLE IF EXISTS {table}";
                await drop.ExecuteNonQueryAsync(CancellationToken.None);
            }
            catch (DuckDBException)
            {
                // A failed transaction can't drop it: it goes with the connection.
            }
        }
    }

    /// <summary>
    /// Plans the row groups of a profile segment written a group at a time (<see cref="WriteProfileRowGroupsAsync"/>),
    /// given its rows' frames in order, a run of up to <see cref="RowGroupGranularity"/> rows at a time: each group as many
    /// rows as hold <c>maxFrames</c> frames at most (a single row holding more makes a group of its own) and
    /// <see cref="DefaultRowGroupRows"/> rows. A run is dense when a default row group of rows like its own would hold more
    /// than that: a group never holds rows of both dense and other runs, so that shallow stacks around deep ones are written
    /// in groups as large as if the deep ones weren't there, and the deep ones in groups of their own.
    /// </summary>
    internal sealed class ProfileRowGroupPlanner(long maxFrames)
    {
        private readonly List<long> _ends = [];
        private long _rows, _groupRows, _groupFrames;
        private bool? _dense;

        /// <summary>Adds the next run of rows (each row's frames): <see cref="RowGroupGranularity"/>, or fewer at the end.</summary>
        public void Add(IReadOnlyList<long> run)
        {
            if (run.Count == 0)
            {
                return;
            }

            var dense = run.Sum() * DefaultRowGroupRows > maxFrames * run.Count;
            if (_dense is { } previous && previous != dense)
            {
                Cut();
            }

            _dense = dense;
            foreach (var frames in run)
            {
                if (_groupFrames + frames > maxFrames || _groupRows == DefaultRowGroupRows)
                {
                    Cut();
                }

                (_rows, _groupRows, _groupFrames) = (_rows + 1, _groupRows + 1, _groupFrames + frames);
            }
        }

        /// <summary>Each group's last row (counting from 1), in order.</summary>
        public IReadOnlyList<long> Ends()
        {
            Cut();
            return _ends;
        }

        private void Cut()
        {
            if (_groupRows > 0)
            {
                _ends.Add(_rows);
                (_groupRows, _groupFrames) = (0, 0);
            }
        }
    }

    /// <summary>
    /// SQL for <see cref="Core.Profiles.ProfileSample.FrameId"/> of the name <paramref name="name"/>: the first 16 hex
    /// digits of its SHA-256 as a number.
    /// </summary>
    internal static string FrameIdSql(string name) => $"('0x' || left(sha256({name}), 16))::UBIGINT";

    /// <summary>
    /// SQL for a row's stack <paramref name="stack"/> (frame ids) as its frame names, in order, from
    /// <paramref name="frames"/> (a relation of <c>frame_id</c> and <c>name</c>; rows may repeat), for writing the format
    /// from before frame ids (tests only: a join and a re-aggregation, its memory growing with the rows). A frame with no
    /// name there is an error naming <paramref name="segment"/>.
    /// </summary>
    private static string OlderStackSql(string stack, string frames, string segment) =>
        $"""
        (SELECT coalesce(list(coalesce(n.name, error({Literal($"The profile segment {segment} has a frame with no name: ")} || coalesce(printf('%016x', u.id), 'NULL'))) ORDER BY u.i), [])
         FROM (SELECT unnest({stack}) AS id, generate_subscripts({stack}, 1) AS i) AS u
         LEFT JOIN (SELECT frame_id, any_value(name) AS name FROM ({frames}) GROUP BY frame_id) AS n ON n.frame_id = u.id)
        """;

    /// <summary>
    /// For the event migration: writes the profile segment file <paramref name="segment"/> to <paramref name="output"/>
    /// (Parquet) with its stacks as lists of frame names, as ClickHouse stores them, from its frames file beside it. The
    /// names are loaded once into a dictionary, and each row's ids are looked up there as the copy streams
    /// (<see cref="FrameNameLookup"/>): time linear in the frames file's names plus the segment's frames, memory for the
    /// names and a row group per thread (<see cref="NamedRowGroupBytes"/>), not the rows (#280). Each stack keeps its
    /// order; the rows don't (the database's <c>preserve_insertion_order</c> is off during the copy, then restored: the
    /// connection must be to a database of its own, so internal).
    /// <para>
    /// A frames file missing, unreadable (damaged), or lacking names its segment uses (lost: never deleted before its
    /// segment), is completed
    /// from <paramref name="lost"/>: a frame id is a hash of its name, so any frames file or the hot table naming it has
    /// its name (checked against the id). Ids still unnamed are written as <c>&lt;unknown frame …&gt;</c>, as reads show
    /// them, if <see cref="LostFrameNames.Placeholders"/>; otherwise nothing is written and it throws.
    /// </para>
    /// </summary>
    /// <returns>
    /// <c>null</c> for a file of a format before <see cref="SegmentInfo.FrameIdsFormat"/>, which already holds names:
    /// nothing written. Otherwise how many frame ids were written as placeholders (0 unless some were lost).
    /// </returns>
    /// <exception cref="MissingFrameNamesException">Some frame ids have no name anywhere, and placeholders weren't asked for.</exception>
    internal static async Task<int?> WriteProfileSegmentWithNamesAsync(
        DuckDBConnection connection, string segment, string output, LostFrameNames? lost = null, CancellationToken cancellationToken = default)
    {
        await using (var describe = connection.CreateCommand())
        {
            describe.CommandText = $"SELECT column_type FROM (DESCRIBE SELECT stack FROM read_parquet({Literal(segment)}))";
            if (await describe.ExecuteScalarAsync(cancellationToken) is not "UBIGINT[]")
            {
                return null;
            }
        }

        var framesFile = Path.ChangeExtension(segment, FramesExtension);
        var names = new Dictionary<ulong, string>();
        FramesFileState? lostFile = File.Exists(framesFile) ? null : FramesFileState.Missing;
        string? problem = null;
        if (lostFile is null)
        {
            try
            {
                await using var read = connection.CreateCommand();
                read.CommandText = $"SELECT frame_id, name FROM read_parquet({Literal(framesFile)})";
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    names.TryAdd(reader.GetFieldValue<ulong>(0), reader.GetString(1));
                }
            }
            catch (DuckDBException e)
            {
                // Gone since checked, or damaged (cut short, not Parquet): its names, any read so far included, are looked
                // up elsewhere as for a missing one.
                names.Clear();
                lostFile = File.Exists(framesFile) ? FramesFileState.Unreadable : FramesFileState.Missing;
                problem = lostFile == FramesFileState.Unreadable ? FirstLine(e.Message) : null;
            }
        }

        var lookup = FrameNameLookup.For(connection);
        try
        {
            if (lostFile is { } state)
            {
                var placeholders = await CompleteFrameNamesAsync(connection, segment, framesFile, state, problem, names, lost, cancellationToken);
                lookup.Load(names, segment);
                await CopyWithNamesAsync(connection, lookup, segment, output, cancellationToken);
                return placeholders;
            }

            lookup.Load(names, segment);
            try
            {
                await CopyWithNamesAsync(connection, lookup, segment, output, cancellationToken);
                return 0;
            }
            catch (DuckDBException) when (lookup.FoundUnknown)
            {
                // The frames file lacks some names (never expected): completed as for a missing one, then copied again.
                File.Delete(output);
                var placeholders = await CompleteFrameNamesAsync(
                    connection, segment, framesFile, FramesFileState.Incomplete, null, names, lost, cancellationToken);
                lookup.Load(names, segment);
                await CopyWithNamesAsync(connection, lookup, segment, output, cancellationToken);
                return placeholders;
            }
        }
        finally
        {
            lookup.Load(null, "");
        }
    }

    // The copy itself, with preserve_insertion_order off (for the row group byte limit) and then restored. A failure to
    // restore it while unwinding from the copy's own failure is dropped (the copy's is the one to see); after a copy that
    // succeeded it surfaces.
    private static async Task CopyWithNamesAsync(
        DuckDBConnection connection, FrameNameLookup lookup, string segment, string output, CancellationToken cancellationToken)
    {
        string? preserveOrder;
        await using (var setting = connection.CreateCommand())
        {
            setting.CommandText = "SELECT current_setting('preserve_insertion_order')::VARCHAR";
            preserveOrder = (string?)await setting.ExecuteScalarAsync(cancellationToken) == "true" ? "true" : "false";
        }

        try
        {
            await using var copy = connection.CreateCommand();
            copy.CommandText = "SET preserve_insertion_order = false";
            await copy.ExecuteNonQueryAsync(cancellationToken);
            copy.CommandText =
                $"COPY (SELECT * REPLACE ({lookup.Function}(src.stack) AS stack) FROM read_parquet({Literal(segment)}) AS src) " +
                $"TO {Literal(output)} (FORMAT parquet, COMPRESSION zstd, ROW_GROUP_SIZE_BYTES '{NamedRowGroupBytes}')";
            await copy.ExecuteNonQueryAsync(cancellationToken);
        }
        catch
        {
            try
            {
                await RestoreAsync();
            }
#pragma warning disable CA1031 // Unwinding: the copy's own exception is rethrown.
            catch (Exception)
#pragma warning restore CA1031
            {
            }

            throw;
        }

        await RestoreAsync();

        async Task RestoreAsync()
        {
            await using var restore = connection.CreateCommand();
            restore.CommandText = $"SET preserve_insertion_order = {preserveOrder}";
            await restore.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Adds to <paramref name="names"/> the names of the frame ids <paramref name="segment"/> uses that it lacks, from the
    /// other frames files in <see cref="LostFrameNames.Folder"/> and then <see cref="LostFrameNames.HotNames"/>, each
    /// checked against its id; then placeholders for those still unnamed, or throws.
    /// </summary>
    /// <returns>How many placeholders were added.</returns>
    private static async Task<int> CompleteFrameNamesAsync(
        DuckDBConnection connection, string segment, string framesFile, FramesFileState state, string? problem, Dictionary<ulong, string> names,
        LostFrameNames? lost,
        CancellationToken cancellationToken)
    {
        var unnamed = new HashSet<ulong>();
        await using (var used = connection.CreateCommand())
        {
            used.CommandText = $"SELECT DISTINCT unnest(stack) FROM read_parquet({Literal(segment)})";
            await using var reader = await used.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetFieldValue<ulong>(0);
                if (!names.ContainsKey(id))
                {
                    unnamed.Add(id);
                }
            }
        }

        void Found(ulong id, string name)
        {
            if (unnamed.Contains(id) && ProfileSample.FrameId(name) == id)
            {
                unnamed.Remove(id);
                names[id] = name;
            }
        }

        if (unnamed.Count > 0 && lost?.Folder is { } folder && Directory.Exists(folder))
        {
            var others = Directory.EnumerateFiles(folder, "*" + FramesExtension, SearchOption.AllDirectories)
                .Where(f => !string.Equals(Path.GetFullPath(f), Path.GetFullPath(framesFile), StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal)
                .ToList();
            foreach (var other in others)
            {
                try
                {
                    await using var read = connection.CreateCommand();
                    read.CommandText = $"SELECT frame_id, name FROM read_parquet({Literal(other)}) WHERE frame_id IN (SELECT unnest($ids))";
                    read.Parameters.Add(new DuckDBParameter("ids", unnamed.ToList()));
                    await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        Found(reader.GetFieldValue<ulong>(0), reader.GetString(1));
                    }
                }
                catch (DuckDBException)
                {
                    // Deleted with its segment since listed (by a server running alongside), or unreadable: only a place
                    // to look, and a cataloged one fails its own segment's copy.
                }

                if (unnamed.Count == 0)
                {
                    break;
                }
            }
        }

        if (unnamed.Count > 0 && lost?.HotNames is { } hot)
        {
            foreach (var (id, name) in await hot([.. unnamed], cancellationToken))
            {
                Found(id, name);
            }
        }

        if (unnamed.Count == 0)
        {
            return 0;
        }

        if (lost?.Placeholders is not true)
        {
            throw new MissingFrameNamesException(segment, framesFile, state, problem, unnamed.Count, unnamed.Min());
        }

        foreach (var id in unnamed)
        {
            names[id] = UnknownFrameName(id);
        }

        return unnamed.Count;
    }

    private static string FirstLine(string text) => text.Split('\n', 2)[0].Trim();

    /// <summary>How a frame id with no name is shown: by reads, and by the event migration when asked to.</summary>
    internal static string UnknownFrameName(ulong id) => $"<unknown frame {id:x16}>";

    /// <summary>
    /// The size a row group of <see cref="WriteProfileSegmentWithNamesAsync"/>'s output is cut at. The copy buffers a row
    /// group per thread before writing it, and with names a default one (122,880 rows) of deep stacks holds gigabytes.
    /// A byte limit needs the rows' order not kept, which ClickHouse doesn't need.
    /// </summary>
    private const string NamedRowGroupBytes = "8MB";

    /// <summary>
    /// A scalar function, registered once per connection (under a name of its own: a database's connections share their
    /// functions), that turns a list of frame ids into their names from the dictionary <see cref="Load"/> set, and fails on
    /// an id it doesn't hold. One dictionary lookup a frame. A lookup structure in SQL (a session variable of every name)
    /// was rebuilt by DuckDB for each chunk of 2,048 frames, so the time grew with frames × names.
    /// </summary>
    private sealed class FrameNameLookup
    {
        private static readonly ConditionalWeakTable<DuckDBConnection, FrameNameLookup> Registered = [];

        private volatile Dictionary<ulong, string>? _names;
        private volatile string _segment = "";
        private volatile bool _foundUnknown;

        /// <summary>The function's name.</summary>
        public string Function { get; } = "telltail_frame_names_" + Guid.NewGuid().ToString("N");

        public static FrameNameLookup For(DuckDBConnection connection) => Registered.GetValue(connection, c =>
        {
            var lookup = new FrameNameLookup();
            c.RegisterScalarFunction<List<ulong>, List<string>>(lookup.Function, lookup.Convert, new ScalarFunctionOptions { IsPureFunction = false });
            return lookup;
        });

        /// <summary>Whether the function failed on an id with no name since the last <see cref="Load"/>.</summary>
        public bool FoundUnknown => _foundUnknown;

        /// <summary>Sets the names the function looks up (<c>null</c>: none, so it fails) and the segment its errors name.</summary>
        public void Load(Dictionary<ulong, string>? names, string segment)
        {
            _foundUnknown = false;
            _segment = segment;
            _names = names;
        }

        private void Convert(IReadOnlyList<IDuckDBDataReader> readers, IDuckDBDataWriter writer, ulong count)
        {
            var names = _names ?? throw new InvalidOperationException("No frame names are loaded.");
            for (ulong row = 0; row < count; row++)
            {
                if (!readers[0].IsValid(row))
                {
                    writer.WriteNull(row);
                    continue;
                }

                var ids = readers[0].GetValue<List<ulong>>(row);
                var stack = new List<string>(ids.Count);
                foreach (var id in ids)
                {
                    if (!names.TryGetValue(id, out var name))
                    {
                        _foundUnknown = true;
                        throw new InvalidOperationException($"The profile segment {_segment} has a frame with no name in its frames file: {id:x16}");
                    }

                    stack.Add(name);
                }

                writer.WriteValue(stack, row);
            }
        }
    }

    /// <summary>
    /// Catalogs the segment file whose rows <paramref name="source"/> reads (parameters: <see cref="AddRegisterParameters"/>),
    /// with its <see cref="Signal.StackBytes"/> and frames file when the signal has them.
    /// </summary>
    private static string RegisterSegmentSql(Signal signal, string source) =>
        $"""
        INSERT INTO {signal.Catalog} ({SegmentColumns}{(signal.StackBytes is null ? "" : ", stack_bytes")}{(signal.FramesTable is null ? "" : ", frames")})
        SELECT $id, $path, min({signal.Time}), max({signal.Time}), count(*), $bytes,
               coalesce(list(DISTINCT service ORDER BY service) FILTER (WHERE service IS NOT NULL), []),
               {signal.Levels},
               $sealed_at,
               map([]::VARCHAR[], []::VARCHAR[]),
               map($shredded_paths, $shredded_types),
               $bloom,
               $format{(signal.StackBytes is null ? "" : ",\n       " + signal.StackBytes)}{(signal.FramesTable is null ? "" : ",\n       $frames")}
        FROM {source}
        """;

    private static void AddRegisterParameters(DuckDBCommand command, Signal signal, Guid id, WrittenSegment written, DateTimeOffset sealedAt)
    {
        command.Parameters.Add(new DuckDBParameter("format", written.Format));
        command.Parameters.Add(new DuckDBParameter("shredded_paths", written.Shredded.Select(p => p.Pointer).ToList()));
        command.Parameters.Add(new DuckDBParameter("shredded_types", written.Shredded.Select(p => p.Type.ToString()).ToList()));
        command.Parameters.Add(new DuckDBParameter("bloom", (object?)written.Bloom ?? DBNull.Value));
        command.Parameters.Add(new DuckDBParameter("id", id));
        command.Parameters.Add(new DuckDBParameter("path", written.RelativePath));
        command.Parameters.Add(new DuckDBParameter("bytes", written.Bytes));
        command.Parameters.Add(new DuckDBParameter("sealed_at", sealedAt));
        if (signal.FramesTable is not null)
        {
            command.Parameters.Add(new DuckDBParameter("frames", (object?)written.Frames ?? DBNull.Value));
        }
    }

    /// <summary>
    /// A cataloged segment's local files: the Parquet file (unless archived), its sidecar and its frames file, if any.
    /// </summary>
    private static IEnumerable<string> SegmentFiles(SegmentInfo segment) =>
        (segment.ArchiveKey is null ? [segment.Path] : Array.Empty<string>())
            .Concat(segment.Bloom is null ? [] : [segment.Bloom])
            .Concat(segment.Frames is null ? [] : [segment.Frames]);

    /// <summary>
    /// A segment file <see cref="WriteSegmentFileAsync"/> wrote, uncataloged: its path, size, shredded attributes, bloom
    /// sidecar, format and frames file (all paths relative).
    /// </summary>
    private sealed record WrittenSegment(
        string RelativePath, long Bytes, IReadOnlyList<ShreddedProperty> Shredded, string? Bloom, int Format, string? Frames)
    {
        /// <summary>Every file written.</summary>
        public IEnumerable<string> Files =>
            new[] { RelativePath, Bloom, Frames }.OfType<string>();
    }

    /// <summary>One committed rewrite: the segments replaced and the one replacing them (<c>null</c> if no row was kept).</summary>
    private sealed record Rewrite(IReadOnlyList<SegmentInfo> Inputs, SegmentInfo? Output)
    {
        public long RowsDropped => Inputs.Sum(s => s.Rows) - (Output?.Rows ?? 0);

        public long BytesFreed => Inputs.Sum(s => s.Bytes) - (Output?.Bytes ?? 0);
    }

    /// <summary>A SQL condition true for rows the retention policy has expired.</summary>
    private sealed record Expiry(string Sql, IReadOnlyList<SqlParameter> Parameters)
    {
        /// <summary>
        /// Spans, metric data points and profile samples: older than their age. Events: the first rule whose filter matches decides the age, else the
        /// events age. <c>null</c> when nothing of the signal can expire.
        /// </summary>
        public static Expiry? For(Signal signal, RetentionPolicy policy, DateTimeOffset now)
        {
            var defaultAge = signal == SpanSignal ? policy.Spans
                : signal == MetricSignal ? policy.Metrics
                : signal == ProfileSignal ? policy.Profiles
                : policy.Events;
            var rules = signal == EventSignal ? policy.EventRules : [];
            if (rules.Count == 0)
            {
                return defaultAge is { } only
                    ? new Expiry($"{signal.Time} < $expire_cutoff", [new SqlParameter("expire_cutoff", now - only)])
                    : null;
            }

            var parameters = new List<SqlParameter>();
            var sql = new StringBuilder("coalesce(CASE");
            for (var i = 0; i < rules.Count; i++)
            {
                var filter = SqlTranslator.Translate(rules[i].Filter, DuckDbDialect.Instance, $"expire_rule{i}_", now: now);
                parameters.AddRange(filter.Parameters);
                parameters.Add(new SqlParameter($"expire_cutoff{i}", now - rules[i].Age));
                sql.Append(CultureInfo.InvariantCulture, $" WHEN ({filter.Sql}) THEN {signal.Time} < $expire_cutoff{i}");
            }

            if (defaultAge is { } age)
            {
                parameters.Add(new SqlParameter("expire_cutoff", now - age));
            }

            sql.Append(defaultAge is null ? " ELSE false END, false)" : $" ELSE {signal.Time} < $expire_cutoff END, false)");
            return new Expiry(sql.ToString(), parameters);
        }
    }
}

/// <summary>What a compaction pass did: segments merged into fewer, rows dropped as expired, bytes before and after.</summary>
/// <param name="Paused">Stopped early because rewrites are not allowed (an event migration is copying segments).</param>
public sealed record CompactionResult(int SegmentsMerged, int SegmentsWritten, long RowsDropped, long BytesBefore, long BytesAfter, bool Paused = false)
{
    public static readonly CompactionResult None = new(0, 0, 0, 0, 0);

    /// <summary>
    /// Profile segments left as they are, tried again on the next pass: those cataloged before the catalog recorded their
    /// stacks' sizes whose files couldn't be read for them, and those whose frames file is missing.
    /// </summary>
    public IReadOnlyList<UnreadableSegment> Unreadable { get; init; } = [];
}

/// <summary>A segment file compaction couldn't read: its path (relative to the data folder) and the error.</summary>
public sealed record UnreadableSegment(string Path, string Error);
