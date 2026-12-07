using System.Data.Common;
using System.Globalization;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Traces;

namespace TellTail.Storage.ClickHouse;

// Service performance: requests per service and operation, both periods in one pass (see IServicePerformanceQuery).
public sealed partial class ClickHouseEventStore : IServicePerformanceQuery
{
    // Stored span starts lie in the range a Date holds (ingest refuses others), so the bounds are clamped to it: they then
    // always prune partitions (no identity()), and stay in DateTime64's range. (The service map clamps the same way.)
    private static readonly DateTimeOffset PerformanceStoredFrom = DateTimeOffset.UnixEpoch;
    private static readonly DateTimeOffset PerformanceStoredTo = new(2149, 6, 7, 0, 0, 0, TimeSpan.Zero);

    // A request: a server or consumer span, or a root (no parent, or itself as its parent).
    private const string IsRequest =
        $"(kind IN ('{SpanKinds.Server}', '{SpanKinds.Consumer}') OR parent_span_id IS NULL OR parent_span_id = span_id)";

    /// <summary>
    /// Past this many bytes, a service performance query's deduplicating aggregation spills to disk rather than hold
    /// every request of its window in memory. Settable so tests run the spilling path on a few spans.
    /// </summary>
    internal long ServicePerformanceSpillBytes { get; set; } = 512L * 1024 * 1024;

    public Task<IReadOnlyList<RequestStatsRow>> GetServicesAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default) =>
        GetRequestStatsAsync(query, "request_service", cancellationToken);

    public Task<IReadOnlyList<RequestStatsRow>> GetOperationsAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default) =>
        GetRequestStatsAsync(Required(query) with { Operation = null }, "request_name", cancellationToken);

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
            {{Spill}}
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
        }, cancellationToken);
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
            {{Spill}}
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
        }, cancellationToken);
    }

    // Per service or name: both periods' numbers in one aggregation, conditional on the period (the If combinators).
    private async Task<IReadOnlyList<RequestStatsRow>> GetRequestStatsAsync(
        ServicePerformanceQuery query, string key, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        var requests = Requests(query, query.PreviousFrom, parameters);
        parameters.AddParameter("perf_limit", query.Limit);
        var order = query.Sort switch
        {
            RequestSort.Errors => "toFloat64(current_errors)",
            RequestSort.ErrorRate => "current_errors / current_requests",
            RequestSort.P50 => "current_latency[1]",
            RequestSort.P95 => "current_latency[2]",
            RequestSort.P99 => "current_latency[3]",
            _ => "toFloat64(current_requests)",
        };

        // Without requests in a period, its quantiles are NaN (read as null); rows with none in the range sort last.
        var sql =
            $$"""
            SELECT {{key}} AS row_key,
                   countIf(is_current) AS current_requests,
                   countIf(is_current AND request_status = '{{SpanStatuses.Error}}') AS current_errors,
                   quantilesExactInclusiveIf(0.5, 0.95, 0.99)(toFloat64(request_duration), is_current) AS current_latency,
                   countIf(NOT is_current) AS previous_requests,
                   countIf(NOT is_current AND request_status = '{{SpanStatuses.Error}}') AS previous_errors,
                   quantilesExactInclusiveIf(0.5, 0.95, 0.99)(toFloat64(request_duration), NOT is_current) AS previous_latency
            FROM ({{requests}})
            GROUP BY row_key
            ORDER BY current_requests = 0, if(current_requests > 0, {{order}}, 0) DESC,
                     previous_requests DESC, row_key ASC NULLS FIRST
            LIMIT {perf_limit:UInt32}
            {{Spill}}
            """;

        return await ReadAsync(sql, parameters, async reader =>
        {
            var rows = new List<RequestStatsRow>();
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new RequestStatsRow(NullableString(reader, 0), ReadStats(reader, 1), ReadStats(reader, 4)));
            }

            return rows;
        }, cancellationToken);
    }

    // The deduplicating GROUP BY and the outer aggregation spill to disk past ServicePerformanceSpillBytes. A number
    // computed here, never request text.
    private string Spill =>
        $"SETTINGS max_bytes_before_external_group_by = {ServicePerformanceSpillBytes.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// The requests (of the service and operation when set) starting in [<paramref name="from"/>,
    /// <see cref="ServicePerformanceQuery.To"/>), each once (its first copy, as <see cref="GetTraceAsync"/>: a GROUP BY
    /// rather than a sort), as request_service, request_name, request_start, request_duration, request_status and
    /// is_current (in the range rather than the previous period). The table's order (service, start) prunes by service.
    /// </summary>
    private static string Requests(ServicePerformanceQuery query, DateTimeOffset from, ClickHouseParameterCollection parameters)
    {
        static DateTime Clamp(DateTimeOffset time) =>
            Microseconds(time < PerformanceStoredFrom ? PerformanceStoredFrom : time > PerformanceStoredTo ? PerformanceStoredTo : time);

        parameters.AddParameter("perf_window_from", Clamp(from));
        parameters.AddParameter("perf_from", Clamp(query.From));
        parameters.AddParameter("perf_to", Clamp(query.To));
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
