using System.Globalization;
using System.Text;
using System.Text.Json;
using ClickHouse.Driver;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using Testcontainers.ClickHouse;
using TellTail.Core.Traces;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>
/// Key batches' room under the server's memory on small servers (#357): ClickHouse in containers of 1, 2 and 4 GiB and 4
/// CPUs, the heavy reads at the default 512 MiB spill limit. What gates is small: that 24.x capped at 2 GiB has a limit
/// of at most 2 GiB (its cgroup's memory), and that on a server with 2 GiB the reads that spill hold with the room the
/// store leaves. The matrix the room was chosen by (<see cref="ClickHouseEventStore.BatchRoom"/>) runs only with
/// <see cref="MatrixVariable"/> set: about an hour here.
/// </summary>
public sealed class ClickHouseSmallServerTests
{
    /// <summary>Set (to anything) to run <see cref="The_server_s_room_for_key_batches_is_measured"/>.</summary>
    public const string MatrixVariable = "TELLTAIL_SMALL_SERVER_MATRIX";

    // The runs per cell of the matrix: 5 by default.
    private const string RunsVariable = "TELLTAIL_SMALL_SERVER_RUNS";

    private const long GiB = 1L << 30;

    private const long MiB = 1L << 20;

    private const long SpillBytes = ClickHouseOptions.DefaultSpillBytes;

    // The share of the server's limit a read's peak may reach for its cell to pass.
    private const double PeakShare = 0.75;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-03T12:00:00Z", CultureInfo.InvariantCulture);

    // The releases measured: the oldest the store reads the cgroup of on its own (24.x), and the conformance suite's.
    private const string Release248 = "clickhouse/clickhouse-server:24.8";

    private const string Release258 = "clickhouse/clickhouse-server:25.8";

