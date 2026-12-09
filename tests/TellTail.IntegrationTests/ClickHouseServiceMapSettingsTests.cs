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
/// The sort setting (<see cref="ClickHouseEventStore.SortRatioSetting"/>, #296) of the service map and the service
/// operations (#317) on a server that rejects it: an older one, or one whose settings profile forbids it. A local
/// listener stands in for ClickHouse.
/// </summary>
public sealed class ClickHouseServiceMapSettingsTests
{
    // RowBinaryWithNamesAndTypes: one UInt64 column, `c`, and no rows (a map without nodes or edges).
    private static readonly byte[] NoRows = [1, 1, (byte)'c', 6, .. "UInt64"u8];

    private static readonly ServiceMapQuery Query = new() { From = DateTimeOffset.UnixEpoch, To = DateTimeOffset.UnixEpoch.AddHours(1) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_server_that_takes_the_setting_gets_it_at_0_on_every_map()
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        using var store = server.Connect(new ManualTime());

        await store.GetServiceMapAsync(Query, Ct);
        await store.GetServiceMapAsync(Query, Ct);

        Assert.Equal(["0", "0"], server.MapQueries);
    }

    [Theory]
    // A server before ClickHouse 24.12.
    [InlineData(115, "Setting max_bytes_ratio_before_external_sort is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. (UNKNOWN_SETTING)")]
    // A profile's constraints: its min, or const.
    [InlineData(452, "Setting max_bytes_ratio_before_external_sort shouldn't be less than 0.5. (SETTING_CONSTRAINT_VIOLATION)")]
    [InlineData(452, "Setting max_bytes_ratio_before_external_sort should not be changed. (SETTING_CONSTRAINT_VIOLATION)")]
    // A readonly user whose profile lets it change the map's other settings.
    [InlineData(164, "Cannot modify 'max_bytes_ratio_before_external_sort' setting in readonly mode. (READONLY)")]
    public async Task A_server_that_rejects_the_setting_gets_the_map_without_it_until_the_retry_time(int code, string message)
    {
        var accepts = false;
        await using var server = await FakeClickHouse.StartAsync(sortRatio => sortRatio is not null && !accepts ? (code, message) : null);
        var time = new ManualTime();
        using var store = server.Connect(time);

        // Rejected, then run again without it.
        Assert.Empty((await store.GetServiceMapAsync(Query, Ct)).Nodes);
        Assert.Equal(["0", null], server.MapQueries);

        // Left out until the retry time, measured on the monotonic clock: setting the wall clock back changes nothing.
        time.Advance(ClickHouseEventStore.SortRatioRetryAfter - TimeSpan.FromSeconds(1));
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal(["0", null, null], server.MapQueries);
        time.SetWallClockBack(TimeSpan.FromHours(1));
        time.Advance(TimeSpan.FromSeconds(1));

        // Then sent again (an upgrade, or a changed profile, may take it by now): still rejected here, so left out
        // again from then on.
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal(["0", null, null, "0", null], server.MapQueries);
        time.Advance(TimeSpan.FromSeconds(1));
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal(["0", null, null, "0", null, null], server.MapQueries);

        // Once the server takes it, every map sends it.
        accepts = true;
        time.Advance(ClickHouseEventStore.SortRatioRetryAfter);
        await store.GetServiceMapAsync(Query, Ct);
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal(["0", null, null, "0", null, null, "0", "0"], server.MapQueries);
    }

    [Theory]
    // The same error for another setting.
    [InlineData(115, "Setting max_bytes_before_external_sort_v2 is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. (UNKNOWN_SETTING)")]
    // The same error for another setting, whose hint names this one.
    [InlineData(115, "Setting max_bytes_ratio_before_extrenal_sort is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. Maybe you meant ['max_bytes_ratio_before_external_sort']. (UNKNOWN_SETTING)")]
    // A setting whose name starts with this one's, and whose hint names this one.
    [InlineData(115, "Setting max_bytes_ratio_before_external_sort_v2 is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. Maybe you meant ['max_bytes_ratio_before_external_sort','max_bytes_ratio_before_external_group_by']. (UNKNOWN_SETTING)")]
    // Another error that names it.
    [InlineData(241, "Memory limit (for query) exceeded, with max_bytes_ratio_before_external_sort = 0. (MEMORY_LIMIT_EXCEEDED)")]
    public async Task Another_error_fails_the_map_without_running_it_again(int code, string message)
    {
        await using var server = await FakeClickHouse.StartAsync(_ => (code, message));
        using var store = server.Connect(new ManualTime());

        var error = await Assert.ThrowsAsync<ClickHouseServerException>(() => store.GetServiceMapAsync(Query, Ct));
        Assert.Equal(code, error.ErrorCode);
        Assert.Equal(["0"], server.MapQueries);

        // And the next map still sends the setting.
        await Assert.ThrowsAsync<ClickHouseServerException>(() => store.GetServiceMapAsync(Query, Ct));
        Assert.Equal(["0", "0"], server.MapQueries);
    }

    [Fact]
    public async Task Service_operations_and_trace_search_send_the_setting_too_and_share_the_maps_retry_time()
    {
        // The operations' ranking sort and the trace search's first-copy sort spill at their limit the same way (#317).
        var accepts = false;
        await using var server = await FakeClickHouse.StartAsync(sortRatio => sortRatio is not null && !accepts
            ? (115, "Setting max_bytes_ratio_before_external_sort is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. (UNKNOWN_SETTING)")
            : null);
        var time = new ManualTime();
        using var store = server.Connect(time);
        var operations = new ServicePerformanceQuery { Service = "api", From = Query.From, To = Query.To };

        // Rejected, then run again without it.
        Assert.Empty((await store.GetOperationsAsync(operations, Ct)).Operations);
        Assert.Equal(["0", null], server.MapQueries);

        // A rejection is the server's, whichever query met it: the map and the trace search leave the setting out too,
        // until the retry time.
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Empty(await store.ListTracesAsync(new TraceSearch(), Ct));
        Assert.Equal(["0", null, null, null], server.MapQueries);
        accepts = true;
        time.Advance(ClickHouseEventStore.SortRatioRetryAfter);
        await store.ListTracesAsync(new TraceSearch(), Ct);
        await store.GetOperationsAsync(operations, Ct);
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal(["0", null, null, null, "0", "0", "0"], server.MapQueries);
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
    /// Answers each query as <c>reject</c> says, given the sort setting's value in it (null without it): an error (code,
    /// message, with the HTTP status ClickHouse 25.8 gives it) or null for no rows. A kill (after a failed read) gets an
    /// empty answer and isn't counted.
    /// </summary>
    private sealed class FakeClickHouse : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly List<string?> _mapQueries = [];

        private FakeClickHouse(WebApplication app) => _app = app;

        /// <summary>For each query but kills, in order, the sort setting's value in it (null without it).</summary>
        public IReadOnlyList<string?> MapQueries
        {
            get
            {
                lock (_mapQueries)
                {
                    return [.. _mapQueries];
                }
            }
        }

        public static async Task<FakeClickHouse> StartAsync(Func<string?, (int Code, string Message)?> reject)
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

                var sortRatio = context.Request.Query.TryGetValue(ClickHouseEventStore.SortRatioSetting, out var value) ? value.ToString() : null;
                lock (server._mapQueries)
                {
                    server._mapQueries.Add(sortRatio);
                }

                if (reject(sortRatio) is { } error)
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
