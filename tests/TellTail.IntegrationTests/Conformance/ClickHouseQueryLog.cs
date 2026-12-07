using System.Globalization;
using System.Text;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace TellTail.IntegrationTests;

/// <summary>
/// Reports, never asserts, how long ClickHouse took over the filter searches of a test (#223: analysis time of filters
/// at the length limit) or over its service maps. Each line goes to the test's output and, in GitHub Actions, to the
/// job summary, since <c>dotnet test</c> shows no output of tests that pass.
/// </summary>
internal static class ClickHouseQueryLog
{
    private static readonly Lock Summary = new();
    private static bool _headed;

    /// <summary>The server's time (microseconds since the epoch), to pass to <see cref="ReportAsync"/> after the search.</summary>
    public static async Task<long> NowAsync(Dataset data, CancellationToken cancellationToken)
    {
        using var client = Client(data);
        return Convert.ToInt64(await client.ExecuteScalarAsync("SELECT toUnixTimestamp64Micro(now64(6))", null, null, cancellationToken), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Writes the server-side time of the event searches (<c>SELECT ... FROM events WHERE ...</c>) run on
    /// <paramref name="data"/> since <paramref name="since"/>: query_duration_ms, the SQL's length and the analysis,
    /// parsing and planning ProfileEvents that ClickHouse counted. A failure to read them is reported, not thrown.
    /// </summary>
    public static async Task ReportAsync(Dataset data, long since, string filter, CancellationToken cancellationToken)
    {
        var terms = filter.Split(" or ");
        var shape = terms[0].Length > 60 ? terms[0][..60] + "…" : terms[0];
        if (terms.Length > 1)
        {
            shape += $" (or ×{terms.Length})";
        }

        var line = await ReadAsync(data, since, "SELECT % FROM events WHERE %", cancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"ClickHouse: {shape}: {line}");
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
        {
            lock (Summary)
            {
                var text = new StringBuilder();
                if (!_headed)
                {
                    _headed = true;
                    text.AppendLine().AppendLine("### ClickHouse: filters at the length limit (Expressions_at_the_limits, #223)").AppendLine()
                        .AppendLine("| Filter (first term) | Length | Server time, SQL size, memory \\| analysis ProfileEvents |")
                        .AppendLine("| --- | --- | --- |");
                }

                text.AppendLine($"| `{shape.Replace("|", "\\|")}` | {filter.Length} | {line.Replace("|", "\\|")} |");
                File.AppendAllText(summary, text.ToString());
            }
        }

        // Also a file the CI job uploads as an artifact (job summaries can't be read through the API).
        AppendArtifact($"{shape}\t{filter.Length}\t{line}");
    }

    /// <summary>
    /// Writes the server-side time of the service maps that finished on <paramref name="data"/> since
    /// <paramref name="since"/>, as <see cref="ReportAsync"/> does, under <paramref name="label"/>.
    /// </summary>
    public static async Task ReportServiceMapAsync(Dataset data, long since, string label, CancellationToken cancellationToken)
    {
        var line = await ReadAsync(data, since, "% OVER w AS call_child%", cancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"ClickHouse service map: {label}: {line}");
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
        {
            lock (Summary)
            {
                File.AppendAllText(summary, $"{Environment.NewLine}ClickHouse service map ({label}): {line}{Environment.NewLine}");
            }
        }

        AppendArtifact($"service map: {label}\t\t{line}");
    }

    // query_duration_ms, the SQL's length, memory and the analysis, parsing and planning ProfileEvents of each query
    // matching like that finished since since; or why they couldn't be read.
    private static async Task<string> ReadAsync(Dataset data, long since, string like, CancellationToken cancellationToken)
    {
        try
        {
            using var client = Client(data);
            await client.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, cancellationToken);
            var parameters = new ClickHouseParameterCollection();
            parameters.AddParameter("since", since);
            parameters.AddParameter("like", like);
            using var reader = await client.ExecuteReaderAsync(
                """
                SELECT query_duration_ms, length(query), memory_usage,
                       arrayStringConcat(arrayMap((k, v) -> concat(k, '=', toString(v)), mapKeys(e), mapValues(e)), ', ')
                FROM (
                    SELECT query_duration_ms, query, memory_usage,
                           mapFilter((k, v) -> v > 0 AND match(k, '(?i)analy|pars|plan|optimi'), ProfileEvents) AS e,
                           event_time_microseconds
                    FROM system.query_log
                    WHERE type = 'QueryFinish' AND current_database = currentDatabase()
                      AND toUnixTimestamp64Micro(event_time_microseconds) >= {since:Int64}
                      AND query LIKE {like:String} AND query NOT LIKE '%system.query_log%'
                )
                ORDER BY event_time_microseconds
                """,
                parameters, null, cancellationToken);
            var rows = new List<string>();
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add($"{reader.GetValue(0)} ms, SQL {Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture) / 1024} KiB, "
                    + $"memory {Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture) / (1024 * 1024)} MiB | {reader.GetString(3)}");
            }

            return rows.Count == 0 ? "no query found in system.query_log" : string.Join(" ; ", rows);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return $"query_log not read: {e.GetType().Name}: {e.Message}";
        }
    }

    private static void AppendArtifact(string line)
    {
        if (Environment.GetEnvironmentVariable("RUNNER_TEMP") is { Length: > 0 } temp)
        {
            lock (Summary)
            {
                File.AppendAllText(Path.Combine(temp, "clickhouse-limits.txt"), line + Environment.NewLine);
            }
        }
    }

    private static ClickHouseClient Client(Dataset data) =>
        new(data.Server.Services.GetRequiredService<IConfiguration>()["Storage:ClickHouse:ConnectionString"]!);
}
