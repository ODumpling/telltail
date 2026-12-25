using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Core.Rollups;
using TellTail.Query.Rollups;
using TellTail.Query.Sql;

namespace TellTail.Storage.Embedded;

/// <summary>
/// Rollups (<see cref="IRollupStore"/>) in the store's database, beside the hot tables: <c>rollup_state</c> (each
/// rollup's watermark, floor and layout) and <c>rollup_rows</c> (its partial aggregates per bucket and group). A range
/// is written, and the watermark moved past it, in one transaction, as buckets expire with the floor moving past them,
/// so a rollup's rows and coverage always agree. Both are in event data snapshots (<see cref="EventSnapshots"/>), and
/// a restore marks each rollup restored (<see cref="RollupProgress.Restored"/>, column <c>restored</c>) until a
/// definition builds it again.
/// </summary>
public sealed partial class DuckDbEventStore : IRollupStore
{
    private const string RollupSchema =
        """
        CREATE TABLE IF NOT EXISTS rollup_state (
            key       UUID NOT NULL,
            signature VARCHAR NOT NULL,
            watermark TIMESTAMPTZ NOT NULL,
            floor     TIMESTAMPTZ,
            restored  TIMESTAMPTZ
        );
        ALTER TABLE rollup_state ADD COLUMN IF NOT EXISTS restored TIMESTAMPTZ;
        CREATE TABLE IF NOT EXISTS rollup_rows (
            key     UUID NOT NULL,
            bucket  TIMESTAMPTZ NOT NULL,
            texts   VARCHAR[] NOT NULL,
            numbers DOUBLE[] NOT NULL,
            vals    DOUBLE[] NOT NULL
        );
        CREATE TABLE IF NOT EXISTS restored_retention (
            filter  VARCHAR,
            before  TIMESTAMPTZ NOT NULL,
            settled TIMESTAMPTZ NOT NULL
        );
        """;

    /// <summary>The rollup tables, in event data snapshots from manifest format 2 on (<see cref="EventSnapshots"/>).</summary>
    internal static IReadOnlyList<string> SnapshotRollupTables => ["rollup_state", "rollup_rows"];

