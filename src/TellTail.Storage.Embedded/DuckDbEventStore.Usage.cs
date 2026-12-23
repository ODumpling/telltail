using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Query.Sql;

namespace TellTail.Storage.Embedded;

public sealed partial class DuckDbEventStore
{
    /// <summary>
    /// Breaks down the hot table plus the cataloged segments overlapping the time range, in one snapshot (a seal
    /// committing meanwhile can't hide or double rows).
    /// </summary>
    public Task<EventUsage> UsageAsync(EventUsageQuery query, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => UsageOnceAsync(query, cancellationToken), cancellationToken);

    private async Task<EventUsage> UsageOnceAsync(EventUsageQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var segments = await FetchAsync(await ListSegmentsToSearchAsync(connection, new EventSearch { From = query.From, To = query.To }, cancellationToken), cancellationToken);
        var now = query.Now ?? DateTimeOffset.UtcNow;
        SqlStatement Translate(string source, IReadOnlyList<string> conditions, AttributeColumns? columns) => query.By == UsageGroup.Filter
            ? SqlTranslator.TranslateUsageFilters(
                query.Filters, DuckDbDialect.Instance, source, conditions, columns: columns, now: now, includeBytes: query.IncludeBytes)
            : SqlTranslator.TranslateUsage(
                query.By, query.ByEvents, DuckDbDialect.Instance, source, conditions, "$limit", query.Bucket, includeBytes: query.IncludeBytes);

        // Filters on attributes a segment shreds read its typed columns, as searches do.
        var source = new QuerySource(AttributesRead(columns => Translate("events", [], columns)), segments);
        var (relation, relationParameters) = source.Relation(this, hot: true, segments);
        var statement = Translate(relation, ["timestamp >= $from", "timestamp < $to"], source.IsEmpty ? null : source.Column);

        await using var command = connection.CreateCommand();
        command.CommandText = statement.Sql;
        if (query.By != UsageGroup.Filter)
        {
            command.Parameters.Add(new DuckDBParameter("limit", query.By == UsageGroup.Time ? EventUsageQuery.MaxBuckets : query.Top));
        }

        AddTimeParameters(command, query.From, query.To);
        foreach (var parameter in statement.Parameters)
        {
            command.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
        }

        foreach (var parameter in relationParameters)
        {
            command.Parameters.Add(parameter);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await EventUsage.ReadAsync(reader, query, (r, i) => r.GetFieldValue<DateTimeOffset>(i), cancellationToken);
    }
}
