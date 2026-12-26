using System.Globalization;
using System.Text;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Testcontainers.ClickHouse;
using TellTail.Core.Traces;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>
/// Key batches' room under the server's memory on small servers (#357): ClickHouse in containers of 1, 2 and 4 GiB and 4
/// CPUs, the heavy reads at the default 512 MiB spill limit. What gates is small: that 24.3, 24.8 and 25.8 capped at 2 GiB
/// have a limit of at most 2 GiB (their cgroup's memory), and that on 25.8 with 2 GiB the server warns that key batches
/// are off and the limit it names turns them on. The matrix the room was chosen by runs only with
/// <see cref="MatrixVariable"/> set (about an hour here, under other work); the table it made is on
/// <see cref="ClickHouseEventStore.BatchRoom"/>.
/// </summary>
public sealed class ClickHouseSmallServerTests
{
    /// <summary>Set (to anything) to run <see cref="The_server_s_room_for_key_batches_is_measured"/>.</summary>
    public const string MatrixVariable = "TELLTAIL_SMALL_SERVER_MATRIX";

    // The runs per cell of the matrix (5 by default), and the releases (tags, comma-separated: 25.8,24.8 by default) and
    // server sizes (GiB: 4,2,1) to run, for part of it.
    private const string RunsVariable = "TELLTAIL_SMALL_SERVER_RUNS";

    private const string ReleasesVariable = "TELLTAIL_SMALL_SERVER_RELEASES";