    public async Task<IReadOnlyDictionary<Guid, RollupProgress>> ListRollupsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, watermark, signature, floor, restored FROM rollup_state";
        var rollups = new Dictionary<Guid, RollupProgress>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rollups[reader.GetGuid(0)] = new RollupProgress(
                reader.GetFieldValue<DateTimeOffset>(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4));
        }

        return rollups;
    }

    public async Task AdoptRollupAsync(Guid key, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await RollupCommandAsync(connection, "UPDATE rollup_state SET restored = NULL WHERE key = $key AND restored IS NOT NULL", cancellationToken, ("key", key));
    }

    /// <inheritdoc />
    /// <remarks>Written by a snapshot restore (<see cref="RestoreSnapshotTablesAsync"/>), from its manifest, in table <c>restored_retention</c>.</remarks>
    public async Task<IReadOnlyList<RetentionReach>> ListRestoredRetentionAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT filter, before, settled FROM restored_retention ORDER BY before DESC";
        var reach = new List<RetentionReach>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            reach.Add(new RetentionReach(reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetFieldValue<DateTimeOffset>(2)));
        }

        return reach;
    }

    /// <inheritdoc />
    public async Task ClearRestoredRetentionAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await RollupCommandAsync(connection, "DELETE FROM restored_retention", cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// From the catalog and the hot table: a segment that reaches past <paramref name="after"/> but starts before it counts
    /// as starting at <paramref name="after"/>, so the answer may be earlier than the first event, never later.
    /// </remarks>
    public async Task<DateTimeOffset?> FirstEventAsync(DateTimeOffset? after, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = after is null
            ? $"SELECT least((SELECT min(min_ts) FROM {EventSignal.Catalog}), (SELECT min(timestamp) FROM events))"
            : $"SELECT least((SELECT min(greatest(min_ts, $after)) FROM {EventSignal.Catalog} WHERE max_ts >= $after), "
                + "(SELECT min(timestamp) FROM events WHERE timestamp >= $after))";
        if (after is { } a)
        {
            command.Parameters.Add(new DuckDBParameter("after", a));
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0) ? reader.GetFieldValue<DateTimeOffset>(0) : null;
    }

    public Task StartRollupAsync(
        Guid key, string signature, DateTimeOffset watermark, DateTimeOffset? floor = null, CancellationToken cancellationToken = default) =>
        UnderRollupLockAsync(async () =>
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await RollupCommandAsync(connection, "DELETE FROM rollup_rows WHERE key = $key", cancellationToken, ("key", key));
            await RollupCommandAsync(connection, "DELETE FROM rollup_state WHERE key = $key", cancellationToken, ("key", key));
            var files = await DropRollupSegmentsAsync(connection, key, before: null, cancellationToken);
            await RollupCommandAsync(
                connection,
                "INSERT INTO rollup_state (key, signature, watermark, floor) VALUES ($key, $signature, $watermark, $floor)",
                cancellationToken, ("key", key), ("signature", signature), ("watermark", watermark), ("floor", floor));
            await transaction.CommitAsync(cancellationToken);
            _reaper.Retire(files);
        }, cancellationToken);

    // Runs `change` holding the rollup lock (see DuckDbEventStore.RollupSegments.cs).
    private async Task UnderRollupLockAsync(Func<Task> change, CancellationToken cancellationToken)
    {
        await _rollupLock.WaitAsync(cancellationToken);
        try
        {
            await change();
        }
        finally
        {
            _rollupLock.Release();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads the events in one snapshot (as <see cref="AggregateAsync"/>), and replaces the range's rows (and moves the
    /// watermark) in the same transaction. Refused (nothing written) when the rollup isn't there any more, when
    /// <see cref="RollupWrite.Advance"/> finds the watermark elsewhere than <see cref="RollupWrite.From"/>, or when a range
    /// written again reaches past the watermark.
    /// <para>
    /// Downloads are bounded by the archive cache, not by <c>MaxQueryBytes</c> (a maintenance lease, as retention's): a
    /// range whose archived segments are more than the cache holds reads them a cacheful at a time (each released before
    /// the next is downloaded, each downloaded once), and adds up their partial aggregates once all are read.
    /// </para>
    /// <para>
    /// Files of the rollup the range overlaps (its sealed buckets, <see cref="SealRollupsAsync(DateTimeOffset, CancellationToken)"/>)
    /// are unsealed first in the same transaction: their rows back in the hot table, then replaced there as any others.
    /// </para>
    /// </remarks>
    public Task WriteRollupAsync(RollupWrite write, CancellationToken cancellationToken = default) =>
        UnderRollupLockAsync(() => RetryScanRaceAsync(() => WriteRollupOnceAsync(write, cancellationToken), cancellationToken), cancellationToken);

    private async Task WriteRollupOnceAsync(RollupWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        using var lease = EnterMaintenance();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var segments = await ListSegmentsToSearchAsync(connection, new EventSearch { From = write.From, To = write.To }, cancellationToken);
        if (await BloomCheckAsync(connection, write.Shape.Where, cancellationToken) is { } mayMatch)
        {
            segments = [.. segments.Where(s => mayMatch(s.Path))];
        }

        // The segments archived as listed: the parts are sized by them, and those archived since are read from their local
        // files (kept while this write runs), so a later part never downloads more than it was sized for.
        var archived = segments.Where(s => _archived.ContainsKey(s.Path)).Select(s => s.Path).ToHashSet(StringComparer.Ordinal);
        var budget = _archiveCache?.Capacity ?? long.MaxValue;
        var archivedBytes = segments.Sum(s => archived.Contains(s.Path) ? _archived.GetValueOrDefault(s.Path)?.Bytes ?? 0 : 0);
        var progress = await RollupStateAsync(connection, write.Key, cancellationToken)
            ?? throw new InvalidOperationException($"Rollup {write.Key} isn't in the store (deleted meanwhile).");
        if (progress.Signature != write.Shape.Signature || (write.Advance ? progress.Watermark != write.From : write.To > progress.Watermark))
        {
            throw new InvalidOperationException(
                $"Rollup {write.Key} reaches {progress.Watermark:O} (or has another layout): can't write {write.From:O} to {write.To:O} (advance: {write.Advance}).");
        }

        // Sealed buckets of the range back in the hot table, replaced there below with the rest.
        var unsealed = await UnsealRollupAsync(connection, write.Key, write.From, write.To, progress.Floor, cancellationToken);

        List<List<SegmentFile>> parts = archivedBytes > budget ? [.. SegmentBatches(segments, archived, budget)] : [segments];
        var partial = parts.Count > 1;
        if (partial)
        {
            await RollupCommandAsync(
                connection, "CREATE OR REPLACE TEMP TABLE rollup_part (bucket TIMESTAMPTZ, texts VARCHAR[], numbers DOUBLE[], vals DOUBLE[])", cancellationToken);
        }
        else
        {
            await DeleteRollupRowsAsync(connection, write, cancellationToken);
        }

        var read = AttributesRead(columns => SqlTranslator.TranslateRollupStates(write.Shape, DuckDbDialect.Instance, new RollupEvents("events", [], columns)));
        for (var i = 0; i < parts.Count; i++)
        {
            // Each part's downloads held only while it is read (the whole write's lease keeps the segment files).
            using var partLease = partial ? EnterMaintenance() : null;
            var fetched = await FetchAsync(parts[i], cancellationToken, archived);
            var source = new QuerySource(read, fetched);
            var (relation, relationParameters) = source.Relation(this, hot: i == 0, fetched);
            var states = SqlTranslator.TranslateRollupStates(
                write.Shape, DuckDbDialect.Instance,
                new RollupEvents(relation, ["timestamp >= $w_from", "timestamp < $w_to"], source.IsEmpty ? null : source.Column));
            await using var insert = connection.CreateCommand();
            var columns = $"bucket, CAST({write.Shape.TextList} AS VARCHAR[]), CAST({write.Shape.NumberList} AS DOUBLE[]), CAST({write.Shape.StateList} AS DOUBLE[])";
            insert.CommandText = partial
                ? $"INSERT INTO rollup_part SELECT {columns} FROM ({states.Sql}) AS s"
                : $"INSERT INTO rollup_rows (key, bucket, texts, numbers, vals) SELECT $key, {columns} FROM ({states.Sql}) AS s";
            if (!partial)
            {
                insert.Parameters.Add(new DuckDBParameter("key", write.Key));
            }

            insert.Parameters.Add(new DuckDBParameter("w_from", write.From));
            insert.Parameters.Add(new DuckDBParameter("w_to", write.To));
            foreach (var parameter in states.Parameters)
            {
                insert.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
            }

            foreach (var parameter in relationParameters)
            {
                insert.Parameters.Add(parameter);
            }

            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        if (partial)
        {
            // The parts' states added up per group: counts and sums summed, minimums and maximums of theirs.
            var merged = string.Join(", ", write.Shape.States.Select((state, i) => state.Kind switch
            {
                RollupStateKind.Min => $"min(vals[{i + 1}])",
                RollupStateKind.Max => $"max(vals[{i + 1}])",
                _ => $"sum(vals[{i + 1}])",
            }));
            await DeleteRollupRowsAsync(connection, write, cancellationToken);
            await RollupCommandAsync(
                connection,
                $"INSERT INTO rollup_rows (key, bucket, texts, numbers, vals) SELECT $key, bucket, texts, numbers, CAST([{merged}] AS DOUBLE[]) "
                + "FROM rollup_part GROUP BY bucket, texts, numbers",
                cancellationToken, ("key", write.Key));
            await RollupCommandAsync(connection, "DROP TABLE rollup_part", cancellationToken);
        }

        if (write.Advance)
        {
            await RollupCommandAsync(
                connection, "UPDATE rollup_state SET watermark = $w_to WHERE key = $key", cancellationToken, ("key", write.Key), ("w_to", write.To));
        }

        await transaction.CommitAsync(cancellationToken);
        RetireUnsealed(unsealed);
    }

    private static Task DeleteRollupRowsAsync(DuckDBConnection connection, RollupWrite write, CancellationToken cancellationToken) =>
        RollupCommandAsync(
            connection, "DELETE FROM rollup_rows WHERE key = $key AND bucket >= $w_from AND bucket < $w_to", cancellationToken,
            ("key", write.Key), ("w_from", write.From), ("w_to", write.To));

    // Segments in order, in batches of at most budget archived bytes (local ones count nothing); one bigger goes alone.
    private IEnumerable<List<SegmentFile>> SegmentBatches(List<SegmentFile> segments, IReadOnlySet<string> archived, long budget)
    {
        var batch = new List<SegmentFile>();
        long bytes = 0;
        foreach (var segment in segments)
        {
            var size = archived.Contains(segment.Path) ? _archived.GetValueOrDefault(segment.Path)?.Bytes ?? 0 : 0;
            if (batch.Count > 0 && bytes + size > budget)
            {
                yield return batch;
                (batch, bytes) = ([], 0);
            }

            batch.Add(segment);
            bytes += size;
        }

        if (batch.Count > 0)
        {
            yield return batch;
        }
    }

    public async Task AdvanceRollupAsync(Guid key, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await RollupWatermarkAsync(connection, key, cancellationToken) != from)
        {
            throw new InvalidOperationException($"Rollup {key} doesn't reach {from:O} (deleted or moved meanwhile).");
        }

        await RollupCommandAsync(connection, "UPDATE rollup_state SET watermark = $to WHERE key = $key", cancellationToken, ("key", key), ("to", to));
        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Its sealed files too (deleted once no read is still at them).</remarks>
    public Task DeleteRollupAsync(Guid key, CancellationToken cancellationToken = default) =>
        UnderRollupLockAsync(async () =>
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await RollupCommandAsync(connection, "DELETE FROM rollup_state WHERE key = $key", cancellationToken, ("key", key));
            await RollupCommandAsync(connection, "DELETE FROM rollup_rows WHERE key = $key", cancellationToken, ("key", key));
            var files = await DropRollupSegmentsAsync(connection, key, before: null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            _reaper.Retire(files);
        }, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Sealed files wholly before <paramref name="before"/> go too; one that straddles it stays whole (its rows before the
    /// floor are never read: reads start at the floor).
    /// </remarks>
    public Task ExpireRollupAsync(Guid key, DateTimeOffset before, CancellationToken cancellationToken = default) =>
        UnderRollupLockAsync(async () =>
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await RollupCommandAsync(
                connection, "UPDATE rollup_state SET floor = greatest(coalesce(floor, $before), $before) WHERE key = $key", cancellationToken,
                ("key", key), ("before", before));
            await RollupCommandAsync(connection, "DELETE FROM rollup_rows WHERE key = $key AND bucket < $before", cancellationToken, ("key", key), ("before", before));
            var files = await DropRollupSegmentsAsync(connection, key, before, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            _reaper.Retire(files);
        }, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// The rows, the hot table and the segments the events' ranges overlap are read in one snapshot, as
    /// <see cref="AggregateAsync"/> reads them, after checking in it that the rollup still covers the rows read (not
    /// deleted, expired or rebuilt since the caller looked): refused (<see cref="InvalidOperationException"/>) if not.
    /// </remarks>
    public Task<AggregateResult> AggregateRollupAsync(RollupAggregation aggregation, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => AggregateRollupOnceAsync(aggregation, cancellationToken), cancellationToken);

    private async Task<AggregateResult> AggregateRollupOnceAsync(RollupAggregation aggregation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aggregation);
        var query = aggregation.Events.Query;
        var shape = aggregation.Match.Shape;
        var now = aggregation.Events.Now ?? DateTimeOffset.UtcNow;
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await RollupStateAsync(connection, aggregation.Key, cancellationToken) is not { } state || !state.Covers(shape.Signature, aggregation.RowsFrom, aggregation.RowsTo))
        {
            throw new InvalidOperationException($"Rollup {aggregation.Key} no longer covers {aggregation.RowsFrom:O} to {aggregation.RowsTo:O}.");
        }

        await using var command = connection.CreateCommand();

        // The hot rows and the sealed files the rows' range overlaps, listed in this snapshot (the lease keeps them).
        var files = await RollupSegmentsAsync(connection, aggregation.Key, aggregation.RowsFrom, aggregation.RowsTo, cancellationToken);
        var stored = RollupStoredRows(
            shape, "r_key", [.. files.Select(f => FullPath(f.Path))], (aggregation.RowsFrom is null ? "" : "bucket >= $r_from AND ") + "bucket < $r_to");
        command.Parameters.Add(new DuckDBParameter("r_key", aggregation.Key));
        if (aggregation.RowsFrom is { } rowsFrom)
        {
            command.Parameters.Add(new DuckDBParameter("r_from", rowsFrom));
        }

        command.Parameters.Add(new DuckDBParameter("r_to", aggregation.RowsTo));

        // The events in the range's ends the rows don't cover (an open end reads on to the last event).
        var (before, after) = aggregation.EventRanges;
        var windows = new List<TimeWindow>(2);
        var conditions = new List<string>(2);
        if (before is { } b)
        {
            windows.Add(b);
            conditions.Add("(timestamp >= $e_before_from AND timestamp < $e_before_to)");
            command.Parameters.Add(new DuckDBParameter("e_before_from", b.From));
            command.Parameters.Add(new DuckDBParameter("e_before_to", b.To));
        }

        if (after is { } a)
        {
            windows.Add(new TimeWindow(a.From, a.To ?? DateTimeOffset.MaxValue));
            conditions.Add(a.To is null ? "timestamp >= $e_after_from" : "(timestamp >= $e_after_from AND timestamp < $e_after_to)");
            command.Parameters.Add(new DuckDBParameter("e_after_from", a.From));
            if (a.To is { } to)
            {
                command.Parameters.Add(new DuckDBParameter("e_after_to", to));
            }
        }

        RollupEvents? events = null;
        if (windows.Count > 0)
        {
            var segments = await ListSegmentsToSearchAsync(connection, new EventSearch(), cancellationToken, ranges: windows);
            if (await BloomCheckAsync(connection, query.EventCondition, cancellationToken) is { } mayMatch)
            {
                segments = [.. segments.Where(s => mayMatch(s.Path))];
            }

            segments = await FetchAsync(segments, cancellationToken);
            var read = AttributesRead(columns => SqlTranslator.TranslateRollupStates(shape, DuckDbDialect.Instance, new RollupEvents("events", [], columns)));
            var source = new QuerySource(read, segments);
            var (relation, relationParameters) = source.Relation(this, hot: true, segments);
            foreach (var parameter in relationParameters)
            {
                command.Parameters.Add(parameter);
            }

            events = new RollupEvents(relation, [conditions.Count == 1 ? conditions[0] : $"({string.Join(" OR ", conditions)})"], source.IsEmpty ? null : source.Column);
        }

        var statement = SqlTranslator.TranslateRollupAggregate(query, aggregation.Match, DuckDbDialect.Instance, stored, events, "$limit", now: now);
        command.CommandText = statement.Sql;
        command.Parameters.Add(new DuckDBParameter("limit", aggregation.Events.RowsToRead));
        foreach (var parameter in statement.Parameters)
        {
            command.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
        }

        return await ReadAggregateAsync(command, query.Columns, aggregation.Events.Limit, cancellationToken);
    }

    /// <summary>
    /// For an event migration to ClickHouse (<c>ClickHouseMigration</c>): every rollup's progress, rows and their
    /// fingerprint (<see cref="RollupExport"/>), read in one transaction.
    /// </summary>
    internal Task<IReadOnlyDictionary<Guid, RollupExport>> ListRollupExportsAsync(CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => ListRollupExportsOnceAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyDictionary<Guid, RollupExport>> ListRollupExportsOnceAsync(CancellationToken cancellationToken)
    {
        // Entered before the catalog is read: the sealed files listed stay while this reads them.
        using var lease = _reaper.Enter();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var prints = await RowPrintsAsync(connection, await RollupSegmentsAsync(connection, key: null, from: null, to: null, cancellationToken), cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT s.key, s.watermark, s.signature, s.floor, s.restored, r.rows, r.print FROM rollup_state s LEFT JOIN ({prints}) r ON r.key = s.key";
        var rollups = new Dictionary<Guid, RollupExport>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rollups[reader.GetGuid(0)] = new RollupExport(
                ProgressOf(reader, 1), reader.IsDBNull(5) ? 0 : reader.GetInt64(5), reader.IsDBNull(6) ? "0" : reader.GetString(6));
        }

        return rollups;
    }

    /// <summary>
    /// For an event migration to ClickHouse (<c>ClickHouseMigration</c>): writes rollup <paramref name="key"/>'s rows to
    /// the Parquet file <paramref name="file"/> (columns <c>bucket</c>, <c>texts</c>, <c>numbers</c>, <c>vals</c>) and
    /// returns its progress, rows and their fingerprint as written, all in one transaction; null when it isn't here.
    /// </summary>
    internal Task<RollupExport?> ExportRollupAsync(Guid key, string file, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => ExportRollupOnceAsync(key, file, cancellationToken), cancellationToken);

    private async Task<RollupExport?> ExportRollupOnceAsync(Guid key, string file, CancellationToken cancellationToken)
    {
        // Entered before the catalog is read: the sealed files listed stay while this reads them.
        using var lease = _reaper.Enter();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await RollupStateAsync(connection, key, cancellationToken) is not { } progress)
        {
            return null;
        }

        // Literals for the key and floor (COPY takes no parameters): a GUID's text and a timestamp's are safe.
        var files = await RollupSegmentsAsync(connection, key, from: null, to: null, cancellationToken);
        await RollupCommandAsync(
            connection,
            $"COPY (SELECT bucket, texts, numbers, vals FROM ({await KeyedStoredRowsAsync(connection, files, key, cancellationToken)}) WHERE {FloorCondition(progress.Floor)}) "
            + $"TO {Literal(file)} (FORMAT parquet, COMPRESSION zstd)",
            cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT rows, print FROM ({await RowPrintsAsync(connection, files, cancellationToken)}) WHERE key = $key";
        command.Parameters.Add(new DuckDBParameter("key", key));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new RollupExport(progress, reader.GetInt64(0), reader.GetString(1))
            : new RollupExport(progress, 0, "0");
    }

    // Each rollup's rows (hot and in `files`, from its floor) and their fingerprint: the sum of DuckDB's hash of each row
    // (as this DuckDB version hashes: a fingerprint another version made may differ for the same rows, which only copies
    // them again). The same rows hot or sealed give the same fingerprint.
    private async Task<string> RowPrintsAsync(DuckDBConnection connection, IReadOnlyList<RollupSegment> files, CancellationToken cancellationToken) =>
        "SELECT r.key, count(*) AS rows, CAST(sum(hash(r.bucket, r.texts, r.numbers, r.vals)) AS VARCHAR) AS print "
        + $"FROM ({await KeyedStoredRowsAsync(connection, files, key: null, cancellationToken)}) r JOIN rollup_state s ON s.key = r.key "
        + "WHERE s.floor IS NULL OR r.bucket >= s.floor GROUP BY r.key";

    // Every stored row (of `key`, or all) with its key, its items as lists: the hot ones and those in `files`.
    private async Task<string> KeyedStoredRowsAsync(DuckDBConnection connection, IReadOnlyList<RollupSegment> files, Guid? key, CancellationToken cancellationToken)
    {
        var parts = new List<string> { "SELECT key, bucket, texts, numbers, vals FROM rollup_rows" + (key is { } k ? $" WHERE key = {UuidLiteral(k)}" : "") };
        foreach (var group in files.GroupBy(f => f.Key))
        {
            var layout = await RollupFileLayoutAsync(connection, group.First(), cancellationToken);
            parts.Add($"SELECT {UuidLiteral(group.Key)} AS key, {layout.Lists} FROM read_parquet([{string.Join(", ", group.Select(f => Literal(FullPath(f.Path))))}])");
        }

        return string.Join(" UNION ALL ", parts);
    }

    private static string FloorCondition(DateTimeOffset? floor) => floor is { } f ? $"bucket >= {TimestampLiteral(f)}" : "true";

    private static RollupProgress ProgressOf(System.Data.Common.DbDataReader reader, int first) => new(
        reader.GetFieldValue<DateTimeOffset>(first),
        reader.GetString(first + 1),
        reader.IsDBNull(first + 2) ? null : reader.GetFieldValue<DateTimeOffset>(first + 2),
        reader.IsDBNull(first + 3) ? null : reader.GetFieldValue<DateTimeOffset>(first + 3));

    private static async Task<DateTimeOffset?> RollupWatermarkAsync(DuckDBConnection connection, Guid key, CancellationToken cancellationToken) =>
        (await RollupStateAsync(connection, key, cancellationToken))?.Watermark;

    private static async Task<RollupProgress?> RollupStateAsync(DuckDBConnection connection, Guid key, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT watermark, signature, floor, restored FROM rollup_state WHERE key = $key";
        command.Parameters.Add(new DuckDBParameter("key", key));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new RollupProgress(
                reader.GetFieldValue<DateTimeOffset>(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3))
            : null;
    }

    private static async Task RollupCommandAsync(
        DuckDBConnection connection, string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.Add(new DuckDBParameter(name, value));
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>
/// A rollup as an event migration to ClickHouse copies it (<see cref="DuckDbEventStore.ExportRollupAsync"/>): its
/// progress, its rows, and their fingerprint (<paramref name="Print"/>: the sum of DuckDB's hash of each row), which a
/// later run compares to tell whether the rollup changed since its copy.
/// </summary>
internal sealed record RollupExport(RollupProgress Progress, long Rows, string Print);
