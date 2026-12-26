using System.Globalization;
using System.Text;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Migration.Events;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>
/// Reports, never asserts, how long ClickHouse took over the filter searches of a test (#223: analysis time of filters
/// at the length limit) or over its service maps, and other numbers a test measured there (<see cref="Note"/>). Each line goes to the test's output and, in GitHub Actions, to the
/// job summary, since <c>dotnet test</c> shows no output of tests that pass. Also reads, for the spill reruns to assert,
/// which of a test's queries spilled (<see cref="SpillsAsync"/>), and for the trace filter tests, whether a trace search ran
/// on the old analyzer (<see cref="RanOnTheOldAnalyzerAsync"/>).
/// </summary>
internal static class ClickHouseQueryLog
{
    private static readonly Lock Summary = new();
    private static bool _headed;

    /// <summary>The server's time (microseconds since the epoch), to pass to <see cref="ReportAsync"/>, <see cref="ReportServiceMapAsync"/> or <see cref="SpillsAsync"/> after the queries.</summary>
    public static Task<long> NowAsync(Dataset data, CancellationToken cancellationToken) => NowAsync(Client(data), cancellationToken);

    /// <summary>
    /// The server's time, as <see cref="NowAsync(Dataset, CancellationToken)"/>, through <paramref name="client"/> (disposed,
    /// unless <paramref name="dispose"/> is false: a caller that reads the log through it after its queries keeps it).
    /// </summary>
    public static async Task<long> NowAsync(ClickHouseClient client, CancellationToken cancellationToken, bool dispose = true)
    {
        using var owned = dispose ? client : null;
        return Convert.ToInt64(await client.ExecuteScalarAsync("SELECT toUnixTimestamp64Micro(now64(6))", null, null, cancellationToken), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Writes the server-side time of the event searches (<c>SELECT ... FROM events WHERE ...</c>) run on
    /// <paramref name="data"/> since <paramref name="since"/>: query_duration_ms, the SQL's length (as logged: see
    /// <c>ReadAsync</c>), the ProfileEvents
    /// that ClickHouse counted and how much of the duration the pipeline ran (the rest being parsing, analysis and
    /// planning). A failure to read them is reported, not thrown.
    /// </summary>
    public static async Task ReportAsync(Dataset data, long since, string filter, CancellationToken cancellationToken)
    {
        var shape = Shape(filter);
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
                        .AppendLine("| Filter (first term) | Length | Server time, SQL size, memory \\| ProfileEvents \\| pipeline |")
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
    /// Writes the server-side time of the trace search with id <paramref name="queryId"/> on <paramref name="data"/>
    /// (#210), as <see cref="ReportAsync"/> does for event searches, as a line under the filter's shape, the server's
    /// version and what the search ran <paramref name="over"/> (when it says).
    /// </summary>
    public static async Task ReportTraceSearchAsync(Dataset data, string queryId, string filter, CancellationToken cancellationToken, string? over = null)
    {
        var line = await ReadAsync(data, 0, "%", cancellationToken, queryId);
        Note($"ClickHouse {await VersionAsync(data, cancellationToken)} trace search{(over is null ? "" : " " + over)}: {Shape(filter)} ({filter.Length} characters)", line);
    }

    /// <summary>
    /// How the server answers a query that asks for ClickHouse's old analyzer (<see cref="ClickHouseEventStore.OldAnalyzerSetting"/>
    /// at 0, #210): null when it takes it, else its error.
    /// </summary>
    public static async Task<ClickHouseServerException?> OldAnalyzerRefusalAsync(Dataset data, CancellationToken cancellationToken)
    {
        using var client = Client(data);
        try
        {
            await client.ExecuteScalarAsync("SELECT 1", null,
                new QueryOptions { CustomSettings = new Dictionary<string, object> { [ClickHouseEventStore.OldAnalyzerSetting] = 0 } }, cancellationToken);
            return null;
        }
        catch (ClickHouseServerException e)
        {
            return e;
        }
    }

    /// <summary>
    /// How the server answers a query that sends the settings that spill a trace search's candidate set
    /// (<see cref="ClickHouseEventStore.ExternalSetSetting"/> and its budgets, #414): null when it takes them (26.10 and
    /// later), else its error (UNKNOWN_SETTING before).
    /// </summary>
    public static async Task<ClickHouseServerException?> ExternalSetRefusalAsync(Dataset data, CancellationToken cancellationToken)
    {
        using var client = Client(data);
        try
        {
            await client.ExecuteScalarAsync("SELECT 1", null, new QueryOptions
            {
                CustomSettings = new Dictionary<string, object>
                {
                    [ClickHouseEventStore.ExternalSetSetting] = 1L << 28,
                    [ClickHouseEventStore.ExternalSetBloomFilterSetting] = 1L << 27,
                    [ClickHouseEventStore.ExternalSetCacheSetting] = 1L << 27,
                },
            }, cancellationToken);
            return null;
        }
        catch (ClickHouseServerException e)
        {
            return e;
        }
    }

    /// <summary>The server's ClickHouse version (of <c>version()</c>, its first two numbers).</summary>
    public static async Task<Version> VersionAsync(Dataset data, CancellationToken cancellationToken)
    {
        using var client = Client(data);
        var text = (string)(await client.ExecuteScalarAsync("SELECT version()", null, null, cancellationToken))!;
        var numbers = text.Split('.');
        return new Version(int.Parse(numbers[0], CultureInfo.InvariantCulture), int.Parse(numbers[1], CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Whether the query with id <paramref name="queryId"/>, finished on <paramref name="data"/>, ran on ClickHouse's old
    /// analyzer: <c>allow_experimental_analyzer</c> or its alias <c>enable_analyzer</c> at 0 in its settings as the server logged them (ClickHouse 26.10 and
    /// later log the analyzer that ran, whatever was asked, #210). Read again for up to 10 seconds while its row is
    /// missing, since ClickHouse may answer a query before it queues its log row.
    /// </summary>
    public static async Task<bool> RanOnTheOldAnalyzerAsync(Dataset data, string queryId, CancellationToken cancellationToken)
    {
        using var client = Client(data);
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("id", queryId);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            await client.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, cancellationToken);
            var old = await client.ExecuteScalarAsync(
                "SELECT any(Settings['allow_experimental_analyzer'] = '0' OR Settings['enable_analyzer'] = '0') FROM system.query_log WHERE query_id = {id:String} AND type = 'QueryFinish' HAVING count() > 0",
                parameters, null, cancellationToken);
            if (old is not null and not DBNull)
            {
                return Convert.ToBoolean(old, CultureInfo.InvariantCulture);
            }

            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), $"No finished query {queryId} in system.query_log.");
            await Task.Delay(200, cancellationToken);
        }
    }

    // The filter's first or term (cut at 60 characters) and how many there are.
    private static string Shape(string filter)
    {
        var terms = filter.Split(" or ");
        var shape = terms[0].Length > 60 ? terms[0][..60] + "…" : terms[0];
        return terms.Length > 1 ? shape + $" (or ×{terms.Length})" : shape;
    }

    /// <summary>
    /// Writes the server-side time of the service maps that finished on <paramref name="data"/> since
    /// <paramref name="since"/>, as <see cref="ReportAsync"/> does, under <paramref name="label"/> after the backend's name
    /// (ClickHouse, or Migrated on data migrated to it).
    /// </summary>
    public static async Task ReportServiceMapAsync(Dataset data, long since, string label, CancellationToken cancellationToken)
    {
        label = $"{Backend(data)}, {label}";
        var line = await ReadAsync(data, since, @"%AS call\_child%", cancellationToken);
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

    /// <summary>The backend's name in reports: ClickHouse, or Migrated on data migrated to it.</summary>
    public static string Backend(Dataset data) => ConfiguredConnectionString(data) is null ? "Migrated" : "ClickHouse";

    /// <summary>
    /// Writes a number a test measured on ClickHouse (reported, not asserted) under <paramref name="title"/>: to the
    /// test's output, the job summary and the artifact, as <see cref="ReportAsync"/> does.
    /// </summary>
    public static void Note(string title, string line)
    {
        TestContext.Current.TestOutputHelper?.WriteLine($"{title}: {line}");
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
        {
            lock (Summary)
            {
                File.AppendAllText(summary, $"{Environment.NewLine}{title}: {line}{Environment.NewLine}");
            }
        }

        AppendArtifact($"{title}\t\t{line}");
    }

    /// <summary>
    /// A query that ran with the spill settings: the sort's byte limit it set (0 if none), the ratio of the server's memory
    /// its sort waited for before spilling (<c>max_bytes_ratio_before_external_sort</c>, 0 for none; null on a server without
    /// the setting, which spills a sort at its byte limit alone), the size of the blocks a spilled sort writes
    /// (<c>prefer_external_sort_block_bytes</c>, 0 for the default), the parts it wrote to disk, its peak memory
    /// (<c>memory_usage</c>), its duration, its aggregation's byte limit (0 if none), and the key count and byte threshold at
    /// which its aggregation becomes two-level (<c>group_by_two_level_threshold</c> and <c>_bytes</c>, 0 if not set: the
    /// key batches, #321), and the threads it ran on (<c>max_threads</c>, as sent or the server's own: the cap on a read that spills, #350).
    /// And the parts it wrote of its IN sets (<c>ExternalSetWritePart</c>: a trace search's candidates, from ClickHouse 26.10, #414).
    /// </summary>
    public readonly record struct Spill(long SortBytes, double? SortRatio, long SortBlockBytes, long AggregationParts, long SortParts, long MemoryBytes, long DurationMs, long GroupByBytes, long AggregationKeys, long AggregationKeyBytes, long Threads, long SetParts)
    {
        /// <summary>Whether its sort spilled at its byte limit alone, whatever the server's memory.</summary>
        public bool SortByBytesAlone => SortRatio is null or 0;

        /// <summary>Whether a sort that spilled merges its files back in the store's 1 MiB blocks (SpilledSortBlockBytes).</summary>
        public bool SmallSortBlocks => SortBlockBytes == 1024 * 1024;

        public override string ToString() => string.Create(CultureInfo.InvariantCulture,
            $"Spill {{ SortBytes = {SortBytes}, GroupByBytes = {GroupByBytes}, SortRatio = {SortRatio}, SortBlockBytes = {SortBlockBytes}, AggregationParts = {AggregationParts}, SortParts = {SortParts}, Memory = {MemoryBytes / (1024.0 * 1024):F1} MiB, Duration = {DurationMs} ms, AggregationKeys = {AggregationKeys}, AggregationKeyBytes = {AggregationKeyBytes}, Threads = {Threads}, SetParts = {SetParts} }}");
    }

    /// <summary>
    /// The queries that finished on <paramref name="data"/> since <paramref name="since"/> with
    /// <c>max_bytes_before_external_group_by</c> or <c>max_bytes_before_external_sort</c> at <paramref name="spillBytes"/>
    /// (a spill rerun's), from
    /// system.query_log; asserted by the spill reruns, which compare results only and so would pass with the settings
    /// dropped or nothing spilled. Read again for up to 10 seconds while there are fewer than <paramref name="expected"/>,
    /// since ClickHouse may answer a query before it queues its log row.
    /// </summary>
    public static Task<IReadOnlyList<Spill>> SpillsAsync(Dataset data, long since, long spillBytes, int expected, CancellationToken cancellationToken) =>
        SpillsAsync(Client(data), since, spillBytes, expected, cancellationToken);

    /// <summary>
    /// The spill reruns' queries, as <see cref="SpillsAsync(Dataset, long, long, int, CancellationToken)"/>, in the database
    /// <paramref name="client"/> connects to (disposed, unless <paramref name="dispose"/> is false).
    /// </summary>
    public static async Task<IReadOnlyList<Spill>> SpillsAsync(
        ClickHouseClient client, long since, long spillBytes, int expected, CancellationToken cancellationToken, bool dispose = true)
    {
        using var owned = dispose ? client : null;
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("since", since);
        parameters.AddParameter("spill", spillBytes.ToString(CultureInfo.InvariantCulture));
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            await client.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, cancellationToken);
            var spills = new List<Spill>();
            using (var reader = await client.ExecuteReaderAsync(
                """
                SELECT toInt64OrZero(Settings['max_bytes_before_external_sort']),
                       -- query_log lists only the settings a query changed from the session's (a ratio sent at the
                       -- server's default isn't listed): those are read from system.settings, in the same profile.
                       if(mapContains(Settings, 'max_bytes_ratio_before_external_sort'),
                          toFloat64OrNull(Settings['max_bytes_ratio_before_external_sort']),
                          (SELECT any(toFloat64OrNull(value)) FROM system.settings WHERE name = 'max_bytes_ratio_before_external_sort')),
                       toInt64OrZero(Settings['prefer_external_sort_block_bytes']),
                       ProfileEvents['ExternalAggregationWritePart'], ProfileEvents['ExternalSortWritePart'], memory_usage,
                       query_duration_ms, toInt64OrZero(Settings['max_bytes_before_external_group_by']),
                       toInt64OrZero(Settings['group_by_two_level_threshold']), toInt64OrZero(Settings['group_by_two_level_threshold_bytes']),
                       -- The same for max_threads: one the query sent at the server's own (auto(N), its cores) isn't listed.
                       if(mapContains(Settings, 'max_threads'), toInt64OrZero(Settings['max_threads']),
                          (SELECT any(toInt64OrZero(extract(value, '[0-9]+'))) FROM system.settings WHERE name = 'max_threads')),
                       ProfileEvents['ExternalSetWritePart']
                FROM system.query_log
                WHERE type = 'QueryFinish' AND current_database = currentDatabase()
                  AND toUnixTimestamp64Micro(event_time_microseconds) >= {since:Int64}
                  AND (Settings['max_bytes_before_external_group_by'] = {spill:String}
                       OR Settings['max_bytes_before_external_sort'] = {spill:String})
                """,
                parameters, null, cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    spills.Add(new(
                        Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                        reader.IsDBNull(1) ? null : Convert.ToDouble(reader.GetValue(1), CultureInfo.InvariantCulture),
                        Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture),
                        Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture),
                        Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture),
                        Convert.ToInt64(reader.GetValue(5), CultureInfo.InvariantCulture),
                        Convert.ToInt64(reader.GetValue(6), CultureInfo.InvariantCulture),
                        Convert.ToInt64(reader.GetValue(7), CultureInfo.InvariantCulture),
                        Convert.ToInt64(reader.GetValue(8), CultureInfo.InvariantCulture),
                        Convert.ToInt64(reader.GetValue(9), CultureInfo.InvariantCulture),
                        Convert.ToInt64(reader.GetValue(10), CultureInfo.InvariantCulture),
                        Convert.ToInt64(reader.GetValue(11), CultureInfo.InvariantCulture)));
                }
            }

