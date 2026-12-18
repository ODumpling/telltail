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
/// Rollups (<see cref="IRollupStore"/>) in <c>rollup_rows</c> and <c>rollup_state</c> (<see cref="ClickHouseSchema"/>,
/// steps 9 and 10). Both are ReplacingMergeTree tables read with <c>FINAL</c>, each write with a version above every
/// earlier one of its rows (so a leader whose clock is behind still replaces them): a range written again replaces its
/// rows (by the group's keys) and then deletes the older ones left, and a rollup's state is its latest row. A range is
/// written before the watermark moves past it, and the floor moves before buckets expire, so a read never takes a range
/// as covered that isn't there.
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

    public async Task StartRollupAsync(Guid key, string signature, DateTimeOffset watermark, CancellationToken cancellationToken = default)
    {
        // Whatever the key held goes first.
        var previous = await RollupStateAsync(key, cancellationToken);
        await DeleteRollupAsync(key, cancellationToken);
        await SetStateAsync(key, new RollupProgress(watermark, signature, watermark), previous?.Version, cancellationToken);
    }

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
        var version = NextVersion(earlier);
        parameters.AddParameter("r_version", version);
        var sql =
            "INSERT INTO rollup_rows (key, bucket, texts, numbers, vals, version) "
            + $"SELECT {{r_key:UUID}}, bucket, CAST({write.Shape.TextList} AS Array(Nullable(String))), "
            + $"CAST({write.Shape.NumberList} AS Array(Nullable(Float64))), CAST({write.Shape.StateList} AS Array(Nullable(Float64))), {{r_version:UInt64}} "
            + $"FROM ({states.Sql})";
        await WriteAsync(sql, parameters, cancellationToken);
        if (earlier > 0)
        {
            range.AddParameter("r_version", version);
            await WriteAsync($"DELETE FROM rollup_rows WHERE {InRange} AND version < {{r_version:UInt64}}", range, cancellationToken);
        }

        if (write.Advance)
        {
            await SetStateAsync(write.Key, progress with { Watermark = write.To }, stateVersion, cancellationToken);
        }
    }

    public async Task AdvanceRollupAsync(Guid key, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        if (await RollupStateAsync(key, cancellationToken) is not ({ } progress, var version) || progress.Watermark != from)
        {
            throw new InvalidOperationException($"Rollup {key} doesn't reach {from:O} (deleted or moved meanwhile).");
        }

        await SetStateAsync(key, progress with { Watermark = to }, version, cancellationToken);
    }

    public async Task RewindRollupAsync(Guid key, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        if (await RollupStateAsync(key, cancellationToken) is ({ } progress, var version) && progress.Watermark > to)
        {
            await SetStateAsync(key, progress with { Watermark = to }, version, cancellationToken);
        }
    }

    public async Task DeleteRollupAsync(Guid key, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", key);

        // The rows first: until the watermark goes too, the key is still listed (an orphan's deleted again next pass), so
        // a failure between leaves no rows behind for good. Nothing reads a key being deleted: no definition has it, or
        // (started again) its layout changed.
        await WriteAsync("DELETE FROM rollup_rows WHERE key = {r_key:UUID}", parameters, cancellationToken);
        await WriteAsync("DELETE FROM rollup_state WHERE key = {r_key:UUID}", parameters, cancellationToken);
    }

    public async Task ExpireRollupAsync(Guid key, DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        // The floor first: a read never takes the buckets being deleted as covered.
        if (await RollupStateAsync(key, cancellationToken) is not ({ } progress, var version))
        {
            return;
        }

        if (progress.Floor is not { } floor || floor < before)
        {
            await SetStateAsync(key, progress with { Floor = before }, version, cancellationToken);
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

        // As the caller saw it a moment ago (rows aren't deleted until well after it moves: RollupRunner.OrphanGrace).
        if (await RollupStateAsync(aggregation.Key, cancellationToken) is not ({ } state, _) || !state.Covers(aggregation.RowsFrom, aggregation.RowsTo))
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

        var events = ranges.Count == 0 ? null : new RollupEvents("events", [ranges.Count == 1 ? ranges[0] : $"({string.Join(" OR ", ranges)})"]);
        var statement = SqlTranslator.TranslateRollupAggregate(
            query, aggregation.Match, ClickHouseDialect.Instance, stored, events, "{limit:UInt32}", now: aggregation.Events.Now);
        AddParameters(parameters, statement.Parameters);
        parameters.AddParameter("limit", aggregation.Events.RowsToRead);

        var columns = query.Columns;
        return await ReadAsync(statement.Sql, parameters, async reader =>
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
    }

    // Each rollup's latest state (one's, or every one's), with its version.
    private async Task<Dictionary<Guid, (RollupProgress Progress, ulong Version)>> RollupStatesAsync(Guid? key, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        if (key is { } k)
        {
            parameters.AddParameter("r_key", k);
        }

        return await ReadAsync(
            "SELECT key, watermark, signature, since, floor, version FROM rollup_state FINAL" + (key is null ? "" : " WHERE key = {r_key:UUID}"),
            parameters,
            async reader =>
            {
                var states = new Dictionary<Guid, (RollupProgress, ulong)>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    var progress = new RollupProgress(
                        Utc(reader.GetValue(1)), reader.GetString(2), Utc(reader.GetValue(3)), reader.IsDBNull(4) ? null : Utc(reader.GetValue(4)));
                    states[reader.GetGuid(0)] = (progress, Convert.ToUInt64(reader.GetValue(5), CultureInfo.InvariantCulture));
                }

                return states;
            },
            cancellationToken);
    }

    private async Task<(RollupProgress Progress, ulong Version)?> RollupStateAsync(Guid key, CancellationToken cancellationToken) =>
        (await RollupStatesAsync(key, cancellationToken)).TryGetValue(key, out var state) ? state : null;

    // A state row, at a version above the one it follows (the latest wins).
    private async Task SetStateAsync(Guid key, RollupProgress progress, ulong? after, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", key);
        parameters.AddParameter("r_signature", progress.Signature);
        parameters.AddParameter("r_watermark", Microseconds(progress.Watermark));
        parameters.AddParameter("r_since", Microseconds(progress.Since));
        parameters.AddParameter("r_floor", progress.Floor is { } floor ? Microseconds(floor) : null);
        parameters.AddParameter("r_version", NextVersion(after ?? 0));
        await WriteAsync(
            "INSERT INTO rollup_state (key, signature, watermark, since, floor, version) "
            + "VALUES ({r_key:UUID}, {r_signature:String}, {r_watermark:DateTime64(9, 'UTC')}, {r_since:DateTime64(9, 'UTC')}, "
            + "{r_floor:Nullable(DateTime64(9, 'UTC'))}, {r_version:UInt64})",
            parameters, cancellationToken);
    }

    // Above the version given, and the clock's (so rows written later by any node win, whatever its clock says).
    private static ulong NextVersion(ulong after) => Math.Max(after + 1, (ulong)DateTimeOffset.UtcNow.UtcTicks);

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
