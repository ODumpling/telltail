using System.Text;
using ClickHouse.Driver;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>
/// The sort settings of the queries whose sorts spill at their limit: <see cref="ClickHouseEventStore.SortRatioSetting"/>
/// in the service map (#296), the trace search and waterfall, and the services list and operations (#317), and
/// <see cref="ClickHouseEventStore.SortBlockSetting"/> in all of them (the map from #321); on a server that rejects either:
/// an older one, or one whose settings profile forbids it; <see cref="ClickHouseEventStore.SharedSnapshotSetting"/> in the
/// flame graph (#320); and the limits and first-copy and aggregation settings that the options and the server's own
/// settings choose (#321). A local listener stands in for ClickHouse.
/// </summary>
public sealed class ClickHouseSpillSettingsTests
{
    // RowBinaryWithNamesAndTypes: one UInt64 column, `c`, and no rows (a map, list or trace without any).
    private static readonly byte[] NoRows = [1, 1, (byte)'c', 6, .. "UInt64"u8];

    private const string Unknown =
        "Setting max_bytes_ratio_before_external_sort is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. (UNKNOWN_SETTING)";

    private static readonly ServiceMapQuery Query = new() { From = DateTimeOffset.UnixEpoch, To = DateTimeOffset.UnixEpoch.AddHours(1) };

    private static readonly ServicePerformanceQuery Performance = new() { Service = "api", From = Query.From, To = Query.To };

    // Each query that sends the setting, by name.
    private static readonly Dictionary<string, Func<ClickHouseEventStore, Task>> Reads = new()
    {
        ["service map"] = store => store.GetServiceMapAsync(Query, Ct),
        ["trace search"] = store => store.ListTracesAsync(new TraceSearch(), Ct),
        ["trace"] = store => store.GetTraceAsync("4bf92f3577b34da6a3ce929d0e0e4736", cancellationToken: Ct),
        ["services"] = store => store.GetServicesAsync(Performance with { Service = null }, Ct),
        ["operations"] = store => store.GetOperationsAsync(Performance, Ct),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_server_that_takes_the_settings_gets_both_on_every_query()
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        using var store = server.Connect(new ManualTime());

        foreach (var read in Reads.Values)
        {
            await read(store);
        }

        Assert.Equal(Enumerable.Repeat<string?>("0", Reads.Count), server.Queries);
        // The small blocks in every one, the service map too (#321).
        Assert.Equal(Enumerable.Repeat<string?>(SmallBlocks, Reads.Count), server.Blocks);
    }

    private const string SortLimit = "max_bytes_before_external_sort";

    private const string GroupByLimit = "max_bytes_before_external_group_by";

    // The value of a setting in each query the server got (null without it).
    private static string?[] Sent(FakeClickHouse server, string name, int skip = 0) =>
        [.. server.Settings.Skip(skip).Select(settings => settings.GetValueOrDefault(name))];

    [Fact]
    public async Task Each_heavy_read_sends_its_options_limits_and_none_at_0()
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        using var store = server.Connect(new ManualTime());
        (store.ServiceMapSpillBytes, store.TraceSpillBytes, store.ServicePerformanceSpillBytes, store.SpilledSortBlockBytes) =
            (11L << 20, 22L << 20, 33L << 20, 128L << 10);

        foreach (var read in Reads.Values)
        {
            await read(store);
        }

        // The service map, trace search, trace (which aggregates nothing), services and operations; the aggregations
        // spilling by their keys until the query has grown to twice its limit (a server whose aggregations don't measure
        // their own size, as the store assumes until it opens).
        Assert.Equal(["11534336", "23068672", "23068672", "34603008", "34603008"], Sent(server, SortLimit));
        Assert.Equal(["11534336", "23068672", null, "34603008", "34603008"], Sent(server, GroupByLimit));
        Assert.Equal(["23068672", "46137344", null, "69206016", "69206016"], Sent(server, ClickHouseEventStore.AggregationBytesSetting));
        Assert.Equal(Enumerable.Repeat<string?>("0", Reads.Count), server.Queries);
        Assert.Equal(Enumerable.Repeat<string?>("131072", Reads.Count), server.Blocks);

        // At 0, no limit of TellTail's, so none of the ratio that makes a sort spill at it, nor key batches: the server's
        // settings decide. The small blocks still help a sort that spills by the server's.
        (store.ServiceMapSpillBytes, store.TraceSpillBytes, store.ServicePerformanceSpillBytes) = (0, 0, 0);
        foreach (var read in Reads.Values)
        {
            await read(store);
        }

        Assert.All([.. Sent(server, SortLimit, Reads.Count), .. Sent(server, GroupByLimit, Reads.Count)], Assert.Null);
        Assert.All(
            [.. Sent(server, ClickHouseEventStore.AggregationKeysSetting, Reads.Count), .. Sent(server, ClickHouseEventStore.AggregationBytesSetting, Reads.Count)],
            Assert.Null);
        Assert.Equal(Enumerable.Repeat<string?>(null, Reads.Count), server.Queries.Skip(Reads.Count));
        Assert.Equal(Enumerable.Repeat<string?>("131072", Reads.Count), server.Blocks.Skip(Reads.Count));

        // And no block size at 0: the server's (16 MiB by default).
        store.SpilledSortBlockBytes = 0;
        foreach (var read in Reads.Values)
        {
            await read(store);
        }

        Assert.Equal(Enumerable.Repeat<string?>(null, Reads.Count), server.Blocks.Skip(2 * Reads.Count));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Trace_search_and_the_waterfall_take_first_copies_from_a_window_on_one_stream_unless_the_server_s_limit_by_streams(bool limitByInOrder)
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        using var store = server.Connect(new ManualTime());
        store.LimitByInOrder = limitByInOrder;

        await Reads["trace search"](store);
        await Reads["trace"](store);

        // LIMIT 1 BY holds a key per span until the query ends where it doesn't stream over sorted input (before 26.8):
        // there, trace search (#321) and the waterfall (#349) keep the first copy of each span as the one whose previous
        // row in the sort is another span's.
        foreach (var sql in server.Sql)
        {
            Assert.Equal(limitByInOrder, sql.Contains("LIMIT 1 BY", StringComparison.Ordinal));
            Assert.Equal(!limitByInOrder, sql.Contains("lagInFrame", StringComparison.Ordinal));
        }

        Assert.Equal(limitByInOrder ? [null, null] : ["0", "0"], Sent(server, "query_plan_enable_multithreading_after_window_functions"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Aggregations_spill_by_their_keys_on_a_server_whose_aggregations_dont_measure_their_own_size(bool byKeys)
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        using var store = server.Connect(new ManualTime());
        store.SpillAggregationsByKeys = byKeys;

        foreach (var read in Reads.Values)
        {
            await read(store);
        }

        // A service's series and latency histogram aggregate a few steps or buckets, which never reach the keys.
        await store.GetRequestSeriesAsync(Performance, TimeSpan.FromMinutes(1), Ct);
        await store.GetLatencyHistogramAsync(Performance, Ct);

        // The service map, trace search, trace (which aggregates nothing), services and operations, then the series and
        // histogram. The byte threshold is twice the limit (512 MiB), not 0: an aggregation of fewer, wider keys (a few
        // operations' quantile states over millions of requests) must still spill once the query has grown that far.
        string?[] keys = byKeys ? ["10000", "10000", null, "10000", "10000", null, null] : [null, null, null, null, null, null, null];
        string?[] bytes = byKeys ? [OneGiB, OneGiB, null, OneGiB, OneGiB, null, null] : [null, null, null, null, null, null, null];
        Assert.Equal(keys, Sent(server, "group_by_two_level_threshold"));
        Assert.Equal(bytes, Sent(server, "group_by_two_level_threshold_bytes"));
    }

    [Theory]
    // At a 96 MiB limit. No cap known: twice the limit.
    [InlineData(0L, 0L, "201326592")]
    // Half the user's cap (max_memory_usage or max_memory_usage_for_user) where that is less: an aggregation's memory
    // grows in steps of up to as much again as it holds.
    [InlineData(300L << 20, 0L, "157286400")]
    [InlineData(10_000_000_000L, 0L, "201326592")]
    // A quarter of the server's limit, shared with every other query (on a server with 1 GiB, batches until half its
    // limit failed 1 run of 2, until a quarter passed 3 of 3; council r3).
    [InlineData(0L, 600L << 20, "157286400")]
    [InlineData(10_000_000_000L, 600L << 20, "157286400")]
    [InlineData(300L << 20, 1L << 30, "157286400")]
    [InlineData(0L, 32_000_000_000L, "201326592")]
    // No room above the limit: no batches, the server's defaults as before #321. At twice the limit, 7,000 keys of 32 KiB
    // on ClickHouse 25.8 never spilled and failed at a 180 MiB cap where the defaults spilled and peaked at 157 MiB
    // (council r2); so did 512 MiB under a 300 MB cap, and 128 MiB under 256 MiB once a hash table doubled (council r3).
    [InlineData(180L << 20, 0L, null)]
    [InlineData(192L << 20, 0L, null)]
    [InlineData(64L << 20, 0L, null)]
    // A server whose limit is no more than four times the query's (on a server with 1 GiB, a 966 MB limit, 4,500 keys of
    // 128 KiB at 512 MiB passed with the defaults and failed with batches until twice the limit).
    [InlineData(0L, 384L << 20, null)]
    [InlineData(10_000_000_000L, 300_000_000L, null)]
    public async Task Key_batches_end_at_half_a_query_s_memory_cap_or_a_quarter_of_the_server_s_and_none_without_room(long cap, long server, string? bytes)
    {
        await using var fake = await FakeClickHouse.StartAsync(_ => null);
        using var store = fake.Connect(new ManualTime());
        (store.ServiceMapSpillBytes, store.TraceSpillBytes, store.ServicePerformanceSpillBytes) = (96L << 20, 96L << 20, 96L << 20);
        (store.QueryMemoryLimit, store.ServerMemoryLimit) = (cap, server);

        foreach (var read in Reads.Values)
        {
            await read(store);
        }

        // The service map, trace search, trace (which aggregates nothing), services and operations.
        var keys = bytes is null ? null : "10000";
        Assert.Equal([keys, keys, null, keys, keys], Sent(fake, Keys));
        Assert.Equal([bytes, bytes, null, bytes, bytes], Sent(fake, KeyBytes));
    }

    [Theory]
    // At the default 512 MiB on servers of 2 and 4 GiB (limits of 1.8 and 3.6 GiB, nine tenths of their memory), the
    // room is the server's limit over the divisor, no further than twice the limit: a quarter, as measured (#357), leaves
    // none at 2 GiB; a third or half would have, and failed there (ClickHouseSmallServerTests).
    [InlineData(4L, 1_932_735_283L, null)]
    [InlineData(3L, 1_932_735_283L, "644245094")]
    [InlineData(2L, 1_932_735_283L, "966367641")]
    [InlineData(4L, 3_865_470_566L, "966367641")]
    [InlineData(3L, 3_865_470_566L, "1073741824")]
    [InlineData(2L, 3_865_470_566L, "1073741824")]
    public async Task Key_batches_end_at_the_server_s_limit_over_its_room_divisor(long divisor, long server, string? bytes)
    {
        await using var fake = await FakeClickHouse.StartAsync(_ => null);
        using var store = fake.Connect(new ManualTime());
        (store.QueryMemoryLimit, store.ServerMemoryLimit, store.ServerRoomDivisor) = (0, server, divisor);

        foreach (var read in Reads.Values)
        {
            await read(store);
        }

        // The service map, trace search, trace (which aggregates nothing), services and operations.
        var keys = bytes is null ? null : "10000";
        Assert.Equal([keys, keys, null, keys, keys], Sent(fake, Keys));
        Assert.Equal([bytes, bytes, null, bytes, bytes], Sent(fake, KeyBytes));
    }

    [Fact]
    public void The_room_is_a_quarter_of_the_server_s_limit_as_measured()
    {
        // The rule (#357): the smallest divisor below 4 whose every cell passed at 1, 2 and 4 GiB on 25.8 and 24.8, else 4.
        // A third and half failed on 25.8 at 2 GiB where no batches passed (the table is on BatchRoom), so a quarter stays.
        Assert.Equal(4, ClickHouseEventStore.DefaultServerRoomDivisor);
    }

    [Fact]
    public async Task The_spill_limits_at_or_above_the_query_memory_cap_or_the_server_s_limit_are_named_for_the_startup_log()
    {
        // Such a limit's queries reach the cap before they spill (council r3): the server warns at startup.
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        using var store = server.Connect(new ManualTime());
        (store.TraceSpillBytes, store.ServicePerformanceSpillBytes, store.ServiceMapSpillBytes) = (512L << 20, 256L << 20, 0);

        Assert.Empty(store.SpillLimitsPastCap);
        store.QueryMemoryLimit = 1L << 30;
        Assert.Empty(store.SpillLimitsPastCap);
        store.QueryMemoryLimit = 512L << 20;
        Assert.Equal([nameof(ClickHouseOptions.TraceSpillBytes)], store.SpillLimitsPastCap);
        // 0 sends no limit: the server's settings decide.
        store.QueryMemoryLimit = 128L << 20;
        Assert.Equal([nameof(ClickHouseOptions.TraceSpillBytes), nameof(ClickHouseOptions.ServicePerformanceSpillBytes)], store.SpillLimitsPastCap);

        // The server's limit, whole (its quarter only ends key batches; on a server with 1 GiB, 512 MiB with the defaults
        // passed).
        (store.QueryMemoryLimit, store.ServerMemoryLimit) = (0, 966_367_641L);
        Assert.Empty(store.SpillLimitsPastCap);
        (store.QueryMemoryLimit, store.ServerMemoryLimit) = (1L << 30, 400_000_000L);
        Assert.Equal([nameof(ClickHouseOptions.TraceSpillBytes)], store.SpillLimitsPastCap);
    }

    private const string OneGiB = "1073741824";

    private const string Keys = ClickHouseEventStore.AggregationKeysSetting;

    private const string KeyBytes = ClickHouseEventStore.AggregationBytesSetting;

    private const string AfterWindow = ClickHouseEventStore.AfterWindowThreadsSetting;

    // A settings profile's constraint on a setting (min, max, const or a disallowed value).
    private static (byte[]?, (int, string)?)? Forbids(string name, IReadOnlyDictionary<string, string> settings) =>
        settings.ContainsKey(name) ? (null, (452, $"Setting {name} should not be changed. (SETTING_CONSTRAINT_VIOLATION)")) : null;

    [Theory]
    [InlineData(Keys)]
    [InlineData(KeyBytes)]
    public async Task A_server_that_rejects_either_batch_setting_gets_the_query_again_without_both_until_the_retry_time(string rejected)
    {
        var accepts = false;
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (_, settings) => accepts ? null : Forbids(rejected, settings);
        var time = new ManualTime();
        using var store = server.Connect(time);

        // The service map is rejected and runs again without both (the key count alone leaves the bytes at 50 MB, which
        // the query's growth passes, and the bytes alone leave the key count at 100,000); the reads after it leave both out
        // until the retry time. Trace search and the waterfall still run what follows their window on one stream.
        foreach (var read in Reads.Values)
        {
            await read(store);
        }

        string?[] none = [null, null, null, null, null];
        Assert.Equal(["10000", .. none], Sent(server, Keys));
        Assert.Equal([OneGiB, .. none], Sent(server, KeyBytes));
        Assert.Equal([null, null, "0", "0", null, null], Sent(server, AfterWindow));

        // Then one query sends them again (an upgrade, or a changed profile, may take them by now), and once the server
        // takes them, every one does.
        accepts = true;
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter);
        await Reads["services"](store);
        await Reads["operations"](store);
        Assert.Equal(["10000", "10000"], Sent(server, Keys, skip: 6));
        Assert.Equal([OneGiB, OneGiB], Sent(server, KeyBytes, skip: 6));
    }

