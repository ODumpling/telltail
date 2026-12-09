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

// TEMPORARY (#210 measurements, removed before review): a trace search at the length limit, as the store writes it (the
// filter twice) and with the filter once, on each analyzer. Each row is one measurement, stopped after 25 s.
public abstract partial class StorageConformanceTests<TBackend>
{
    private static readonly string[] ExperimentPhases =
    [
        "main shape",
        "main shape, old analyzer",
        "filter once",
        "filter once, old analyzer",
    ];

    public static TheoryData<int, int> ExperimentRows()
    {
        var rows = new TheoryData<int, int>();
        for (var f = 0; f < 6; f++)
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
        3 => UpToTheLimit(i => $"a{i} > a{i + 1}"),
        4 => UpToTheLimit(i => $"a = {i}"),
        _ => UpToTheLimit(i => $"a{i} = {i}"),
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
        var tql = SqlTranslator.Translate(TqlParser.Parse(filter, TqlTarget.Spans), ClickHouseDialect.Instance, target: TqlTarget.Spans);
        var where = tql.Sql;
        const string Order = "ingested_at, start, duration_ns, status, parent_span_id NULLS LAST, name, service NULLS LAST";
        var candidates = p < 2 ? where : "start >= '2000-01-01'";
        var sql = $"""
            SELECT trace_id, min(start) AS trace_start, count() AS span_count FROM (
                SELECT trace_id, span_id, start, ({where}) AS is_match
                FROM spans WHERE trace_id IN (SELECT DISTINCT trace_id FROM spans WHERE {candidates})
                ORDER BY trace_id, span_id, {Order} LIMIT 1 BY trace_id, span_id
            ) GROUP BY trace_id HAVING max(is_match) ORDER BY trace_start DESC LIMIT 100
            """;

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
        };
        if (p is 1 or 3)
        {
            settings["allow_experimental_analyzer"] = 0;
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

        var details = new List<string> { outcome, $"SQL {sql.Length / 1024} KiB, {tql.Parameters.Count} parameters" };
        try
        {
            await client.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, Ct);
            var ids = new ClickHouseParameterCollection();
            ids.AddParameter("id", id);
            using var reader = await client.ExecuteReaderAsync(
                """
                SELECT type, query_duration_ms, memory_usage, Settings['allow_experimental_analyzer'],
                       arrayStringConcat(arrayMap((k, v) -> concat(k, '=', toString(v)),
                           mapKeys(mapFilter((k, v) -> v > 0 AND (k LIKE 'Query%Microseconds' OR k IN ('UserTimeMicroseconds', 'RealTimeMicroseconds')), ProfileEvents)),
                           mapValues(mapFilter((k, v) -> v > 0 AND (k LIKE 'Query%Microseconds' OR k IN ('UserTimeMicroseconds', 'RealTimeMicroseconds')), ProfileEvents))), ', ')
                FROM system.query_log WHERE query_id = {id:String} AND type != 'QueryStart'
                """,
                ids, null, Ct);
            while (await reader.ReadAsync(Ct))
            {
                details.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{reader.GetValue(0)} {reader.GetValue(1)} ms, memory {Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture) / (1024 * 1024)} MiB, analyzer setting '{reader.GetValue(3)}', {reader.GetValue(4)}"));
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            details.Add($"log not read: {e.Message[..Math.Min(300, e.Message.Length)]}");
        }

        var first = filter.Split(" or ");
        var version = (await client.ExecuteScalarAsync("SELECT version()", null, null, Ct))?.ToString();
        ClickHouseQueryLog.Note($"Experiment #210 ({version}): {first[0][..Math.Min(30, first[0].Length)]} (or ×{first.Length}), {ExperimentPhases[p]}", string.Join(" | ", details));
    }
}
