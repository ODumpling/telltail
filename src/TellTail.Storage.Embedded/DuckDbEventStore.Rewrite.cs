using System.Globalization;
using System.Text;
using DuckDB.NET.Data;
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
    /// rows: one with at least half that is left alone, and so is one whose total can't be read from its file
    /// (<see cref="CompactionResult.Unreadable"/>); at 0 or less, profile segments aren't merged. Rows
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

                if (maxStackBytes != long.MaxValue)
                {
                    var (filled, unreadable) = await BackfillStackBytesAsync(signal, segments, now, maxRows, cancellationToken);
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
    /// <see cref="PlanCompaction"/> could merge (<see cref="Plannable"/>) are read; the others stay unknown. A file that
    /// can't be read (missing, say) leaves its segment unknown, which the planner leaves alone, and is returned with the
    /// error: it never stops the others. Runs under the maintenance lock, as archiving (the other catalog update) does.
    /// </summary>
    private async Task<(IReadOnlyList<SegmentInfo> Segments, IReadOnlyList<UnreadableSegment> Unreadable)> BackfillStackBytesAsync(
        Signal signal, IReadOnlyList<SegmentInfo> segments, DateTimeOffset now, long maxRows, CancellationToken cancellationToken)
    {
        if (signal.StackBytes is null || !segments.Any(s => s.StackBytes is null && Plannable(s, now, maxRows)))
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
            if (segment.StackBytes is not null || !Plannable(segment, now, maxRows))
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
                unreadable.Add(new UnreadableSegment(segment.Path, ex.Message));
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
        var (relativePath, bytes, shredded, bloom, format) = await WriteSegmentFileAsync(
            connection, signal, source, expiry is null ? null : $"NOT ({expiry.Sql})", expiry?.Parameters ?? [], id, writtenAt, cancellationToken);
        var output = $"read_parquet({Literal(FullPath(relativePath))})";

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
                    AddRegisterParameters(register, id, relativePath, bytes, writtenAt, shredded, bloom, format);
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
                TryDelete(FullPath(relativePath));
                if (bloom is not null)
                {
                    TryDelete(FullPath(bloom));
                }
            }
        }
    }

    /// <summary>
    /// Writes the rows of <paramref name="source"/> (a table or <c>read_parquet</c>) matching <paramref name="where"/> as a
    /// segment file: <c>&lt;folder&gt;/yyyy/MM/dd/seg-&lt;id&gt;.parquet</c>, zstd, sorted by the signal's sort key, flushed to
    /// disk before it gets its final name, with the attributes it shreds (DuckDbEventStore.Shredding.cs), then its token
    /// bloom sidecar (DuckDbEventStore.Blooms.cs). Uncataloged: the caller registers both (or deletes them), with the
    /// format written (<see cref="WriteFormat"/>). The only writer of segment files, for seals and rewrites alike.
    /// </summary>
    private async Task<(string RelativePath, long Bytes, IReadOnlyList<ShreddedProperty> Shredded, string? Bloom, int Format)> WriteSegmentFileAsync(
        DuckDBConnection connection, Signal signal, string source, string? where, IReadOnlyList<SqlParameter> parameters,
        Guid id, DateTimeOffset writtenAt, CancellationToken cancellationToken)
    {
        var relativePath = string.Create(
            CultureInfo.InvariantCulture, $"{signal.Folder}/{writtenAt:yyyy}/{writtenAt:MM}/{writtenAt:dd}/seg-{id}.parquet");
        var path = FullPath(relativePath);
        var tempPath = path + TempSuffix;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var format = WriteFormat;
        try
        {
            var shredded = await ChooseShreddedAsync(connection, signal, source, where, parameters, cancellationToken);

            // DuckDB (1.5) marks every column OPTIONAL in the Parquet schema, NOT NULL ones too, and has no option to
            // mark them REQUIRED. Readers here (DuckDB, the ClickHouse migration's typed staging table) don't depend on it.
            await using (var copy = connection.CreateCommand())
            {
                var shredColumns = ShredColumns(shredded);
                copy.CommandText =
                    $"COPY (SELECT {signal.FileColumns(format)}{shredColumns.Sql} FROM {source}{(where is null ? "" : " WHERE " + where)} ORDER BY {signal.SortKey}) " +
                    $"TO {Literal(tempPath)} (FORMAT parquet, COMPRESSION zstd)";
                foreach (var parameter in parameters)
                {
                    copy.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
                }

                foreach (var parameter in shredColumns.Parameters)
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

            File.Move(tempPath, path);
            var bytes = new FileInfo(path).Length;
            return (relativePath, bytes, shredded, await WriteBloomAsync(connection, signal, relativePath, cancellationToken), format);
        }
        catch
        {
            TryDelete(tempPath);
            TryDelete(path);
            throw;
        }
    }

    /// <summary>
    /// Catalogs the segment file whose rows <paramref name="source"/> reads (parameters: <see cref="AddRegisterParameters"/>),
    /// with its <see cref="Signal.StackBytes"/> when the signal has one.
    /// </summary>
    private static string RegisterSegmentSql(Signal signal, string source) =>
        $"""
        INSERT INTO {signal.Catalog} ({SegmentColumns}{(signal.StackBytes is null ? "" : ", stack_bytes")})
        SELECT $id, $path, min({signal.Time}), max({signal.Time}), count(*), $bytes,
               coalesce(list(DISTINCT service ORDER BY service) FILTER (WHERE service IS NOT NULL), []),
               {signal.Levels},
               $sealed_at,
               map([]::VARCHAR[], []::VARCHAR[]),
               map($shredded_paths, $shredded_types),
               $bloom,
               $format{(signal.StackBytes is null ? "" : ",\n       " + signal.StackBytes)}
        FROM {source}
        """;

    private static void AddRegisterParameters(
        DuckDBCommand command, Guid id, string relativePath, long bytes, DateTimeOffset sealedAt, IReadOnlyList<ShreddedProperty> shredded,
        string? bloom, int format)
    {
        command.Parameters.Add(new DuckDBParameter("format", format));
        command.Parameters.Add(new DuckDBParameter("shredded_paths", shredded.Select(p => p.Pointer).ToList()));
        command.Parameters.Add(new DuckDBParameter("shredded_types", shredded.Select(p => p.Type.ToString()).ToList()));
        command.Parameters.Add(new DuckDBParameter("bloom", (object?)bloom ?? DBNull.Value));
        command.Parameters.Add(new DuckDBParameter("id", id));
        command.Parameters.Add(new DuckDBParameter("path", relativePath));
        command.Parameters.Add(new DuckDBParameter("bytes", bytes));
        command.Parameters.Add(new DuckDBParameter("sealed_at", sealedAt));
    }

    /// <summary>A cataloged segment's local files: the Parquet file (unless archived) and its sidecar, if any.</summary>
    private static IEnumerable<string> SegmentFiles(SegmentInfo segment) =>
        (segment.ArchiveKey is null ? [segment.Path] : Array.Empty<string>()).Concat(segment.Bloom is null ? [] : [segment.Bloom]);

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
    /// Profile segments cataloged before the catalog recorded their stacks' sizes whose files couldn't be read for them:
    /// left as they are, and tried again on the next pass.
    /// </summary>
    public IReadOnlyList<UnreadableSegment> Unreadable { get; init; } = [];
}

/// <summary>A segment file compaction couldn't read: its path (relative to the data folder) and the error.</summary>
public sealed record UnreadableSegment(string Path, string Error);
