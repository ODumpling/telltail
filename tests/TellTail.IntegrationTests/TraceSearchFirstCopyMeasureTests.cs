using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Traces;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>
/// TEMPORARY (#317, removed before merge): the trace search's first-copy step as a sort (ORDER BY ... LIMIT 1 BY) and as
/// a GROUP BY with argMin, side by side on the same spans: their results compared, their time and memory reported.
/// </summary>
public sealed class TraceSearchFirstCopyMeasureTests(ClickHouseBackend fixture) : IClassFixture<ClickHouseBackend>
{
    private const string Key =
        "tuple(ingested_at, start, duration_ns, status, isNull(parent_span_id), ifNull(parent_span_id, ''), name, isNull(service), ifNull(service, ''))";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Sorted(string order, string condition) =>
        $$"""
        SELECT trace_id,
               min(start) AS trace_start,
               toInt64(least(max(toInt128(toUnixTimestamp64Nano(start)) + duration_ns) - toInt128(toUnixTimestamp64Nano(min(start))),
                             toInt128(9223372036854775807))) AS trace_duration,
               argMin(tuple(name, service), tuple(parent_span_id IS NOT NULL, start)) AS root,
               count() AS span_count,
               countIf(status = 'Error') AS error_count,
               max(parent_span_id IS NULL) AS has_root
        FROM (
            SELECT trace_id, span_id, parent_span_id, name, service, start, duration_ns, status,
                   {{condition}} AS is_match
            FROM spans
            WHERE trace_id IN (SELECT DISTINCT trace_id FROM spans WHERE {{condition}})
            ORDER BY trace_id, span_id, ingested_at, start, duration_ns, status, parent_span_id NULLS LAST, name, service NULLS LAST
            LIMIT 1 BY trace_id, span_id
        )
        GROUP BY trace_id
        HAVING max(is_match)
        ORDER BY {{order}}
        LIMIT 101
        """;

    private static string Grouped(string order, string condition) =>
        $$"""
        SELECT trace_id,
               min(span_start) AS trace_start,
               toInt64(least(max(toInt128(toUnixTimestamp64Nano(span_start)) + span_duration) - toInt128(toUnixTimestamp64Nano(min(span_start))),
                             toInt128(9223372036854775807))) AS trace_duration,
               argMin(tuple(span_name, span_service), tuple(isNotNull(span_parent), span_start)) AS root,
               count() AS span_count,
               countIf(span_status = 'Error') AS error_count,
               max(isNull(span_parent)) AS has_root
        FROM (
            SELECT trace_id, tupleElement(copy, 1) AS span_parent, tupleElement(copy, 2) AS span_name,
                   CAST(tupleElement(copy, 3) AS Nullable(String)) AS span_service, tupleElement(copy, 4) AS span_start,
                   tupleElement(copy, 5) AS span_duration, CAST(tupleElement(copy, 6) AS String) AS span_status,
                   tupleElement(copy, 7) AS span_match
            FROM (
                SELECT trace_id,
                       argMin(tuple(parent_span_id, name, service, start, duration_ns, status, {{condition}}), {{Key}}) AS copy
                FROM spans
                WHERE trace_id IN (SELECT DISTINCT trace_id FROM spans WHERE {{condition}})
                GROUP BY trace_id, span_id
            )
        )
        GROUP BY trace_id
        HAVING max(span_match)
        ORDER BY {{order}}
        LIMIT 101
        """;

