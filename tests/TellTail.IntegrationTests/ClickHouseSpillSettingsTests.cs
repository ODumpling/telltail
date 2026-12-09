using System.Text;
using ClickHouse.Driver;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using TellTail.Core.Traces;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>
/// The sort settings (<see cref="ClickHouseEventStore.SortRatioSetting"/>, and <see cref="ClickHouseEventStore.SortBlockSetting"/>
/// with it in the trace reads and the ranked service performance lists) of the queries whose sorts spill at their limit: the service map (#296), the trace search and waterfall,
/// and the services list and operations (#317), on a server that rejects either: an older one, or one whose settings
/// profile forbids it. A local listener stands in for ClickHouse.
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
        // The small blocks in all but the service map.
        Assert.Equal([null, "1048576", "1048576", "1048576", "1048576"], server.Blocks);
    }

    [Theory]
    // A server before ClickHouse 24.12.
    [InlineData(115, Unknown)]
    // A profile's constraints: its min, or const.
    [InlineData(452, "Setting max_bytes_ratio_before_external_sort shouldn't be less than 0.5. (SETTING_CONSTRAINT_VIOLATION)")]
    [InlineData(452, "Setting max_bytes_ratio_before_external_sort should not be changed. (SETTING_CONSTRAINT_VIOLATION)")]
    // A readonly user whose profile lets it change the map's other settings.
    [InlineData(164, "Cannot modify 'max_bytes_ratio_before_external_sort' setting in readonly mode. (READONLY)")]
    public async Task A_server_that_rejects_either_setting_gets_the_map_without_both_until_the_retry_time(int code, string message)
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

    [Theory]
    // A server before ClickHouse 24.5.
    [InlineData(115, "Setting prefer_external_sort_block_bytes is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. (UNKNOWN_SETTING)")]
    // A profile's min.
    [InlineData(452, "Setting prefer_external_sort_block_bytes shouldn't be less than 16777216. (SETTING_CONSTRAINT_VIOLATION)")]
    public async Task A_server_that_rejects_the_block_size_gets_the_trace_search_and_the_map_without_either_until_the_retry_time(int code, string message)
    {
        await using var server = await FakeClickHouse.StartAsync((_, blocks) => blocks is not null ? (code, message) : null);
        using var store = server.Connect(new ManualTime());

        // Rejected, then run again without both; the map then leaves out the ratio it would have sent.
        await store.ListTracesAsync(new TraceSearch(), Ct);
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal(["0", null, null], server.Queries);
        Assert.Equal(["1048576", null, null], server.Blocks);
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

        public override long GetTimestamp() => _ticks;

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

        private FakeClickHouse(WebApplication app) => _app = app;

        /// <summary>
        /// For each query but kills, in the order they arrived, the sort ratio in it (null without it, and a mismatch with
        /// the block size but not the ratio).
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

        public static Task<FakeClickHouse> StartAsync(Func<string?, (int Code, string Message)?> reject, Func<string?, Task>? hold = null) =>
            StartAsync((sortRatio, _) => reject(sortRatio), hold);

        public static async Task<FakeClickHouse> StartAsync(Func<string?, string?, (int Code, string Message)?> reject, Func<string?, Task>? hold = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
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
                var sortRatio = Setting(ClickHouseEventStore.SortRatioSetting) ?? (blocks is null ? null : "block size without the ratio");
                lock (server._queries)
                {
                    server._queries.Add(sortRatio);
                    server._blocks.Add(blocks);
                }

                if (hold is not null)
                {
                    await hold(sortRatio);
                }

                if (reject(sortRatio, blocks) is { } error)
                {
                    // UNKNOWN_SETTING is a 404; the others here are 500s.
                    context.Response.StatusCode = error.Code == 115 ? StatusCodes.Status404NotFound : StatusCodes.Status500InternalServerError;
                    context.Response.Headers["X-ClickHouse-Exception-Code"] = error.Code.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    context.Response.ContentType = "text/plain; charset=UTF-8";
                    await context.Response.WriteAsync($"Code: {error.Code}. DB::Exception: {error.Message}", context.RequestAborted);
                    return;
                }

                context.Response.ContentType = "application/octet-stream";
                await context.Response.Body.WriteAsync(NoRows, context.RequestAborted);
            });
            await app.StartAsync(Ct);
            return server;
        }

        public ClickHouseEventStore Connect(TimeProvider time)
        {
            var port = new Uri(_app.Urls.Single()).Port;
            var store = ClickHouseEventStore.Connect($"Host=127.0.0.1;Port={port};Protocol=http;Compression=false");
            store.Time = time;
            return store;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }
    }
}