            if (spills.Count >= expected || waited.Elapsed >= TimeSpan.FromSeconds(10))
            {
                return spills;
            }

            await Task.Delay(200, cancellationToken);
        }
    }

    /// <summary>
    /// The parts each query that finished on <paramref name="data"/> since <paramref name="since"/> with
    /// <c>max_bytes_before_external_set</c> at <paramref name="setBytes"/> wrote of its IN sets
    /// (<c>ExternalSetWritePart</c>, #414): none on a server before ClickHouse 26.10, which rejects the setting before
    /// the query starts. Read again for up to 10 seconds while there are fewer than <paramref name="expected"/>, as
    /// <see cref="SpillsAsync(Dataset, long, long, int, CancellationToken)"/>.
    /// </summary>
    public static async Task<IReadOnlyList<long>> SetSpillsAsync(Dataset data, long since, long setBytes, int expected, CancellationToken cancellationToken)
    {
        using var client = Client(data);
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("since", since);
        parameters.AddParameter("set", setBytes.ToString(CultureInfo.InvariantCulture));
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            await client.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, cancellationToken);
            var parts = new List<long>();
            using (var reader = await client.ExecuteReaderAsync(
                """
                SELECT ProfileEvents['ExternalSetWritePart']
                FROM system.query_log
                WHERE type = 'QueryFinish' AND current_database = currentDatabase()
                  AND toUnixTimestamp64Micro(event_time_microseconds) >= {since:Int64}
                  AND Settings['max_bytes_before_external_set'] = {set:String}
                """,
                parameters, null, cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    parts.Add(Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture));
                }
            }

            if (parts.Count >= expected || waited.Elapsed >= TimeSpan.FromSeconds(10))
            {
                return parts;
            }

            await Task.Delay(200, cancellationToken);
        }
    }

    // The ProfileEvents reported: CPU and waits, compiling, index analysis, what was read and spilled. ClickHouse 25.8
    // counts no analysis or planning time (QueryParseMicroseconds, QueryAnalysisMicroseconds, QueryPlanBuildMicroseconds
    // and QueryPlanOptimizeMicroseconds come in later versions, reported when there).
    private const string Events =
        "['QueryParseMicroseconds', 'QueryAnalysisMicroseconds', 'QueryPlanBuildMicroseconds', 'QueryPlanOptimizeMicroseconds', "
        + "'RealTimeMicroseconds', 'UserTimeMicroseconds', 'SystemTimeMicroseconds', 'OSCPUWaitMicroseconds', "
        + "'ConcurrencyControlWaitMicroseconds', 'ConcurrentQueryWaitMicroseconds', 'ContextLockWaitMicroseconds', "
        + "'CompileExpressionsMicroseconds', 'FilteringMarksWithPrimaryKeyMicroseconds', 'SelectedParts', 'SelectedMarks', "
        + "'SelectedRows', 'ExternalSortWritePart', 'ExternalAggregationWritePart']";

    // The queries reported: finished, or failed (a timeout's kill, while running or before it started), in the test's
    // database since since.
    private const string Matching =
        """
        FROM system.query_log
        WHERE type IN ('QueryFinish', 'ExceptionBeforeStart', 'ExceptionWhileProcessing') AND current_database = currentDatabase()
          AND toUnixTimestamp64Micro(event_time_microseconds) >= {since:Int64}
          AND query LIKE {like:String} AND query NOT LIKE '%system.query_log%' AND query NOT LIKE '%processors_profile_log%'
          AND ({id:String} = '' OR query_id = {id:String})
        """;

    // Of each query matching like (and with id queryId, when given) that finished or failed since since: query_duration_ms,
    // the SQL's length (the log keeps at most log_queries_cut_to_length of it, said cut when within 1 KiB of that, as it
    // cuts a little short: a whole query that close is said cut too), memory, the ProfileEvents above and, from
    // system.processors_profile_log (log_processors_profiles is on by default), how long the pipeline ran (its
    // longest-lived processor, so what is left of the duration went to parsing, analysis and planning), the processors'
    // summed busy time and the three busiest; or why they couldn't be read. Read again for up to 10 seconds while there
    // are none, since ClickHouse may answer a query before it queues its log row.
    private static async Task<string> ReadAsync(Dataset data, long since, string like, CancellationToken cancellationToken, string? queryId = null)
    {
        try
        {
            using var client = Client(data);
            var parameters = new ClickHouseParameterCollection();
            parameters.AddParameter("since", since);
            parameters.AddParameter("like", like);
            parameters.AddParameter("id", queryId ?? "");
            var rows = new List<(string Id, long Duration, string Line)>();
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (rows.Count == 0)
            {
                await client.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, cancellationToken);
                using (var reader = await client.ExecuteReaderAsync(
                    $$"""
                    SELECT query_id, query_duration_ms, type = 'QueryFinish', length(query), memory_usage,
                           arrayStringConcat(arrayMap((k, v) -> concat(k, '=', toString(v)), mapKeys(e), mapValues(e)), ', '),
                           length(query) >= getSetting('log_queries_cut_to_length') - 1024
                    FROM (
                        SELECT query_id, query_duration_ms, type, query, memory_usage, event_time_microseconds,
                               mapFilter((k, v) -> v > 0 AND has({{Events}}, k), ProfileEvents) AS e
                        {{Matching}}
                    )
                    ORDER BY event_time_microseconds
                    """,
                    parameters, null, cancellationToken))
                {
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        var duration = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
                        var cut = Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture) == 1;
                        rows.Add((reader.GetString(0), duration,
                            $"{(Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture) == 1 ? "" : "failed after ")}{duration} ms, "
                            + $"SQL {(cut ? "over " : "")}{Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture) / 1024} KiB{(cut ? " (the log keeps no more)" : "")}, "
                            + $"memory {Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture) / (1024 * 1024)} MiB | {reader.GetString(5)}"));
                    }
                }

                if (rows.Count == 0)
                {
                    if (waited.Elapsed >= TimeSpan.FromSeconds(10))
                    {
                        return "no query found in system.query_log";
                    }

                    await Task.Delay(200, cancellationToken);
                }
            }

            var pipelines = await ReadPipelinesAsync(client, parameters, cancellationToken);
            return string.Join(" ; ", rows.Select(r => r.Line + (pipelines.TryGetValue(r.Id, out var p)
                ? $" | pipeline {p.Microseconds / 1000} ms ({r.Duration - (p.Microseconds / 1000)} ms outside it: parsing, analysis, planning), {p.Busy}"
                : " | no processors_profile_log rows")));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return $"query_log not read: {e.GetType().Name}: {e.Message}";
        }
    }

    // By query id: the longest lifetime (busy plus waiting) of a processor of its pipeline, and the processors' summed
    // busy time with the three busiest. Empty, not thrown, when the log can't be read.
    private static async Task<Dictionary<string, (long Microseconds, string Busy)>> ReadPipelinesAsync(
        ClickHouseClient client, ClickHouseParameterCollection parameters, CancellationToken cancellationToken)
    {
        var pipelines = new Dictionary<string, (long, string)>(StringComparer.Ordinal);
        try
        {
            using var reader = await client.ExecuteReaderAsync(
                $$"""
                SELECT query_id, max(elapsed_us + input_wait_elapsed_us + output_wait_elapsed_us), sum(elapsed_us),
                       arrayStringConcat(
                           arrayMap(p -> concat(tupleElement(p, 1), ' ', toString(intDiv(tupleElement(p, 2), 1000)), ' ms'),
                                    arraySlice(arrayReverseSort(p -> tupleElement(p, 2), groupArray((toString(name), elapsed_us))), 1, 3)),
                           ', ')
                FROM system.processors_profile_log
                WHERE query_id IN (SELECT query_id {{Matching}})
                GROUP BY query_id
                """,
                parameters, null, cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                pipelines[reader.GetString(0)] = (
                    Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                    $"processors busy {Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture) / 1000} ms ({reader.GetString(3)})");
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"processors_profile_log not read: {e.GetType().Name}: {e.Message}");
        }

        return pipelines;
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

    // The server's ClickHouse: the configured one or, on migrated data, the one the event migration cut over to.
    private static ClickHouseClient Client(Dataset data) => new(ConnectionString(data));

    /// <summary>
    /// The connection string of <paramref name="data"/>'s ClickHouse store (configured, or migrated to), as the container's
    /// own user: a store opened as a tenant's user (<see cref="TenantUserClickHouseBackend"/>) can't read others' queries.
    /// </summary>
    public static string ConnectionString(Dataset data) =>
        new ClickHouseConnectionStringBuilder(
            ConfiguredConnectionString(data)
                ?? EventMigrationState.Read(data.Server.DataPath)?.ConnectionString
                ?? throw new InvalidOperationException("The server has no ClickHouse connection string."))
        {
            Username = ClickHouseBackend.Username,
            Password = ClickHouseBackend.Password,
        }.ConnectionString;

    private static string? ConfiguredConnectionString(Dataset data) =>
        data.Server.Services.GetRequiredService<IConfiguration>()["Storage:ClickHouse:ConnectionString"];
}
