using System.Diagnostics;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.IntegrationTests;

// TEMPORARY (#210 measurements, removed before review): where ClickHouse spends its time on filters at the length limit,
// SQL shape by shape: EXPLAIN QUERY TREE (parsing and analysis), then the query itself. Each is stopped (and killed)
// after 20 s.
public abstract partial class StorageConformanceTests<TBackend>
{
    private static readonly string[] ExperimentShapes =
    [
        "events, as main",
        "events, as main, old analyzer",
        "trace, as main",
        "trace, as main, old analyzer",
        "events, columns in a subquery",
        "events, columns in a subquery, old analyzer",
        "events, columns in a subquery, no filter push down",
        "events, columns as WITH aliases",
        "events, filter selected over the columns",
        "trace, columns in subqueries (this branch)",
    ];

    public static TheoryData<int, int> ExperimentRows()
    {
        var rows = new TheoryData<int, int>();
        for (var f = 0; f < 5; f++)
        {
            for (var s = 0; s < ExperimentShapes.Length; s++)
            {
                rows.Add(f, s);
            }
        }

        return rows;
    }

    private static string ExperimentFilter(int f) => f switch
    {
        0 => UpToTheLimit(_ => "a=b"),
        1 => UpToTheLimit(i => $"a=b{i}"),
        2 => ModuloChains,
        3 => UpToTheLimit(_ => "a[*][?].b[*][?]=1"),
        _ => UpToTheLimit(i => $"a{i} = {i}"),
    };

    [Theory]
    [MemberData(nameof(ExperimentRows))]
    public async Task Trace_filter_shapes_on_ClickHouse(int f, int s)
    {
        if (Backend is not ClickHouseBackend)
        {
            return;
        }

        var filter = ExperimentFilter(f);
        var data = await TraceLimitDatasetAsync();
        var parsed = TqlParser.Parse(filter, TqlTarget.Spans);
        var u = SqlTranslator.Translate(parsed, ClickHouseDialect.Instance, target: TqlTarget.Spans);
        var b = SqlTranslator.Translate(parsed, ClickHouseDialect.Instance, target: TqlTarget.Spans, bindReads: true);
        var cols = string.Join(", ", b.Bindings.Select(x => $"{x.Expression} AS {x.Name}"));
        const string Order = "ingested_at, start, duration_ns, status, parent_span_id NULLS LAST, name, service NULLS LAST";
        static string Trace(string where, string source) =>
            $"""
            SELECT trace_id, min(start) AS trace_start, count() AS span_count FROM (
                SELECT trace_id, span_id, start, ({where}) AS is_match FROM {source}
                ORDER BY trace_id, span_id, {Order} LIMIT 1 BY trace_id, span_id
            ) GROUP BY trace_id HAVING max(is_match) ORDER BY trace_start DESC LIMIT 100
            """;

        var old = new Dictionary<string, object> { ["enable_analyzer"] = 0 };
        var name = ExperimentShapes[s];
        if (name.Contains("columns", StringComparison.Ordinal) && b.Bindings.Count == 0)
        {
            return;
        }

        var (sql, translated, extra) = s switch
        {
            0 => ($"SELECT count() FROM spans WHERE {u.Sql}", u, null),
            1 => ($"SELECT count() FROM spans WHERE {u.Sql}", u, old),
            2 => (Trace(u.Sql, $"spans WHERE trace_id IN (SELECT DISTINCT trace_id FROM spans WHERE {u.Sql})"), u, null),
            3 => (Trace(u.Sql, $"spans WHERE trace_id IN (SELECT DISTINCT trace_id FROM spans WHERE {u.Sql})"), u, old),
            4 => ($"SELECT count() FROM (SELECT *, {cols} FROM spans) WHERE {b.Sql}", b, null),
            5 => ($"SELECT count() FROM (SELECT *, {cols} FROM spans) WHERE {b.Sql}", b, old),
            6 => ($"SELECT count() FROM (SELECT *, {cols} FROM spans) WHERE {b.Sql}", b, new Dictionary<string, object> { ["query_plan_filter_push_down"] = 0 }),
            7 => ($"WITH {cols} SELECT count() FROM spans WHERE {b.Sql}", b, null),
            8 => ($"SELECT count() FROM (SELECT {b.Sql} AS m FROM (SELECT *, {cols} FROM spans)) WHERE m", b, null),
            _ => (Trace(b.Sql, $"(SELECT *, {cols} FROM spans WHERE trace_id IN (SELECT DISTINCT trace_id FROM (SELECT *, {cols} FROM spans) WHERE {b.Sql}))"), b, null),
        };

        var connection = data.Server.Services.GetRequiredService<IConfiguration>()["Storage:ClickHouse:ConnectionString"]!;
        using var client = new ClickHouseClient(connection);
        var results = new List<string> { $"SQL {sql.Length / 1024} KiB" };
        foreach (var (phase, text) in new[] { ("analysis (EXPLAIN QUERY TREE)", "EXPLAIN QUERY TREE " + sql), ("run", sql) })
        {
            var parameters = new ClickHouseParameterCollection();
            foreach (var p in translated.Parameters)
            {
                parameters.AddParameter(p.Name, p.Value);
            }

            var settings = new Dictionary<string, object>
            {
                ["max_query_size"] = 16 * 1024 * 1024,
                ["max_ast_elements"] = 5_000_000,
                ["max_expanded_ast_elements"] = 50_000_000,
                ["max_parser_backtracks"] = 20_000_000,
            };
            foreach (var (k, v) in extra ?? [])
            {
                settings[k] = v;
            }

            var id = Guid.NewGuid().ToString();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var watch = Stopwatch.StartNew();
            string outcome;
            try
            {
                using var reader = await client.ExecuteReaderAsync(text, parameters, new QueryOptions { QueryId = id, CustomSettings = settings }, timeout.Token);
                while (await reader.ReadAsync(timeout.Token))
                {
                }

                outcome = $"{watch.ElapsedMilliseconds} ms";
            }
            catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
            {
                outcome = "over 20 s";
                var kill = new ClickHouseParameterCollection();
                kill.AddParameter("id", id);
                await client.ExecuteNonQueryAsync("KILL QUERY WHERE query_id = {id:String} SYNC", kill, new QueryOptions { UseSession = false }, Ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                outcome = $"error after {watch.ElapsedMilliseconds} ms: {e.Message[..Math.Min(150, e.Message.Length)]}";
            }

            results.Add($"{phase} {outcome}");
            if (!outcome.EndsWith(" ms", StringComparison.Ordinal))
            {
                break; // the run takes longer still
            }
        }

        var terms = filter.Split(" or ");
        ClickHouseQueryLog.Note($"Experiment #210: {terms[0][..Math.Min(30, terms[0].Length)]} (or ×{terms.Length}), {name}", string.Join(", ", results));
    }
}
