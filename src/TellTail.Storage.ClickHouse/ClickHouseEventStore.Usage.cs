using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Events;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    /// <summary>Breaks down the <c>events</c> table over the time range; the query is killed on cancel.</summary>
    public async Task<EventUsage> UsageAsync(EventUsageQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parameters = new ClickHouseParameterCollection();
        var conditions = TimeConditions(query.From, query.To, parameters, "timestamp");
        var statement = query.By == UsageGroup.Filter
            ? SqlTranslator.TranslateUsageFilters(
                query.Filters, ClickHouseDialect.Instance, "events", conditions, now: query.Now, includeBytes: query.IncludeBytes)
            : SqlTranslator.TranslateUsage(
                query.By, query.ByEvents, ClickHouseDialect.Instance, "events", conditions, "{limit:UInt32}", query.Bucket,
                includeBytes: query.IncludeBytes);
        AddParameters(parameters, statement.Parameters);
        if (query.By != UsageGroup.Filter)
        {
            parameters.AddParameter("limit", query.By == UsageGroup.Time ? EventUsageQuery.MaxBuckets : query.Top);
        }

        return await ReadAsync(
            statement.Sql, parameters, reader => EventUsage.ReadAsync(reader, query, (r, i) => Utc(r.GetValue(i)), cancellationToken), cancellationToken);
    }
}
