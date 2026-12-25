using System.Globalization;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Events;
using TellTail.Core.Rollups;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

/// <summary>
/// Rollups (<see cref="IRollupStore"/>) in <c>rollup_rows</c>, <c>rollup_state</c> and <c>rollup_floors</c>
/// (<see cref="ClickHouseSchema"/>, steps 9 to 11). Rows and state are ReplacingMergeTree tables read with <c>FINAL</c>,
/// each write versioned by the ClickHouse server's clock as it starts (above every earlier version of its rows): a range
/// written again replaces its rows (by the group's keys) and then deletes the ones that were there before, and a
/// rollup's state is its latest row. A write from a read of the events started later wins, whichever node made it and
/// whatever its clock says (a leader that lost the lead finishing a write doesn't replace its successor's). Its floor
/// is the highest of its <c>rollup_floors</c> rows, which only ever move it up. A range is written before the watermark
/// moves past it, and the floor moves before buckets expire; a read checks the state before and after reading, so it
/// never takes a range as covered that isn't there. Each start is a build of its own, which its state names: rows and
/// floors are written, read and deleted for one build, so a writer still at an earlier one changes nothing read. An
/// event migration from the embedded store brings its rollups as builds of their own (<see cref="ImportRollupAsync"/>),
/// each with its restored mark (<see cref="RollupProgress.Restored"/>, step 12) if it had one.
/// </summary>
public sealed partial class ClickHouseEventStore : IRollupStore
{
    public async Task<IReadOnlyDictionary<Guid, RollupProgress>> ListRollupsAsync(CancellationToken cancellationToken = default) =>
        (await RollupStatesAsync(null, cancellationToken)).ToDictionary(s => s.Key, s => s.Value.Progress);

