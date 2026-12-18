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
/// steps 9 and 10). Both are ReplacingMergeTree tables read with <c>FINAL</c>: a range written again replaces its rows
/// (by the group's keys, the latest write winning), and a rollup's watermark is its latest one. A range is written before
/// the watermark moves past it, so a read never takes a range the watermark covers that isn't there.
/// </summary>
public sealed partial class ClickHouseEventStore : IRollupStore
{
    public async Task<IReadOnlyDictionary<Guid, RollupProgress>> ListRollupsAsync(CancellationToken cancellationToken = default) =>
        await ReadAsync("SELECT key, watermark, signature FROM rollup_state FINAL", null, async reader =>
        {
            var rollups = new Dictionary<Guid, RollupProgress>();
            while (await reader.ReadAsync(cancellationToken))
            {
                rollups[reader.GetGuid(0)] = new RollupProgress(Utc(reader.GetValue(1)), reader.GetString(2));
            }

            return (IReadOnlyDictionary<Guid, RollupProgress>)rollups;
        }, cancellationToken);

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
        // Whatever the key held goes first: the new watermark may be earlier than the old, which would win by version.
        await DeleteRollupAsync(key, cancellationToken);
        await SetWatermarkAsync(key, signature, watermark, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// One <c>INSERT ... SELECT</c> from the events; the rows replace the range's earlier ones by version. With
    /// <see cref="RollupWrite.Advance"/>, the watermark moves once they are in. Refused when the rollup isn't there, when
    /// <c>Advance</c> finds its watermark elsewhere than <see cref="RollupWrite.From"/>, or when a range written again
    /// reaches past it.
    /// </remarks>
    public async Task WriteRollupAsync(RollupWrite write, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var progress = (await ListRollupsAsync(cancellationToken)).GetValueOrDefault(write.Key)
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
        parameters.AddParameter("r_version", (ulong)DateTimeOffset.UtcNow.UtcTicks);
        var sql =
            "INSERT INTO rollup_rows (key, bucket, texts, numbers, vals, version) "
            + $"SELECT {{r_key:UUID}}, bucket, CAST({write.Shape.TextList} AS Array(Nullable(String))), "
            + $"CAST({write.Shape.NumberList} AS Array(Nullable(Float64))), CAST({write.Shape.StateList} AS Array(Nullable(Float64))), {{r_version:UInt64}} "
            + $"FROM ({states.Sql})";
        await WriteAsync(sql, parameters, cancellationToken);

        if (write.Advance)
        {
            await SetWatermarkAsync(write.Key, progress.Signature, write.To, cancellationToken);
        }
    }

    public async Task AdvanceRollupAsync(Guid key, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        var progress = (await ListRollupsAsync(cancellationToken)).GetValueOrDefault(key);
        if (progress?.Watermark != from)
        {
            throw new InvalidOperationException($"Rollup {key} doesn't reach {from:O} (deleted or moved meanwhile).");
        }

        await SetWatermarkAsync(key, progress.Signature, to, cancellationToken);
    }

    public async Task DeleteRollupAsync(Guid key, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", key);

        // The watermark first: a rollup without one is never read, whatever rows are left.
        await WriteAsync("DELETE FROM rollup_state WHERE key = {r_key:UUID}", parameters, cancellationToken);
        await WriteAsync("DELETE FROM rollup_rows WHERE key = {r_key:UUID}", parameters, cancellationToken);
    }

    public async Task ExpireRollupAsync(Guid key, DateTimeOffset before, CancellationToken cancellationToken = default)
    {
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

    // A watermark row; the latest watermark wins (its version is its time).
    private async Task SetWatermarkAsync(Guid key, string signature, DateTimeOffset watermark, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("r_key", key);
        parameters.AddParameter("r_signature", signature);
        parameters.AddParameter("r_watermark", Microseconds(watermark));
        parameters.AddParameter("r_version", (ulong)watermark.UtcTicks);
        await WriteAsync(
            "INSERT INTO rollup_state (key, signature, watermark, version) "
            + "VALUES ({r_key:UUID}, {r_signature:String}, {r_watermark:DateTime64(9, 'UTC')}, {r_version:UInt64})",
            parameters, cancellationToken);
    }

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
