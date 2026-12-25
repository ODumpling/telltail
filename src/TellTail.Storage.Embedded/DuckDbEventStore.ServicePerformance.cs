using System.Data.Common;
using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.Embedded;

// Service performance: requests per service and operation, both periods in one pass (see IServicePerformanceQuery).
public sealed partial class DuckDbEventStore : IServicePerformanceQuery
{
    // A request: a server or consumer span, or a root (no parent, or itself as its parent).
    private const string IsRequest =
        $"(kind IN ('{SpanKinds.Server}', '{SpanKinds.Consumer}') OR parent_span_id IS NULL OR parent_span_id = span_id)";

    public async Task<IReadOnlyList<RequestStatsRow>> GetServicesAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default) =>
        (await GetRequestStatsAsync(query, "service", null, cancellationToken)).Rows;

    /// <inheritdoc />
    public async Task<ServiceOperationStats> GetOperationsAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default)
    {
        var (rows, total, selected) = await GetRequestStatsAsync(Required(query) with { Operation = null }, "name", query.Operation, cancellationToken);
        return new ServiceOperationStats(
            rows, (total ?? new RequestStatsRow(null, RequestStats.None, RequestStats.None)) with { Name = query.Service }, selected);
    }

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

    /// <summary>
    /// Per key column (service or name): both periods' numbers in one aggregation, conditional on the period; the first
    /// <see cref="ServicePerformanceQuery.Limit"/> rows in order. For operations (<paramref name="selected"/> given, or
    /// not), also the whole service's row (a grouping set without the key, so the requests are read and deduplicated
    /// once) and the selected operation's, ranked apart so neither counts toward the limit or is cut off by it.
    /// </summary>
    private async Task<(IReadOnlyList<RequestStatsRow> Rows, RequestStatsRow? Total, RequestStatsRow? Selected)> GetRequestStatsAsync(
        ServicePerformanceQuery query, string key, string? selected, CancellationToken cancellationToken)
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
        var operations = key == "name";
        var (isTotal, grouping) = operations ? ("grouping(name) = 1", "GROUPING SETS ((name), ())") : ("false", key);
        var pick = selected is null ? "" : " OR (NOT is_total AND row_key = $perf_selected)";

        return await ReadRequestsAsync(query, query.PreviousFrom,
            requests =>
                $"""
                SELECT row_key, is_total, position <= $perf_limit AS listed,
                       current_requests, current_errors, current_latency, previous_requests, previous_errors, previous_latency
                FROM (
                    SELECT *, row_number() OVER (
                               PARTITION BY is_total
                               ORDER BY current_requests = 0, CASE WHEN current_requests > 0 THEN {order} END DESC NULLS LAST,
                                        previous_requests DESC, row_key NULLS FIRST) AS position
                    FROM (
                        SELECT {key} AS row_key, {isTotal} AS is_total,
                               count(*) FILTER (WHERE start >= $perf_from) AS current_requests,
                               count(*) FILTER (WHERE start >= $perf_from AND status = '{SpanStatuses.Error}') AS current_errors,
                               quantile_cont(CAST(duration_ns AS DOUBLE), [0.5, 0.95, 0.99]) FILTER (WHERE start >= $perf_from) AS current_latency,
                               count(*) FILTER (WHERE start < $perf_from) AS previous_requests,
                               count(*) FILTER (WHERE start < $perf_from AND status = '{SpanStatuses.Error}') AS previous_errors,
                               quantile_cont(CAST(duration_ns AS DOUBLE), [0.5, 0.95, 0.99]) FILTER (WHERE start < $perf_from) AS previous_latency
                        FROM ({requests})
                        GROUP BY {grouping}
                    )
                )
                WHERE is_total OR position <= $perf_limit{pick}
                ORDER BY is_total, position
                """,
            (command, _) =>
            {
                command.Parameters.Add(new DuckDBParameter("perf_limit", query.Limit));
                if (selected is not null)
                {
                    command.Parameters.Add(new DuckDBParameter("perf_selected", selected));
                }
            },
            async reader =>
            {
                var rows = new List<RequestStatsRow>();
                RequestStatsRow? total = null, chosen = null;
                while (await reader.ReadAsync(cancellationToken))
                {
                    var row = new RequestStatsRow(GetNullableString(reader, 0), ReadStats(reader, 3), ReadStats(reader, 6));
                    if (reader.GetBoolean(1))
                    {
                        total = row;
                        continue;
                    }

                    if (reader.GetBoolean(2))
                    {
                        rows.Add(row);
                    }

                    if (selected is not null && row.Name == selected)
                    {
                        chosen = row;
                    }
                }

                return ((IReadOnlyList<RequestStatsRow>)rows, total, chosen);
            }, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="select"/> over the requests (of the service and operation when set)
    /// starting in [<paramref name="from"/>, <see cref="ServicePerformanceQuery.To"/>), each once (its first copy): hot
    /// spans plus the span segments that overlap that window. <c>$perf_from</c> is bound to the range's start.
    /// </summary>
    private Task<T> ReadRequestsAsync<T>(
        ServicePerformanceQuery query, DateTimeOffset from, Func<string, string> select,
        Action<DuckDBCommand, ServicePerformanceQuery> bind, Func<DbDataReader, Task<T>> read, CancellationToken cancellationToken) =>
        RetryScanRaceAsync(() => ReadRequestsOnceAsync(query, from, select, bind, read, cancellationToken), cancellationToken);

    private async Task<T> ReadRequestsOnceAsync<T>(
        ServicePerformanceQuery query, DateTimeOffset from, Func<string, string> select,
        Action<DuckDBCommand, ServicePerformanceQuery> bind, Func<DbDataReader, Task<T>> read, CancellationToken cancellationToken)
    {
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var segments = await FetchAsync(await ListSegmentsToSearchAsync(
            connection, new EventSearch { From = from, To = query.To }, cancellationToken, SpanSignal.Catalog), cancellationToken);
        // Only the columns read, unless a scope is to be applied: it may read any (attributes, resource), and segments of
        // older formats store some of them otherwise (SegmentRows reads each as the current one).
        const string Columns = "trace_id, span_id, parent_span_id, name, kind, start, duration_ns, status, service, ingested_at";
        var scope = query.Scope is null ? null : SqlTranslator.Translate(query.Scope, DuckDbDialect.Instance, "scope", TqlTarget.Spans);
        var source = (segments.Count, scope) switch
        {
            (0, null) => $"SELECT {Columns} FROM spans",
            (_, null) => $"SELECT {Columns} FROM spans UNION ALL SELECT {Columns} FROM read_parquet([{string.Join(", ", segments.Select(f => Literal(FullPath(f.Path))))}])",
            (0, _) => $"SELECT {SpanColumns} FROM spans",
            _ => $"SELECT {SpanColumns} FROM spans UNION ALL SELECT {SpanColumns} FROM {SegmentRows(SpanSignal, segments.Select(f => (f.Path, f.Format)))}",
        };

        await using var command = connection.CreateCommand();
        var conditions = new List<string> { "start >= $perf_window_from", "start < $perf_to", IsRequest };
        if (scope is not null)
        {
            // Before the copies are told apart: the first copy counted is the first the caller may read.
            conditions.Add($"({scope.Sql})");
            foreach (var parameter in scope.Parameters)
            {
                command.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
            }
        }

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

        // Each request's first copy (FirstCopyOrder, as GetTraceAsync) by a GROUP BY rather than a sort, as the
        // ClickHouse store: arg_min over a key struct ordered as FirstCopyOrder, its nullable fields split into
        // (is null, value) so nulls sort last without comparing a null in a struct. Copies tied on the whole key are
        // alike in every column read.
        var requests =
            $"""
            SELECT copy.service AS service, copy.name AS name, copy.start AS start, copy.duration_ns AS duration_ns, copy.status AS status
            FROM (
                SELECT arg_min(
                           struct_pack(service := service, name := name, start := start, duration_ns := duration_ns, status := status),
                           struct_pack(k1 := ingested_at, k2 := start, k3 := duration_ns, k4 := status, k5 := parent_span_id IS NULL,
                                       k6 := coalesce(parent_span_id, ''), k7 := name, k8 := service IS NULL, k9 := coalesce(service, ''))) AS copy
                FROM ({source})
                WHERE {string.Join(" AND ", conditions)}
                GROUP BY trace_id, span_id
            )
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
