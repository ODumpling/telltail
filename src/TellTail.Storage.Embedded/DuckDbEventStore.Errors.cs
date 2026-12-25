using System.Globalization;
using DuckDB.NET.Data;
using TellTail.Core.Errors;
using TellTail.Core.Events;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.Embedded;

// Error groups: events and spans with an error_group, over the hot tables and the segments overlapping the range.
// Segments written before error grouping read NULL there, so their rows never count.
public sealed partial class DuckDbEventStore : IErrorGroupQuery
{
    public Task<ErrorGroupList> ListErrorGroupsAsync(ErrorGroupSearch search, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => ListErrorGroupsOnceAsync(search, cancellationToken), cancellationToken);

    private async Task<ErrorGroupList> ListErrorGroupsOnceAsync(ErrorGroupSearch search, CancellationToken cancellationToken = default)
    {
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        // One snapshot for the catalogs and the hot tables: a seal committing meanwhile can't hide or double rows.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var occurrences = await OccurrencesAsync(connection, command, search.From, search.To, search.Service, search.Environment, search.Fingerprints, search.EventScope, search.SpanScope, cancellationToken);
        // The sample trace is the trace and span of one row: concatenated, so ties on time can't mix two rows.
        command.CommandText =
            $"""
            SELECT error_group, count(*), count(id), min(seen), max(seen),
                   coalesce(list(DISTINCT service ORDER BY service) FILTER (WHERE service IS NOT NULL), []),
                   arg_max(id, seen) FILTER (WHERE id IS NOT NULL),
                   arg_max(trace_id || '/' || coalesce(span_id, ''), seen) FILTER (WHERE trace_id IS NOT NULL)
            FROM {occurrences}
            GROUP BY error_group
            ORDER BY max(seen) DESC, error_group
            LIMIT $limit
            """;
        command.Parameters.Add(new DuckDBParameter("limit", search.Limit + 1));

        var groups = new List<ErrorGroupStats>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var (traceId, spanId) = SampleTrace(GetNullableString(reader, 7));
            groups.Add(new ErrorGroupStats(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetFieldValue<DateTimeOffset>(3),
                reader.GetFieldValue<DateTimeOffset>(4),
                reader.GetFieldValue<List<string>>(5),
                reader.IsDBNull(6) ? null : reader.GetGuid(6),
                traceId,
                spanId));
        }

        var truncated = groups.Count > search.Limit;
        return new ErrorGroupList(truncated ? groups[..search.Limit] : groups, truncated);
    }

    public Task<IReadOnlyList<ErrorGroupBucket>> ErrorGroupTrendAsync(ErrorGroupTrendQuery query, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => ErrorGroupTrendOnceAsync(query, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<ErrorGroupBucket>> ErrorGroupTrendOnceAsync(ErrorGroupTrendQuery query, CancellationToken cancellationToken = default)
    {
        if (query.Fingerprints.Count == 0 || query.To <= query.From)
        {
            return [];
        }

        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var occurrences = await OccurrencesAsync(connection, command, query.From, query.To, query.Service, query.Environment, query.Fingerprints, query.EventScope, query.SpanScope, cancellationToken);
        command.CommandText =
            $"""
            SELECT error_group, (epoch_us(seen) - $from_us) // $bucket_us AS bucket, count(*)
            FROM {occurrences}
            GROUP BY error_group, bucket
            ORDER BY error_group, bucket
            """;
        command.Parameters.Add(new DuckDBParameter("from_us", (query.From.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10));
        command.Parameters.Add(new DuckDBParameter("bucket_us", Math.Max(1, query.Bucket.Ticks / 10)));

        var buckets = new List<ErrorGroupBucket>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            buckets.Add(new ErrorGroupBucket(reader.GetString(0), (int)reader.GetInt64(1), reader.GetInt64(2)));
        }

        return buckets;
    }

    /// <summary>A sample trace read as <c>trace/span</c>.</summary>
    internal static (string? TraceId, string? SpanId) SampleTrace(string? sample)
    {
        if (sample is null)
        {
            return (null, null);
        }

        var slash = sample.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? (sample, null) : (sample[..slash], slash == sample.Length - 1 ? null : sample[(slash + 1)..]);
    }

    /// <summary>
    /// The relation (aliased) of every occurrence in the range: <c>error_group, seen, service, id, trace_id, span_id</c>, events
    /// (with their id) then spans (id NULL), each from its hot table and the segments overlapping the range. Adds its
    /// parameters to <paramref name="command"/>.
    /// </summary>
    private async Task<string> OccurrencesAsync(
        DuckDBConnection connection, DuckDBCommand command, DateTimeOffset from, DateTimeOffset to, string? service, string? environment,
        IReadOnlyList<string>? fingerprints, Predicate? eventScope, Predicate? spanScope, CancellationToken cancellationToken)
    {
        var range = new EventSearch { From = from, To = to };
        var segments = await FetchAsync(await ListSegmentsToSearchAsync(connection, range, cancellationToken), cancellationToken);
        var spanSegments = await FetchAsync(await ListSegmentsToSearchAsync(connection, range, cancellationToken, SpanSignal.Catalog), cancellationToken);
        var (events, _) = new QuerySource([], segments).Relation(this, hot: true, segments);
        var spans = spanSegments.Count == 0
            ? "spans"
            : $"(SELECT {SpanColumns} FROM spans UNION ALL SELECT {SpanColumns} FROM {SegmentRows(SpanSignal, spanSegments.Select(s => (s.Path, s.Format)))}) AS s";

        var conditions = new List<string> { "error_group IS NOT NULL" };
        if (service is not null)
        {
            conditions.Add("service = $service");
            command.Parameters.Add(new DuckDBParameter("service", service));
        }

        if (environment is not null)
        {
            conditions.Add("environment = $environment");
            command.Parameters.Add(new DuckDBParameter("environment", environment));
        }

        if (fingerprints is not null)
        {
            // `=` or `IN` (each bound), not list_contains: comparisons let Parquet statistics skip row groups.
            var names = new List<string>(fingerprints.Count);
            foreach (var fingerprint in fingerprints.Distinct(StringComparer.Ordinal))
            {
                var name = "fp" + names.Count.ToString(CultureInfo.InvariantCulture);
                names.Add("$" + name);
                command.Parameters.Add(new DuckDBParameter(name, fingerprint));
            }

            conditions.Add(names.Count switch
            {
                0 => "FALSE",
                1 => $"error_group = {names[0]}",
                _ => $"error_group IN ({string.Join(", ", names)})",
            });
        }

        AddTimeParameters(command, from, to);
        var where = string.Join(" AND ", conditions);
        // A caller's scope, on each half: the relations have every column (the JSON whole, also in shredded segments).
        string Scope(Predicate? scope, string prefix, TqlTarget target)
        {
            if (scope is null)
            {
                return "";
            }

            var translated = SqlTranslator.Translate(scope, DuckDbDialect.Instance, prefix, target);
            foreach (var parameter in translated.Parameters)
            {
                command.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
            }

            return $" AND ({translated.Sql})";
        }

        return
            $"""
            (SELECT error_group, timestamp AS seen, service, id, trace_id, span_id FROM {events}
             WHERE timestamp >= $from AND timestamp < $to AND {where}{Scope(eventScope, "escope", TqlTarget.Events)}
             UNION ALL
             SELECT error_group, start AS seen, service, NULL::UUID AS id, trace_id, span_id FROM {spans}
             WHERE start >= $from AND start < $to AND {where}{Scope(spanScope, "sscope", TqlTarget.Spans)}) AS o
            """;
    }
}