    [Fact]
    public async Task Sort_and_group_by_give_the_same_traces_and_are_measured()
    {
        const int traces = 200_000;
        var database = "m" + Guid.NewGuid().ToString("N");
        var options = new ClickHouseOptions { ConnectionString = fixture.ConnectionString(database) };
        using var store = await ClickHouseEventStore.OpenAsync(options, Ct);
        using var ch = new ClickHouseClient(options.ConnectionString);

        // 200,000 traces of five spans with an attribute each, one in twenty resent later with other values: 1,050,000 rows.
        var t0 = DateTimeOffset.Parse("2026-12-03T12:00:00Z", CultureInfo.InvariantCulture);
        var batch = new List<Span>();
        for (var i = 1; i <= traces; i++)
        {
            var trace = i.ToString("x32", CultureInfo.InvariantCulture);
            var start = t0.AddMilliseconds(i * 3);
            for (var s = 1; s <= 5; s++)
            {
                var span = new Span
                {
                    TraceId = trace,
                    SpanId = s.ToString("x16", CultureInfo.InvariantCulture),
                    ParentSpanId = s == 1 ? null : (s - 1).ToString("x16", CultureInfo.InvariantCulture),
                    Name = s == 1 ? "GET /orders/{id}" : $"step {s}",
                    Kind = s == 1 ? SpanKinds.Server : SpanKinds.Internal,
                    Start = start.AddMilliseconds(s),
                    DurationNs = (100 - s) * 1_000_000L + (i % 997),
                    Status = (i + s) % 13 == 0 ? SpanStatuses.Error : SpanStatuses.Unset,
                    IngestedAt = t0,
                    Service = s <= 2 ? "api" : "db",
                    Attributes = new Dictionary<string, JsonElement> { ["http.route"] = JsonSerializer.SerializeToElement($"/orders/{i}") },
                    Resource = new Dictionary<string, string> { ["host"] = "a" },
                };
                batch.Add(span);
                if (i % 20 == 0 && s <= 2)
                {
                    batch.Add(span with { IngestedAt = t0.AddMinutes(1), DurationNs = 9_000_000_000, Status = SpanStatuses.Error, Service = "other" });
                }
            }

            if (batch.Count >= 100_000)
            {
                await store.AppendAsync(batch, Ct);
                batch.Clear();
            }
        }

        await store.AppendAsync(batch, Ct);

        var cases = new (string Name, string Order, string Condition)[]
        {
            ("newest, no filter", "trace_start DESC, trace_id DESC", "true"),
            ("longest, no filter", "trace_duration DESC, trace_id", "true"),
            ("newest, status = Error", "trace_start DESC, trace_id DESC", "status = 'Error'"),
        };
        var since = Convert.ToInt64(await ch.ExecuteScalarAsync("SELECT toUnixTimestamp64Micro(now64(6))", null, null, Ct), CultureInfo.InvariantCulture);
        foreach (var (name, order, condition) in cases)
        {
            for (var run = 1; run <= 3; run++)
            {
                var sorted = await RowsAsync(ch, Sorted(order, condition), $"317 sort | {name}", Ct);
                var grouped = await RowsAsync(ch, Grouped(order, condition), $"317 group by | {name}", Ct);
                Assert.Equal(sorted, grouped);
                Assert.Equal(101, sorted.Count);
            }
        }

        await ch.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, Ct);
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("since", since);
        using var reader = await ch.ExecuteReaderAsync(
            """
            SELECT log_comment, groupArray(query_duration_ms), groupArray(intDiv(memory_usage, 1048576)),
                   groupArray(ProfileEvents['ExternalSortWritePart']), groupArray(ProfileEvents['ExternalAggregationWritePart'])
            FROM system.query_log
            WHERE type = 'QueryFinish' AND current_database = currentDatabase() AND log_comment LIKE '317 %'
              AND toUnixTimestamp64Micro(event_time_microseconds) >= {since:Int64}
            GROUP BY log_comment
            ORDER BY log_comment
            """,
            parameters, null, Ct);
        while (await reader.ReadAsync(Ct))
        {
            ClickHouseQueryLog.Note($"#317 measure ({traces * 5 + traces / 20 * 2} rows): {reader.GetString(0)}",
                $"ms {Join(reader.GetValue(1))}, MiB {Join(reader.GetValue(2))}, sort parts {Join(reader.GetValue(3))}, aggregation parts {Join(reader.GetValue(4))}");
        }

        static string Join(object values) => string.Join(" ", ((System.Collections.IEnumerable)values).Cast<object>());
    }

    private static async Task<List<string>> RowsAsync(ClickHouseClient ch, string sql, string comment, CancellationToken cancellationToken)
    {
        var rows = new List<string>();
        using var reader = await ch.ExecuteReaderAsync($"{sql}\nSETTINGS log_comment = '{comment}'", null, null, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i) switch
            {
                ITuple t => string.Join(",", Enumerable.Range(0, t.Length).Select(k => t[k]?.ToString() ?? "null")),
                var v => Convert.ToString(v, CultureInfo.InvariantCulture),
            })));
        }

        return rows;
    }
}