    public async Task<DateTimeOffset?> FirstEventAsync(DateTimeOffset? after, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(after, null, parameters, "timestamp");
        var sql = "SELECT minOrNull(timestamp) FROM events" + (conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : "");
        return await ReadAsync(sql, parameters, async reader =>
            await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0) ? Utc(reader.GetValue(0)) : (DateTimeOffset?)null, cancellationToken);
    }

    public async Task StartRollupAsync(
        Guid key, string signature, DateTimeOffset watermark, DateTimeOffset? floor = null, CancellationToken cancellationToken = default)
    {
        // A build of its own: nothing reads it until its state goes in (after its floor), which at once stops every read
        // and write of the build before; that one's rows go last (cut short before then, they stay unread until the
        // rollup is deleted).
        var previous = await RollupStateAsync(key, cancellationToken);
        var build = Guid.NewGuid();
        if (floor is { } f)
        {
            await AddFloorAsync(key, build, f, cancellationToken);
        }

        await SetStateAsync(key, build, new RollupProgress(watermark, signature), previous?.Version, cancellationToken);
        if ((await RollupStateAsync(key, cancellationToken))?.Build != build)
        {
            throw new InvalidOperationException($"Rollup {key} was started or moved by another node meanwhile.");
        }

        if (previous is { } replaced)
        {
            var parameters = new ClickHouseParameterCollection();
            parameters.AddParameter("r_key", key);
            parameters.AddParameter("r_build", replaced.Build);
            await WriteAsync("DELETE FROM rollup_rows WHERE key = {r_key:UUID} AND build = {r_build:UUID}", parameters, cancellationToken);
            await WriteAsync("DELETE FROM rollup_floors WHERE key = {r_key:UUID} AND build = {r_build:UUID}", parameters, cancellationToken);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// One <c>INSERT ... SELECT</c> from the events, at a version above the range's earlier rows: they replace those of
    /// the same groups at once (FINAL), and the earlier rows left (groups the range no longer has) are deleted next. With
    /// <see cref="RollupWrite.Advance"/>, the watermark moves once they are in. Refused when the rollup isn't there or has another layout, when
    /// <c>Advance</c> finds its watermark elsewhere than <see cref="RollupWrite.From"/>, or when a range written again
    /// reaches past it or the rollup was started again while it was written.
    /// </remarks>
    public async Task WriteRollupAsync(RollupWrite write, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var (progress, build, stateVersion) = await RollupStateAsync(write.Key, cancellationToken)
            ?? throw new InvalidOperationException($"Rollup {write.Key} isn't in the store (deleted meanwhile).");
        if (progress.Signature != write.Shape.Signature || (write.Advance ? progress.Watermark != write.From : write.To > progress.Watermark))
        {
            throw new InvalidOperationException(
                $"Rollup {write.Key} reaches {progress.Watermark:O} (or has another layout): can't write {write.From:O} to {write.To:O} (advance: {write.Advance}).");
        }

        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(write.From, write.To, parameters, "timestamp");
        var states = SqlTranslator.TranslateRollupStates(write.Shape, ClickHouseDialect.Instance, new RollupEvents("events", conditions));
        AddParameters(parameters, states.Parameters);
        parameters.AddParameter("r_key", write.Key);
        parameters.AddParameter("r_build", build);
        var range = new ClickHouseParameterCollection();
        range.AddParameter("r_key", write.Key);
        range.AddParameter("r_build", build);
        range.AddParameter("r_from", Microseconds(write.From));
        range.AddParameter("r_to", Microseconds(write.To));
        const string InRange = "key = {r_key:UUID} AND build = {r_build:UUID} AND bucket >= {r_from:DateTime64(9, 'UTC')} AND bucket < {r_to:DateTime64(9, 'UTC')}";
        var earlier = await ReadAsync($"SELECT max(version) FROM rollup_rows WHERE {InRange}", range, async reader =>
            await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0) ? Convert.ToUInt64(reader.GetValue(0), CultureInfo.InvariantCulture) : 0UL, cancellationToken);
        parameters.AddParameter("r_after", earlier);
        var sql =
            "INSERT INTO rollup_rows (key, build, bucket, texts, numbers, vals, version) "
            + $"SELECT {{r_key:UUID}}, {{r_build:UUID}}, bucket, CAST({write.Shape.TextList} AS Array(Nullable(String))), "
            + $"CAST({write.Shape.NumberList} AS Array(Nullable(Float64))), CAST({write.Shape.StateList} AS Array(Nullable(Float64))), {VersionAfter} "
            + $"FROM ({states.Sql})";
        await WriteAsync(sql, parameters, cancellationToken);
        if (earlier > 0)
        {
            // The rows there before this write (a concurrent later one's, from a later read, stay).
            range.AddParameter("r_after", earlier);
            await WriteAsync($"DELETE FROM rollup_rows WHERE {InRange} AND version <= {{r_after:UInt64}}", range, cancellationToken);
        }

        if (write.Advance)
        {
            await SetStateAsync(write.Key, build, progress with { Watermark = write.To }, stateVersion, cancellationToken);
        }
        else if ((await RollupStateAsync(write.Key, cancellationToken))?.Build != build)
        {
            // Into a build no longer read: the late events it was for are still to be counted.
            throw new InvalidOperationException($"Rollup {write.Key} was started again or deleted while {write.From:O} to {write.To:O} was written.");
        }
    }

    public async Task AdvanceRollupAsync(Guid key, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        if (await RollupStateAsync(key, cancellationToken) is not ({ } progress, var build, var version) || progress.Watermark != from)
        {
            throw new InvalidOperationException($"Rollup {key} doesn't reach {from:O} (deleted or moved meanwhile).");
        }

        await SetStateAsync(key, build, progress with { Watermark = to }, version, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ClickHouse has no event data snapshots (its own backups restore the tables as they were): a rollup here is marked
    /// restored only when an event migration brought it so from the embedded store (<see cref="ImportRollupAsync"/>).
    /// </remarks>
    public async Task AdoptRollupAsync(Guid key, CancellationToken cancellationToken = default)
    {
        if (await RollupStateAsync(key, cancellationToken) is ({ Restored: not null } progress, var build, var version))
        {
            await SetStateAsync(key, build, progress with { Restored = null }, version, cancellationToken);
        }
    }

    /// <inheritdoc />
    /// <remarks>None: event data snapshots are the embedded store's (an event migration takes them in first).</remarks>
    public Task<IReadOnlyList<RetentionReach>> ListRestoredRetentionAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RetentionReach>>([]);

    /// <inheritdoc />
    public Task ClearRestoredRetentionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>
    /// For an event migration from the embedded store (<c>ClickHouseMigration</c>): a rollup's build, how far it reaches
    /// and its rows there (every version, not only the latest: an import writes each row once); null when it isn't here.
    /// </summary>
    internal async Task<(Guid Build, RollupProgress Progress, long Rows)?> RollupCopyAsync(Guid key, CancellationToken cancellationToken = default)
    {
        if (await RollupStateAsync(key, cancellationToken) is not ({ } progress, var build, _))
        {
            return null;
        }

        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", key);
        parameters.AddParameter("r_build", build);
        var rows = await ReadAsync("SELECT count() FROM rollup_rows WHERE key = {r_key:UUID} AND build = {r_build:UUID}", parameters, async reader =>
            await reader.ReadAsync(cancellationToken) ? Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture) : 0L, cancellationToken);
        return (build, progress, rows);
    }

    /// <summary>
    /// For an event migration from the embedded store (<c>ClickHouseMigration</c>), while nothing else writes the rollup
    /// tables: deletes the rows and floors of every build no state names (an import that failed or was cut off before its
    /// state went in, or that landed after it was stopped), which nothing would ever read or delete otherwise. Read first,
    /// then deleted by key and build (<see cref="UnreadBuildsPerDelete"/> to a statement): a mutation with a subquery is
    /// refused as nondeterministic on a replicated table (#384), which an operator or a cloud service may make these.
    /// Never the builds in <paramref name="named"/> (the ones the migration imported and recorded): with more than one
    /// replica, the one that answers the read may not have a state row just written yet, and the delete goes to them all.
    /// </summary>
    internal async Task DeleteUnreadBuildsAsync(IReadOnlySet<Guid> named, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(named);
        foreach (var table in (string[])["rollup_rows", "rollup_floors"])
        {
            var unread = await ReadAsync(
                $"SELECT DISTINCT key, build FROM {table} WHERE (key, build) NOT IN (SELECT key, build FROM rollup_state FINAL)",
                new ClickHouseParameterCollection(),
                async reader =>
                {
                    var builds = new List<(Guid Key, Guid Build)>();
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        if (!named.Contains(reader.GetGuid(1)))
                        {
                            builds.Add((reader.GetGuid(0), reader.GetGuid(1)));
                        }
                    }

                    return builds;
                },
                cancellationToken);
            foreach (var chunk in unread.Chunk(UnreadBuildsPerDelete))
            {
                var parameters = new ClickHouseParameterCollection();
                var builds = new List<string>(chunk.Length);
                for (var i = 0; i < chunk.Length; i++)
                {
                    parameters.AddParameter($"r_key{i}", chunk[i].Key);
                    parameters.AddParameter($"r_build{i}", chunk[i].Build);
                    builds.Add($"(key = {{r_key{i}:UUID}} AND build = {{r_build{i}:UUID}})");
                }

                await WriteAsync($"DELETE FROM {table} WHERE {string.Join(" OR ", builds)}", parameters, cancellationToken);
            }
        }
    }

    // Builds DeleteUnreadBuildsAsync deletes in one statement: two parameters each, well within the fields a request
    // takes (ParameterBudget) and a few kilobytes of them, whatever a proxy in front allows a request. There are seldom
    // any: one per rollup an earlier cutover's import was cut off for.
    internal const int UnreadBuildsPerDelete = 25;

    /// <summary>
    /// For an event migration from the embedded store (<c>ClickHouseMigration</c>): replaces rollup
    /// <paramref name="key"/> with the rows in the Parquet file <paramref name="file"/> (columns <c>bucket</c>,
    /// <c>texts</c>, <c>numbers</c>, <c>vals</c>, as the embedded store keeps them; <paramref name="rows"/> of them) and
    /// <paramref name="progress"/> (watermark, layout, floor and restored mark), as a build of its own: its rows and
    /// floor go in first, checked by count, then its state, which at once replaces whatever the key held; the rows and
    /// floors of every other build of the key go last. Its statements run under query ids starting with
    /// <paramref name="queryId"/>, so a later run can end them. Refused when another state was written meanwhile.
    /// </summary>
    /// <returns>The build.</returns>
    internal async Task<Guid> ImportRollupAsync(
        Guid key, RollupProgress progress, string file, long rows, string queryId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var previous = await RollupStateAsync(key, cancellationToken);
        var build = Guid.NewGuid();
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", key);
        parameters.AddParameter("r_build", build);
        if (rows > 0)
        {
            // GUIDs as text are safe literals (a stream's statement takes no parameters).
            const string Structure = "bucket DateTime64(6, 'UTC'), texts Array(Nullable(String)), numbers Array(Nullable(Float64)), vals Array(Nullable(Float64))";
            var insert =
                "INSERT INTO rollup_rows (key, build, bucket, texts, numbers, vals, version) "
                + $"SELECT toUUID('{key:D}'), toUUID('{build:D}'), bucket, texts, numbers, vals, {VersionNow} "
                + $"FROM input('{Structure.Replace("'", "''", StringComparison.Ordinal)}') FORMAT Parquet";
            await using var stream = File.OpenRead(file);
            await PostAsync(insert, stream, queryId + "load", cancellationToken);
        }

        var inserted = await ReadAsync("SELECT count() FROM rollup_rows WHERE key = {r_key:UUID} AND build = {r_build:UUID}", parameters, async reader =>
            await reader.ReadAsync(cancellationToken) ? Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture) : 0L, cancellationToken);
        if (inserted != rows)
        {
            throw new InvalidOperationException($"Rollup {key} has {rows} rows but ClickHouse read {inserted}.");
        }

        if (progress.Floor is { } floor)
        {
            await AddFloorAsync(key, build, floor, cancellationToken);
        }

        await SetStateAsync(key, build, progress, previous?.Version, cancellationToken);
        if ((await RollupStateAsync(key, cancellationToken))?.Build != build)
        {
            throw new InvalidOperationException($"Rollup {key} was started or moved by another writer meanwhile.");
        }

        await WriteAsync("DELETE FROM rollup_rows WHERE key = {r_key:UUID} AND build != {r_build:UUID}", parameters, cancellationToken);
        await WriteAsync("DELETE FROM rollup_floors WHERE key = {r_key:UUID} AND build != {r_build:UUID}", parameters, cancellationToken);
        return build;
    }

    public async Task DeleteRollupAsync(Guid key, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", key);

        // The rows first: until the watermark goes too, the key is still listed (an orphan's deleted again next pass), so
        // a failure between leaves no rows behind for good. Nothing reads a key being deleted: no definition has it, or
        // (started again) its layout changed.
        await WriteAsync("DELETE FROM rollup_rows WHERE key = {r_key:UUID}", parameters, cancellationToken);
        await WriteAsync("DELETE FROM rollup_floors WHERE key = {r_key:UUID}", parameters, cancellationToken);
        await WriteAsync("DELETE FROM rollup_state WHERE key = {r_key:UUID}", parameters, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Each rollup's rows of its current build (as stored: a range written again counts twice until a merge drops the
    /// rows it replaced), and the table's bytes on disk (as the server that answers has it, <c>system.tables</c>) shared out by rows.
    /// </remarks>
    public async Task<IReadOnlyDictionary<Guid, RollupSize>> RollupSizesAsync(CancellationToken cancellationToken = default)
    {
        var rows = await ReadAsync(
            "SELECT key, count() FROM rollup_rows WHERE (key, build) IN (SELECT key, build FROM rollup_state FINAL) GROUP BY key",
            new ClickHouseParameterCollection(),
            async reader =>
            {
                var counts = new Dictionary<Guid, long>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    counts[reader.GetGuid(0)] = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
                }

                return counts;
            },
            cancellationToken);
        var (tableRows, tableBytes) = await ReadAsync(
            "SELECT total_rows, total_bytes FROM system.tables WHERE database = currentDatabase() AND name = 'rollup_rows'",
            new ClickHouseParameterCollection(),
            async reader => await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0)
                ? (Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture))
                : (0L, 0L),
            cancellationToken);
        var perRow = tableRows > 0 ? (double)tableBytes / tableRows : 0;
        var states = await RollupStatesAsync(null, cancellationToken);
        return states.Keys.ToDictionary(key => key, key =>
        {
            var count = rows.GetValueOrDefault(key);
            return new RollupSize(count, (long)Math.Round(count * perRow));
        });
    }

    public async Task ExpireRollupAsync(Guid key, DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        // The floor first (a row of its own: the highest wins, so no other write moves it back), then the rows: a read
        // never takes the buckets being deleted as covered.
        if (await RollupStateAsync(key, cancellationToken) is not ({ } progress, var build, _))
        {
            return;
        }

        if (progress.Floor is not { } floor || floor < before)
        {
            await AddFloorAsync(key, build, before, cancellationToken);
        }

        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", key);
        parameters.AddParameter("r_build", build);
        parameters.AddParameter("r_before", Microseconds(before));
        await WriteAsync(
            "DELETE FROM rollup_rows WHERE key = {r_key:UUID} AND build = {r_build:UUID} AND bucket < {r_before:DateTime64(9, 'UTC')}", parameters, cancellationToken);
    }

    public async Task<AggregateResult> AggregateRollupAsync(RollupAggregation aggregation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aggregation);
        var query = aggregation.Events.Query;
        var shape = aggregation.Match.Shape;

        // As the caller saw it a moment ago, and still so once read (rows go only after the floor moves past them, or
        // after the state goes: RollupRunner.OrphanGrace), else refused: the caller reads the events.
        if (await RollupStateAsync(aggregation.Key, cancellationToken) is not ({ } state, var build, _) || !state.Covers(shape.Signature, aggregation.RowsFrom, aggregation.RowsTo))
        {
            throw new InvalidOperationException($"Rollup {aggregation.Key} no longer covers {aggregation.RowsFrom:O} to {aggregation.RowsTo:O}.");
        }

        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", aggregation.Key);
        parameters.AddParameter("r_build", build);
        parameters.AddParameter("r_to", Microseconds(aggregation.RowsTo));
        var stored = $"SELECT {shape.StoredColumns("bucket", "texts", "numbers", "vals")} FROM rollup_rows FINAL WHERE key = {{r_key:UUID}} AND build = {{r_build:UUID}}"
            + " AND bucket < {r_to:DateTime64(9, 'UTC')}";
        if (aggregation.RowsFrom is { } rowsFrom)
        {
            stored += " AND bucket >= {r_from:DateTime64(9, 'UTC')}";
            parameters.AddParameter("r_from", Microseconds(rowsFrom));
        }

        // The events in the range's ends the rows don't cover, each as bounds of its own, so partitions prune by them.
        var (before, after) = aggregation.EventRanges;
        var ranges = new List<string>(2);
        if (before is { } b)
        {
            parameters.AddParameter("e_before_from", Microseconds(b.From));
            parameters.AddParameter("e_before_to", Microseconds(b.To));
            ranges.Add($"(timestamp >= {ClickHouseDialect.Bound("{e_before_from:DateTime64(9, 'UTC')}", b.From)}"
                + $" AND timestamp < {ClickHouseDialect.Bound("{e_before_to:DateTime64(9, 'UTC')}", b.To)})");
        }

        if (after is { } a)
        {
            parameters.AddParameter("e_after_from", Microseconds(a.From));
            var from = $"timestamp >= {ClickHouseDialect.Bound("{e_after_from:DateTime64(9, 'UTC')}", a.From)}";
            if (a.To is { } to)
            {
                parameters.AddParameter("e_after_to", Microseconds(to));
                ranges.Add($"({from} AND timestamp < {ClickHouseDialect.Bound("{e_after_to:DateTime64(9, 'UTC')}", to)})");
            }
            else
            {
                ranges.Add(from);
            }
        }

        // None: still the events, read for none, so a query of one row over no rows gives what they give for none (an
        // aggregate of no rows isn't always NULL here: ClickHouseDialect.AggregatesOfNoRowsAreNull).
        var events = new RollupEvents("events", [ranges.Count switch { 0 => "false", 1 => ranges[0], _ => $"({string.Join(" OR ", ranges)})" }]);
        var statement = SqlTranslator.TranslateRollupAggregate(
            query, aggregation.Match, ClickHouseDialect.Instance, stored, events, "{limit:UInt32}", now: aggregation.Events.Now);
        AddParameters(parameters, statement.Parameters);
        parameters.AddParameter("limit", aggregation.Events.RowsToRead);

        var columns = query.Columns;
        var result = await ReadAsync(statement.Sql, parameters, async reader =>
        {
            var rows = new List<object?[]>();
            while (await reader.ReadAsync(cancellationToken))
            {
                if (rows.Count == aggregation.Events.Limit)
                {
                    return new AggregateResult(columns, rows, Truncated: true);
                }

                var row = new object?[columns.Count];
                for (var i = 0; i < row.Length; i++)
                {
                    row[i] = reader.IsDBNull(i) ? null : columns[i].Type switch
                    {
                        ColumnType.Time => Utc(reader.GetValue(i)),
                        ColumnType.String => reader.GetString(i),
                        ColumnType.Number => Finite(Convert.ToDouble(reader.GetValue(i), CultureInfo.InvariantCulture)),
                        _ => AggregateResult.JsonValue(reader.GetString(i)),
                    };
                }

                rows.Add(row);
            }

            return new AggregateResult(columns, rows, Truncated: false);
        }, cancellationToken);

        if (await RollupStateAsync(aggregation.Key, cancellationToken) is not ({ } later, var readBuild, _)
            || readBuild != build || !later.Covers(shape.Signature, aggregation.RowsFrom, aggregation.RowsTo))
        {
            throw new InvalidOperationException($"Rollup {aggregation.Key} changed while read ({aggregation.RowsFrom:O} to {aggregation.RowsTo:O}).");
        }

        return result;
    }

    // A rollup's latest state: how far it reaches, the build whose rows it is about, and its version.
    private readonly record struct RollupState(RollupProgress Progress, Guid Build, ulong Version);

    // Each rollup's latest state (one's, or every one's).
    private async Task<Dictionary<Guid, RollupState>> RollupStatesAsync(Guid? key, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        if (key is { } k)
        {
            parameters.AddParameter("r_key", k);
        }

        var where = key is null ? "" : " WHERE key = {r_key:UUID}";
        var states = await ReadAsync(
            "SELECT key, watermark, signature, build, version, restored FROM rollup_state FINAL" + where,
            parameters,
            async reader =>
            {
                var states = new Dictionary<Guid, RollupState>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    var progress = new RollupProgress(
                        Utc(reader.GetValue(1)), reader.GetString(2), Restored: reader.IsDBNull(5) ? null : Utc(reader.GetValue(5)));
                    states[reader.GetGuid(0)] = new RollupState(progress, reader.GetGuid(3), Convert.ToUInt64(reader.GetValue(4), CultureInfo.InvariantCulture));
                }

                return states;
            },
            cancellationToken);

        // After the state: a floor added since only makes the read more careful.
        var floors = await ReadAsync(
            "SELECT key, build, max(floor) FROM rollup_floors" + where + " GROUP BY key, build",
            parameters,
            async reader =>
            {
                var floors = new Dictionary<(Guid Key, Guid Build), DateTimeOffset>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    floors[(reader.GetGuid(0), reader.GetGuid(1))] = Utc(reader.GetValue(2));
                }

                return floors;
            },
            cancellationToken);
        foreach (var (rollup, state) in states.ToList())
        {
            if (floors.TryGetValue((rollup, state.Build), out var floor))
            {
                states[rollup] = state with { Progress = state.Progress with { Floor = floor } };
            }
        }

        return states;
    }

    private async Task<RollupState?> RollupStateAsync(Guid key, CancellationToken cancellationToken) =>
        (await RollupStatesAsync(key, cancellationToken)).TryGetValue(key, out var state) ? state : null;

    // A state row (its floor aside: AddFloorAsync), at a version above the one it follows (after; null: none). Only while
    // that is still the latest: a leader that lost the lead, finishing a start or a write it read the state for before
    // its successor moved the watermark on, deleted the rollup or started it, changes nothing (two at the same instant
    // may both land: the later wins, at worst a watermark back where the next pass builds again). The restored mark goes
    // with it (progress.Restored: null but for a rollup an event migration brought so).
    private async Task SetStateAsync(Guid key, Guid build, RollupProgress progress, ulong? after, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", key);
        parameters.AddParameter("r_build", build);
        parameters.AddParameter("r_signature", progress.Signature);
        parameters.AddParameter("r_watermark", Microseconds(progress.Watermark));
        parameters.AddParameter("r_after", after ?? 0);
        var restored = "NULL";
        if (progress.Restored is { } at)
        {
            parameters.AddParameter("r_restored", Microseconds(at));
            restored = "{r_restored:DateTime64(9, 'UTC')}";
        }

        await WriteAsync(
            "INSERT INTO rollup_state (key, build, signature, watermark, restored, version) "
            + $"SELECT {{r_key:UUID}}, {{r_build:UUID}}, {{r_signature:String}}, {{r_watermark:DateTime64(9, 'UTC')}}, {restored}, "
            + $"{VersionAfter} "
            + "FROM (SELECT maxOrDefault(version) AS latest FROM rollup_state WHERE key = {r_key:UUID}) WHERE latest = {r_after:UInt64}",
            parameters,
            cancellationToken);
    }

    // Moves a build's floor up to floor (a lower one than it has changes nothing).
    private async Task AddFloorAsync(Guid key, Guid build, DateTimeOffset floor, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", key);
        parameters.AddParameter("r_build", build);
        parameters.AddParameter("r_floor", Microseconds(floor));
        await WriteAsync(
            "INSERT INTO rollup_floors (key, build, floor) VALUES ({r_key:UUID}, {r_build:UUID}, {r_floor:DateTime64(9, 'UTC')})", parameters, cancellationToken);
    }

    // A write's version: above r_after (the latest before it), and the ClickHouse server's clock (.NET ticks) as the
    // statement starts, its read of the events included, so rows written from a later read win whichever node writes them.
    private const string VersionAfter =
        "greatest({r_after:UInt64} + 1, " + VersionNow + ")";

    // The ClickHouse server's clock (.NET ticks) as the statement starts: the version of an imported build's rows (no
    // earlier rows of theirs to be above).
    private const string VersionNow = "toUInt64(intDiv(toUnixTimestamp64Nano(now64(9)), 100)) + toUInt64(621355968000000000)";

    // A statement that writes, under a query id of its own: killed on the server when cancelled (or failing on the
    // client), as reads are (ReadAsync), with the store's read settings (an INSERT ... SELECT reads a query's worth of SQL),
    // not the operator's QuerySettings, which are for reads only.
    private async Task WriteAsync(string sql, ClickHouseParameterCollection parameters, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString();
        var killed = 0;
        void Kill()
        {
            if (Interlocked.Exchange(ref killed, 1) == 0)
            {
                _ = KillAsync(_killer, id);
            }
        }

        using var registration = cancellationToken.Register(Kill);
        ClickHouseHttp.ReadBodiesWith(cancellationToken);
        var custom = StoreSettings();
        var (text, sent) = WithinFieldLimit(sql, parameters, ParameterBudget(_client.Settings, custom));
        try
        {
            await _client.ExecuteNonQueryAsync(text, sent, new QueryOptions { QueryId = id, CustomSettings = custom }, cancellationToken);
        }
        catch
        {
            Kill();
            throw;
        }
    }

    // An insert of the rows in data, under query id id: killed on the server when cancelled (or failing on the client), as
    // WriteAsync's statements are.
    private async Task PostAsync(string sql, Stream data, string id, CancellationToken cancellationToken)
    {
        var killed = 0;
        void Kill()
        {
            if (Interlocked.Exchange(ref killed, 1) == 0)
            {
                _ = KillAsync(_killer, id);
            }
        }

        using var registration = cancellationToken.Register(Kill);
        try
        {
            // A rollup's buckets may span any number of months (partitions), all in one insert.
            using var response = await _client.PostStreamAsync(sql, data, isCompressed: false, cancellationToken, new QueryOptions
            {
                QueryId = id,
                CustomSettings = new Dictionary<string, object> { ["max_partitions_per_insert_block"] = 0 },
            });
        }
        catch
        {
            Kill();
            throw;
        }
    }
}
