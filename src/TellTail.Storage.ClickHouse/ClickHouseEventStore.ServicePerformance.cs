using System.Data.Common;
using System.Globalization;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

// Service performance: requests per service and operation, both periods in one pass (see IServicePerformanceQuery).
public sealed partial class ClickHouseEventStore : IServicePerformanceQuery
{
    // A request: a server or consumer span, or a root (no parent, or itself as its parent).
    private const string IsRequest =
        $"(kind IN ('{SpanKinds.Server}', '{SpanKinds.Consumer}') OR parent_span_id IS NULL OR parent_span_id = span_id)";

    /// <summary>
    /// Past this many bytes, a service performance query's deduplicating aggregation, its aggregation by service, name
    /// or step, and the sort that ranks the services or operations spill to disk rather than hold every request (or row)
    /// in memory (the sort's limit is shared across its streams, and it spills whatever the server's free memory).
    /// <see cref="ClickHouseOptions.ServicePerformanceSpillBytes"/>; 0 sends no limit (the server's settings decide).
    /// Settable so tests run the spilling paths on a few spans.
    /// </summary>
    internal long ServicePerformanceSpillBytes { get; set; } = ClickHouseOptions.DefaultSpillBytes;

    public async Task<IReadOnlyList<RequestStatsRow>> GetServicesAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default) =>
        (await GetRequestStatsAsync(query, "request_service", null, cancellationToken)).Rows;

    /// <inheritdoc />
    public async Task<ServiceOperationStats> GetOperationsAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default)
    {
        var (rows, total, selected) = await GetRequestStatsAsync(Required(query) with { Operation = null }, "request_name", query.Operation, cancellationToken);
        return new ServiceOperationStats(
            rows, (total ?? new RequestStatsRow(null, RequestStats.None, RequestStats.None)) with { Name = query.Service }, selected);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LatencyBucket>> GetLatencyHistogramAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default)
    {
        var parameters = new ClickHouseParameterCollection();
        var requests = Requests(Required(query), query.PreviousFrom, parameters);
        var sql =
            $$"""
            SELECT {{LatencyBuckets.Sql("request_duration")}} AS bucket,
                   countIf(is_current) AS current_requests,
                   countIf(NOT is_current) AS previous_requests
            FROM ({{requests}})
            GROUP BY bucket
            """;

        return await ReadAsync(sql, parameters, async reader =>
        {
            var counts = new List<(int, long, long)>();
            while (await reader.ReadAsync(cancellationToken))
            {
                counts.Add((
                    Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture)));
            }

            return LatencyBuckets.Fill(counts);
        }, cancellationToken, settings: PerformanceSettings());
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RequestStatsPoint>> GetRequestSeriesAsync(
        ServicePerformanceQuery query, TimeSpan step, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(step, TimeSpan.FromMicroseconds(1));
        var stepMicros = (long)step.TotalMicroseconds;
        var fromMicros = (query.From.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;
        var parameters = new ClickHouseParameterCollection();
        var requests = Requests(Required(query), query.From, parameters);
        parameters.AddParameter("perf_from_us", fromMicros);
        parameters.AddParameter("perf_step_us", stepMicros);
        var sql =
            $$"""
            SELECT intDiv(toUnixTimestamp64Micro(request_start) - {perf_from_us:Int64}, {perf_step_us:Int64}) AS step_index,
                   count() AS requests,
                   countIf(request_status = '{{SpanStatuses.Error}}') AS errors,
                   quantilesExactInclusive(0.5, 0.95, 0.99)(toFloat64(request_duration)) AS latency
            FROM ({{requests}})
            GROUP BY step_index
            ORDER BY step_index
            """;

        return await ReadAsync(sql, parameters, async reader =>
        {
            var points = new List<RequestStatsPoint>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var index = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
                var start = DateTimeOffset.UnixEpoch.AddTicks((fromMicros + index * stepMicros) * 10);
                points.Add(new RequestStatsPoint(start, ReadStats(reader, 1)));
            }

            return points;
        }, cancellationToken, settings: PerformanceSettings());
    }

    /// <summary>
    /// Per service or name: both periods' numbers in one aggregation, conditional on the period (the If combinators);
    /// the first <see cref="ServicePerformanceQuery.Limit"/> rows in order. For operations, also the whole service's row
    /// (a grouping set without the key, so the requests are read and deduplicated once) and the selected operation's,
    /// ranked apart so neither counts toward the limit or is cut off by it.
    /// </summary>
    private async Task<(IReadOnlyList<RequestStatsRow> Rows, RequestStatsRow? Total, RequestStatsRow? Selected)> GetRequestStatsAsync(
        ServicePerformanceQuery query, string key, string? selected, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        var requests = Requests(query, query.PreviousFrom, parameters);
        parameters.AddParameter("perf_limit", query.Limit);
        // grouping() is 1 on the row aggregated over every name (the standard's meaning, pinned by the setting).
        var operations = key == "request_name";
        var (isTotal, grouping) = operations
            ? ("grouping(request_name) = 1", "GROUPING SETS ((request_name), ())")
            : ("toUInt8(0)", key);
        var pick = "";
        if (selected is not null)
        {
            pick = " OR (NOT is_total AND row_key = {perf_selected:String})";
            parameters.AddParameter("perf_selected", selected);
        }
        var order = query.Sort switch
        {
            RequestSort.Errors => "toFloat64(current_errors)",
            RequestSort.ErrorRate => "current_errors / current_requests",
            RequestSort.P50 => "current_latency[1]",
            RequestSort.P95 => "current_latency[2]",
            RequestSort.P99 => "current_latency[3]",
            _ => "toFloat64(current_requests)",
        };

        // Without requests in a period, its quantiles are NaN (read as null); rows with none in the range sort last. The
        // ranking's frame is the row itself (row_number ignores it): with the default frame, from the partition's start,
        // the window keeps every row of the partition (one of two: is_total) in memory, sorted to disk or not.
        var sql =
            $$"""
            SELECT row_key, is_total, position <= {perf_limit:UInt32} AS listed,
                   current_requests, current_errors, current_latency, previous_requests, previous_errors, previous_latency
            FROM (
                SELECT *, row_number() OVER (
                           PARTITION BY is_total
                           ORDER BY current_requests = 0, if(current_requests > 0, {{order}}, 0) DESC,
                                    previous_requests DESC, row_key ASC NULLS FIRST
                           ROWS BETWEEN CURRENT ROW AND CURRENT ROW) AS position
                FROM (
                    SELECT {{key}} AS row_key, {{isTotal}} AS is_total,
                           countIf(is_current) AS current_requests,
                           countIf(is_current AND request_status = '{{SpanStatuses.Error}}') AS current_errors,
                           quantilesExactInclusiveIf(0.5, 0.95, 0.99)(toFloat64(request_duration), is_current) AS current_latency,
                           countIf(NOT is_current) AS previous_requests,
                           countIf(NOT is_current AND request_status = '{{SpanStatuses.Error}}') AS previous_errors,
                           quantilesExactInclusiveIf(0.5, 0.95, 0.99)(toFloat64(request_duration), NOT is_current) AS previous_latency
                    FROM ({{requests}})
                    GROUP BY {{grouping}}
                )
            )
            WHERE is_total OR position <= {perf_limit:UInt32}{{pick}}
            ORDER BY is_total, position
            """;

        // The ranking sorts one row per name: few for most services, but one per request when names carry URLs or ids. Its
        // sort spills past ServicePerformanceSpillBytes, whatever the server's free memory, and merges back in small blocks
        // (ReadSpillingSortAsync): with long names, a few rows fill a default block.
        return await ReadSpillingSortAsync(sql, parameters, async reader =>
        {
            var rows = new List<RequestStatsRow>();
            RequestStatsRow? total = null, chosen = null;
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new RequestStatsRow(NullableString(reader, 0), ReadStats(reader, 3), ReadStats(reader, 6));
                if (Convert.ToBoolean(reader.GetValue(1), CultureInfo.InvariantCulture))
                {
                    total = row;
                    continue;
                }

                if (Convert.ToBoolean(reader.GetValue(2), CultureInfo.InvariantCulture))
                {
                    rows.Add(row);
                }

                if (selected is not null && row.Name == selected)
                {
                    chosen = row;
                }
            }

            return ((IReadOnlyList<RequestStatsRow>)rows, total, chosen);
        }, PerformanceSettings(ranked: true), smallSortBlocks: true, cancellationToken, sortByBytes: ServicePerformanceSpillBytes > 0,
            threadsFor: ServicePerformanceSpillBytes);
    }

    // The query settings of a service performance read: the deduplicating GROUP BY and the outer aggregation spill to
    // disk past ServicePerformanceSpillBytes (as the service map's, query settings rather than a SETTINGS clause), and so
    // does a ranked read's sort. On a server whose aggregations don't measure their own size, the aggregation by service
    // or name, fed by the merge of the deduplication's spilled files, spills by its keys rather than after each block it
    // receives, in a ranked read (SpillAggregationsByKeys): ranking 250,000 operations with 2 KiB names at a 32 MiB limit
    // on 25.8 (4 cores) wrote 61 files rather than 322, and peaked at 304 rather than 402 to 412 MiB, in half the time.
    // The series and the histogram aggregate a few steps or buckets, which never reach its keys. A ranked read goes
    // through ReadSpillingSortAsync, which a server that rejects those settings gets again without them.
    private Dictionary<string, object> PerformanceSettings(bool ranked = false)
    {
        var settings = new Dictionary<string, object>();
        if (ServicePerformanceSpillBytes > 0)
        {
            settings["max_bytes_before_external_group_by"] = ServicePerformanceSpillBytes;
            if (ranked)
            {
                settings["max_bytes_before_external_sort"] = ServicePerformanceSpillBytes;
            }
        }

        if (ranked)
        {
            settings["force_grouping_standard_compatibility"] = 1;
            AddAggregationSpill(settings, ServicePerformanceSpillBytes);
        }

        AddTwoLevelAggregation(settings);
        return settings;
    }

    /// <summary>
    /// The requests (of the service and operation when set) starting in [<paramref name="from"/>,
    /// <see cref="ServicePerformanceQuery.To"/>), each once (its first copy, as <see cref="GetTraceAsync(string, int, CancellationToken)"/>: a GROUP BY
    /// rather than a sort), as request_service, request_name, request_start, request_duration, request_status and
    /// is_current (in the range rather than the previous period). The table's order (service, start) prunes by service.
    /// </summary>
    private static string Requests(ServicePerformanceQuery query, DateTimeOffset from, ClickHouseParameterCollection parameters)
    {
        parameters.AddParameter("perf_window_from", StoredMicroseconds(from));
        parameters.AddParameter("perf_from", StoredMicroseconds(query.From));
        parameters.AddParameter("perf_to", StoredMicroseconds(query.To));
        var conditions = new List<string>
        {
            "start >= {perf_window_from:DateTime64(9, 'UTC')}",
            "start < {perf_to:DateTime64(9, 'UTC')}",
            IsRequest,
        };
        if (query.Service is not null)
        {
            conditions.Add("service = {perf_service:String}");
            parameters.AddParameter("perf_service", query.Service);
        }

        if (query.Operation is not null)
        {
            conditions.Add("name = {perf_operation:String}");
            parameters.AddParameter("perf_operation", query.Operation);
        }

        // The caller's scope, before the copies are told apart: the first copy counted is the first the caller may read.
        if (query.Scope is not null)
        {
            var scope = SqlTranslator.Translate(query.Scope, ClickHouseDialect.Instance, "scope", TqlTarget.Spans);
            conditions.Add($"({scope.Sql})");
            AddParameters(parameters, scope.Parameters);
        }

        // Aliases differ from column names: ClickHouse substitutes an alias wherever its name appears in the query.
        // copy: the first copy's (service, name, start, duration, status), the service a plain Nullable(String).
        return
            $$"""
            SELECT CAST(tupleElement(copy, 1) AS Nullable(String)) AS request_service, tupleElement(copy, 2) AS request_name,
                   tupleElement(copy, 3) AS request_start, tupleElement(copy, 4) AS request_duration,
                   CAST(tupleElement(copy, 5) AS String) AS request_status,
                   request_start >= {perf_from:DateTime64(9, 'UTC')} AS is_current
            FROM (
                SELECT argMin(
                           tuple(service, name, start, duration_ns, status),
                           tuple(ingested_at, start, duration_ns, status, isNull(parent_span_id), ifNull(parent_span_id, ''),
                                 name, isNull(service), ifNull(service, ''))) AS copy
                FROM spans
                WHERE {{string.Join(" AND ", conditions)}}
                GROUP BY trace_id, span_id
            )
            """;
    }

    private static ServicePerformanceQuery Required(ServicePerformanceQuery query) =>
        query.Service is null ? throw new ArgumentException("A service is required.", nameof(query)) : query;

    // Requests, errors and the quantiles array at ordinal, ordinal + 1 and ordinal + 2; percentiles null without requests.
    private static RequestStats ReadStats(DbDataReader reader, int ordinal)
    {
        var requests = Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
        var errors = Convert.ToInt64(reader.GetValue(ordinal + 1), CultureInfo.InvariantCulture);
        var latency = (double[])reader.GetValue(ordinal + 2);
        return requests == 0 || latency.Length < 3
            ? RequestStats.None with { Requests = requests, Errors = errors }
            : new RequestStats(requests, errors, latency[0], latency[1], latency[2]);
    }
}