    [Fact]
    public async Task A_server_that_rejects_one_stream_after_a_window_gets_the_trace_search_again_without_it_and_keeps_the_batches()
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (_, settings) => Forbids(AfterWindow, settings);
        using var store = server.Connect(new ManualTime());

        await Reads["trace search"](store);
        await Reads["trace search"](store);

        // The same results; the aggregation after the window on several threads.
        Assert.Equal(["0", null, null], Sent(server, AfterWindow));
        Assert.Equal(["10000", "10000", "10000"], Sent(server, Keys));
        Assert.Equal([OneGiB, OneGiB, OneGiB], Sent(server, KeyBytes));
    }

    private const string Threads = ClickHouseEventStore.ThreadsSetting;

    [Theory]
    // At the default 512 MiB: 8 threads (64 MiB each) on a server of more.
    [InlineData(512, 0, 16, "8")]
    [InlineData(512, 0, 9, "8")]
    // Never more than the user's queries run on, nor where that is unknown (a server that won't show its settings).
    [InlineData(512, 0, 8, null)]
    [InlineData(512, 0, 4, null)]
    [InlineData(512, 0, 0, null)]
    // At least 4 threads, however small the limit; a larger limit, more (2 GiB: 32).
    [InlineData(32, 0, 16, "4")]
    [InlineData(1, 0, 16, "4")]
    [InlineData(2048, 0, 64, "32")]
    [InlineData(2048, 0, 32, null)]
    // An operator's fixed cap, whatever the limit; at the server's threads or more, none.
    [InlineData(512, 2, 16, "2")]
    [InlineData(32, 12, 16, "12")]
    [InlineData(512, 16, 16, null)]
    [InlineData(512, 64, 16, null)]
    public async Task The_reads_that_spill_run_on_a_capped_number_of_threads_where_the_server_would_run_them_on_more(
        long limitMiB, int spillThreads, int serverThreads, string? sent)
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        using var store = server.Connect(new ManualTime());
        (store.ServiceMapSpillBytes, store.TraceSpillBytes, store.ServicePerformanceSpillBytes) = (limitMiB << 20, limitMiB << 20, limitMiB << 20);
        (store.SpillThreads, store.ServerThreads) = (spillThreads, serverThreads);

        foreach (var read in Reads.Values)
        {
            await read(store);
        }

        // The service map, trace search, trace, services and operations (#350).
        Assert.Equal(Enumerable.Repeat(sent, Reads.Count), Sent(server, Threads));
    }

    [Fact]
    public async Task Each_read_s_thread_cap_follows_its_own_limit_and_a_read_without_one_sends_none()
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        using var store = server.Connect(new ManualTime());
        (store.ServiceMapSpillBytes, store.TraceSpillBytes, store.ServicePerformanceSpillBytes, store.ServerThreads) = (256L << 20, 1L << 30, 0, 64);

        foreach (var read in Reads.Values)
        {
            await read(store);
        }

        // At 0 the server's settings decide how the read spills, and how many threads it runs on.
        Assert.Equal(["4", "16", "16", null, null], Sent(server, Threads));

        // Nor do the reads that don't spill a sort by TellTail's limits: a service's series and latency histogram, the
        // flame graph, metric queries.
        store.ServicePerformanceSpillBytes = 32L << 20;
        await store.GetRequestSeriesAsync(Performance, TimeSpan.FromMinutes(1), Ct);
        await store.GetLatencyHistogramAsync(Performance, Ct);
        await store.ReadStacksAsync(Flames, maxStacks: 100, FlameGraph.MaxStackSize, Ct);
        await store.QueryMetricAsync(new MetricAggregation { Query = TqlParser.ParseMetric("metric avg(memory) group by time(1m)"), Type = MetricType.Gauge, From = Query.From, To = Query.To, Limit = 100 }, Ct);
        Assert.NotEmpty(Sent(server, Threads, skip: Reads.Count));
        Assert.All(Sent(server, Threads, skip: Reads.Count), Assert.Null);
    }

    [Theory]
    // A profile's max or const, and a readonly user whose profile lets it change the other settings.
    [InlineData(452, "Setting max_threads shouldn't be less than 16. (SETTING_CONSTRAINT_VIOLATION)")]
    [InlineData(452, "Setting max_threads should not be changed. (SETTING_CONSTRAINT_VIOLATION)")]
    [InlineData(164, "Cannot modify 'max_threads' setting in readonly mode. (READONLY)")]
    public async Task A_server_that_rejects_the_thread_cap_gets_the_read_again_without_it_until_the_retry_time(int code, string message)
    {
        var accepts = false;
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (_, settings) => !accepts && settings.ContainsKey(Threads) ? (null, (code, message)) : null;
        var time = new ManualTime();
        using var store = server.Connect(time);
        store.ServerThreads = 16;

        // The service map is rejected and runs again without it; the reads after it leave it out until the retry time,
        // and keep the other settings.
        foreach (var read in Reads.Values)
        {
            await read(store);
        }

        Assert.Equal(["8", .. Enumerable.Repeat<string?>(null, Reads.Count)], Sent(server, Threads));
        Assert.Equal(Enumerable.Repeat<string?>(SmallBlocks, Reads.Count + 1), server.Blocks);
        Assert.Equal(Enumerable.Repeat<string?>("0", Reads.Count + 1), server.Queries);

        // Then one read sends it again, and once the server takes it, every one does.
        accepts = true;
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter);
        await Reads["trace search"](store);
        await Reads["operations"](store);
        Assert.Equal(["8", "8"], Sent(server, Threads, skip: Reads.Count + 1));
    }

    [Theory]
    [InlineData("auto(16)", 16)]
    [InlineData("'auto(8)'", 8)]
    [InlineData("12", 12)]
    // Not a number of threads, or more than an int holds: unknown, so no cap is sent.
    [InlineData("auto", 0)]
    [InlineData("x", 0)]
    [InlineData("99999999999", 0)]
    public async Task The_store_reads_how_many_threads_its_queries_run_on(string value, int threads)
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (sql, _) => sql.Contains("system.settings", StringComparison.Ordinal)
            ? (SettingRows((Threads, value)), null)
            : null;
        using var store = server.Connect(new ManualTime());
        store.ServerThreads = 1;

        await store.ReadServerSpillingAsync(Ct);

        Assert.Equal(threads, store.ServerThreads);
    }

    private static readonly DateTimeOffset End = DateTimeOffset.Parse("2026-12-03T12:00:00.1234567Z", System.Globalization.CultureInfo.InvariantCulture);

    // End in whole microseconds, as a window's start is sent.
    private static readonly DateTimeOffset EndMicroseconds = new(End.UtcTicks - End.UtcTicks % 10, TimeSpan.Zero);

    [Fact]
    public void A_newest_first_trace_search_reads_windows_of_15_minutes_2_hours_and_a_day_that_start_after_its_range()
    {
        var (quarter, hours, day) = (EndMicroseconds.AddMinutes(-15), EndMicroseconds.AddHours(-2), EndMicroseconds.AddDays(-1));
        Assert.Equal([quarter, hours, day], ClickHouseEventStore.TraceSearchWindowStarts(null, End));
        Assert.Equal([quarter, hours, day], ClickHouseEventStore.TraceSearchWindowStarts(End.AddDays(-2), End));
        Assert.Equal([quarter, hours], ClickHouseEventStore.TraceSearchWindowStarts(End.AddHours(-3), End));
        // A window as wide as the range or wider is skipped, and so are the wider ones.
        Assert.Equal([quarter, hours], ClickHouseEventStore.TraceSearchWindowStarts(day.AddTicks(1), End));
        Assert.Equal([quarter], ClickHouseEventStore.TraceSearchWindowStarts(End.AddHours(-2), End));
        Assert.Empty(ClickHouseEventStore.TraceSearchWindowStarts(End.AddMinutes(-15), End));
        Assert.Empty(ClickHouseEventStore.TraceSearchWindowStarts(End.AddMinutes(-1), End));
        // A window from 1970 or before holds every stored span: the range's.
        Assert.Empty(ClickHouseEventStore.TraceSearchWindowStarts(null, DateTimeOffset.UnixEpoch.AddMinutes(15)));
        Assert.Empty(ClickHouseEventStore.TraceSearchWindowStarts(null, DateTimeOffset.MinValue));
        Assert.Equal([DateTimeOffset.UnixEpoch.AddMinutes(1)], ClickHouseEventStore.TraceSearchWindowStarts(null, DateTimeOffset.UnixEpoch.AddMinutes(16)));

        // A page is the range's when it is full and its last trace starts in the window.
        TraceSummary At(DateTimeOffset start) => new("t", start, 1, "root", null, 1, 0, true);
        Assert.True(ClickHouseEventStore.TraceSearchPageIsFinal([At(End), At(quarter)], 2, quarter));
        Assert.False(ClickHouseEventStore.TraceSearchPageIsFinal([At(End), At(quarter.AddTicks(-1))], 2, quarter));
        Assert.False(ClickHouseEventStore.TraceSearchPageIsFinal([At(End)], 2, quarter));
        Assert.False(ClickHouseEventStore.TraceSearchPageIsFinal([], 0, quarter));
    }

    // The window start each query sent (null for none), read back as a time.
    private static DateTimeOffset?[] WindowStarts(FakeClickHouse server) =>
    [
        .. server.Parameters.Select(p => p.TryGetValue("window_from", out var value)
            ? DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal)
            : (DateTimeOffset?)null),
    ];

    [Fact]
    public async Task A_newest_first_trace_search_widens_its_window_until_a_full_page_ends_in_it_then_reads_the_range()
    {
        var (quarter, hours, day) = (EndMicroseconds.AddMinutes(-15), EndMicroseconds.AddHours(-2), EndMicroseconds.AddDays(-1));
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        var time = new ManualTime();
        time.Advance(EndMicroseconds.AddDays(1) - time.GetUtcNow());
        using var store = server.Connect(time);
        store.TraceSearchWindows = true;

        // Nothing in any window: each in turn, then the range, its candidates bounded by the window's start alone.
        Assert.Empty(await store.ListTracesAsync(new TraceSearch { Limit = 2, To = End }, Ct));
        Assert.Equal([quarter, hours, day, null], WindowStarts(server));
        Assert.Equal([true, true, true, false], server.Sql.Select(sql => sql.Contains("start >= {window_from:DateTime64(9, 'UTC')}", StringComparison.Ordinal)));

        // A full page whose last trace starts in the window ends it; one whose last trace starts before the window, or
        // that isn't full, reads the next: here the day's.
        byte[][] pages =
        [
            TraceRows(("b", End.AddMinutes(-1)), ("a", quarter.AddTicks(-10))),
            TraceRows(("b", End.AddMinutes(-1))),
            TraceRows(("b", End.AddMinutes(-1)), ("a", day)),
        ];
        var asked = 0;
        server.Answer = (_, _) => (pages[Interlocked.Increment(ref asked) - 1], null);
        var traces = await store.ListTracesAsync(new TraceSearch { Limit = 2, To = End }, Ct);
        Assert.Equal(["b", "a"], traces.Select(t => t.TraceId));
        Assert.Equal([quarter, hours, day], WindowStarts(server)[4..]);

        // Without an end, the windows end at the search's now, else the store's clock.
        server.Answer = null;
        await store.ListTracesAsync(new TraceSearch { Limit = 2, Now = End }, Ct);
        Assert.Equal([quarter, hours, day, null], WindowStarts(server)[7..]);
        await store.ListTracesAsync(new TraceSearch { Limit = 2 }, Ct);
        Assert.Equal(time.GetUtcNow().AddMinutes(-15), WindowStarts(server)[11]);

        // An end ahead of now: the windows end at now.
        await store.ListTracesAsync(new TraceSearch { Limit = 2, To = End.AddHours(1), Now = End }, Ct);
        Assert.Equal([quarter, hours, day, null], WindowStarts(server)[15..]);

        // A range narrower than a window reads the narrower ones; longest first, the range alone; and so with the
        // windows off.
        await store.ListTracesAsync(new TraceSearch { Limit = 2, From = End.AddMinutes(-30), To = End }, Ct);
        Assert.Equal([quarter, null], WindowStarts(server)[19..]);
        await store.ListTracesAsync(new TraceSearch { Limit = 2, To = End, Sort = TraceSort.Duration }, Ct);
        store.TraceSearchWindows = false;
        await store.ListTracesAsync(new TraceSearch { Limit = 2, To = End }, Ct);
        Assert.Equal([null, null], WindowStarts(server)[21..]);
    }

    [Fact]
    public async Task A_heavy_trace_search_reads_its_range_alone_and_a_newest_first_one_stops_its_windows_at_a_cancel()
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        using var store = server.Connect(new ManualTime());
        store.TraceSearchWindows = true;
        var turns = new List<int>();
        server.Answer = (_, _) =>
        {
            lock (turns)
            {
                turns.Add(store.HeavyTraceSearchesFree);
            }

            return null;
        };

        // Heavy: one query, in its turn (each window would analyse the filter again).
        Assert.Empty(await store.ListTracesAsync(HeavySearch with { To = End, Now = End }, Ct));
        Assert.Equal([0], turns);
        Assert.Equal([null], WindowStarts(server));
        Assert.Equal(1, store.HeavyTraceSearchesFree);

        // So with a heavy scope (an access policy's) and a light filter.
        var heavyScope = new TraceSearch { Limit = 2, To = End, Now = End, Filter = TqlParser.Parse("a = 1", TqlTarget.Spans), Scope = HeavySearch.Filter };
        Assert.Empty(await store.ListTracesAsync(heavyScope, Ct));
        Assert.Equal([0, 0], turns);
        Assert.Equal([null, null], WindowStarts(server));
        Assert.Equal(1, store.HeavyTraceSearchesFree);

        // Cancelled as the second window's query is sent: no other follows.
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var sending = 0;
        store.TraceSearchSent = (_, _) =>
        {
            if (Interlocked.Increment(ref sending) == 2)
            {
                cancel.Cancel();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ListTracesAsync(new TraceSearch { Limit = 2, To = End, Now = End }, cancel.Token));
        Assert.Equal(2, sending);
        Assert.True(server.Sql.Count <= 4, string.Join(Environment.NewLine, server.Sql));
    }

    [Fact]
    public async Task Trace_search_caps_its_candidate_trace_ids_at_its_spill_limit_and_refuses_a_search_past_it()
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        var time = new ManualTime();
        using var store = server.Connect(time);
        store.TraceSpillBytes = 22L << 20;

        // Trace search alone, at its limit, and the set past it fails rather than overflowing quietly.
        foreach (var read in Reads.Values)
        {
            await read(store);
        }

        Assert.Equal([null, "23068672", null, null, null], Sent(server, ClickHouseEventStore.CandidateSetSetting));
        Assert.Equal([null, "throw", null, null, null], Sent(server, ClickHouseEventStore.CandidateSetOverflowSetting));
        // From ClickHouse 26.10 the set spills to disk once the query holds the cap less 16 MiB, at least half of it (here,
        // half), with a quarter of it each for the spilled set's Bloom filter and cache of blocks (#414).
        Assert.Equal([null, "11534336", null, null, null], Sent(server, ClickHouseEventStore.ExternalSetSetting));
        Assert.Equal([null, "5767168", null, null, null], Sent(server, ClickHouseEventStore.ExternalSetBloomFilterSetting));
        Assert.Equal([null, "5767168", null, null, null], Sent(server, ClickHouseEventStore.ExternalSetCacheSetting));

        // At the default 512 MiB: the set spills at 496 MiB, about where the cap would refuse it (council r7), its budgets
        // at ClickHouse's own (128 MiB).
        store.TraceSpillBytes = ClickHouseOptions.DefaultSpillBytes;
        await Reads["trace search"](store);
        Assert.Equal(["520093696"], Sent(server, ClickHouseEventStore.ExternalSetSetting, skip: Reads.Count));
        Assert.Equal(["134217728"], Sent(server, ClickHouseEventStore.ExternalSetBloomFilterSetting, skip: Reads.Count));
        Assert.Equal(["134217728"], Sent(server, ClickHouseEventStore.ExternalSetCacheSetting, skip: Reads.Count));
        // Half up to 32 MiB (a set under the threshold or 16 MiB never spills), 16 MiB under the cap past it.
        Assert.Equal([0, 512L << 10, 16L << 20, 32L << 20, 496L << 20],
            ((long[])[0, 1L << 20, 32L << 20, 48L << 20, 512L << 20]).Select(ClickHouseEventStore.ExternalSetThreshold));

        // None at 0.
        store.TraceSpillBytes = 0;
        await Reads["trace search"](store);
        Assert.Equal([null], Sent(server, ClickHouseEventStore.CandidateSetSetting, skip: Reads.Count + 1));
        Assert.Equal([null], Sent(server, ClickHouseEventStore.ExternalSetSetting, skip: Reads.Count + 1));
        Assert.Equal([null], Sent(server, ClickHouseEventStore.ExternalSetBloomFilterSetting, skip: Reads.Count + 1));
        Assert.Equal([null], Sent(server, ClickHouseEventStore.ExternalSetCacheSetting, skip: Reads.Count + 1));

        // SET_SIZE_LIMIT_EXCEEDED, as 25.8 and 26.11 say it: refused as too large (a 400).
        store.TraceSpillBytes = 1L << 20;
        server.Answer = (_, _) => (null, (191, "Limit for set exceeded, max bytes: 1.00 MiB, current bytes: 4.00 MiB. (SET_SIZE_LIMIT_EXCEEDED)"));
        var refused = await Assert.ThrowsAsync<QueryTooLargeException>(() => Reads["trace search"](store));
        Assert.Equal(ClickHouseEventStore.TooManyTraces, refused.Message);
    }

    [Theory]
    [InlineData(452, "Setting max_bytes_in_set shouldn't be greater than 1000000. (SETTING_CONSTRAINT_VIOLATION)")]
    [InlineData(452, "Setting set_overflow_mode should not be changed. (SETTING_CONSTRAINT_VIOLATION)")]
    [InlineData(164, "Cannot modify 'max_bytes_in_set' setting in readonly mode. (READONLY)")]
    public async Task A_server_that_rejects_the_candidate_cap_gets_the_search_again_without_it_until_the_retry_time(int code, string message)
    {
        var accepts = false;
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (_, settings) => !accepts && settings.ContainsKey(ClickHouseEventStore.CandidateSetSetting) ? (null, (code, message)) : null;
        var time = new ManualTime();
        using var store = server.Connect(time);

        // Rejected, the search runs again without both, the spill settings kept; the next leaves them out.
        await Reads["trace search"](store);
        await Reads["trace search"](store);
        Assert.Equal(["536870912", null, null], Sent(server, ClickHouseEventStore.CandidateSetSetting));
        Assert.Equal(["throw", null, null], Sent(server, ClickHouseEventStore.CandidateSetOverflowSetting));
        Assert.Equal(Enumerable.Repeat<string?>(SmallBlocks, 3), server.Blocks);

        // Then one search sends them again, and once the server takes them, every one does.
        accepts = true;
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter);
        await Reads["trace search"](store);
        await Reads["trace search"](store);
        Assert.Equal(["536870912", "536870912"], Sent(server, ClickHouseEventStore.CandidateSetSetting, skip: 3));
    }

    [Theory]
    // ClickHouse 25.8's and 26.9's own answers (25.8.33.6 and 26.9.51.8), which don't know the settings (#414).
    [InlineData(115, "Setting max_bytes_before_external_set is neither a builtin setting nor started with the prefix 'SQL_' registered for user-defined settings: Maybe you meant ['max_bytes_before_external_sort','max_bytes_before_external_group_by']. (UNKNOWN_SETTING) (version 25.8.33.6 (official build))")]
    [InlineData(115, "Setting max_bytes_before_external_set is neither a builtin setting nor started with the prefix 'SQL_' registered for user-defined settings: Maybe you meant ['max_bytes_before_external_sort','max_bytes_before_external_join']. (UNKNOWN_SETTING) (version 26.9.51.8 (official build))")]
    [InlineData(115, "Setting max_bytes_for_external_set_cache is neither a builtin setting nor started with the prefix 'SQL_' registered for user-defined settings: Maybe you meant ['max_bytes_before_external_sort']. (UNKNOWN_SETTING) (version 25.8.33.6 (official build))")]
    [InlineData(452, "Setting max_bytes_for_external_set_bloom_filter shouldn't be greater than 1000000. (SETTING_CONSTRAINT_VIOLATION)")]
    [InlineData(164, "Cannot modify 'max_bytes_before_external_set' setting in readonly mode. (READONLY)")]
    public async Task A_server_that_rejects_spilling_the_candidates_gets_the_search_again_without_it_and_the_cap_kept_until_the_retry_time(int code, string message)
    {
        var accepts = false;
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (_, settings) => !accepts && settings.ContainsKey(ClickHouseEventStore.ExternalSetSetting) ? (null, (code, message)) : null;
        var time = new ManualTime();
        using var store = server.Connect(time);

        // Rejected, the search runs again without all three, the cap and the spill settings kept; the next leaves them out.
        await Reads["trace search"](store);
        await Reads["trace search"](store);
        Assert.Equal(["520093696", null, null], Sent(server, ClickHouseEventStore.ExternalSetSetting));
        Assert.Equal(["134217728", null, null], Sent(server, ClickHouseEventStore.ExternalSetBloomFilterSetting));
        Assert.Equal(["134217728", null, null], Sent(server, ClickHouseEventStore.ExternalSetCacheSetting));
        Assert.Equal(Enumerable.Repeat<string?>("536870912", 3), Sent(server, ClickHouseEventStore.CandidateSetSetting));
        Assert.Equal(Enumerable.Repeat<string?>(SmallBlocks, 3), server.Blocks);
        Assert.Equal(Enumerable.Repeat<string?>("0", 3), server.Queries);

        // Then one search sends them again, and once the server takes them, every one does.
        accepts = true;
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter);
        await Reads["trace search"](store);
        await Reads["trace search"](store);
        Assert.Equal(["520093696", "520093696"], Sent(server, ClickHouseEventStore.ExternalSetSetting, skip: 3));
    }

    [Fact]
    public async Task A_search_cancelled_after_one_probe_is_rejected_leaves_the_other_probe_to_the_next_search()
    {
        // Both set groups left out after rejections, then probed together once the retry time has passed (council r1):
        // the server rejects the cap, and the search is cancelled before it runs again. The spill settings' probe never
        // got an answer, so the next search tries them, rather than leaving them out for another retry time.
        const string capRejected = "Setting max_bytes_in_set should not be changed. (SETTING_CONSTRAINT_VIOLATION)";
        const string spillRejected = "Setting max_bytes_before_external_set is neither a builtin setting nor started with the prefix 'SQL_' registered for user-defined settings. (UNKNOWN_SETTING)";
        var (rejectCap, rejectSpill) = (true, true);
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (_, settings) =>
            rejectCap && settings.ContainsKey(ClickHouseEventStore.CandidateSetSetting) ? (null, (452, capRejected))
            : rejectSpill && settings.ContainsKey(ClickHouseEventStore.ExternalSetSetting) ? (null, (115, spillRejected))
            : null;
        var time = new ManualTime();
        using var store = server.Connect(time);
        await Reads["trace search"](store);
        Assert.Equal(["520093696", "520093696", null], Sent(server, ClickHouseEventStore.ExternalSetSetting));

        rejectSpill = false;
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var cancelling = false;
        // The cap's rejection is answered, and the search is cancelled as it marks it rejected (a timestamp read).
        server.Answer = (_, settings) =>
        {
            if (settings.ContainsKey(ClickHouseEventStore.CandidateSetSetting))
            {
                cancelling = true;
                return (null, (452, capRejected));
            }

            return null;
        };
        time.OnTimestamp = () =>
        {
            if (cancelling)
            {
                cancel.Cancel();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ListTracesAsync(new TraceSearch(), cancel.Token));
        Assert.Equal(["520093696"], Sent(server, ClickHouseEventStore.ExternalSetSetting, skip: 3));
        (cancelling, time.OnTimestamp) = (false, null);

        // The next search sends the spill settings (the server takes them now); the cap stays out, rejected just now.
        await Reads["trace search"](store);
        Assert.Equal(["520093696"], Sent(server, ClickHouseEventStore.ExternalSetSetting, skip: 4));
        Assert.Equal([null], Sent(server, ClickHouseEventStore.CandidateSetSetting, skip: 4));
    }

    [Fact]
    public async Task A_server_that_rejects_the_candidate_cap_still_spills_the_candidates()
    {
        // A profile may forbid max_bytes_in_set and take the spill settings (26.10 on): the search runs again without
        // the cap alone, its set still spilling.
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (_, settings) => settings.ContainsKey(ClickHouseEventStore.CandidateSetSetting)
            ? (null, (452, "Setting max_bytes_in_set should not be changed. (SETTING_CONSTRAINT_VIOLATION)"))
            : null;
        using var store = server.Connect(new ManualTime());

        await Reads["trace search"](store);
        Assert.Equal(["536870912", null], Sent(server, ClickHouseEventStore.CandidateSetSetting));
        Assert.Equal(["520093696", "520093696"], Sent(server, ClickHouseEventStore.ExternalSetSetting));
    }

    // RowBinaryWithNamesAndTypes: the trace search's columns, a row per trace (its id and start; one root span).
    private static byte[] TraceRows(params (string Id, DateTimeOffset Start)[] traces)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        void Text(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            writer.Write((byte)bytes.Length);
            writer.Write(bytes);
        }

        (string Name, string Type)[] columns =
        [
            ("trace_id", "String"), ("trace_start", "DateTime64(6, 'UTC')"), ("trace_duration", "Int64"),
            ("root", "Tuple(String, Nullable(String))"), ("span_count", "UInt64"), ("error_count", "UInt64"), ("has_root", "UInt8"),
        ];
        writer.Write((byte)columns.Length);
        foreach (var (name, _) in columns)
        {
            Text(name);
        }

        foreach (var (_, type) in columns)
        {
            Text(type);
        }

        foreach (var (id, start) in traces)
        {
            Text(id);
            writer.Write((start.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10);
            writer.Write(1_000L);
            Text("GET /");
            writer.Write((byte)0);
            Text("api");
            writer.Write(1UL);
            writer.Write(0UL);
            writer.Write((byte)1);
        }

        writer.Flush();
        return stream.ToArray();
    }

    // RowBinaryWithNamesAndTypes: two String columns, `name` and `value`, with these rows (each part shorter than 128 bytes).
    private static byte[] SettingRows(params (string Name, string Value)[] rows) =>
        [2, 4, .. "name"u8, 5, .. "value"u8, 6, .. "String"u8, 6, .. "String"u8,
            .. rows.SelectMany(row => (string[])[row.Name, row.Value]).SelectMany(s => (byte[])[(byte)Encoding.UTF8.GetByteCount(s), .. Encoding.UTF8.GetBytes(s)])];

    // RowBinaryWithNamesAndTypes: one String column, `value`, with these rows (each shorter than 128 bytes).
    private static byte[] MetricRows(params string[] values) =>
        [1, 5, .. "value"u8, 6, .. "String"u8,
            .. values.SelectMany(s => (byte[])[(byte)Encoding.UTF8.GetByteCount(s), .. Encoding.UTF8.GetBytes(s)])];

    private const string Memory = ClickHouseEventStore.QueryMemorySetting;

    [Theory]
    [InlineData("0", "0", "0", "0", false, true, 0L)]
    [InlineData("1", "0", "0", "0", true, true, 0L)]
    [InlineData("0", "1", "10000000000", "0", false, false, 10_000_000_000L)]
    [InlineData("true", "true", "188743680", "0", true, false, 188_743_680L)]
    // The user's cap, shared by its queries (council r3), or the lower of the two set.
    [InlineData("0", "0", "0", "188743680", false, true, 188_743_680L)]
    [InlineData("0", "0", "10000000000", "188743680", false, true, 188_743_680L)]
    [InlineData("0", "0", "188743680", "10000000000", false, true, 188_743_680L)]
    // More than a long holds, or not a number of bytes: as good as no cap.
    [InlineData("1", "0", "18446744073709551615", "0", true, true, 0L)]
    [InlineData("1", "0", "10 GiB", "x", true, true, 0L)]
    public async Task The_store_reads_how_its_queries_spill_from_the_server_s_settings(
        string limitBy, string tracker, string memory, string userMemory, bool limitByInOrder, bool byKeys, long cap)
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (sql, _) => sql.Contains("system.settings", StringComparison.Ordinal)
            ? (SettingRows((ClickHouseEventStore.LimitByInOrderSetting, limitBy), (ClickHouseEventStore.AggregationMemoryTrackerSetting, tracker), (Memory, memory), (ClickHouseEventStore.UserMemorySetting, userMemory), (Threads, "auto(16)")), null)
            : sql.Contains("system.server_settings", StringComparison.Ordinal)
                ? (SettingRows((ClickHouseEventStore.ServerMemorySetting, "966367641")), null)
                : null;
        using var store = server.Connect(new ManualTime());
        (store.LimitByInOrder, store.SpillAggregationsByKeys, store.QueryMemoryLimit, store.ServerMemoryLimit) = (!limitByInOrder, !byKeys, 1, 1);

        await store.ReadServerSpillingAsync(Ct);

        Assert.Equal((limitByInOrder, byKeys, cap, 966_367_641L), (store.LimitByInOrder, store.SpillAggregationsByKeys, store.QueryMemoryLimit, store.ServerMemoryLimit));
        Assert.Null(store.ServerSpillingUnread);
        Assert.EndsWith($"query memory cap {(cap > 0 ? cap.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none")}; server memory limit 966367641; cgroup memory unknown; query threads 16", store.ServerSpilling, StringComparison.Ordinal);
        Assert.Equal(3, server.Sql.Count);
        Assert.Contains("FROM system.settings", server.Sql[0], StringComparison.Ordinal);
        Assert.Contains("FROM system.server_settings", server.Sql[1], StringComparison.Ordinal);
        Assert.Contains("FROM system.asynchronous_metrics", server.Sql[2], StringComparison.Ordinal);
    }

    [Theory]
    // A user that may not read the server's settings (select_from_system_db_requires_grant), a server that doesn't show
    // them, or a limit of 0 (none): the server's limit is unknown, the rest as read.
    [InlineData(true, "966367641")]
    [InlineData(false, "0")]
    [InlineData(false, "x")]
    public async Task A_server_s_memory_limit_it_wont_show_is_unknown_and_the_rest_is_read(bool denied, string limit)
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (sql, _) => sql.Contains("system.settings", StringComparison.Ordinal)
            ? (SettingRows((ClickHouseEventStore.LimitByInOrderSetting, "1"), (Memory, "188743680")), null)
            : sql.Contains("system.server_settings", StringComparison.Ordinal)
                ? denied
                    ? (null, (497, "user: Not enough privileges. To execute this query, it's necessary to have the grant SELECT(name, value) ON system.server_settings. (ACCESS_DENIED)"))
                    : (SettingRows((ClickHouseEventStore.ServerMemorySetting, limit)), null)
                : null;
        using var store = server.Connect(new ManualTime());
        store.ServerMemoryLimit = 1;

        await store.ReadServerSpillingAsync(Ct);

        Assert.Equal((true, 188_743_680L, 0L), (store.LimitByInOrder, store.QueryMemoryLimit, store.ServerMemoryLimit));
        Assert.Null(store.ServerSpillingUnread);
        Assert.EndsWith("server memory limit unknown; cgroup memory unknown; query threads unknown", store.ServerSpilling, StringComparison.Ordinal);
    }

    [Theory]
    // 24.x in a container capped at 2 GiB shows its host's memory as its limit (24.3: 14.9 GB): nine tenths of the
    // cgroup's memory, as the server would take of its own (#357).
    [InlineData("13900000000", "2147483648", 1_932_735_283L, 2_147_483_648L)]
    // A fraction, as the metric is a Float64.
    [InlineData("13900000000", "2147483648.5", 1_932_735_283L, 2_147_483_648L)]
    // The host's memory, where the server has no cgroup limit, or a server whose own limit is lower: its setting.
    [InlineData("966367641", "34359738368", 966_367_641L, 34_359_738_368L)]
    [InlineData("966367641", "1073741824", 966_367_641L, 1_073_741_824L)]
    // A user that may not read the server's settings: nine tenths of its cgroup's memory.
    [InlineData(null, "2147483648", 1_932_735_283L, 2_147_483_648L)]
    // No metric (a release without it), 0, or not a number: the setting as read.
    [InlineData("13900000000", "", 13_900_000_000L, 0L)]
    [InlineData("13900000000", "0", 13_900_000_000L, 0L)]
    [InlineData("13900000000", "nan", 13_900_000_000L, 0L)]
    [InlineData("13900000000", "1e300", 13_900_000_000L, 0L)]
    public async Task The_server_s_memory_limit_is_at_most_nine_tenths_of_its_cgroup_s_memory(string? setting, string metric, long limit, long cgroup)
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (sql, _) => sql.Contains("system.settings", StringComparison.Ordinal)
            ? (SettingRows((ClickHouseEventStore.LimitByInOrderSetting, "1"), (Threads, "auto(4)")), null)
            : sql.Contains("system.server_settings", StringComparison.Ordinal)
                ? setting is null
                    ? (null, (497, "user: Not enough privileges. To execute this query, it's necessary to have the grant SELECT(name, value) ON system.server_settings. (ACCESS_DENIED)"))
                    : (SettingRows((ClickHouseEventStore.ServerMemorySetting, setting)), null)
                : sql.Contains("system.asynchronous_metrics", StringComparison.Ordinal)
                    ? (MetricRows(metric is "" ? [] : [metric]), null)
                    : null;
        using var store = server.Connect(new ManualTime());
        (store.ServerMemoryLimit, store.CGroupMemory) = (1, 1);

        await store.ReadServerSpillingAsync(Ct);

        Assert.Equal((true, limit, cgroup), (store.LimitByInOrder, store.ServerMemoryLimit, store.CGroupMemory));
        Assert.Null(store.ServerSpillingUnread);
        var shown = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"server memory limit {limit}; cgroup memory {(cgroup > 0 ? cgroup.ToString(System.Globalization.CultureInfo.InvariantCulture) : "unknown")}; query threads 4");
        Assert.EndsWith(shown, store.ServerSpilling, StringComparison.Ordinal);
        Assert.Contains("FROM system.asynchronous_metrics", server.Sql[^1], StringComparison.Ordinal);
        Assert.Equal(ClickHouseEventStore.CGroupMemoryMetric, server.Parameters[^1]["cgroup"]);
    }

    [Theory]
    // A user that may not read the server's metrics (select_from_system_db_requires_grant), or a metric read that stalls
    // past the deadline, before its row or after it (council r2): the server's setting stands, and the rest is read.
    [InlineData("denied")]
    [InlineData("stalls")]
    [InlineData("stalls after its row")]
    public async Task A_cgroup_memory_the_server_wont_show_leaves_its_limit_as_read(string answer)
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (sql, _) => sql.Contains("system.settings", StringComparison.Ordinal)
            ? (SettingRows((ClickHouseEventStore.LimitByInOrderSetting, "1"), (Memory, "188743680")), null)
            : sql.Contains("system.server_settings", StringComparison.Ordinal)
                ? (SettingRows((ClickHouseEventStore.ServerMemorySetting, "13900000000")), null)
                : !sql.Contains("system.asynchronous_metrics", StringComparison.Ordinal)
                    ? null
                    : answer == "denied"
                        ? (null, (497, "user: Not enough privileges. To execute this query, it's necessary to have the grant SELECT(metric, value) ON system.asynchronous_metrics. (ACCESS_DENIED)"))
                        : answer == "stalls after its row" ? (MetricRows("2147483648"), null) : null;
        server.Stall = sql => answer != "denied" && sql.Contains("system.asynchronous_metrics", StringComparison.Ordinal);
        using var store = server.Connect(new ManualTime());
        store.ServerSpillingTimeout = TimeSpan.FromSeconds(1);
        (store.ServerMemoryLimit, store.CGroupMemory) = (1, 1);

        await store.ReadServerSpillingAsync(Ct);

        Assert.Equal((true, 188_743_680L, 13_900_000_000L, 0L), (store.LimitByInOrder, store.QueryMemoryLimit, store.ServerMemoryLimit, store.CGroupMemory));
        Assert.Null(store.ServerSpillingUnread);
    }

    [Fact]
    public async Task The_spill_limits_whose_key_batches_the_server_s_memory_turns_off_are_named_for_the_startup_log_with_the_limit_that_turns_them_on()
    {
        // At the default 512 MiB on a server whose limit is 2 GiB or less, a quarter of it leaves no room above the limit
        // (#357): the server warns at startup, with the limit at or below which batches run until twice it.
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        using var store = server.Connect(new ManualTime());
        (store.TraceSpillBytes, store.ServicePerformanceSpillBytes, store.ServiceMapSpillBytes) = (512L << 20, 256L << 20, 0);
        store.ServerRoomDivisor = 4;

        // No cap known: batches until twice each limit.
        Assert.Empty(store.SpillLimitsWithoutBatches);
        Assert.Equal(0, store.BatchesOnAtOrBelow);
        // A server with 2 GiB (a 1.8 GiB limit): room for 256 MiB, not 512.
        store.ServerMemoryLimit = 1_932_735_283L;
        Assert.Equal([nameof(ClickHouseOptions.TraceSpillBytes)], store.SpillLimitsWithoutBatches);
        Assert.Equal(1_932_735_283L / 8, store.BatchesOnAtOrBelow);
        NamedValueTurnsBatchesOn(store);
        Assert.False(store.BatchRoomIsTheUsersCap);
        // A server with 1 GiB: neither.
        store.ServerMemoryLimit = 966_367_641L;
        Assert.Equal([nameof(ClickHouseOptions.TraceSpillBytes), nameof(ClickHouseOptions.ServicePerformanceSpillBytes)], store.SpillLimitsWithoutBatches);
        Assert.Equal(966_367_641L / 8, store.BatchesOnAtOrBelow);
        // A larger share: what turns them on follows it.
        store.ServerRoomDivisor = 2;
        Assert.Equal([nameof(ClickHouseOptions.TraceSpillBytes)], store.SpillLimitsWithoutBatches);
        Assert.Equal(966_367_641L / 4, store.BatchesOnAtOrBelow);
        // The user's cap, where it leaves less.
        store.QueryMemoryLimit = 600L << 20;
        Assert.Equal([nameof(ClickHouseOptions.TraceSpillBytes)], store.SpillLimitsWithoutBatches);
        Assert.Equal(150L << 20, store.BatchesOnAtOrBelow);
        NamedValueTurnsBatchesOn(store);
        Assert.True(store.BatchRoomIsTheUsersCap);
        // A cap whose room holds twice the least limit TellTail takes (1 MiB): that.
        store.QueryMemoryLimit = 4L << 20;
        Assert.Equal(ClickHouseOptions.MinSpillBytes, store.BatchesOnAtOrBelow);
        Assert.Equal([nameof(ClickHouseOptions.TraceSpillBytes), nameof(ClickHouseOptions.ServicePerformanceSpillBytes)], store.SpillLimitsWithoutBatches);
        // A room above the least limit but under twice it (council r2): the least limit still turns batches on, until
        // the room (1.5 MiB here).
        store.QueryMemoryLimit = 3L << 20;
        Assert.Equal(ClickHouseOptions.MinSpillBytes, store.BatchesOnAtOrBelow);
        NamedValueTurnsBatchesOn(store);
        Assert.Equal([nameof(ClickHouseOptions.TraceSpillBytes), nameof(ClickHouseOptions.ServicePerformanceSpillBytes)], store.SpillLimitsWithoutBatches);
        store.TraceSpillBytes = ClickHouseOptions.MinSpillBytes;
        Assert.Equal([nameof(ClickHouseOptions.ServicePerformanceSpillBytes)], store.SpillLimitsWithoutBatches);
        store.TraceSpillBytes = 512L << 20;
        // A room of the least limit or less: no limit TellTail takes turns them on, so nothing to name.
        store.QueryMemoryLimit = 2L << 20;
        Assert.Equal(0, store.BatchesOnAtOrBelow);
        Assert.Empty(store.SpillLimitsWithoutBatches);
        store.QueryMemoryLimit = 600L << 20;
        // From 26.9 the server spills aggregations by their own size: no batches to turn off.
        store.SpillAggregationsByKeys = false;
        Assert.Empty(store.SpillLimitsWithoutBatches);
    }

    // The value the warning names turns the batches on: a limit set to it sends them (council r3).
    private static void NamedValueTurnsBatchesOn(ClickHouseEventStore store)
    {
        var limit = store.TraceSpillBytes;
        store.TraceSpillBytes = store.BatchesOnAtOrBelow;
        Assert.DoesNotContain(nameof(ClickHouseOptions.TraceSpillBytes), store.SpillLimitsWithoutBatches);
        store.TraceSpillBytes = limit;
    }

    [Fact]
    public async Task A_server_s_memory_limit_that_stalls_past_the_deadline_is_unknown_and_the_rest_is_read()
    {
        // Behind a load balancer the second read may reach another server (council r4): the user's settings stand. The
        // cgroup's memory, read after it, finds the deadline spent (council r2 of #357): unknown too.
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (sql, _) => sql.Contains("system.settings", StringComparison.Ordinal)
            ? (SettingRows((ClickHouseEventStore.LimitByInOrderSetting, "1"), (ClickHouseEventStore.AggregationMemoryTrackerSetting, "1"), (Memory, "188743680")), null)
            : sql.Contains("system.asynchronous_metrics", StringComparison.Ordinal) ? (MetricRows("2147483648"), null) : null;
        server.Stall = sql => sql.Contains("system.server_settings", StringComparison.Ordinal);
        using var store = server.Connect(new ManualTime());
        store.ServerSpillingTimeout = TimeSpan.FromSeconds(1);
        (store.ServerMemoryLimit, store.CGroupMemory) = (1, 1);

        await store.ReadServerSpillingAsync(Ct);

        Assert.Equal((true, false, 188_743_680L, 0L, 0L), (store.LimitByInOrder, store.SpillAggregationsByKeys, store.QueryMemoryLimit, store.ServerMemoryLimit, store.CGroupMemory));
        Assert.Null(store.ServerSpillingUnread);
    }

    [Fact]
    public async Task A_server_that_wont_show_its_settings_gets_the_shapes_that_run_everywhere()
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (sql, _) => sql.Contains("system.settings", StringComparison.Ordinal)
            ? (null, (497, "user: Not enough privileges. To execute this query, it's necessary to have the grant SELECT(name, value) ON system.settings. (ACCESS_DENIED)"))
            : null;
        using var store = server.Connect(new ManualTime());
        (store.LimitByInOrder, store.SpillAggregationsByKeys, store.QueryMemoryLimit, store.ServerMemoryLimit, store.ServerThreads) = (true, false, 1, 1, 16);

        await store.ReadServerSpillingAsync(Ct);

        Assert.Equal((false, true, 0L, 0L, 0), (store.LimitByInOrder, store.SpillAggregationsByKeys, store.QueryMemoryLimit, store.ServerMemoryLimit, store.ServerThreads));
        Assert.Contains("ACCESS_DENIED", store.ServerSpillingUnread, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_server_that_wont_show_its_settings_still_caps_its_limit_at_its_cgroup_s_memory()
    {
        // The cgroup's memory is read on its own (council r3 of #357): a user that may read neither the user's settings
        // nor the server's still gets nine tenths of its container's memory as the server's limit.
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (sql, _) => sql.Contains("system.asynchronous_metrics", StringComparison.Ordinal)
            ? (MetricRows("2147483648"), null)
            : (null, (497, "user: Not enough privileges. To execute this query, it's necessary to have the grant SELECT(name, value) ON system.settings. (ACCESS_DENIED)"));
        using var store = server.Connect(new ManualTime());

        await store.ReadServerSpillingAsync(Ct);

        Assert.Equal((false, true, 0L, 1_932_735_283L, 2_147_483_648L), (store.LimitByInOrder, store.SpillAggregationsByKeys, store.QueryMemoryLimit, store.ServerMemoryLimit, store.CGroupMemory));
        Assert.Contains("ACCESS_DENIED", store.ServerSpillingUnread, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_user_that_may_not_read_its_settings_still_reads_the_server_s_limit_where_it_is_below_the_cgroup_s()
    {
        // The server's limit is read on its own too (council r4 of #357): a lower one than nine tenths of the container's
        // memory stands, rather than the cgroup's alone.
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (sql, _) => sql.Contains("system.asynchronous_metrics", StringComparison.Ordinal)
            ? (MetricRows("2147483648"), null)
            : sql.Contains("system.server_settings", StringComparison.Ordinal)
                ? (SettingRows((ClickHouseEventStore.ServerMemorySetting, "536870912")), null)
                : (null, (497, "user: Not enough privileges. To execute this query, it's necessary to have the grant SELECT(name, value) ON system.settings. (ACCESS_DENIED)"));
        using var store = server.Connect(new ManualTime());

        await store.ReadServerSpillingAsync(Ct);

        Assert.Equal((0L, 536_870_912L, 2_147_483_648L), (store.QueryMemoryLimit, store.ServerMemoryLimit, store.CGroupMemory));
        // A release it couldn't read may spill aggregations by their own size (26.9 and later): no batches-off warning.
        Assert.Empty(store.SpillLimitsWithoutBatches);
        Assert.Contains("ACCESS_DENIED", store.ServerSpillingUnread, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_server_whose_settings_cant_be_decoded_gets_the_shapes_that_run_everywhere()
    {
        // A proxy that marks a plain body gzip (council r2): the driver's decompression fails, which is no reason not to
        // open.
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Answer = (sql, _) => sql.Contains("system.settings", StringComparison.Ordinal)
            ? (SettingRows((ClickHouseEventStore.LimitByInOrderSetting, "1"), (Memory, "188743680")), null)
            : null;
        server.Gzip = sql => sql.Contains("system.settings", StringComparison.Ordinal);
        using var store = server.Connect(new ManualTime());
        (store.LimitByInOrder, store.SpillAggregationsByKeys, store.QueryMemoryLimit, store.ServerMemoryLimit) = (true, false, 1, 1);

        await store.ReadServerSpillingAsync(Ct);

        Assert.Equal((false, true, 0L, 0L), (store.LimitByInOrder, store.SpillAggregationsByKeys, store.QueryMemoryLimit, store.ServerMemoryLimit));
        Assert.StartsWith(nameof(InvalidDataException), store.ServerSpillingUnread, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_server_whose_settings_stall_after_their_headers_gets_the_shapes_that_run_everywhere_by_the_timeout()
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Stall = sql => sql.Contains("system.settings", StringComparison.Ordinal);
        using var store = server.Connect(new ManualTime());
        store.ServerSpillingTimeout = TimeSpan.FromSeconds(1);
        (store.LimitByInOrder, store.SpillAggregationsByKeys, store.QueryMemoryLimit, store.ServerMemoryLimit) = (true, false, 1, 1);

        // A store opening during ingest (the dual writes of a migration) doesn't wait on the connection for it.
        var timer = System.Diagnostics.Stopwatch.StartNew();
        await store.ReadServerSpillingAsync(Ct);

        Assert.InRange(timer.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(30));
        Assert.Equal((false, true, 0L, 0L), (store.LimitByInOrder, store.SpillAggregationsByKeys, store.QueryMemoryLimit, store.ServerMemoryLimit));
        Assert.Equal("no answer within 1 s", store.ServerSpillingUnread);
    }

    [Fact]
    public async Task An_open_cancelled_while_the_server_s_settings_stall_is_cancelled()
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.Stall = sql => sql.Contains("system.settings", StringComparison.Ordinal);
        using var store = server.Connect(new ManualTime());
        store.ServerSpillingTimeout = TimeSpan.FromMinutes(10);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ReadServerSpillingAsync(cancel.Token));
    }

    private static readonly ProfileFilter Flames = new() { Type = "cpu", Unit = "nanoseconds", From = Query.From, To = Query.To };

    [Fact]
    public async Task A_flame_graph_asks_for_one_snapshot_of_its_samples_and_neither_sort_setting()
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        using var store = server.Connect(new ManualTime());

        await store.ReadStacksAsync(Flames, maxStacks: 100, FlameGraph.MaxStackSize, Ct);
        foreach (var read in Reads.Values)
        {
            await read(store);
        }

        // The flame graph's reads of its samples see the same parts (#320); it sorts nothing big, so it sends no
        // sort setting. The other queries read each table once and don't ask for the snapshot.
        Assert.Equal(["1", .. Enumerable.Repeat<string?>(null, Reads.Count)], server.Snapshots);
        Assert.Null(server.Queries[0]);
        Assert.Null(server.Blocks[0]);
    }

    [Theory]
    // A server that doesn't know it.
    [InlineData(115, "Setting enable_shared_storage_snapshot_in_query is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. (UNKNOWN_SETTING)")]
    // A profile's const.
    [InlineData(452, "Setting enable_shared_storage_snapshot_in_query should not be changed. (SETTING_CONSTRAINT_VIOLATION)")]
    public async Task A_server_that_rejects_the_shared_snapshot_gets_flame_graphs_without_it_until_the_retry_time(int code, string message)
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        server.RejectSnapshot = snapshot => snapshot is not null ? (code, message) : null;
        var time = new ManualTime();
        using var store = server.Connect(time);
        var sent = new List<string>();
        store.ProfileStacksSent = (_, settings) => sent.Add(settings.TryGetValue(ClickHouseEventStore.SharedSnapshotSetting, out var value) ? $"{value}" : "-");

        // Rejected, then run again without it; the next leaves it out.
        await store.ReadStacksAsync(Flames, maxStacks: 100, FlameGraph.MaxStackSize, Ct);
        await store.ReadStacksAsync(Flames, maxStacks: 100, FlameGraph.MaxStackSize, Ct);
        Assert.Equal(["1", null, null], server.Snapshots);
        Assert.Equal(["1", "-", "-"], sent);
        // Without the snapshot, the same query: its total, stack count and ranking come from one read either way.
        Assert.Single(server.Sql.Distinct());

        // After the retry time, asked for again.
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter);
        await store.ReadStacksAsync(Flames, maxStacks: 100, FlameGraph.MaxStackSize, Ct);
        Assert.Equal(["1", null, null, "1", null], server.Snapshots);
    }

    [Theory]
    // Increases by time alone, or not at all: a few numbers per group, no limit.
    [InlineData("metric increase(requests) group by time(1m)", MetricType.Sum, false)]
    [InlineData("metric rate(requests)", MetricType.Sum, false)]
    [InlineData("metric count(latency) group by time(1s)", MetricType.Histogram, false)]
    // A histogram percentile's bucket counts per time bucket, increases by a key, and every other aggregation: the limit.
    [InlineData("metric percentile(latency, 99) group by time(1s)", MetricType.Histogram, true)]
    [InlineData("metric percentile(latency, 99)", MetricType.Histogram, true)]
    [InlineData("metric increase(requests) group by time(1m), route", MetricType.Sum, true)]
    [InlineData("metric last(memory) group by time(1m)", MetricType.Gauge, true)]
    [InlineData("metric avg(memory) group by time(1m)", MetricType.Gauge, true)]
    public async Task A_metric_query_has_the_group_by_limit_unless_its_increases_keep_a_few_numbers_per_time_bucket(string query, MetricType type, bool limited)
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        using var store = server.Connect(new ManualTime());
        store.MetricSpillBytes = 12345;

        await store.QueryMetricAsync(new MetricAggregation { Query = TqlParser.ParseMetric(query), Type = type, From = Query.From, To = Query.To, Limit = 100 }, Ct);

        Assert.Equal(limited ? "12345" : null, Assert.Single(server.GroupByLimits));
    }

    [Theory]
    // An hour of 1s buckets (with the lookback, 4,202 at most), and 100 days of 1m ones (144,012): the range bounds them.
    [InlineData("metric increase(requests) group by time(1s)", 1, false)]
    [InlineData("metric increase(requests) group by time(1m)", 24 * 100, true)]
    // A year of 1s buckets: room for 31.6 million groups, which nothing else caps (#320, council r7).
    [InlineData("metric increase(requests) group by time(1s)", 24 * 366, true)]
    [InlineData("metric rate(requests) group by time(1s)", 24 * 366, true)]
    // Not grouped: one group, whatever the range.
    [InlineData("metric increase(requests)", 24 * 366, false)]
    public async Task An_increase_by_time_alone_has_the_group_by_limit_when_its_range_has_room_for_many_buckets(string query, int hours, bool limited)
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        using var store = server.Connect(new ManualTime());
        store.MetricSpillBytes = 12345;

        var from = DateTimeOffset.UnixEpoch.AddDays(1);
        await store.QueryMetricAsync(new MetricAggregation { Query = TqlParser.ParseMetric(query), Type = MetricType.Sum, From = from, To = from.AddHours(hours), Limit = 100 }, Ct);
        // An open range has room for any number.
        await store.QueryMetricAsync(new MetricAggregation { Query = TqlParser.ParseMetric(query), Type = MetricType.Sum, To = from.AddHours(hours), Limit = 100 }, Ct);

        var open = query.Contains("time(", StringComparison.Ordinal) ? "12345" : null;
        Assert.Equal([limited ? "12345" : null, open], server.GroupByLimits);
    }

    [Theory]
    // A server before ClickHouse 24.12.
    [InlineData(115, Unknown)]
    // A profile's constraints: its min, or const.
    [InlineData(452, "Setting max_bytes_ratio_before_external_sort shouldn't be less than 0.5. (SETTING_CONSTRAINT_VIOLATION)")]
    [InlineData(452, "Setting max_bytes_ratio_before_external_sort should not be changed. (SETTING_CONSTRAINT_VIOLATION)")]
    // A readonly user whose profile lets it change the map's other settings.
    [InlineData(164, "Cannot modify 'max_bytes_ratio_before_external_sort' setting in readonly mode. (READONLY)")]
    public async Task A_server_that_rejects_the_ratio_gets_the_map_without_it_until_the_retry_time(int code, string message)
    {
        var accepts = false;
        await using var server = await FakeClickHouse.StartAsync(sortRatio => sortRatio is not null && !accepts ? (code, message) : null);
        var time = new ManualTime();
        using var store = server.Connect(time);

        // Rejected, then run again without it.
        Assert.Empty((await store.GetServiceMapAsync(Query, Ct)).Nodes);
        Assert.Equal(["0", null], server.Queries);

        // Left out until the retry time, measured on the monotonic clock: setting the wall clock back changes nothing.
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter - TimeSpan.FromSeconds(1));
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal(["0", null, null], server.Queries);
        time.SetWallClockBack(TimeSpan.FromHours(1));
        time.Advance(TimeSpan.FromSeconds(1));

        // Then sent again (an upgrade, or a changed profile, may take it by now): still rejected here, so left out
        // again from then on.
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal(["0", null, null, "0", null], server.Queries);
        time.Advance(TimeSpan.FromSeconds(1));
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal(["0", null, null, "0", null, null], server.Queries);

        // Once the server takes it, every map sends it.
        accepts = true;
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter);
        await store.GetServiceMapAsync(Query, Ct);
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal(["0", null, null, "0", null, null, "0", "0"], server.Queries);
    }

    private const string UnknownBlocks =
        "Setting prefer_external_sort_block_bytes is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. (UNKNOWN_SETTING)";

    private const string SmallBlocks = "1048576";

    [Fact]
    public async Task A_server_that_rejects_the_ratio_but_takes_the_block_size_keeps_the_block_size()
    {
        // ClickHouse 24.5 to 24.11 (24.8 LTS among them): the block size, not the ratio.
        await using var server = await FakeClickHouse.StartAsync((ratio, _) => ratio is not null ? (115, Unknown) : null);
        var time = new ManualTime();
        using var store = server.Connect(time);

        // Run again without the ratio alone, and left out of the next queries; the block size still sent.
        await store.ListTracesAsync(new TraceSearch(), Ct);
        await store.ListTracesAsync(new TraceSearch(), Ct);
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal(["0", null, null, null], server.Queries);
        Assert.Equal([SmallBlocks, SmallBlocks, SmallBlocks, SmallBlocks], server.Blocks);

        // After the retry time, the probe tries the ratio alone again.
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter);
        await store.ListTracesAsync(new TraceSearch(), Ct);
        Assert.Equal(["0", null, null, null, "0", null], server.Queries);
        Assert.Equal([SmallBlocks, SmallBlocks, SmallBlocks, SmallBlocks, SmallBlocks, SmallBlocks], server.Blocks);
    }

    [Fact]
    public async Task A_server_that_rejects_both_gets_the_query_without_either_and_probes_both()
    {
        // ClickHouse before 24.5 (24.3 LTS): neither setting.
        await using var server = await FakeClickHouse.StartAsync((ratio, blocks) =>
            ratio is not null ? (115, Unknown) : blocks is not null ? (115, UnknownBlocks) : null);
        var time = new ManualTime();
        using var store = server.Connect(time);

        // Rejected for one, then the other; then left out of the next queries.
        await store.ListTracesAsync(new TraceSearch(), Ct);
        await store.ListTracesAsync(new TraceSearch(), Ct);
        Assert.Equal(["0", null, null, null], server.Queries);
        Assert.Equal([SmallBlocks, SmallBlocks, null, null], server.Blocks);

        // After the retry time, the probe tries both again.
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter);
        await store.ListTracesAsync(new TraceSearch(), Ct);
        Assert.Equal(["0", null, null, null, "0", null, null], server.Queries);
        Assert.Equal([SmallBlocks, SmallBlocks, null, null, SmallBlocks, SmallBlocks, null], server.Blocks);
    }

    [Theory]
    // A profile's min.
    [InlineData(452, "Setting prefer_external_sort_block_bytes shouldn't be less than 16777216. (SETTING_CONSTRAINT_VIOLATION)")]
    // A readonly user whose profile lets it change the other settings.
    [InlineData(164, "Cannot modify 'prefer_external_sort_block_bytes' setting in readonly mode. (READONLY)")]
    public async Task A_server_that_rejects_only_the_block_size_keeps_the_ratio(int code, string message)
    {
        await using var server = await FakeClickHouse.StartAsync((_, blocks) => blocks is not null ? (code, message) : null);
        var time = new ManualTime();
        using var store = server.Connect(time);

        // Run again without the block size alone; the ratio still sent, by the map too.
        await store.ListTracesAsync(new TraceSearch(), Ct);
        await store.GetServiceMapAsync(Query, Ct);
        await store.GetOperationsAsync(Performance, Ct);
        Assert.Equal(["0", "0", "0", "0"], server.Queries);
        Assert.Equal([SmallBlocks, null, null, null], server.Blocks);

        // After the retry time, the probe tries the block size again.
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter);
        await store.ListTracesAsync(new TraceSearch(), Ct);
        Assert.Equal([SmallBlocks, null, null, null, SmallBlocks, null], server.Blocks);
    }

    [Theory]
    // The same error for another setting.
    [InlineData(115, "Setting max_bytes_before_external_sort_v2 is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. (UNKNOWN_SETTING)")]
    // The same error for another setting, whose hint names this one.
    [InlineData(115, "Setting max_bytes_ratio_before_extrenal_sort is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. Maybe you meant ['max_bytes_ratio_before_external_sort']. (UNKNOWN_SETTING)")]
    // A setting whose name starts with this one's, and whose hint names this one.
    [InlineData(115, "Setting max_bytes_ratio_before_external_sort_v2 is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. Maybe you meant ['max_bytes_ratio_before_external_sort','max_bytes_ratio_before_external_group_by']. (UNKNOWN_SETTING)")]
    // A setting whose name starts with the block size's.
    [InlineData(115, "Setting prefer_external_sort_block_bytes_v2 is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. (UNKNOWN_SETTING)")]
    // Another error that names it.
    [InlineData(241, "Memory limit (for query) exceeded, with max_bytes_ratio_before_external_sort = 0. (MEMORY_LIMIT_EXCEEDED)")]
    public async Task Another_error_fails_the_map_without_running_it_again(int code, string message)
    {
        await using var server = await FakeClickHouse.StartAsync(_ => (code, message));
        using var store = server.Connect(new ManualTime());

        var error = await Assert.ThrowsAsync<ClickHouseServerException>(() => store.GetServiceMapAsync(Query, Ct));
        Assert.Equal(code, error.ErrorCode);
        Assert.Equal(["0"], server.Queries);

        // And the next map still sends the setting.
        await Assert.ThrowsAsync<ClickHouseServerException>(() => store.GetServiceMapAsync(Query, Ct));
        Assert.Equal(["0", "0"], server.Queries);
    }

    [Theory]
    [InlineData("service map")]
    [InlineData("trace search")]
    [InlineData("trace")]
    [InlineData("services")]
    [InlineData("operations")]
    public async Task Whichever_query_the_server_rejects_the_setting_in_the_others_leave_it_out_until_the_retry_time(string first)
    {
        var accepts = false;
        await using var server = await FakeClickHouse.StartAsync(sortRatio => sortRatio is not null && !accepts ? (115, Unknown) : null);
        var time = new ManualTime();
        using var store = server.Connect(time);

        // Rejected, then run again without it.
        await Reads[first](store);
        Assert.Equal(["0", null], server.Queries);

        // A rejection is the server's, whichever query met it: every query leaves the setting out until the retry time.
        foreach (var read in Reads.Values)
        {
            await read(store);
        }

        Assert.Equal(["0", null, .. Enumerable.Repeat<string?>(null, Reads.Count)], server.Queries);

        // Then one query tries it again and, taken, every query sends it.
        accepts = true;
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter);
        foreach (var read in Reads.Values)
        {
            await read(store);
        }

        Assert.Equal(["0", null, .. Enumerable.Repeat<string?>(null, Reads.Count), .. Enumerable.Repeat<string?>("0", Reads.Count)], server.Queries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task After_the_retry_time_one_query_tries_the_setting_while_the_others_leave_it_out(bool taken)
    {
        // Once the retry time has passed, the queries running at once don't all send the setting (and, on a server that
        // still rejects it, all fail and run again): one does, and the rest leave it out until it settles.
        var accepts = false;
        var holding = false;
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await FakeClickHouse.StartAsync(
            sortRatio => sortRatio is not null && !accepts ? (115, Unknown) : null,
            async sortRatio =>
            {
                if (sortRatio is not null && holding)
                {
                    probing.TrySetResult();
                    await release.Task;
                }
            });
        var time = new ManualTime();
        using var store = server.Connect(time);
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal(["0", null], server.Queries);

        // The probe is held on the server while the other queries run.
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter);
        holding = true;
        var probe = store.GetServiceMapAsync(Query, Ct);
        await probing.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await Task.WhenAll(Reads.Values.Select(read => read(store)));
        Assert.Equal(["0", null, "0", .. Enumerable.Repeat<string?>(null, Reads.Count)], server.Queries);

        // Settled: taken, every query sends it again; still rejected, the probe runs again without it, and the rest
        // leave it out until the next retry time.
        accepts = taken;
        holding = false;
        release.SetResult();
        await probe;
        await store.GetServiceMapAsync(Query, Ct);
        string?[] settled = taken ? ["0"] : [null, null];
        Assert.Equal(["0", null, "0", .. Enumerable.Repeat<string?>(null, Reads.Count), .. settled], server.Queries);
    }

    [Fact]
    public async Task A_probe_that_fails_otherwise_leaves_the_next_query_to_try_again()
    {
        // The probe fails for another reason (the setting not named): that tells nothing, so the next query tries it.
        var fails = false;
        await using var server = await FakeClickHouse.StartAsync(sortRatio => sortRatio is null
            ? null
            : fails ? (241, "Memory limit (for query) exceeded. (MEMORY_LIMIT_EXCEEDED)") : (115, Unknown));
        var time = new ManualTime();
        using var store = server.Connect(time);
        await store.GetServiceMapAsync(Query, Ct);
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter);

        fails = true;
        await Assert.ThrowsAsync<ClickHouseServerException>(() => store.GetServiceMapAsync(Query, Ct));
        fails = false;
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal(["0", null, "0", "0", null], server.Queries);
    }

    [Fact]
    public async Task A_probe_cancelled_in_flight_leaves_the_next_query_to_try_again()
    {
        // The probe is cancelled while the server holds it: that tells nothing either, so the next query tries it.
        var holding = false;
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await FakeClickHouse.StartAsync(
            sortRatio => sortRatio is not null && !holding ? (115, Unknown) : null,
            async sortRatio =>
            {
                if (sortRatio is not null && holding)
                {
                    probing.TrySetResult();
                    await release.Task;
                }
            });
        var time = new ManualTime();
        using var store = server.Connect(time);
        await store.GetServiceMapAsync(Query, Ct);
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter);

        holding = true;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var probe = store.GetServiceMapAsync(Query, cancel.Token);
        await probing.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe);
        release.SetResult();

        // Taken now: the next query probes, and every query sends them again.
        await store.GetServiceMapAsync(Query, Ct);
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal(["0", null, "0", "0", "0"], server.Queries);
    }

    // A trace filter that is heavy on ClickHouse (HeavyTraceFilterSql): a=b up to the length limit.
    private static readonly TraceSearch HeavySearch = new() { Filter = TqlParser.Parse(string.Join(" or ", Enumerable.Repeat("a=b", 585)), TqlTarget.Spans) };

    [Theory]
    // ClickHouse 26.9's own answer (26.9.51.8, as ClickHouse269ConformanceTests meet it, #210).
    [InlineData(452, "Setting 'allow_experimental_analyzer' cannot be disabled: the analyzer is mandatory since v26.9 and the old query analysis is no longer supported. Remove 'allow_experimental_analyzer = 0' from the query, the session, the settings profile and the client configuration. To compare with the old query analysis, use a ClickHouse version older than v26.9. (SETTING_CONSTRAINT_VIOLATION) (version 26.9.51.8 (official build))")]
    // A profile's const, naming the setting's alias.
    [InlineData(452, "Setting enable_analyzer should not be changed. (SETTING_CONSTRAINT_VIOLATION)")]
    // A readonly user whose profile lets it change the other settings.
    [InlineData(164, "Cannot modify 'allow_experimental_analyzer' setting in readonly mode. (READONLY)")]
    public async Task A_server_that_rejects_the_old_analyzer_gets_heavy_trace_searches_without_it_until_the_retry_time(int code, string message)
    {
        await using var server = await FakeClickHouse.StartAsync((_, _, analyzer) => analyzer is not null ? (code, message) : null);
        var time = new ManualTime();
        using var store = server.Connect(time);

        // A light search never asks for it. A heavy one does: rejected, it runs again without it (the spill settings
        // kept), and the next heavy one leaves it out.
        await store.ListTracesAsync(new TraceSearch { Filter = TqlParser.Parse("a = b", TqlTarget.Spans) }, Ct);
        Assert.Empty(await store.ListTracesAsync(HeavySearch, Ct));
        Assert.Empty(await store.ListTracesAsync(HeavySearch, Ct));
        Assert.Equal([null, "0", null, null], server.Analyzers);
        Assert.Equal(["0", "0", "0", "0"], server.Queries);
        Assert.Equal(Enumerable.Repeat<string?>(SmallBlocks, 4), server.Blocks);

        // After the retry time, asked for again.
        time.Advance(ClickHouseEventStore.SpillSettingsRetryAfter);
        Assert.Empty(await store.ListTracesAsync(HeavySearch, Ct));
        Assert.Equal([null, "0", null, null, "0", null], server.Analyzers);
    }

    [Fact]
    public async Task A_server_that_takes_the_old_analyzer_gets_it_on_every_heavy_trace_search()
    {
        // ClickHouse before 26.9; and from 26.10, which takes and ignores it.
        await using var server = await FakeClickHouse.StartAsync((_, _, _) => null);
        using var store = server.Connect(new ManualTime());

        await store.ListTracesAsync(HeavySearch, Ct);
        await store.ListTracesAsync(new TraceSearch(), Ct);
        await store.ListTracesAsync(HeavySearch, Ct);

        // Not a heavy one of many paths, which the new one analyses faster.
        var paths = string.Join(" or ", Enumerable.Range(0, 287).Select(i => $"a{i} > a{i + 1}")); // 4083 characters
        await store.ListTracesAsync(new TraceSearch { Filter = TqlParser.Parse(paths, TqlTarget.Spans) }, Ct);
        Assert.Equal(["0", null, "0", null], server.Analyzers);
    }

    [Fact]
    public async Task A_heavy_trace_search_over_the_memory_limit_is_too_large_and_a_light_one_a_server_error()
    {
        // Analysing a heavy filter can take over a GiB, whatever the spans: a server short of it says so as a 400.
        await using var server = await FakeClickHouse.StartAsync((_, _, _) => (241, "Memory limit (for query) exceeded: would use 1.30 GiB, maximum: 1.00 GiB. (MEMORY_LIMIT_EXCEEDED)"));
        using var store = server.Connect(new ManualTime());

        await Assert.ThrowsAsync<Core.Events.QueryTooLargeException>(() => store.ListTracesAsync(HeavySearch, Ct));
        var light = await Assert.ThrowsAsync<ClickHouseServerException>(() => store.ListTracesAsync(new TraceSearch(), Ct));
        Assert.Equal(241, light.ErrorCode);
    }

    [Fact]
    public async Task Heavy_trace_searches_run_one_at_a_time_and_one_that_stops_waiting_takes_no_turn()
    {
        // The first heavy search is held on the server while the others come.
        var holding = 1;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await FakeClickHouse.StartAsync((_, _, _) => null, async _ =>
        {
            if (Interlocked.Exchange(ref holding, 0) == 1)
            {
                held.SetResult();
                await release.Task;
            }
        });
        using var store = server.Connect(new ManualTime());
        var first = store.ListTracesAsync(HeavySearch, Ct);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(0, store.HeavyTraceSearchesFree);

        // One cancelled while it waits, and one whose timeout passes while it waits (a 503 at the endpoints: the wait
        // counts in its timeout): neither reaches the server, nor takes or gives up a turn.
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var cancelled = store.ListTracesAsync(HeavySearch, cancel.Token);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        }

        await Assert.ThrowsAsync<QueryTimeoutException>(() =>
            QueryTimeout.RunAsync(TimeSpan.FromMilliseconds(200), ct => store.ListTracesAsync(HeavySearch, ct), Ct));
        Assert.Equal(0, store.HeavyTraceSearchesFree);
        Assert.Single(server.Queries);

        // A light search doesn't wait.
        await store.ListTracesAsync(new TraceSearch(), Ct);
        Assert.Equal(2, server.Queries.Count);

        // The next heavy one runs once the first has ended, and then the turn is free.
        var next = store.ListTracesAsync(HeavySearch, Ct);
        Assert.False(next.IsCompleted);
        release.SetResult();
        await first;
        await next;
        Assert.Equal(3, server.Queries.Count);
        Assert.Equal(1, store.HeavyTraceSearchesFree);
    }

    [Fact]
    public async Task A_search_the_connection_timeout_cuts_off_is_a_query_timeout()
    {
        // The connection string's own Timeout (the driver's default is 100 s) shorter than Query:Timeout: a query
        // timeout (a 503 at the endpoints), not the HTTP client's cancellation, which would be a server error.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await FakeClickHouse.StartAsync((_, _, _) => null, _ => release.Task);
        using var store = server.Connect(new ManualTime(), ";Timeout=1");

        var timeout = await Assert.ThrowsAsync<QueryTimeoutException>(() => store.ListTracesAsync(HeavySearch, Ct));

        Assert.Equal(TimeSpan.FromSeconds(1), timeout.Timeout);
        Assert.Equal(1, store.HeavyTraceSearchesFree);
        release.SetResult();
    }

    /// <summary>A clock moved by hand: its monotonic timestamps only forward, its wall clock either way.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private long _ticks;
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddYears(56);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan by)
        {
            _ticks += by.Ticks;
            _now += by;
        }

        public void SetWallClockBack(TimeSpan by) => _now -= by;

        /// <summary>Called on each read of the monotonic timestamp, before it is returned (for a test to act at that moment).</summary>
        public Action? OnTimestamp { get; set; }

        public override long GetTimestamp()
        {
            OnTimestamp?.Invoke();
            return _ticks;
        }

        public override DateTimeOffset GetUtcNow() => _now;
    }

    /// <summary>
    /// Answers each query as <c>reject</c> says, given the sort settings in it (as <see cref="Queries"/> lists them): an error (code,
    /// message, with the HTTP status ClickHouse 25.8 gives it) or null for no rows, after <c>hold</c> (if given) lets it.
    /// A kill (after a failed read) gets an empty answer and isn't counted.
    /// </summary>
    private sealed class FakeClickHouse : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly List<string?> _queries = [];
        private readonly List<string?> _blocks = [];
        private readonly List<string?> _analyzers = [];
        private readonly List<string?> _snapshots = [];
        private readonly List<string> _sql = [];
        private readonly List<string?> _groupByLimits = [];
        private readonly List<IReadOnlyDictionary<string, string>> _settings = [];
        private readonly List<IReadOnlyDictionary<string, string>> _parameters = [];

        private FakeClickHouse(WebApplication app) => _app = app;

        /// <summary>
        /// For each query but kills, in the order they arrived, the sort ratio in it (null without it).
        /// </summary>
        public IReadOnlyList<string?> Queries
        {
            get
            {
                lock (_queries)
                {
                    return [.. _queries];
                }
            }
        }

        /// <summary>For each query but kills, the block size in it (null without it).</summary>
        public IReadOnlyList<string?> Blocks
        {
            get
            {
                lock (_queries)
                {
                    return [.. _blocks];
                }
            }
        }

        /// <summary>For each query but kills, the old analyzer setting in it (null without it).</summary>
        public IReadOnlyList<string?> Analyzers
        {
            get
            {
                lock (_queries)
                {
                    return [.. _analyzers];
                }
            }
        }

        /// <summary>For each query but kills, the shared snapshot setting in it (null without it).</summary>
        public IReadOnlyList<string?> Snapshots
        {
            get
            {
                lock (_queries)
                {
                    return [.. _snapshots];
                }
            }
        }

        /// <summary>For each query but kills, its group-by limit (null without it).</summary>
        public IReadOnlyList<string?> GroupByLimits
        {
            get
            {
                lock (_queries)
                {
                    return [.. _groupByLimits];
                }
            }
        }

        /// <summary>For each query but kills, every setting in it (each URL parameter but the query and parameters' own).</summary>
        public IReadOnlyList<IReadOnlyDictionary<string, string>> Settings
        {
            get
            {
                lock (_queries)
                {
                    return [.. _settings];
                }
            }
        }

        /// <summary>For each query but kills, its parameters (by name, without <c>param_</c>), as sent.</summary>
        public IReadOnlyList<IReadOnlyDictionary<string, string>> Parameters
        {
            get
            {
                lock (_queries)
                {
                    return [.. _parameters];
                }
            }
        }

        /// <summary>For each query but kills, its SQL.</summary>
        public IReadOnlyList<string> Sql
        {
            get
            {
                lock (_queries)
                {
                    return [.. _sql];
                }
            }
        }

        /// <summary>Answers a query with an error, given the shared snapshot setting in it, before <c>reject</c> is asked.</summary>
        public Func<string?, (int Code, string Message)?>? RejectSnapshot { get; set; }

        /// <summary>
        /// Answers a query, given its SQL and settings, with these rows (RowBinaryWithNamesAndTypes) or this error, before the others are
        /// asked; null leaves it to them.
        /// </summary>
        public Func<string, IReadOnlyDictionary<string, string>, (byte[]? Rows, (int Code, string Message)? Error)?>? Answer { get; set; }

        /// <summary>
        /// Whether to stall the answer to a query, given its SQL, after its headers and a byte of its body, or after the
        /// rows <see cref="Answer"/> gives it.
        /// </summary>
        public Func<string, bool>? Stall { get; set; }

        /// <summary>Whether to mark the answer to a query, given its SQL, gzip-encoded, though it isn't.</summary>
        public Func<string, bool>? Gzip { get; set; }

        public static Task<FakeClickHouse> StartAsync(Func<string?, (int Code, string Message)?> reject, Func<string?, Task>? hold = null) =>
            StartAsync((sortRatio, _, _) => reject(sortRatio), hold);

        public static Task<FakeClickHouse> StartAsync(Func<string?, string?, (int Code, string Message)?> reject, Func<string?, Task>? hold = null) =>
            StartAsync((sortRatio, blocks, _) => reject(sortRatio, blocks), hold);

        public static async Task<FakeClickHouse> StartAsync(Func<string?, string?, string?, (int Code, string Message)?> reject, Func<string?, Task>? hold = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            // A heavy trace filter of many paths sends hundreds of parameters in the URL, as ClickHouse takes them.
            builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestLineSize = 1024 * 1024);
            builder.Logging.ClearProviders();
            var app = builder.Build();
            var server = new FakeClickHouse(app);
            app.Run(async context =>
            {
                using var body = new StreamReader(context.Request.Body, Encoding.UTF8);
                var sql = (context.Request.Query["query"].ToString() + await body.ReadToEndAsync(context.RequestAborted)).Trim();
                if (sql.StartsWith("KILL", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                string? Setting(string name) => context.Request.Query.TryGetValue(name, out var value) ? value.ToString() : null;
                var blocks = Setting(ClickHouseEventStore.SortBlockSetting);
                var sortRatio = Setting(ClickHouseEventStore.SortRatioSetting);
                var analyzer = Setting(ClickHouseEventStore.OldAnalyzerSetting);
                var snapshot = Setting(ClickHouseEventStore.SharedSnapshotSetting);
                var settings = context.Request.Query.Where(p => p.Key is not ("query" or "database" or "default_format") && !p.Key.StartsWith("param_", StringComparison.Ordinal))
                    .ToDictionary(p => p.Key, p => p.Value.ToString());
                lock (server._queries)
                {
                    server._queries.Add(sortRatio);
                    server._blocks.Add(blocks);
                    server._analyzers.Add(analyzer);
                    server._snapshots.Add(snapshot);
                    server._sql.Add(sql);
                    server._groupByLimits.Add(Setting("max_bytes_before_external_group_by"));
                    server._settings.Add(settings);
                    server._parameters.Add(context.Request.Query.Where(p => p.Key.StartsWith("param_", StringComparison.Ordinal))
                        .ToDictionary(p => p.Key["param_".Length..], p => p.Value.ToString()));
                }

                if (hold is not null)
                {
                    await hold(sortRatio);
                }

                if (server.Stall?.Invoke(sql) == true)
                {
                    // The headers and a byte of the body (or the rows given, but not the end), then nothing until the
                    // client gives up.
                    context.Response.ContentType = "application/octet-stream";
                    var rows = server.Answer?.Invoke(sql, settings)?.Rows;
                    await context.Response.Body.WriteAsync(rows is { } stalled ? stalled.AsMemory() : NoRows.AsMemory(0, 1), context.RequestAborted);
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                    try
                    {
                        await Task.Delay(Timeout.Infinite, context.RequestAborted);
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    return;
                }

                var answer = server.Answer?.Invoke(sql, settings);
                if ((answer is { } given ? given.Error : server.RejectSnapshot?.Invoke(snapshot) ?? reject(sortRatio, blocks, analyzer)) is { } error)
                {
                    // UNKNOWN_SETTING is a 404; the others here are 500s.
                    context.Response.StatusCode = error.Code == 115 ? StatusCodes.Status404NotFound : StatusCodes.Status500InternalServerError;
                    context.Response.Headers["X-ClickHouse-Exception-Code"] = error.Code.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    context.Response.ContentType = "text/plain; charset=UTF-8";
                    await context.Response.WriteAsync($"Code: {error.Code}. DB::Exception: {error.Message}", context.RequestAborted);
                    return;
                }

                context.Response.ContentType = "application/octet-stream";
                if (server.Gzip?.Invoke(sql) == true)
                {
                    context.Response.Headers.ContentEncoding = "gzip";
                }

                await context.Response.Body.WriteAsync(answer?.Rows ?? NoRows, context.RequestAborted);
            });
            await app.StartAsync(Ct);
            return server;
        }

        public ClickHouseEventStore Connect(TimeProvider time, string extra = "")
        {
            var port = new Uri(_app.Urls.Single()).Port;
            var store = ClickHouseEventStore.Connect($"Host=127.0.0.1;Port={port};Protocol=http;Compression=false{extra}");
            store.Time = time;
            // One query per newest-first trace search, as the tests that count queries expect (#349): those of the
            // windows turn them on.
            store.TraceSearchWindows = false;
            return store;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }
    }
}
