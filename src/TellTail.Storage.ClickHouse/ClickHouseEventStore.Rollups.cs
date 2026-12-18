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
/// never takes a range as covered that isn't there.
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
        // Whatever the key held goes, after a state of no layout when it had one: from then on every read of it is refused
        // (also by its check after reading), so none takes the rows being deleted as there, and a start cut short is
        // started again (its layout isn't the rollup's). Its new state goes in last, after the floor; without an earlier
        // one, nothing reads it until then.
        var previous = await RollupStateAsync(key, cancellationToken);
        if (previous is { } held)
        {
            await SetStateAsync(key, new RollupProgress(watermark, Restarting, watermark), held.Version, advance: false, cancellationToken);
        }

        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", key);
        await WriteAsync("DELETE FROM rollup_rows WHERE key = {r_key:UUID}", parameters, cancellationToken);
        await WriteAsync("DELETE FROM rollup_floors WHERE key = {r_key:UUID}", parameters, cancellationToken);
        if (floor is { } f)
        {
            await AddFloorAsync(key, f, cancellationToken);
        }

        var restarting = previous is null ? null : await RollupStateAsync(key, cancellationToken);
        await SetStateAsync(key, new RollupProgress(watermark, signature, watermark), restarting?.Version, advance: false, cancellationToken);
    }

    // The layout of a rollup being started again: none (no shape's signature is empty).
    private const string Restarting = "";

    /// <inheritdoc />
    /// <remarks>
    /// One <c>INSERT ... SELECT</c> from the events, at a version above the range's earlier rows: they replace those of
    /// the same groups at once (FINAL), and the earlier rows left (groups the range no longer has) are deleted next. With
    /// <see cref="RollupWrite.Advance"/>, the watermark moves once they are in. Refused when the rollup isn't there, when
    /// <c>Advance</c> finds its watermark elsewhere than <see cref="RollupWrite.From"/>, or when a range written again
    /// reaches past it.
    /// </remarks>
    public async Task WriteRollupAsync(RollupWrite write, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var (progress, stateVersion) = await RollupStateAsync(write.Key, cancellationToken)
            ?? throw new InvalidOperationException($"Rollup {write.Key} isn't in the store (deleted meanwhile).");
        if (write.Advance ? progress.Watermark != write.From : write.To > progress.Watermark)
        {
            throw new InvalidOperationException(
                $"Rollup {write.Key} reaches {progress.Watermark:O}: can't write {write.From:O} to {write.To:O} (advance: {write.Advance}).");
        }

        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(write.From, write.To, parameters, "timestamp");
        var states = SqlTranslator.TranslateRollupStates(write.Shape, ClickHouseDialect.Instance, new RollupEvents("events", conditions));
        AddParameters(parameters, states.Parameters);
        parameters.AddParameter("r_key", write.Key);
        var range = new ClickHouseParameterCollection();
        range.AddParameter("r_key", write.Key);
        range.AddParameter("r_from", Microseconds(write.From));
        range.AddParameter("r_to", Microseconds(write.To));
        const string InRange = "key = {r_key:UUID} AND bucket >= {r_from:DateTime64(9, 'UTC')} AND bucket < {r_to:DateTime64(9, 'UTC')}";
        var earlier = await ReadAsync($"SELECT max(version) FROM rollup_rows WHERE {InRange}", range, async reader =>
            await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0) ? Convert.ToUInt64(reader.GetValue(0), CultureInfo.InvariantCulture) : 0UL, cancellationToken);
        parameters.AddParameter("r_after", earlier);
        var sql =
            "INSERT INTO rollup_rows (key, bucket, texts, numbers, vals, version) "
            + $"SELECT {{r_key:UUID}}, bucket, CAST({write.Shape.TextList} AS Array(Nullable(String))), "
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
            await SetStateAsync(write.Key, progress with { Watermark = write.To }, stateVersion, advance: true, cancellationToken);
        }
    }

    public async Task AdvanceRollupAsync(Guid key, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        if (await RollupStateAsync(key, cancellationToken) is not ({ } progress, var version) || progress.Watermark != from)
        {
            throw new InvalidOperationException($"Rollup {key} doesn't reach {from:O} (deleted or moved meanwhile).");
        }

        await SetStateAsync(key, progress with { Watermark = to }, version, advance: true, cancellationToken);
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

    public async Task ExpireRollupAsync(Guid key, DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        // The floor first (a row of its own: the highest wins, so no other write moves it back), then the rows: a read
        // never takes the buckets being deleted as covered.
        if (await RollupStateAsync(key, cancellationToken) is not ({ } progress, _))
        {
            return;
        }

        if (progress.Floor is not { } floor || floor < before)
        {
            await AddFloorAsync(key, before, cancellationToken);
        }

        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", key);
        parameters.AddParameter("r_before", Microseconds(before));
        await WriteAsync("DELETE FROM rollup_rows WHERE key = {r_key:UUID} AND bucket < {r_before:DateTime64(9, 'UTC')}", parameters, cancellationToken);
    }

    public async Task<AggregateResult> AggregateRollupAsync(RollupAggregation aggregation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aggregation);
        var query = aggregation.Events.Query;
        var shape = aggregation.Match.Shape;

        // As the caller saw it a moment ago, and still so once read (rows go only after the floor moves past them, or
        // after the state goes: RollupRunner.OrphanGrace), else refused: the caller reads the events.
        if (await RollupStateAsync(aggregation.Key, cancellationToken) is not ({ } state, _) || !state.Covers(shape.Signature, aggregation.RowsFrom, aggregation.RowsTo))
        {
            throw new InvalidOperationException($"Rollup {aggregation.Key} no longer covers {aggregation.RowsFrom:O} to {aggregation.RowsTo:O}.");
        }

        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", aggregation.Key);
        parameters.AddParameter("r_to", Microseconds(aggregation.RowsTo));
        var stored = $"SELECT {shape.StoredColumns("bucket", "texts", "numbers", "vals")} FROM rollup_rows FINAL WHERE key = {{r_key:UUID}}"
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

        if (await RollupStateAsync(aggregation.Key, cancellationToken) is not ({ } later, _)
            || later.Since != state.Since || !later.Covers(shape.Signature, aggregation.RowsFrom, aggregation.RowsTo))
        {
            throw new InvalidOperationException($"Rollup {aggregation.Key} changed while read ({aggregation.RowsFrom:O} to {aggregation.RowsTo:O}).");
        }

        return result;
    }

    // Each rollup's latest state (one's, or every one's), with its version.
    private async Task<Dictionary<Guid, (RollupProgress Progress, ulong Version)>> RollupStatesAsync(Guid? key, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        if (key is { } k)
        {
            parameters.AddParameter("r_key", k);
        }

        var where = key is null ? "" : " WHERE key = {r_key:UUID}";
        var states = await ReadAsync(
            "SELECT key, watermark, signature, since, version FROM rollup_state FINAL" + where,
            parameters,
            async reader =>
            {
                var states = new Dictionary<Guid, (RollupProgress, ulong)>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    var progress = new RollupProgress(Utc(reader.GetValue(1)), reader.GetString(2), Utc(reader.GetValue(3)));
                    states[reader.GetGuid(0)] = (progress, Convert.ToUInt64(reader.GetValue(4), CultureInfo.InvariantCulture));
                }

                return states;
            },
            cancellationToken);

        // After the state: a floor added since only makes the read more careful.
        var floors = await ReadAsync(
            "SELECT key, max(floor) FROM rollup_floors" + where + " GROUP BY key",
            parameters,
            async reader =>
            {
                var floors = new Dictionary<Guid, DateTimeOffset>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    floors[reader.GetGuid(0)] = Utc(reader.GetValue(1));
                }

                return floors;
            },
            cancellationToken);
        foreach (var (rollup, (progress, version)) in states.ToList())
        {
            if (floors.TryGetValue(rollup, out var floor))
            {
                states[rollup] = (progress with { Floor = floor }, version);
            }
        }

        return states;
    }

    private async Task<(RollupProgress Progress, ulong Version)?> RollupStateAsync(Guid key, CancellationToken cancellationToken) =>
        (await RollupStatesAsync(key, cancellationToken)).TryGetValue(key, out var state) ? state : null;

    // A state row (its floor aside: AddFloorAsync), at a version above the one it follows (the latest wins). A start sets
    // it; an advance only while the state it read (version after) is still the latest: a leader that lost the lead,
    // finishing a write it read the state for before its successor moved the watermark on, deleted the rollup or started
    // it again, changes nothing (two at the same instant may both land: the later wins, at worst a watermark back where
    // the next pass builds again).
    private async Task SetStateAsync(Guid key, RollupProgress progress, ulong? after, bool advance, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", key);
        parameters.AddParameter("r_signature", progress.Signature);
        parameters.AddParameter("r_watermark", Microseconds(progress.Watermark));
        parameters.AddParameter("r_since", Microseconds(progress.Since));
        parameters.AddParameter("r_after", after ?? 0);
        const string Watermark = "{r_watermark:DateTime64(9, 'UTC')}";
        const string Since = "{r_since:DateTime64(9, 'UTC')}";
        const string Insert = "INSERT INTO rollup_state (key, signature, watermark, since, version) SELECT {r_key:UUID}, {r_signature:String}, ";
        await WriteAsync(
            $"{Insert}{Watermark}, {Since}, {VersionAfter}"
                + (advance ? " FROM (SELECT version FROM rollup_state FINAL WHERE key = {r_key:UUID}) WHERE version = {r_after:UInt64}" : ""),
            parameters,
            cancellationToken);
    }

    // Moves a rollup's floor up to floor (a lower one than it has changes nothing).
    private async Task AddFloorAsync(Guid key, DateTimeOffset floor, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", key);
        parameters.AddParameter("r_floor", Microseconds(floor));
        await WriteAsync("INSERT INTO rollup_floors (key, floor) VALUES ({r_key:UUID}, {r_floor:DateTime64(9, 'UTC')})", parameters, cancellationToken);
    }

    // A write's version: above r_after (the latest before it), and the ClickHouse server's clock (.NET ticks) as the
    // statement starts, its read of the events included, so rows written from a later read win whichever node writes them.
    private const string VersionAfter =
        "greatest({r_after:UInt64} + 1, toUInt64(intDiv(toUnixTimestamp64Nano(now64(9)), 100)) + toUInt64(621355968000000000))";

    // A statement that writes, under a query id of its own: killed on the server when cancelled (or failing on the
    // client), as reads are (ReadAsync), with the read settings (an INSERT ... SELECT reads a query's worth of SQL).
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
        var custom = ReadSettings();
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
}
