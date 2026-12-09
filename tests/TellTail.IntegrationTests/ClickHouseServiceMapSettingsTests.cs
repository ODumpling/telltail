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
/// The service map's sort setting (<see cref="ClickHouseEventStore.SortRatioSetting"/>, #296) on a server that rejects
/// it: an older one, or one whose settings profile forbids it. A local listener stands in for ClickHouse.
/// </summary>
public sealed class ClickHouseServiceMapSettingsTests
{
    // RowBinaryWithNamesAndTypes: one UInt64 column, `c`, and no rows (a map without nodes or edges).
    private static readonly byte[] NoRows = [1, 1, (byte)'c', 6, .. "UInt64"u8];

    private static readonly ServiceMapQuery Query = new() { From = DateTimeOffset.UnixEpoch, To = DateTimeOffset.UnixEpoch.AddHours(1) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_server_that_takes_the_setting_gets_it_on_every_map()
    {
        await using var server = await FakeClickHouse.StartAsync(_ => null);
        using var store = server.Connect(new ManualTime());

        await store.GetServiceMapAsync(Query, Ct);
        await store.GetServiceMapAsync(Query, Ct);

        Assert.Equal([true, true], server.MapQueries);
    }

    [Theory]
    [InlineData(115, "Setting max_bytes_ratio_before_external_sort is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. (UNKNOWN_SETTING)")]
    [InlineData(452, "Setting max_bytes_ratio_before_external_sort shouldn't be less than 0.5. (SETTING_CONSTRAINT_VIOLATION)")]
    [InlineData(472, "Setting max_bytes_ratio_before_external_sort should not be changed. (READONLY_SETTING)")]
    [InlineData(164, "Cannot modify 'max_bytes_ratio_before_external_sort' setting in readonly mode. (READONLY)")]
    public async Task A_server_that_rejects_the_setting_gets_the_map_without_it_until_the_retry_time(int code, string message)
    {
        await using var server = await FakeClickHouse.StartAsync(sortRatio => sortRatio ? (code, message) : null);
        var time = new ManualTime();
        using var store = server.Connect(time);

        // Rejected, then run again without it.
        Assert.Empty((await store.GetServiceMapAsync(Query, Ct)).Nodes);
        Assert.Equal([true, false], server.MapQueries);

        // Left out until the retry time.
        time.Now += ClickHouseEventStore.SortRatioRetryAfter - TimeSpan.FromSeconds(1);
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal([true, false, false], server.MapQueries);

        // Then sent again (an upgrade, or a changed profile, may take it by now): still rejected here.
        time.Now += TimeSpan.FromSeconds(1);
        await store.GetServiceMapAsync(Query, Ct);
        Assert.Equal([true, false, false, true, false], server.MapQueries);
    }

    [Theory]
    // The same error for another setting.
    [InlineData(115, "Setting max_bytes_before_external_sort is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. (UNKNOWN_SETTING)")]
    // Another error that names it.
    [InlineData(241, "Memory limit (for query) exceeded, with max_bytes_ratio_before_external_sort = 0. (MEMORY_LIMIT_EXCEEDED)")]
    public async Task Another_error_fails_the_map_without_running_it_again(int code, string message)
    {
        await using var server = await FakeClickHouse.StartAsync(_ => (code, message));
        using var store = server.Connect(new ManualTime());

        var error = await Assert.ThrowsAsync<ClickHouseServerException>(() => store.GetServiceMapAsync(Query, Ct));
        Assert.Equal(code, error.ErrorCode);
        Assert.Equal([true], server.MapQueries);

        // And the next map still sends the setting.
        await Assert.ThrowsAsync<ClickHouseServerException>(() => store.GetServiceMapAsync(Query, Ct));
        Assert.Equal([true, true], server.MapQueries);
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddYears(56);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>
    /// Answers each query as <c>reject</c> says, given whether it sets the sort setting: an error (code, message) or
    /// null for no rows. A kill (after a failed read) gets an empty answer and isn't counted.
    /// </summary>
    private sealed class FakeClickHouse : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly List<bool> _mapQueries = [];

        private FakeClickHouse(WebApplication app) => _app = app;

        /// <summary>For each query but kills, in order, whether it set the sort setting.</summary>
        public IReadOnlyList<bool> MapQueries
        {
            get
            {
                lock (_mapQueries)
                {
                    return [.. _mapQueries];
                }
            }
        }

        public static async Task<FakeClickHouse> StartAsync(Func<bool, (int Code, string Message)?> reject)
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

                var sortRatio = context.Request.Query[ClickHouseEventStore.SortRatioSetting] == "0";
                lock (server._mapQueries)
                {
                    server._mapQueries.Add(sortRatio);
                }

                if (reject(sortRatio) is { } error)
                {
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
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
