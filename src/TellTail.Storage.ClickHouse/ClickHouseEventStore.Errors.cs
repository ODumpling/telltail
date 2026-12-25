using System.Globalization;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Errors;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

// Error groups: events and spans with an error_group (NULL for rows stored before error grouping).
public sealed partial class ClickHouseEventStore : IErrorGroupQuery
{
    public async Task<ErrorGroupList> ListErrorGroupsAsync(ErrorGroupSearch search, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var occurrences = Occurrences(parameters, search.From, search.To, search.Service, search.Environment, search.Fingerprints, search.EventScope, search.SpanScope);
        parameters.AddParameter("limit", search.Limit + 1);
        // The sample trace is the trace and span of one row: concatenated, so ties on time can't mix two rows.
        var sql =
            $$"""
            SELECT error_group, count(), countIf(is_event), min(at), max(at),
                   arraySort(groupUniqArray(service)),
                   argMaxIf(id, at, is_event),
                   argMaxIf(concat(trace_id, '/', ifNull(span_id, '')), at, trace_id IS NOT NULL),
                   countIf(trace_id IS NOT NULL)
            FROM {{occurrences}}
            GROUP BY error_group
            ORDER BY max(at) DESC, error_group
            LIMIT {limit:UInt32}
            """;

        var groups = await ReadAsync(sql, parameters, async reader =>
        {
            var groups = new List<ErrorGroupStats>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var events = Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture);
                var traced = Convert.ToInt64(reader.GetValue(8), CultureInfo.InvariantCulture);
                var (traceId, spanId) = SampleTrace(traced == 0 ? null : NullableString(reader, 7));
                groups.Add(new ErrorGroupStats(
                    reader.GetString(0),
                    Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                    events,
                    Utc(reader.GetValue(3)),
                    Utc(reader.GetValue(4)),
                    [.. ((IEnumerable<object?>)reader.GetValue(5)).OfType<string>()],
                    events == 0 ? null : reader.GetGuid(6),
                    traceId,
                    spanId));
            }

            return groups;
        }, cancellationToken);

        var truncated = groups.Count > search.Limit;
        return new ErrorGroupList(truncated ? groups[..search.Limit] : groups, truncated);
    }

    public async Task<IReadOnlyList<ErrorGroupBucket>> ErrorGroupTrendAsync(ErrorGroupTrendQuery query, CancellationToken cancellationToken = default)
    {
        if (query.Fingerprints.Count == 0 || query.To <= query.From)
        {
            return [];
        }

        var parameters = new ClickHouseParameterCollection();
        var occurrences = Occurrences(parameters, query.From, query.To, query.Service, query.Environment, query.Fingerprints, query.EventScope, query.SpanScope);
        parameters.AddParameter("from_us", (Microseconds(query.From).Ticks - DateTime.UnixEpoch.Ticks) / 10);
        parameters.AddParameter("bucket_us", Math.Max(1, query.Bucket.Ticks / 10));
        var sql =
            $$"""
            SELECT error_group, intDiv(toUnixTimestamp64Micro(at) - {from_us:Int64}, {bucket_us:Int64}) AS bucket, count()
            FROM {{occurrences}}
            GROUP BY error_group, bucket
            ORDER BY error_group, bucket
            """;

        return await ReadAsync(sql, parameters, async reader =>
        {
            var buckets = new List<ErrorGroupBucket>();
            while (await reader.ReadAsync(cancellationToken))
            {
                buckets.Add(new ErrorGroupBucket(
                    reader.GetString(0),
                    Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture)));
            }

            return (IReadOnlyList<ErrorGroupBucket>)buckets;
        }, cancellationToken);
    }

    private static (string? TraceId, string? SpanId) SampleTrace(string? sample)
    {
        if (sample is null)
        {
            return (null, null);
        }

        var slash = sample.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? (sample, null) : (sample[..slash], slash == sample.Length - 1 ? null : sample[(slash + 1)..]);
    }

    /// <summary>
    /// Every occurrence in the range (a subquery): <c>error_group, at, service, id, trace_id, span_id, is_event</c>, events then
    /// spans (with a zero id). Adds its parameters.
    /// </summary>
    private static string Occurrences(
        ClickHouseParameterCollection parameters, DateTimeOffset from, DateTimeOffset to, string? service, string? environment,
        IReadOnlyList<string>? fingerprints, Predicate? eventScope, Predicate? spanScope)
    {
        var conditions = new List<string> { "error_group IS NOT NULL" };
        if (service is not null)
        {
            conditions.Add("service = {service:String}");
            parameters.AddParameter("service", service);
        }

        if (environment is not null)
        {
            conditions.Add("environment = {environment:String}");
            parameters.AddParameter("environment", environment);
        }

        if (fingerprints is { Count: 0 })
        {
            conditions.Add("0");
        }
        else if (fingerprints is not null)
        {
            // IN, on the column itself, so its bloom filter index skips granules without them.
            conditions.Add("error_group IN {fingerprints:Array(String)}");
            parameters.AddParameter("fingerprints", fingerprints.ToArray());
        }

        var where = string.Join(" AND ", conditions);
        // The same bounds (parameters) for both tables' time columns.
        var range = TimeConditions(from, to, parameters, "at");
        // A caller's scope, on each half (the aliases below are the columns they name, or names no column has).
        IEnumerable<string> Scope(Predicate? scope, string prefix, TqlTarget target)
        {
            if (scope is null)
            {
                return [];
            }

            var translated = SqlTranslator.Translate(scope, ClickHouseDialect.Instance, prefix, target);
            AddParameters(parameters, translated.Parameters);
            return [$"({translated.Sql})"];
        }

        var events = string.Join(" AND ", range.Select(c => "timestamp" + c[2..]).Append(where).Concat(Scope(eventScope, "escope", TqlTarget.Events)));
        var spans = string.Join(" AND ", range.Select(c => "start" + c[2..]).Append(where).Concat(Scope(spanScope, "sscope", TqlTarget.Spans)));
        return
            $"""
            (
                SELECT error_group, timestamp AS at, service, id, trace_id, span_id, 1 AS is_event FROM events WHERE {events}
                UNION ALL
                SELECT error_group, start AS at, service, toUUID('00000000-0000-0000-0000-000000000000') AS id,
                       CAST(trace_id AS Nullable(String)) AS trace_id, CAST(span_id AS Nullable(String)) AS span_id, 0 AS is_event
                FROM spans WHERE {spans}
            )
            """;
    }
}
