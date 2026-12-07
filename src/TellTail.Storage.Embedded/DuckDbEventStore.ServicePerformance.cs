using System.Data.Common;
using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Core.Traces;

namespace TellTail.Storage.Embedded;

// Service performance: requests per service and operation, both periods in one pass (see IServicePerformanceQuery).
public sealed partial class DuckDbEventStore : IServicePerformanceQuery
{
    // A request: a server or consumer span, or a root (no parent, or itself as its parent).
    private const string IsRequest =
        $"(kind IN ('{SpanKinds.Server}', '{SpanKinds.Consumer}') OR parent_span_id IS NULL OR parent_span_id = span_id)";

    public Task<IReadOnlyList<RequestStatsRow>> GetServicesAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default) =>
        GetRequestStatsAsync(query, "service", cancellationToken);

    public Task<IReadOnlyList<RequestStatsRow>> GetOperationsAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default) =>
        GetRequestStatsAsync(Required(query) with { Operation = null }, "name", cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<LatencyBucket>> GetLatencyHistogramAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default)
    {
        return await ReadRequestsAsync(Required(query), query.PreviousFrom,
            requests =>
                $"""
                SELECT {LatencyBuckets.Sql("duration_ns")} AS bucket,
                       count(*) FILTER (WHERE start >= $perf_from) AS current_requests,
                       count(*) FILTER (WHERE start < $perf_from) AS previous_requests
                FROM ({requests})
                GROUP BY bucket
                """,
            static (_, _) => { },
            async reader =>
            {
                var counts = new List<(int, long, long)>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    counts.Add((reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2)));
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
        var fromMicros = EpochMicros(query.From);
        return await ReadRequestsAsync(Required(query), query.From,
            requests =>
                $"""
                SELECT (epoch_us(start) - $perf_from_us) // $perf_step_us AS step_index,
                       count(*) AS requests,
                       count(*) FILTER (WHERE status = '{SpanStatuses.Error}') AS errors,
                       quantile_cont(CAST(duration_ns AS DOUBLE), [0.5, 0.95, 0.99]) AS latency
                FROM ({requests})
                GROUP BY step_index
                ORDER BY step_index
                """,
            (command, _) =>
            {
                command.Parameters.Add(new DuckDBParameter("perf_from_us", fromMicros));
                command.Parameters.Add(new DuckDBParameter("perf_step_us", stepMicros));
            },
            async reader =>
            {
                var points = new List<RequestStatsPoint>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    var start = DateTimeOffset.UnixEpoch.AddTicks((fromMicros + reader.GetInt64(0) * stepMicros) * 10);
                    points.Add(new RequestStatsPoint(start, ReadStats(reader, 1)));
                }

                return points;
            }, cancellationToken);
    }

    // Per key column (service or name): both periods' numbers in one aggregation, conditional on the period.
    private async Task<IReadOnlyList<RequestStatsRow>> GetRequestStatsAsync(
        ServicePerformanceQuery query, string key, CancellationToken cancellationToken)
    {
        var order = query.Sort switch
        {
            RequestSort.Errors => "current_errors",
            RequestSort.ErrorRate => "CAST(current_errors AS DOUBLE) / current_requests",
            RequestSort.P50 => "current_latency[1]",
            RequestSort.P95 => "current_latency[2]",
            RequestSort.P99 => "current_latency[3]",
            _ => "current_requests",
        };

        return await ReadRequestsAsync(query, query.PreviousFrom,
            requests =>
                $"""
                SELECT {key} AS row_key,
                       count(*) FILTER (WHERE start >= $perf_from) AS current_requests,
                       count(*) FILTER (WHERE start >= $perf_from AND status = '{SpanStatuses.Error}') AS current_errors,
                       quantile_cont(CAST(duration_ns AS DOUBLE), [0.5, 0.95, 0.99]) FILTER (WHERE start >= $perf_from) AS current_latency,
                       count(*) FILTER (WHERE start < $perf_from) AS previous_requests,
                       count(*) FILTER (WHERE start < $perf_from AND status = '{SpanStatuses.Error}') AS previous_errors,
                       quantile_cont(CAST(duration_ns AS DOUBLE), [0.5, 0.95, 0.99]) FILTER (WHERE start < $perf_from) AS previous_latency
                FROM ({requests})
                GROUP BY row_key
                ORDER BY current_requests = 0, CASE WHEN current_requests > 0 THEN {order} END DESC NULLS LAST,
                         previous_requests DESC, row_key NULLS FIRST
                LIMIT $perf_limit
                """,
            (command, _) => command.Parameters.Add(new DuckDBParameter("perf_limit", query.Limit)),
            async reader =>
            {
                var rows = new List<RequestStatsRow>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    rows.Add(new RequestStatsRow(GetNullableString(reader, 0), ReadStats(reader, 1), ReadStats(reader, 4)));
                }

                return rows;
            }, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="select"/> over the requests (of the service and operation when set)
    /// starting in [<paramref name="from"/>, <see cref="ServicePerformanceQuery.To"/>), each once (its first copy): hot
    /// spans plus the span segments that overlap that window. <c>$perf_from</c> is bound to the range's start.
    /// </summary>
    private async Task<T> ReadRequestsAsync<T>(
        ServicePerformanceQuery query, DateTimeOffset from, Func<string, string> select,
        Action<DuckDBCommand, ServicePerformanceQuery> bind, Func<DbDataReader, Task<T>> read, CancellationToken cancellationToken)
    {
        using var lease = _reaper.Enter();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var segments = await ListSegmentsToSearchAsync(
            connection, new EventSearch { From = from, To = query.To }, cancellationToken, SpanSignal.Catalog);
        const string Columns = "trace_id, span_id, parent_span_id, name, kind, start, duration_ns, status, service, ingested_at";
        var source = segments.Count == 0
            ? $"SELECT {Columns} FROM spans"
            : $"SELECT {Columns} FROM spans UNION ALL SELECT {Columns} FROM read_parquet([{string.Join(", ", segments.Select(f => Literal(FullPath(f.Path))))}])";

        await using var command = connection.CreateCommand();
        var conditions = new List<string> { "start >= $perf_window_from", "start < $perf_to", IsRequest };
        if (query.Service is not null)
        {
            conditions.Add("service = $perf_service");
            command.Parameters.Add(new DuckDBParameter("perf_service", query.Service));
        }

        if (query.Operation is not null)
        {
            conditions.Add("name = $perf_operation");
            command.Parameters.Add(new DuckDBParameter("perf_operation", query.Operation));
        }

        var requests =
            $"""
            SELECT service, name, start, duration_ns, status FROM ({source})
            WHERE {string.Join(" AND ", conditions)}
            QUALIFY row_number() OVER (PARTITION BY trace_id, span_id ORDER BY {FirstCopyOrder}) = 1
            """;
        command.CommandText = select(requests);
        command.Parameters.Add(new DuckDBParameter("perf_window_from", from));
        command.Parameters.Add(new DuckDBParameter("perf_from", query.From));
        command.Parameters.Add(new DuckDBParameter("perf_to", query.To));
        bind(command, query);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await read(reader);
    }

    // Requests, errors and the latency list at ordinal, ordinal + 1 and ordinal + 2; percentiles null without requests.
    private static RequestStats ReadStats(DbDataReader reader, int ordinal)
    {
        var requests = reader.GetInt64(ordinal);
        if (requests == 0 || reader.IsDBNull(ordinal + 2))
        {
            return RequestStats.None with { Requests = requests, Errors = reader.GetInt64(ordinal + 1) };
        }

        var latency = reader.GetFieldValue<List<double>>(ordinal + 2);
        return new RequestStats(requests, reader.GetInt64(ordinal + 1), latency[0], latency[1], latency[2]);
    }

    private static ServicePerformanceQuery Required(ServicePerformanceQuery query) =>
        query.Service is null ? throw new ArgumentException("A service is required.", nameof(query)) : query;

    private static long EpochMicros(DateTimeOffset time) => (time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;
}