    private const string SizesVariable = "TELLTAIL_SMALL_SERVER_SIZES";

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
        // 24.3 in a container capped at 2 GiB showed the host's memory as max_server_memory_usage (14.9 GB): the store
        // takes nine tenths of the cgroup's memory where that is lower.
        await using var server = await StartAsync(image, 2 * GiB);
        using var store = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = server.ConnectionString("d" + Guid.NewGuid().ToString("N")) }, Ct);

        ClickHouseQueryLog.Note($"ClickHouse {await server.VersionAsync()} capped at 2 GiB, as the store found it", store.ServerSpilling);
        Assert.True(store.ServerMemoryLimit is > 0 and <= 2 * GiB, store.ServerSpilling);
        Assert.Equal(2 * GiB, store.CGroupMemory);
    }

    [Fact]
    public async Task On_a_server_with_2_GiB_the_server_warns_that_key_batches_are_off_and_the_limit_it_names_turns_them_on()
    {
        // At the default 512 MiB, the room a server with 2 GiB leaves (its limit, 1.8 GiB, over the divisor) is no further
        // than the limit: no batches, as before #321, and a warning at startup naming the limits and the one at or below
        // which they run until twice it.
        await using var clickHouse = await StartAsync(Release258, 2 * GiB);
        var logs = new ListLoggerProvider();
        var connectionString = clickHouse.ConnectionString("d" + Guid.NewGuid().ToString("N"));
        await using var server = TellTailFactory.With(
            new Dictionary<string, string> { ["Storage:Provider"] = "ClickHouse", ["Storage:ClickHouse:ConnectionString"] = connectionString },
            services => services.AddSingleton<ILoggerProvider>(logs));
        var store = server.Services.GetRequiredService<ClickHouseEventStore>();

        const long limit = 1_932_735_283L;
        var on = limit / (2 * ClickHouseEventStore.DefaultServerRoomDivisor);
        Assert.Equal((limit, on), (store.ServerMemoryLimit, store.BatchesOnAtOrBelow));
        var warning = Assert.Single(logs.Messages, m => m.Level == LogLevel.Warning && m.Text.StartsWith("Key batches are off", StringComparison.Ordinal)).Text;
        Assert.Contains(": the ClickHouse server's memory leaves no room above them", warning, StringComparison.Ordinal);
        Assert.Contains("Storage:ClickHouse:TraceSpillBytes, Storage:ClickHouse:ServicePerformanceSpillBytes, Storage:ClickHouse:ServiceMapSpillBytes", warning, StringComparison.Ordinal);
        Assert.Contains(string.Create(CultureInfo.InvariantCulture, $"Set them to {on} or less"), warning, StringComparison.Ordinal);

        await store.AppendAsync(
            [.. Enumerable.Range(1, 100).Select(i => new Span
            {
                TraceId = i.ToString("x32", CultureInfo.InvariantCulture),
                SpanId = "0000000000000001",
                Name = "GET /",
                Kind = SpanKinds.Server,
                Start = T0.AddMilliseconds(i),
                DurationNs = 1_000_000,
                Status = SpanStatuses.Unset,
                IngestedAt = T0,
                Service = "api",
            })],
            Ct);
        store.TraceSearchWindows = false;
        using var client = new ClickHouseClient(ClickHouseConnections.Settings(connectionString));
        foreach (var (spillBytes, batches) in new[] { (SpillBytes, 0L), (on, 2 * on) })
        {
            store.TraceSpillBytes = spillBytes;
            var since = await ClickHouseQueryLog.NowAsync(client, Ct, dispose: false);
            Assert.Equal(100, (await store.ListTracesAsync(new TraceSearch { Limit = 101 }, Ct)).Count);
            var search = Assert.Single(await ClickHouseQueryLog.SpillsAsync(client, since, spillBytes, expected: 1, Ct, dispose: false));
            Assert.Equal(batches, search.AggregationKeyBytes);
        }
    }

    /// <summary>The shapes of the matrix: the reads, over the data each seeds.</summary>
    private sealed record Shape(string Name, string Data, Func<ClickHouseEventStore, Task<object>> Read);

    // The data sets: each the rows one INSERT ... SELECT seeds, in blocks of the rows given (4 to 32 MiB).
    private static readonly Dictionary<string, (string Sql, int BlockRows)> Data = new()
    {
        // Traces of one span whose root name is 128 KiB long: as many keys as traces, few and wide (council r3 of #321).
        ["4,500 keys"] = (WideRoots(4_500), 32),
        ["3,500 keys"] = (WideRoots(3_500), 32),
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
        // Per release and server size, each shape 5 times without batches (the store's shape where the room leaves none)
        // and 5 times per divisor whose room sends batches (a divisor whose threshold another already ran shares its
        // runs), taking turns. A cell passes when every run finishes, without MEMORY_LIMIT_EXCEEDED (241), with the
        // result of the runs without batches, and at a peak of at most 75% of the server's limit; a divisor whose room
        // sends no batches at a size is the runs without them there.
        if (Environment.GetEnvironmentVariable(MatrixVariable) is null)
        {
            Assert.Skip($"Set {MatrixVariable} to run the matrix (about an hour).");
        }

        var runs = int.TryParse(Environment.GetEnvironmentVariable(RunsVariable), CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 5;
        long[] divisors = [4, 3, 2];
        // The releases (tags) and sizes (GiB) to run, for a run of part of the matrix: all by default.
        var releases = (Environment.GetEnvironmentVariable(ReleasesVariable) ?? "25.8,24.8").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var sizes = (Environment.GetEnvironmentVariable(SizesVariable) ?? "4,2,1").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(s => long.Parse(s, CultureInfo.InvariantCulture) * GiB).ToList();
        var report = Path.Combine(Path.GetTempPath(), "telltail-small-server-matrix.md");
        File.WriteAllText(report, $"| ClickHouse | Server | Limit | Shape | No batches | {string.Join(" | ", divisors.Select(d => $"÷{d}"))} |{Environment.NewLine}| --- | --- | --- | --- | --- |{string.Concat(divisors.Select(_ => " --- |"))}{Environment.NewLine}");
        TestContext.Current.TestOutputHelper?.WriteLine($"Matrix: {report}");
        var (failed, inconclusive, unmeasured, withoutBatchesFailed) = (new List<string>(), new List<string>(), new List<string>(), new List<string>());
        void Report(string line)
        {
            File.AppendAllText(report, line + Environment.NewLine);
            ClickHouseQueryLog.Note("ClickHouse small servers (#357)", line);
        }

        foreach (var image in releases.Select(r => $"clickhouse/clickhouse-server:{r}"))
        {
            // A shape's result without batches, by its name: the same data at every size.
            var expected = new Dictionary<string, string>();
            foreach (var size in sizes)
            {
                await using var server = await StartAsync(image, size, fourCpus: true);
                var version = await server.VersionAsync();
                var idle = await server.ScalarAsync("SELECT value FROM system.metrics WHERE metric = 'MemoryTracking'");
                ClickHouseQueryLog.Note($"ClickHouse {version} with {size / GiB} GiB", $"idle at {long.Parse(idle, CultureInfo.InvariantCulture) / MiB} MiB");
                // A data set dropped, or why not (council r6): a server too stressed to drop one leaves it in its memory
                // and on its disk, so the data sets after it on this server aren't measured, and the matrix goes on.
                string? dropFailed = null;
                async Task<string?> DroppedAsync(Seeded dropped)
                {
                    try
                    {
                        await DropAsync(server, dropped.ConnectionString);
                        return null;
                    }
                    catch (Exception e) when (!Ct.IsCancellationRequested && e is ClickHouseServerException or HttpRequestException or OperationCanceledException or TimeoutException or IOException)
                    {
                        return e is TimeoutException ? e.Message : Failure(e);
                    }
                }

                // One data set at a time, dropped after its shapes: what the others leave in the server's memory (its
                // caches, the pages jemalloc keeps) is no part of a run.
                foreach (var data in Shapes.Select(s => s.Data).Distinct())
                {
                    if (!await server.AliveAsync())
                    {
                        Report($"| {version} | {size / GiB} GiB | | {data}: the server stopped (killed or crashed) |");
                        unmeasured.Add($"{version}, {size / GiB} GiB, {data}");
                        continue;
                    }

                    // After the liveness check (council r9): a server that stopped is reported as stopped, not as a failed
                    // drop.
                    if (dropFailed is not null)
                    {
                        Report($"| {version} | {size / GiB} GiB | | {data}: not measured, the data set before it wasn't dropped ({dropFailed}) |");
                        unmeasured.Add($"{version}, {size / GiB} GiB, {data}");
                        continue;
                    }

                    Seeded seeded;
                    try
                    {
                        seeded = await SeedAsync(server, Data[data].Sql, Data[data].BlockRows);
                    }
                    catch (Exception e) when (!Ct.IsCancellationRequested && e is ClickHouseServerException or HttpRequestException or OperationCanceledException or TimeoutException or IOException or SeedingLeftBehindException)
                    {
                        dropFailed = (e as SeedingLeftBehindException)?.DropFailure;
                        Report($"| {version} | {size / GiB} GiB | | seeding {data} failed: {e.Message.Split('\n')[0]} |");
                        unmeasured.Add($"{version}, {size / GiB} GiB, {data}");
                        continue;
                    }

                    using var seededStore = seeded.Store;
                    var limit = seeded.Store.ServerMemoryLimit;
                    if (limit <= 0)
                    {
                        // No limit read: a room of 0 would send batches until twice the limit, not none.
                        Report($"| {version} | {size / GiB} GiB | | {data}: the server's memory limit wasn't read, not measured |");
                        unmeasured.Add($"{version}, {size / GiB} GiB, {data}");
                        dropFailed = await DroppedAsync(seeded);
                        continue;
                    }

                    foreach (var shape in Shapes.Where(s => s.Data == data))
                    {
                        if (!await server.AliveAsync())
                        {
                            // Stopped since (council r4): its cells aren't measured, rather than filled with runs
                            // that weren't.
                            Report($"| {version} | {size / GiB} GiB | | {shape.Name}: the server stopped (killed or crashed) |");
                            unmeasured.Add($"{version}, {size / GiB} GiB, {shape.Name}");
                            continue;
                        }

                        var (store, connectionString) = seeded;
                        // No batches and each threshold a divisor sends (a divisor whose threshold another sends shares
                        // its runs), taking turns run by run, each round starting one setting further on (council r1,
                        // r2): no setting always runs first, or after the same one.
                        var settings = new List<(long Divisor, long? Threshold, List<Run> Results)> { (Math.Max(1, limit), null, []) };
                        foreach (var divisor in divisors)
                        {
                            var threshold = Math.Min(2 * SpillBytes, limit / divisor);
                            if (threshold > SpillBytes && settings.All(s => s.Threshold != threshold))
                            {
                                settings.Add((divisor, threshold, []));
                            }
                        }

                        for (var i = 0; i < runs; i++)
                        {
                            for (var j = 0; j < settings.Count; j++)
                            {
                                var (divisor, threshold, results) = settings[(i + j) % settings.Count];
                                store.ServerRoomDivisor = divisor;
                                var run = await RunAsync(connectionString, store, shape);
                                results.Add(run);
                                if (threshold is null && run.Result is { } result)
                                {
                                    expected.TryAdd(shape.Name, result);
                                }
                            }
                        }

                        // The runs without batches at this size, or where none finished, at another size of this release
                        // (council r5).
                        var reference = settings[0].Results.Select(r => r.Result).FirstOrDefault(r => r is not null) ?? expected.GetValueOrDefault(shape.Name);
                        var cells = new List<string> { Cell(settings[0].Results, limit, reference) };
                        // Reported (council r3, r5): the cells a divisor turns off are these runs.
                        switch (Judge(settings[0].Results, limit, reference))
                        {
                            case Verdict.Fail:
                                withoutBatchesFailed.Add($"{version}, {size / GiB} GiB, {shape.Name}");
                                break;
                            case Verdict.NotMeasured:
                                inconclusive.Add($"{version}, {size / GiB} GiB, {shape.Name}, no batches");
                                break;
                        }

                        foreach (var divisor in divisors)
                        {
                            var threshold = Math.Min(2 * SpillBytes, limit / divisor);
                            if (threshold <= SpillBytes)
                            {
                                cells.Add("off");
                                continue;
                            }

                            var results = settings.Single(s => s.Threshold == threshold).Results;
                            Assert.All(results.Where(r => r.Spill is not null), r => Assert.Equal(threshold, r.Spill!.Value.AggregationKeyBytes));
                            cells.Add(Cell(results, limit, reference, threshold));
                            switch (Judge(results, limit, reference))
                            {
                                case Verdict.Fail:
                                    failed.Add($"{version}, {size / GiB} GiB, {shape.Name}, ÷{divisor}");
                                    break;
                                case Verdict.NotMeasured:
                                    // Runs the harness couldn't measure, or none without batches finished, here or at
                                    // another size, to hold them to: neither a pass nor a fail.
                                    inconclusive.Add($"{version}, {size / GiB} GiB, {shape.Name}, ÷{divisor}");
                                    break;
                            }
                        }

                        Report($"| {version} | {size / GiB} GiB | {limit / MiB} MiB | {shape.Name} | {string.Join(" | ", cells)} |");
                    }

                    if (size == 2 * GiB && data == "10M spans" && await server.AliveAsync())
                    {
                        try
                        {
                            await ConcurrentSearchesAsync(version, seeded, divisors, report);
                        }
                        catch (Exception e) when (!Ct.IsCancellationRequested)
                        {
                            // Reported, not gating, so no end to the matrix (council r3).
                            Report($"{Environment.NewLine}Two 10M-span searches at once: stopped, {Failure(e)}{Environment.NewLine}");
                        }
                    }

                    dropFailed = await DroppedAsync(seeded);
                }
            }
        }

        File.AppendAllText(report, $"{Environment.NewLine}Cells that failed: {(failed.Count == 0 ? "none" : string.Join("; ", failed))}{Environment.NewLine}");
        File.AppendAllText(report, $"{Environment.NewLine}Cells not measured in full, or without a result without batches to compare: {(inconclusive.Count == 0 ? "none" : string.Join("; ", inconclusive))}{Environment.NewLine}");
        File.AppendAllText(report, $"{Environment.NewLine}Not measured (the server stopped, a seeding failed, or no limit read): {(unmeasured.Count == 0 ? "none" : string.Join("; ", unmeasured))}{Environment.NewLine}");
        File.AppendAllText(report, $"{Environment.NewLine}Failed without batches (what the cells a divisor turns off run): {(withoutBatchesFailed.Count == 0 ? "none" : string.Join("; ", withoutBatchesFailed))}{Environment.NewLine}");
        ClickHouseQueryLog.Note("ClickHouse small servers (#357), cells that failed", failed.Count == 0 ? "none" : string.Join("; ", failed));
    }

    // Two 10M-span searches at once on a server with 2 GiB, from two stores (one heavy search at a time per node), per
    // divisor whose room sends batches there: reported, not gating.
    private static async Task ConcurrentSearchesAsync(string version, Seeded seeded, long[] divisors, string report)
    {
        var (store, connectionString) = seeded;
        using var other = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connectionString }, Ct);
        other.TraceSearchWindows = false;
        if (other.ServerSpilling != store.ServerSpilling)
        {
            // The second store read something else at its open (a read past its deadline on a busy server, say), so the
            // two wouldn't send the same settings (council r8): not measured.
            File.AppendAllText(report, $"{Environment.NewLine}Two 10M-span searches at once: not measured, the second store read {other.ServerSpilling}, the first {store.ServerSpilling}{Environment.NewLine}");
            return;
        }

        var limit = store.ServerMemoryLimit;
        foreach (var divisor in divisors.Prepend(Math.Max(1, limit)))
        {
            (store.ServerRoomDivisor, other.ServerRoomDivisor) = (divisor, divisor);
            using var client = new ClickHouseClient(ClickHouseConnections.Settings(connectionString));
            var setting = divisor == limit ? "no batches" : Math.Min(2 * SpillBytes, limit / divisor) <= SpillBytes ? string.Create(CultureInfo.InvariantCulture, $"÷{divisor} (off: no batches)") : string.Create(CultureInfo.InvariantCulture, $"÷{divisor}");
            string line;
            try
            {
                if (!await SettleAsync(client))
                {
                    // Not from a server at rest (council r6): not measured, like a matrix run.
                    File.AppendAllText(report, $"{Environment.NewLine}Two 10M-span searches at once, {setting}: not measured, the server's memory still moving after 20 s{Environment.NewLine}");
                    continue;
                }

                var since = await WithinAsync(TimeSpan.FromSeconds(30), t => ClickHouseQueryLog.NowAsync(client, t, dispose: false));
                var outcomes = await Task.WhenAll(Outcome(store), Outcome(other));
                var spills = await WithinAsync(TimeSpan.FromSeconds(90), t => ClickHouseQueryLog.SpillsAsync(client, since, SpillBytes, expected: outcomes.Count(o => o is null), t, dispose: false));
                line = string.Create(CultureInfo.InvariantCulture,
                    $"Two 10M-span searches at once, {setting}: {string.Join(", ", outcomes.Select(o => o ?? "finished"))}; peaks {string.Join(" and ", spills.Select(s => $"{s.MemoryBytes / MiB} MiB in {s.DurationMs} ms"))}");
            }
            catch (Exception e) when (!Ct.IsCancellationRequested)
            {
                // A harness step that failed (settling, query_log) leaves this setting unmeasured and the next ones to run
                // (council r8), as in a matrix run.
                File.AppendAllText(report, $"{Environment.NewLine}Two 10M-span searches at once, {setting}: not measured, {Failure(e)}{Environment.NewLine}");
                continue;
            }

            File.AppendAllText(report, $"{Environment.NewLine}{line}{Environment.NewLine}");
            ClickHouseQueryLog.Note($"ClickHouse {version} with 2 GiB (#357)", line);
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

    /// <summary>A seeding that failed, whose database couldn't be dropped after it: the seeding's error, and the drop's.</summary>
    private sealed class SeedingLeftBehindException(string dropFailure, Exception seeding) : Exception(seeding.Message, seeding)
    {
        public string DropFailure { get; } = dropFailure;
    }

    /// <summary>
    /// A run: its result (as JSON) and query_log row, or why the server failed it; or why it wasn't measured (the
    /// harness's own steps failing: settling, or a query_log row that didn't come), which counts for no setting.
    /// </summary>
    private sealed record Run(string? Result, ClickHouseQueryLog.Spill? Spill, string? Failure, string? Unmeasured = null);

    private static async Task<Run> RunAsync(string connectionString, ClickHouseEventStore store, Shape shape)
    {
        // Only the shape's own read fails a run (council r3): a busy host can make the harness's steps around it fail.
        using var client = new ClickHouseClient(ClickHouseConnections.Settings(connectionString));
        long since;
        try
        {
            if (!await SettleAsync(client))
            {
                return new(null, null, null, "settling: the server's memory still moving after 20 s");
            }

            since = await WithinAsync(TimeSpan.FromSeconds(30), t => ClickHouseQueryLog.NowAsync(client, t, dispose: false));
        }
        catch (Exception e) when (!Ct.IsCancellationRequested)
        {
            return new(null, null, null, $"settling: {Failure(e)}");
        }

        string result;
        try
        {
            result = JsonSerializer.Serialize(await shape.Read(store));
        }
        catch (Exception e) when (!Ct.IsCancellationRequested)
        {
            return new(null, null, Failure(e));
        }

        try
        {
            var spills = await WithinAsync(TimeSpan.FromSeconds(90), t => ClickHouseQueryLog.SpillsAsync(client, since, SpillBytes, expected: 1, t, dispose: false));
            return new(result, Assert.Single(spills), null);
        }
        catch (Exception e) when (!Ct.IsCancellationRequested)
        {
            return new(result, null, null, $"query_log: {Failure(e)}");
        }
    }

    // The runs a setting's cell counts: those measured.
    private static List<Run> Measured(IEnumerable<Run> runs) => [.. runs.Where(r => r.Unmeasured is null)];

    // Each run starts from a server at rest: jemalloc keeps the pages a query freed, and ClickHouse sets its total memory
    // to the process's resident memory every second, so back to back, a run would pay for the one before it (in the first
    // pass, without this, the run without batches failed at 2 GiB for 3 of 5 shapes, "(total) memory limit exceeded").
    // Purged (where the release can), then until the total's last three samples, a second apart, lie within 8 MiB of
    // one another, all within 20 s of the start, the purge's time included (council r4, r5, r6, r7); false if they didn't,
    // and the run then isn't measured. A read that hangs throws a TimeoutException after 10 s.
    private static async Task<bool> SettleAsync(ClickHouseClient client)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var samples = new List<long>();
        try
        {
            try
            {
                await WithinAsync(TimeSpan.FromSeconds(10), t => client.ExecuteNonQueryAsync("SYSTEM JEMALLOC PURGE", null, null, t));
            }
            catch (ClickHouseServerException)
            {
                // A release or build without it: the wait alone.
            }

            while (true)
            {
                await Task.Delay(1000, deadline.Token);
                var total = await WithinAsync(TimeSpan.FromSeconds(10), t => client.ExecuteScalarAsync("SELECT value FROM system.metrics WHERE metric = 'MemoryTracking'", null, null, t));
                if (deadline.IsCancellationRequested)
                {
                    // A sample that came after the deadline (a read takes up to 10 s): not settled in time (council r7).
                    return false;
                }

                samples.Add(Convert.ToInt64(total, CultureInfo.InvariantCulture));
                if (samples.Count >= 3 && samples[^3..].Max() - samples[^3..].Min() <= 8 * MiB)
                {
                    return true;
                }
            }
        }
        catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
        {
            return false;
        }
    }

    // A harness read waited on for at most limit, whatever the driver does (council r5, r6): it reads a body with blocking
    // reads its token can't stop, so a server that stalls after its headers would hold the matrix. Past the limit the
    // read is cancelled and left behind, and a TimeoutException thrown: the run isn't measured, a seeding fails, the
    // server counts as stopped.
    private static async Task<T> WithinAsync<T>(TimeSpan limit, Func<CancellationToken, Task<T>> read)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var task = read(wait.Token);
        if (await Task.WhenAny(task, Task.Delay(limit, Ct)) != task)
        {
            Ct.ThrowIfCancellationRequested();
            await wait.CancelAsync();
            _ = task.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw new TimeoutException($"no answer within {limit.TotalSeconds:0} s");
        }

        return await task;
    }

    private static Task WithinAsync(TimeSpan limit, Func<CancellationToken, Task> read) =>
        WithinAsync(limit, async t =>
        {
            await read(t);
            return true;
        });

    // An exception as the matrix shows it: ClickHouse's error code (241 for MEMORY_LIMIT_EXCEEDED: "241 total" where the
    // server's total memory stopped it, rather than the query's own), or its type.
    private static string Failure(Exception e)
    {
        for (var inner = e; inner is not null; inner = inner.InnerException)
        {
            if (inner is ClickHouseServerException server)
            {
                return server.ErrorCode.ToString(CultureInfo.InvariantCulture)
                    + (server.Message.Contains("(total) memory limit", StringComparison.Ordinal) ? " total" : "");
            }
        }

        return e.GetType().Name;
    }

    private enum Verdict
    {
        Pass,
        Fail,
        NotMeasured,
    }

    // A cell's verdict (council r4): a measured run that failed (241 or another error), peaked past the bar or answered
    // otherwise than without batches fails it, whatever the rest; it passes only with every run measured and a result
    // without batches to hold them to; else it wasn't measured.
    private static Verdict Judge(IReadOnlyList<Run> runs, long limit, string? expected)
    {
        var measured = Measured(runs);
        if (measured.Any(r => r.Failure is not null || r.Spill!.Value.MemoryBytes > limit * PeakShare || (expected is not null && r.Result != expected)))
        {
            return Verdict.Fail;
        }

        return expected is not null && runs.Count > 0 && measured.Count == runs.Count ? Verdict.Pass : Verdict.NotMeasured;
    }

    // A cell: how many runs finished, and their peaks (as a share of the server's limit) and durations; a pass needs a
    // result without batches to hold it to.
    private static string Cell(IReadOnlyList<Run> runs, long limit, string? expected, long? threshold = null)
    {
        var finished = runs.Where(r => r.Spill is not null).Select(r => r.Spill!.Value).ToList();
        var text = new StringBuilder();
        var measured = Measured(runs);
        var verdict = Judge(runs, limit, expected) switch
        {
            Verdict.Pass => "**pass**",
            Verdict.Fail => "fail",
            _ => "not measured",
        };
        text.Append(CultureInfo.InvariantCulture, $"{verdict} {measured.Count(r => r.Failure is null)}/{measured.Count}");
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

        if (expected is null)
        {
            text.Append(", no result without batches to compare");
        }

        if (runs.Select(r => r.Failure).OfType<string>().Distinct().ToList() is [_, ..] failures)
        {
            text.Append(CultureInfo.InvariantCulture, $", failed: {string.Join(", ", failures)}");
        }

        if (runs.Select(r => r.Unmeasured).OfType<string>().ToList() is [_, ..] unmeasured)
        {
            text.Append(CultureInfo.InvariantCulture, $", {unmeasured.Count} not measured: {string.Join(", ", unmeasured.Distinct())}");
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
        try
        {
            store.TraceSearchWindows = false;
            using var client = new ClickHouseClient(ClickHouseConnections.Settings(connectionString));
            var settings = new Dictionary<string, object>
            {
                ["max_block_size"] = blockRows,
                ["max_insert_block_size"] = blockRows,
                ["min_insert_block_size_rows"] = blockRows,
                ["min_insert_block_size_bytes"] = 0,
                ["max_insert_threads"] = 1,
                ["max_threads"] = 1,
            };
            await client.ExecuteNonQueryAsync(
                $$"""
                INSERT INTO spans (trace_id, span_id, parent_span_id, name, kind, start, duration_ns, status, attributes, events, links, service, ingested_at)
                SELECT trace_id, span_id, parent_span_id, name, kind, start, duration_ns, 'Unset', '{}', '[]', '[]', 'api', toDateTime64('2026-12-03 12:00:00', 6, 'UTC')
                FROM ({{sql}})
                """,
                null, new QueryOptions { CustomSettings = settings }, Ct);
            await client.ExecuteNonQueryAsync("OPTIMIZE TABLE spans FINAL", null, new QueryOptions { CustomSettings = new Dictionary<string, object> { ["max_threads"] = 1 } }, Ct);
            _ = await SettleAsync(client);
            return new(store, connectionString);
        }
        catch (Exception e)
        {
            // A seeding that failed leaves nothing behind for the next data set (council r2): its store, and the parts
            // it committed. A drop that fails too keeps the seeding's error, and says so (council r7), so the data sets
            // after it on this server aren't measured beside what it left.
            store.Dispose();
            try
            {
                await DropAsync(server, connectionString);
            }
            catch (Exception drop) when (!Ct.IsCancellationRequested && drop is ClickHouseServerException or HttpRequestException or OperationCanceledException or TimeoutException or IOException)
            {
                throw new SeedingLeftBehindException(drop is TimeoutException ? drop.Message : Failure(drop), e);
            }

            throw;
        }
    }

    // A seeded database dropped, or a TimeoutException where the server doesn't answer.
    private static async Task DropAsync(ClickHouseServer server, string connectionString)
    {
        if (!await server.AliveAsync())
        {
            // Not dropped is not dropped (council r8): a server slow rather than gone may answer by the next data set,
            // which would then be measured beside this one.
            throw new TimeoutException("the server didn't answer, so the database wasn't dropped");
        }

        await server.ExecuteAsync($"DROP DATABASE IF EXISTS {new ClickHouseClientSettings(connectionString).Database} SYNC");
    }

    // ClickHouse in a container with memory bytes, and 4 CPUs for the matrix (the gating tests ask for none, so that a
    // Docker host with fewer runs them, council r2); skipped without Docker, except in CI.
    private static async Task<ClickHouseServer> StartAsync(string image, long memory, bool fourCpus = false)
    {
        // Built inside the try: without Docker, Build() itself may throw (council r2).
        ClickHouseContainer? container = null;
        try
        {
            container = new ClickHouseBuilder(image)
                .WithUsername(ClickHouseBackend.Username)
                .WithPassword(ClickHouseBackend.Password)
                .WithCreateParameterModifier(p =>
                {
                    var host = p.HostConfig ??= new HostConfig();
                    (host.Memory, host.MemorySwap) = (memory, memory);
                    if (fourCpus)
                    {
                        host.NanoCPUs = 4_000_000_000;
                    }
                })
                .Build();
            await container.StartAsync(Ct);
        }
        catch (Exception e)
        {
            // A container that didn't start goes now, not when the reaper gets to it (council r3).
            if (container is not null)
            {
                await container.DisposeAsync();
            }

            if (e is DockerUnavailableException && Environment.GetEnvironmentVariable("CI") is null)
            {
                Assert.Skip("Docker is not available.");
            }

            throw;
        }

        return new(container);
    }

    private sealed class ClickHouseServer(ClickHouseContainer container) : IAsyncDisposable
    {
        public string ConnectionString(string database) =>
            $"Host={container.Hostname};Port={container.GetMappedPublicPort(8123)};Protocol=http;Database={database};Username={ClickHouseBackend.Username};Password={ClickHouseBackend.Password}";

        // The server's own reads, each waited on for at most its time (council r6).
        public async Task<string> ScalarAsync(string sql)
        {
            using var client = new ClickHouseClient(ClickHouseConnections.Settings(ConnectionString("default")));
            return Convert.ToString(await WithinAsync(TimeSpan.FromSeconds(30), t => client.ExecuteScalarAsync(sql, null, null, t)), CultureInfo.InvariantCulture)!;
        }

        public Task<string> VersionAsync() => ScalarAsync("SELECT version()");

        public async Task ExecuteAsync(string sql)
        {
            using var client = new ClickHouseClient(ClickHouseConnections.Settings(ConnectionString("default")));
            await WithinAsync(TimeSpan.FromMinutes(2), t => client.ExecuteNonQueryAsync(sql, null, null, t));
        }

        // Whether the server answers within 10 s, the probe waited on for that long whatever it does (council r4, r5):
        // the kernel may kill it past its container's memory, and one that closed the connection or hangs has stopped.
        public async Task<bool> AliveAsync()
        {
            try
            {
                return await WithinAsync(TimeSpan.FromSeconds(10), ProbeAsync);
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        private async Task<bool> ProbeAsync(CancellationToken cancellationToken)
        {
            try
            {
                using var client = new ClickHouseClient(ClickHouseConnections.Settings(ConnectionString("default")));
                await client.ExecuteScalarAsync("SELECT 1", null, null, cancellationToken);
                return true;
            }
            catch (ClickHouseServerException)
            {
                // An error is an answer (241 right after a heavy shape, say): the server is alive (council r5).
                return true;
            }
            catch (Exception e) when (!Ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or TimeoutException or IOException)
            {
                return false;
            }
        }

        public ValueTask DisposeAsync() => container.DisposeAsync();
    }
}
