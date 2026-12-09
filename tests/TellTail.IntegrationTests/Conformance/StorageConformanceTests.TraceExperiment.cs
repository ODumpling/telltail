using System.Diagnostics;
using System.Globalization;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.IntegrationTests;

// TEMPORARY (#210 measurements, removed before review): where ClickHouse's analyzer spends its time on filters at the
// length limit. Each row is one measurement, stopped (and killed) after 25 s.
public abstract partial class StorageConformanceTests<TBackend>
{
    private static readonly string[] ExperimentPhases =
    [
        "parse (EXPLAIN AST)",
        "resolve (EXPLAIN QUERY TREE run_passes = 0)",
        "analysis (EXPLAIN QUERY TREE)",
        "analysis, rewrites off (EXPLAIN QUERY TREE)",
        "plan (EXPLAIN PLAN)",
        "run events, profiled",
        "run trace, main shape",
        "run trace, filter once",
        "run trace, filter once, rewrites off",
    ];

    public static TheoryData<int, int> ExperimentRows()
    {
        var rows = new TheoryData<int, int>();
        for (var f = 0; f < 4; f++)
        {
            for (var p = 0; p < ExperimentPhases.Length; p++)
            {
                rows.Add(f, p);
            }
        }

        return rows;
    }

    private static string ExperimentFilter(int f) => f switch
    {
        0 => UpToTheLimit(_ => "a=b"),
        1 => ModuloChains,
        2 => UpToTheLimit(_ => "a[*][?].b[*][?]=1"),
        _ => UpToTheLimit(i => $"a{i} = {i}"),
    };

    // Query tree rewrites that walk or compare whole or/and chains.
    private static readonly Dictionary<string, object> RewritesOff = new()
    {
        ["optimize_extract_common_expressions"] = 0,
        ["optimize_min_equality_disjunction_chain_length"] = 1_000_000_000,
        ["optimize_min_inequality_conjunction_chain_length"] = 1_000_000_000,
        ["optimize_or_like_chain"] = 0,
        ["optimize_and_compare_chain"] = 0,
        ["optimize_injective_functions_inside_uniq"] = 0,
        ["optimize_if_chain_to_multiif"] = 0,
        ["optimize_multiif_to_if"] = 0,
        ["optimize_if_transform_strings_to_enum"] = 0,
        ["optimize_functions_to_subcolumns"] = 0,
        ["optimize_using_constraints"] = 0,
        ["optimize_append_index"] = 0,
        ["optimize_rewrite_array_exists_to_has"] = 0,
        ["optimize_time_filter_with_preimage"] = 0,
        ["optimize_normalize_count_variants"] = 0,
        ["optimize_arithmetic_operations_in_aggregate_functions"] = 0,
        ["optimize_redundant_functions_in_order_by"] = 0,
        ["optimize_group_by_function_keys"] = 0,
        ["optimize_move_to_prewhere"] = 0,
    };