    [Theory]
    [InlineData("clickhouse/clickhouse-server:24.3")]
    [InlineData(Release248)]
    [InlineData(Release258)]
    public async Task A_server_capped_at_2_GiB_has_a_limit_of_at_most_2_GiB_whatever_memory_its_host_has(string image)
    {
        // 24.3 in a container capped at 2 GiB showed the host's memory as max_server_memory_usage (13.9 GB): the store
        // takes nine tenths of the cgroup's memory where that is lower.
        await using var server = await StartAsync(image, 2 * GiB);
        using var store = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = server.ConnectionString("d" + Guid.NewGuid().ToString("N")) }, Ct);

        ClickHouseQueryLog.Note($"ClickHouse {await server.VersionAsync()} capped at 2 GiB, as the store found it", store.ServerSpilling);
        Assert.True(store.ServerMemoryLimit is > 0 and <= 2 * GiB, store.ServerSpilling);
        Assert.Equal(2 * GiB, store.CGroupMemory);
    }

    /// <summary>The shapes of the matrix: the reads, over the data each seeds.</summary>
    private sealed record Shape(string Name, string Data, Func<ClickHouseEventStore, Task<object>> Read);

    // The data sets: each the rows one INSERT ... SELECT seeds, in blocks of the rows given (32 MiB or less).
    private static readonly Dictionary<string, (string Sql, int BlockRows)> Data = new()
    {
        // Traces of one span whose root name is 128 KiB long: as many keys as traces, few and wide (council r3 of #321).
        ["4,500 keys"] = (WideRoots(4_500), 256),
        ["3,500 keys"] = (WideRoots(3_500), 256),
        // A million traces of ten spans: the trace search and service map over 10 million spans.
        ["10M spans"] = (
            """
            SELECT leftPad(lower(hex(intDiv(number, 10) + 1)), 32, '0') AS trace_id,
                   leftPad(lower(hex(number % 10 + 1)), 16, '0') AS span_id,
                   if(number % 10 = 0, NULL, leftPad(lower(hex(number % 10)), 16, '0')) AS parent_span_id,
                   concat('step ', toString(number % 10 + 1)) AS name,
                   if(number % 10 = 0, 'Server', 'Internal') AS kind,
                   addMilliseconds(toDateTime64('2026-12-03 12:00:00', 9, 'UTC'), intDiv(number, 10) + 1 + number % 10 + 1) AS start,
                   (19 - number % 10) * 1000000 AS duration_ns
            FROM numbers(10000000)
            """, 65_536),
        // A million operations of one service, one request each, whose names carry a 2 KiB query string.
        ["1M operations"] = (
            """
            SELECT leftPad(lower(hex(number + 1)), 32, '0') AS trace_id,
                   leftPad('1', 16, '0') AS span_id,
                   CAST(NULL, 'Nullable(String)') AS parent_span_id,
                   concat('GET /items/', leftPad(toString(number + 1), 7, '0'), '?', repeat('q', 2048)) AS name,
                   'Server' AS kind,
                   addMilliseconds(toDateTime64('2026-12-03 12:00:00', 9, 'UTC'), number + 2) AS start,
                   19000000 AS duration_ns
            FROM numbers(1000000)
            """, 16_384),
    };

    private static string WideRoots(int traces) => string.Create(CultureInfo.InvariantCulture,
        $"""
        SELECT leftPad(lower(hex(number + 1)), 32, '0') AS trace_id,
               leftPad('1', 16, '0') AS span_id,
               CAST(NULL, 'Nullable(String)') AS parent_span_id,
               concat(leftPad(toString(number + 1), 5, '0'), ' ', repeat('n', 131072)) AS name,
               'Server' AS kind,
               addMilliseconds(toDateTime64('2026-12-03 12:00:00', 9, 'UTC'), number + 2) AS start,
               19000000 AS duration_ns
        FROM numbers({traces})
        """);

    private static readonly Shape[] Shapes =
    [
        new("trace search, 4,500 keys of 128 KiB", "4,500 keys", Search),
        new("trace search, 3,500 keys of 128 KiB", "3,500 keys", Search),
        new("trace search, 10M spans", "10M spans", Search),
        new("operations ranking, 1M operations with 2 KiB names", "1M operations", async store =>
            await store.GetOperationsAsync(new ServicePerformanceQuery { Service = "api", From = T0, To = T0.AddHours(1), Limit = 100, Sort = RequestSort.P95 }, Ct)),
        new("service map, 10M spans", "10M spans", async store =>
            await store.GetServiceMapAsync(new ServiceMapQuery { From = T0, To = T0.AddHours(1) }, Ct)),
    ];

    private static async Task<object> Search(ClickHouseEventStore store) => await store.ListTracesAsync(new TraceSearch { Limit = 101 }, Ct);

    [Fact]
    public async Task The_server_s_room_for_key_batches_is_measured()
    {
        // Per release and server size, each shape once without batches (the store's shape where the room leaves none),
        // then 5 times per divisor whose room sends batches (a divisor whose threshold another already ran shares its
        // runs). A cell passes when every run finishes, without MEMORY_LIMIT_EXCEEDED (241), with the result of the run
        // without batches, and at a peak of at most 75% of the server's limit; a divisor whose room sends no batches at a
        // size is the run without them there.
        if (Environment.GetEnvironmentVariable(MatrixVariable) is null)
        {
            Assert.Skip($"Set {MatrixVariable} to run the matrix (about an hour).");
        }

        var runs = int.TryParse(Environment.GetEnvironmentVariable(RunsVariable), CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 5;
        long[] divisors = [4, 3, 2];
        var report = Path.Combine(Path.GetTempPath(), "telltail-small-server-matrix.md");
        File.WriteAllText(report, $"| ClickHouse | Server | Limit | Shape | No batches | {string.Join(" | ", divisors.Select(d => $"÷{d}"))} |{Environment.NewLine}| --- | --- | --- | --- | --- |{string.Concat(divisors.Select(_ => " --- |"))}{Environment.NewLine}");
        TestContext.Current.TestOutputHelper?.WriteLine($"Matrix: {report}");
        var failed = new List<string>();
        foreach (var image in new[] { Release258, Release248 })
        {
            // A shape's result without batches, by its name: the same data at every size.
            var expected = new Dictionary<string, string>();
            foreach (var size in new[] { 4 * GiB, 2 * GiB, 1 * GiB })
            {
                await using var server = await StartAsync(image, size);
                var version = await server.VersionAsync();
                var stores = new Dictionary<string, Seeded>();
                try
                {
                    foreach (var (name, (sql, blockRows)) in Data)
                    {
                        stores[name] = await SeedAsync(server, sql, blockRows);
                    }

                    var limit = stores.Values.First().Store.ServerMemoryLimit;
                    var idle = await server.ScalarAsync("SELECT value FROM system.metrics WHERE metric = 'MemoryTracking'");
                    ClickHouseQueryLog.Note($"ClickHouse {version} with {size / GiB} GiB, as the store found it (idle at {long.Parse(idle, CultureInfo.InvariantCulture) / MiB} MiB)", stores.Values.First().Store.ServerSpilling);
                    foreach (var shape in Shapes)
                    {
                        var (store, connectionString) = stores[shape.Data];
                        var cells = new List<string>();
                        store.ServerRoomDivisor = Math.Max(1, limit);
                        var free = await RunAsync(connectionString, store, shape);
                        if (free.Result is { } result)
                        {
                            expected.TryAdd(shape.Name, result);
                        }

                        cells.Add(Cell([free], limit, expected.GetValueOrDefault(shape.Name)));
                        var byThreshold = new Dictionary<long, string>();
                        foreach (var divisor in divisors)
                        {
                            store.ServerRoomDivisor = divisor;
                            var threshold = Math.Min(2 * SpillBytes, limit / divisor);
                            if (threshold <= SpillBytes)
                            {
                                cells.Add("off");
                                continue;
                            }

                            if (byThreshold.TryGetValue(threshold, out var same))
                            {
                                cells.Add(same);
                                continue;
                            }

                            var results = new List<Run>();
                            for (var i = 0; i < runs; i++)
                            {
                                results.Add(await RunAsync(connectionString, store, shape));
                            }

                            Assert.All(results.Where(r => r.Spill is not null), r => Assert.Equal(threshold, r.Spill!.Value.AggregationKeyBytes));
                            var cell = Cell(results, limit, expected.GetValueOrDefault(shape.Name), threshold);
                            byThreshold[threshold] = cell;
                            cells.Add(cell);
                            if (!Passes(results, limit, expected.GetValueOrDefault(shape.Name)))
                            {
                                failed.Add($"{version}, {size / GiB} GiB, {shape.Name}, ÷{divisor}");
                            }
                        }

                        var line = $"| {version} | {size / GiB} GiB | {limit / MiB} MiB | {shape.Name} | {string.Join(" | ", cells)} |";
                        File.AppendAllText(report, line + Environment.NewLine);
                        ClickHouseQueryLog.Note("ClickHouse small servers (#357)", line);
                    }

                    if (size == 2 * GiB)
                    {
                        await ConcurrentSearchesAsync(server, stores["10M spans"], divisors, report);
                    }
                }
                finally
                {
                    foreach (var (store, _) in stores.Values)
                    {
                        store.Dispose();
                    }
                }
            }
        }

        File.AppendAllText(report, $"{Environment.NewLine}Cells that failed: {(failed.Count == 0 ? "none" : string.Join("; ", failed))}{Environment.NewLine}");
        ClickHouseQueryLog.Note("ClickHouse small servers (#357), cells that failed", failed.Count == 0 ? "none" : string.Join("; ", failed));
    }

    // Two 10M-span searches at once on a server with 2 GiB, from two stores (one heavy search at a time per node), per
    // divisor whose room sends batches there: reported, not gating.
    private static async Task ConcurrentSearchesAsync(ClickHouseServer server, Seeded seeded, long[] divisors, string report)
    {
        var (store, connectionString) = seeded;
        using var other = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connectionString }, Ct);
        other.TraceSearchWindows = false;
        var limit = store.ServerMemoryLimit;
        foreach (var divisor in divisors.Prepend(Math.Max(1, limit)))
        {
            (store.ServerRoomDivisor, other.ServerRoomDivisor) = (divisor, divisor);
            using var client = new ClickHouseClient(ClickHouseConnections.Settings(connectionString));
            var since = await ClickHouseQueryLog.NowAsync(client, Ct, dispose: false);
            var outcomes = await Task.WhenAll(Outcome(store), Outcome(other));
            var spills = await ClickHouseQueryLog.SpillsAsync(client, since, SpillBytes, expected: outcomes.Count(o => o is null), Ct, dispose: false);
            var line = string.Create(CultureInfo.InvariantCulture,
                $"Two 10M-span searches at once, {(divisor == limit ? "no batches" : $"÷{divisor}")}: {string.Join(", ", outcomes.Select(o => o ?? "finished"))}; peaks {string.Join(" and ", spills.Select(s => $"{s.MemoryBytes / MiB} MiB in {s.DurationMs} ms"))}");
            File.AppendAllText(report, $"{Environment.NewLine}{line}{Environment.NewLine}");
            ClickHouseQueryLog.Note($"ClickHouse {await server.VersionAsync()} with 2 GiB (#357)", line);
        }

        static async Task<string?> Outcome(ClickHouseEventStore store)
        {
            try
            {
                await Search(store);
                return null;
            }
            catch (Exception e)
            {
                return Failure(e);
            }
        }
    }

    /// <summary>A seeded database: the store on it, and how to connect to it.</summary>
    private sealed record Seeded(ClickHouseEventStore Store, string ConnectionString);

    /// <summary>A run: its result (as JSON) and query_log row, or why it failed.</summary>
    private sealed record Run(string? Result, ClickHouseQueryLog.Spill? Spill, string? Failure);

    private static async Task<Run> RunAsync(string connectionString, ClickHouseEventStore store, Shape shape)
    {
        using var client = new ClickHouseClient(ClickHouseConnections.Settings(connectionString));
        var since = await ClickHouseQueryLog.NowAsync(client, Ct, dispose: false);
        try
        {
            var result = JsonSerializer.Serialize(await shape.Read(store));
            var spills = await ClickHouseQueryLog.SpillsAsync(client, since, SpillBytes, expected: 1, Ct, dispose: false);
            return new(result, Assert.Single(spills), null);
        }
        catch (Exception e) when (!Ct.IsCancellationRequested)
        {
            return new(null, null, Failure(e));
        }
    }

    // An exception as the matrix shows it: ClickHouse's error code (241 for MEMORY_LIMIT_EXCEEDED), or its type.
    private static string Failure(Exception e)
    {
        for (var inner = e; inner is not null; inner = inner.InnerException)
        {
            if (inner is ClickHouseServerException server)
            {
                return server.ErrorCode.ToString(CultureInfo.InvariantCulture);
            }
        }

        return e.GetType().Name;
    }

    private static bool Passes(IReadOnlyList<Run> runs, long limit, string? expected) =>
        runs.All(r => r.Failure is null && (expected is null || r.Result == expected) && r.Spill!.Value.MemoryBytes <= limit * PeakShare);

    // A cell: how many runs passed, and their peaks (as a share of the server's limit) and durations.
    private static string Cell(IReadOnlyList<Run> runs, long limit, string? expected, long? threshold = null)
    {
        var finished = runs.Where(r => r.Spill is not null).Select(r => r.Spill!.Value).ToList();
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{(Passes(runs, limit, expected) ? "**pass**" : "fail")} {runs.Count(r => r.Failure is null)}/{runs.Count}");
        if (finished.Count > 0)
        {
            var (low, high) = (finished.Min(s => s.MemoryBytes), finished.Max(s => s.MemoryBytes));
            text.Append(CultureInfo.InvariantCulture,
                $", {low / MiB}–{high / MiB} MiB ({100.0 * high / limit:0}%), {finished.Min(s => s.DurationMs) / 1000.0:0.0}–{finished.Max(s => s.DurationMs) / 1000.0:0.0} s, {finished.Max(s => s.AggregationParts)} files");
        }

        if (runs.Any(r => r.Result is not null && expected is not null && r.Result != expected))
        {
            text.Append(", results differ");
        }

        if (runs.Select(r => r.Failure).OfType<string>().Distinct().ToList() is [_, ..] failures)
        {
            text.Append(CultureInfo.InvariantCulture, $", failed: {string.Join(", ", failures)}");
        }

        if (threshold is { } bytes)
        {
            text.Append(CultureInfo.InvariantCulture, $" (until {bytes / MiB} MiB)");
        }

        return text.ToString();
    }

    // A database with the store's schema, seeded by sql in blocks of blockRows, merged into one part.
    private static async Task<Seeded> SeedAsync(ClickHouseServer server, string sql, int blockRows)
    {
        var connectionString = server.ConnectionString("d" + Guid.NewGuid().ToString("N"));
        var store = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connectionString }, Ct);
        store.TraceSearchWindows = false;
        using var client = new ClickHouseClient(ClickHouseConnections.Settings(connectionString));
        var settings = new Dictionary<string, object>
        {
            ["max_block_size"] = blockRows,
            ["max_insert_block_size"] = blockRows,
            ["min_insert_block_size_rows"] = blockRows,
            ["min_insert_block_size_bytes"] = 0,
            ["max_insert_threads"] = 1,
            ["max_threads"] = 2,
        };
        await client.ExecuteNonQueryAsync(
            $$"""
            INSERT INTO spans (trace_id, span_id, parent_span_id, name, kind, start, duration_ns, status, attributes, events, links, service, ingested_at)
            SELECT trace_id, span_id, parent_span_id, name, kind, start, duration_ns, 'Unset', '{}', '[]', '[]', 'api', toDateTime64('2026-12-03 12:00:00', 6, 'UTC')
            FROM ({{sql}})
            """,
            null, new QueryOptions { CustomSettings = settings }, Ct);
        await client.ExecuteNonQueryAsync("OPTIMIZE TABLE spans FINAL", null, new QueryOptions { CustomSettings = new Dictionary<string, object> { ["max_threads"] = 2 } }, Ct);
        return new(store, connectionString);
    }

    // ClickHouse in a container with memory bytes and 4 CPUs; skipped without Docker, except in CI.
    private static async Task<ClickHouseServer> StartAsync(string image, long memory)
    {
        var container = new ClickHouseBuilder(image)
            .WithUsername(ClickHouseBackend.Username)
            .WithPassword(ClickHouseBackend.Password)
            .WithCreateParameterModifier(p =>
            {
                var host = p.HostConfig ??= new HostConfig();
                (host.Memory, host.MemorySwap, host.NanoCPUs) = (memory, memory, 4_000_000_000);
            })
            .Build();
        try
        {
            await container.StartAsync(Ct);
        }
        catch (DockerUnavailableException) when (Environment.GetEnvironmentVariable("CI") is null)
        {
            await container.DisposeAsync();
            Assert.Skip("Docker is not available.");
        }

        return new(container);
    }

    private sealed class ClickHouseServer(ClickHouseContainer container) : IAsyncDisposable
    {
        public string ConnectionString(string database) =>
            $"Host={container.Hostname};Port={container.GetMappedPublicPort(8123)};Protocol=http;Database={database};Username={ClickHouseBackend.Username};Password={ClickHouseBackend.Password}";

        public async Task<string> ScalarAsync(string sql)
        {
            using var client = new ClickHouseClient(ClickHouseConnections.Settings(ConnectionString("default")));
            return Convert.ToString(await client.ExecuteScalarAsync(sql, null, null, Ct), CultureInfo.InvariantCulture)!;
        }

        public Task<string> VersionAsync() => ScalarAsync("SELECT version()");

        public ValueTask DisposeAsync() => container.DisposeAsync();
    }
}
