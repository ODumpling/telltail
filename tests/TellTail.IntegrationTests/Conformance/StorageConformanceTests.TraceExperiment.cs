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
// by the shape of the filter's or run: EXPLAIN QUERY TREE (parsing and analysis), then the query itself. Each is stopped
// (and killed) after 20 s.
public abstract partial class StorageConformanceTests<TBackend>
{
    private static readonly string[] ExperimentShapes =
    [
        "flat or (as main)",
        "flat or, old analyzer",
        "or of ors of 8",
        "or of ors of 32",
        "balanced binary or",
        "flat or, path columns",
        "or of ors of 32, path columns",
        "trace: or of ors of 32",
        "trace: or of ors of 32, path columns",
    ];

    public static TheoryData<int, int> ExperimentRows()
    {
        var rows = new TheoryData<int, int>();
        for (var f = 0; f < 4; f++)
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
        1 => UpToTheLimit(i => $"a{i} = {i}"),
        2 => ModuloChains,
        _ => UpToTheLimit(_ => "a[*][?].b[*][?]=1"),
    };

    // The terms joined by or: flat, in ors of size each, or as a balanced binary tree (size 2, recursively).
    private static string Ored(IReadOnlyList<string> terms, int size) => size switch
    {
        0 => $"({string.Join(" OR ", terms)})",
        2 => terms.Count == 1 ? terms[0] : $"({Ored(terms.Take(terms.Count / 2).ToList(), 2)} OR {Ored(terms.Skip(terms.Count / 2).ToList(), 2)})",
        _ => terms.Count <= size ? Ored(terms, 0) : Ored([.. terms.Chunk(size).Select(c => Ored(c, 0))], size),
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
        var name = ExperimentShapes[s];
        var columns = name.Contains("columns", StringComparison.Ordinal);

        // Each term translated apart (its own parameters, as the whole filter's), or with the whole filter's path columns.
        var parameters = new List<SqlParameter>();
        var bindings = new List<SqlBinding>();
        List<string> terms;
        if (columns)
        {
            var b = SqlTranslator.Translate(TqlParser.Parse(filter, TqlTarget.Spans), ClickHouseDialect.Instance, target: TqlTarget.Spans, bindReads: true);
            if (b.Bindings.Count == 0 || !b.Sql.StartsWith('('))
            {
                return;
            }

            // The flat run's operands, split at top-level ORs.
            terms = [];
            var depth = 0;
            var start = 1;
            var text = b.Sql[1..^1];
            for (var i = 0; i < text.Length; i++)
            {
                depth += text[i] == '(' ? 1 : text[i] == ')' ? -1 : 0;
                if (depth == 0 && string.CompareOrdinal(text, i, " OR ", 0, 4) == 0)
                {
                    terms.Add(text[(start - 1)..i]);
                    start = i + 5;
                }
            }

            terms.Add(text[(start - 1)..]);
            parameters.AddRange(b.Parameters);
            bindings.AddRange(b.Bindings);
        }
        else
        {
            terms = [.. filter.Split(" or ").Select((term, i) =>
            {
                var t = SqlTranslator.Translate(TqlParser.Parse(term, TqlTarget.Spans), ClickHouseDialect.Instance, $"t{i}_", TqlTarget.Spans);
                parameters.AddRange(t.Parameters);
                return t.Sql;
            })];
        }

        var size = name.Contains("of 8", StringComparison.Ordinal) ? 8 : name.Contains("of 32", StringComparison.Ordinal) ? 32 : name.Contains("binary", StringComparison.Ordinal) ? 2 : 0;
        var where = Ored(terms, size);
        var cols = string.Join(", ", bindings.Select(x => $"{x.Expression} AS {x.Name}"));
        var spans = columns ? $"(SELECT *, {cols} FROM spans)" : "spans";
        const string Order = "ingested_at, start, duration_ns, status, parent_span_id NULLS LAST, name, service NULLS LAST";
        var sql = name.StartsWith("trace", StringComparison.Ordinal)
            ? $"""
              SELECT trace_id, min(start) AS trace_start, count() AS span_count FROM (
                  SELECT trace_id, span_id, start, {where} AS is_match
                  FROM {(columns ? $"(SELECT *, {cols} FROM spans WHERE trace_id IN (SELECT DISTINCT trace_id FROM {spans} WHERE {where}))" : $"spans WHERE trace_id IN (SELECT DISTINCT trace_id FROM spans WHERE {where})")}
                  ORDER BY trace_id, span_id, {Order} LIMIT 1 BY trace_id, span_id
              ) GROUP BY trace_id HAVING max(is_match) ORDER BY trace_start DESC LIMIT 100
              """
            : $"SELECT count() FROM {spans} WHERE {where}";
        var old = name.Contains("old analyzer", StringComparison.Ordinal);

        var connection = data.Server.Services.GetRequiredService<IConfiguration>()["Storage:ClickHouse:ConnectionString"]!;
        using var client = new ClickHouseClient(connection);
        var results = new List<string> { $"SQL {sql.Length / 1024} KiB" };
        var phases = old ? new[] { ("run", sql) } : [("analysis (EXPLAIN QUERY TREE)", "EXPLAIN QUERY TREE " + sql), ("run", sql)];
        foreach (var (phase, text) in phases)
        {
            var bound = new ClickHouseParameterCollection();
            foreach (var p in parameters)
            {
                bound.AddParameter(p.Name, p.Value);
            }

            var settings = new Dictionary<string, object>
            {
                ["max_query_size"] = 16 * 1024 * 1024,
                ["max_ast_elements"] = 5_000_000,
                ["max_expanded_ast_elements"] = 50_000_000,
                ["max_parser_backtracks"] = 20_000_000,
            };
            if (old)
            {
                settings["enable_analyzer"] = 0;
            }

            var id = Guid.NewGuid().ToString();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var watch = Stopwatch.StartNew();
            string outcome;
            try
            {
                using var reader = await client.ExecuteReaderAsync(text, bound, new QueryOptions { QueryId = id, CustomSettings = settings }, timeout.Token);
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
                outcome = $"error after {watch.ElapsedMilliseconds} ms: {e.Message[..Math.Min(200, e.Message.Length)]}";
            }

            results.Add($"{phase} {outcome}");
            if (!outcome.EndsWith(" ms", StringComparison.Ordinal))
            {
                break; // the run takes longer still
            }
        }

        var first = filter.Split(" or ");
        ClickHouseQueryLog.Note($"Experiment #210: {first[0][..Math.Min(30, first[0].Length)]} (or ×{first.Length}), {name}", string.Join(", ", results));
    }
}
