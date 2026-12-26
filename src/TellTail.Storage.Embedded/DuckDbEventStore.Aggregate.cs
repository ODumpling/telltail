using System.Globalization;
using System.Text.Json;
using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.Embedded;

public sealed partial class DuckDbEventStore
{
    /// <summary>
    /// Aggregates over the hot table plus the cataloged segments overlapping the time range (and one of its
    /// <see cref="EventAggregation.Ranges"/>), in one snapshot (a seal committing meanwhile can't hide or double rows).
    /// </summary>
    public Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => AggregateOnceAsync(aggregation, cancellationToken), cancellationToken);

    private async Task<AggregateResult> AggregateOnceAsync(EventAggregation aggregation, CancellationToken cancellationToken = default)
    {
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var segments = await ListSegmentsToSearchAsync(
            connection, new EventSearch { From = aggregation.From, To = aggregation.To }, cancellationToken, ranges: aggregation.Ranges);
        // A piped query's where stages before stats too: ANDed with its filter, they rule segments out as it does. Not
        // with a join: its joined query reads the same segments under a filter of its own.
        if (aggregation.Query.Pipeline is not { } pipeline || !pipeline.Joins.Any())
        {
            if (await BloomCheckAsync(connection, aggregation.Query.EventCondition, cancellationToken) is { } mayMatch)
            {
                segments = [.. segments.Where(s => mayMatch(s.Path))];
            }
        }

        segments = await FetchAsync(segments, cancellationToken);

        // One now() for every source the query reads.
        var now = aggregation.Now ?? DateTimeOffset.UtcNow;
        var read = AttributesRead(columns => SqlTranslator.TranslateAggregate(aggregation.Query, DuckDbDialect.Instance, "events", [], "0", columns: columns, now: now));
        var source = new QuerySource(read, segments);
        var (relation, relationParameters) = source.Relation(this, hot: true, segments);

        await using var command = connection.CreateCommand();
        var conditions = new List<string>(3);
        if (aggregation.From is not null)
        {
            conditions.Add("timestamp >= $from");
        }

        if (aggregation.To is not null)
        {
            conditions.Add("timestamp < $to");
        }

        if (aggregation.Ranges is { } ranges)
        {
            conditions.Add(RangesCondition(command, ranges, "timestamp", "timestamp"));
        }

        var statement = SqlTranslator.TranslateAggregate(
            aggregation.Query, DuckDbDialect.Instance, relation, conditions, "$limit", columns: source.IsEmpty ? null : source.Column, now: now);

        command.CommandText = statement.Sql;
        command.Parameters.Add(new DuckDBParameter("limit", aggregation.RowsToRead));
        AddTimeParameters(command, aggregation.From, aggregation.To);
        foreach (var parameter in statement.Parameters)
        {
            command.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
        }

        foreach (var parameter in relationParameters)
        {
            command.Parameters.Add(parameter);
        }

        return await ReadAggregateAsync(command, aggregation.Query.Columns, aggregation.Limit, cancellationToken);
    }

    // An aggregate query's rows, in column order, at most limit (more mark the result truncated). A joined query past
    // its cap stops the query with error()'s message, the translator's marker (not another error quoting the statement: Opus r1).
    private static async Task<AggregateResult> ReadAggregateAsync(
        DuckDBCommand command, IReadOnlyList<ResultColumn> columns, int limit, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadAggregateRowsAsync(command, columns, limit, cancellationToken);
        }
        catch (DuckDBException e) when (e.Message.StartsWith("Invalid Input Error: " + SqlTranslator.JoinRowsMarker, StringComparison.Ordinal))
        {
            throw new QueryTooLargeException(SqlTranslator.JoinRowsMessage);
        }
    }

    private static async Task<AggregateResult> ReadAggregateRowsAsync(
        DuckDBCommand command, IReadOnlyList<ResultColumn> columns, int limit, CancellationToken cancellationToken)
    {
        var rows = new List<object?[]>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (rows.Count == limit)
            {
                return new AggregateResult(columns, rows, Truncated: true);
            }

            var row = new object?[columns.Count];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = reader.IsDBNull(i) ? null : columns[i].Type switch
                {
                    ColumnType.Time => reader.GetFieldValue<DateTimeOffset>(i),
                    ColumnType.String => reader.GetString(i),
                    ColumnType.Number => Finite(Convert.ToDouble(reader.GetValue(i), CultureInfo.InvariantCulture)),
                    _ => AggregateResult.JsonValue(reader.GetString(i)),
                };
            }

            rows.Add(row);
        }

        return new AggregateResult(columns, rows, Truncated: false);
    }

    // JSON has no infinity (a sum can overflow); report it as no value. -0 is 0, as on every backend.
    private static double? Finite(double value) => !double.IsFinite(value) ? null : value == 0 ? 0 : value;
}