    [Theory]
    [MemberData(nameof(ExperimentRows))]
    public async Task Trace_filter_analysis_on_ClickHouse(int f, int p)
    {
        if (Backend is not ClickHouseBackend)
        {
            return;
        }

        var filter = ExperimentFilter(f);
        var data = await TraceLimitDatasetAsync();
        var phase = ExperimentPhases[p];
        var tql = SqlTranslator.Translate(TqlParser.Parse(filter, TqlTarget.Spans), ClickHouseDialect.Instance, target: TqlTarget.Spans);
        var where = tql.Sql;
        const string Order = "ingested_at, start, duration_ns, status, parent_span_id NULLS LAST, name, service NULLS LAST";
        var events = $"SELECT count() FROM spans WHERE {where}";
        var main = $"""
            SELECT trace_id, min(start) AS trace_start, count() AS span_count FROM (
                SELECT trace_id, span_id, start, ({where}) AS is_match
                FROM spans WHERE trace_id IN (SELECT DISTINCT trace_id FROM spans WHERE {where})
                ORDER BY trace_id, span_id, {Order} LIMIT 1 BY trace_id, span_id
            ) GROUP BY trace_id HAVING max(is_match) ORDER BY trace_start DESC LIMIT 100
            """;
        var once = $"""
            SELECT trace_id, min(start) AS trace_start, count() AS span_count FROM (
                SELECT trace_id, span_id, start, ({where}) AS is_match
                FROM spans WHERE trace_id IN (SELECT DISTINCT trace_id FROM spans WHERE start >= '2000-01-01')
                ORDER BY trace_id, span_id, {Order} LIMIT 1 BY trace_id, span_id
            ) GROUP BY trace_id HAVING max(is_match) ORDER BY trace_start DESC LIMIT 100
            """;
        var sql = p switch
        {
            0 => "EXPLAIN AST " + events,
            1 => "EXPLAIN QUERY TREE run_passes = 0 " + events,
            2 or 3 => "EXPLAIN QUERY TREE " + events,
            4 => "EXPLAIN PLAN " + events,
            5 => events,
            6 => main,
            7 or 8 => once,
            _ => throw new ArgumentOutOfRangeException(nameof(p)),
        };

        var connection = data.Server.Services.GetRequiredService<IConfiguration>()["Storage:ClickHouse:ConnectionString"]!;
        using var client = new ClickHouseClient(connection);
        var bound = new ClickHouseParameterCollection();
        foreach (var parameter in tql.Parameters)
        {
            bound.AddParameter(parameter.Name, parameter.Value);
        }

        var settings = new Dictionary<string, object>
        {
            ["max_query_size"] = 16 * 1024 * 1024,
            ["max_ast_elements"] = 5_000_000,
            ["max_expanded_ast_elements"] = 50_000_000,
            ["max_parser_backtracks"] = 20_000_000,
            ["query_profiler_cpu_time_period_ns"] = 10_000_000,
            ["query_profiler_real_time_period_ns"] = 0,
        };
        if (p is 3 or 8)
        {
            foreach (var (k, v) in RewritesOff)
            {
                settings[k] = v;
            }
        }

        var id = Guid.NewGuid().ToString();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var watch = Stopwatch.StartNew();
        string outcome;
        try
        {
            using var reader = await client.ExecuteReaderAsync(sql, bound, new QueryOptions { QueryId = id, CustomSettings = settings }, timeout.Token);
            while (await reader.ReadAsync(timeout.Token))
            {
            }

            outcome = $"{watch.ElapsedMilliseconds} ms";
        }
        catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
        {
            outcome = "over 25 s";
            var kill = new ClickHouseParameterCollection();
            kill.AddParameter("id", id);
            await client.ExecuteNonQueryAsync("KILL QUERY WHERE query_id = {id:String} SYNC", kill, new QueryOptions { UseSession = false }, Ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            outcome = $"error after {watch.ElapsedMilliseconds} ms: {e.Message[..Math.Min(300, e.Message.Length)]}";
        }

        var details = new List<string> { outcome, $"SQL {sql.Length / 1024} KiB" };
        try
        {
            await client.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, Ct);
            var ids = new ClickHouseParameterCollection();
            ids.AddParameter("id", id);
            using (var reader = await client.ExecuteReaderAsync(
                """
                SELECT type, query_duration_ms, memory_usage, peak_threads_usage,
                       arrayStringConcat(arrayMap((k, v) -> concat(k, '=', toString(v)),
                           mapKeys(mapFilter((k, v) -> v > 0 AND (k LIKE 'Query%Microseconds' OR k IN ('UserTimeMicroseconds', 'RealTimeMicroseconds')), ProfileEvents)),
                           mapValues(mapFilter((k, v) -> v > 0 AND (k LIKE 'Query%Microseconds' OR k IN ('UserTimeMicroseconds', 'RealTimeMicroseconds')), ProfileEvents))), ', ')
                FROM system.query_log WHERE query_id = {id:String} AND type != 'QueryStart'
                """,
                ids, null, Ct))
            {
                while (await reader.ReadAsync(Ct))
                {
                    details.Add(string.Create(CultureInfo.InvariantCulture,
                        $"{reader.GetValue(0)} {reader.GetValue(1)} ms, memory {Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture) / (1024 * 1024)} MiB, {reader.GetValue(4)}"));
                }
            }

            // Where the CPU went: each function's share of the samples it is on the stack of (inclusive), top 45.
            if (p is 2 or 5 or 6)
            {
                using var reader = await client.ExecuteReaderAsync(
                    """
                    SELECT count() OVER () AS total, sym, c FROM (
                        SELECT sym, count() AS c FROM (
                            SELECT arrayDistinct(arrayMap(x -> substring(demangle(addressToSymbol(x)), 1, 140), trace)) AS syms
                            FROM system.trace_log WHERE query_id = {id:String} AND trace_type = 'CPU'
                        ) ARRAY JOIN syms AS sym GROUP BY sym
                    ) ORDER BY c DESC LIMIT 45
                    SETTINGS allow_introspection_functions = 1
                    """,
                    ids, null, Ct);
                var samples = (await client.ExecuteScalarAsync("SELECT count() FROM system.trace_log WHERE query_id = {id:String} AND trace_type = 'CPU'", ids, null, Ct))?.ToString();
                var top = new List<string>();
                while (await reader.ReadAsync(Ct))
                {
                    top.Add($"{reader.GetValue(2)} {reader.GetString(1)}");
                }

                details.Add($"samples {samples}: " + string.Join(" ;; ", top));
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            details.Add($"log not read: {e.Message[..Math.Min(300, e.Message.Length)]}");
        }

        var first = filter.Split(" or ");
        var version = (await client.ExecuteScalarAsync("SELECT version()", null, null, Ct))?.ToString();
        ClickHouseQueryLog.Note($"Experiment #210 ({version}): {first[0][..Math.Min(30, first[0].Length)]} (or ×{first.Length}), {phase}", string.Join(" | ", details));
    }
}
