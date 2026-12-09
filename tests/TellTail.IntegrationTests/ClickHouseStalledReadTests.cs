using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ClickHouse.Driver;
using TellTail.Core.Events;
using TellTail.Core.Profiles;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>
/// Reads from <see cref="ClickHouseEventStore"/> whose response body stalls (#212): the read ends when its token
/// cancels, its connection is closed, and its query is killed. A local listener stands in for ClickHouse.
/// </summary>
public sealed class ClickHouseStalledReadTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    // RowBinaryWithNamesAndTypes: one UInt64 column, `c`.
    private static readonly byte[] CountHeader = [1, 1, (byte)'c', 6, .. "UInt64"u8];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("search")]
    [InlineData("aggregate")]
    [InlineData("trace")]
    [InlineData("traces")]
    [InlineData("services")]
    [InlineData("service map")]
    [InlineData("profile types")]
    [InlineData("flame graph")]
    [InlineData("profile series")]
    public async Task A_read_whose_body_stalls_after_the_headers_ends_on_cancellation_and_closes_its_connection(string read)
    {
        await using var server = new StallingServer(_ => Response.Stall([]));
        using var store = Connect(server);

        await AssertEndsOnCancellationAsync(server, cancel => read switch
        {
            "search" => store.SearchAsync(new EventSearch { Limit = 10 }, cancel),
            "aggregate" => store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select count(*)") }, cancel),
            "trace" => store.GetTraceAsync("0af7651916cd43dd8448eb211c80319c", cancellationToken: cancel),
            "traces" => store.ListTracesAsync(new TraceSearch { Limit = 10 }, cancel),
            "services" => store.GetServicesAsync(new ServicePerformanceQuery { From = DateTimeOffset.UnixEpoch, To = DateTimeOffset.UtcNow }, cancel),
            "service map" => store.GetServiceMapAsync(new ServiceMapQuery { From = DateTimeOffset.UnixEpoch, To = DateTimeOffset.UtcNow }, cancel),
            "profile types" => store.ListProfileTypesAsync(new ProfileTypeQuery(), cancel),
            "flame graph" => store.ReadStacksAsync(new ProfileFilter { Type = "cpu", Unit = "nanoseconds" }, FlameGraph.MaxStacks, FlameGraph.MaxStackSize, cancel),
            "profile series" => store.ReadSeriesAsync(new ProfileFilter { Type = "cpu", Unit = "nanoseconds" }, TimeSpan.FromMinutes(1), cancel),
            _ => store.ListTracesAsync(new TraceSearch { Limit = 10 }, cancel),
        });

        // The map's own query stalled (it reads nothing before it).
        if (read == "service map")
        {
            Assert.Contains("AS call_child", Assert.Single(server.Exchanges, e => !e.IsKill).Request, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_service_map_run_again_without_its_sort_setting_ends_on_cancellation_and_closes_its_connection()
    {
        // The server rejects the sort setting (#296), and the map's second run, without it, stalls.
        var withSetting = $"{ClickHouseEventStore.SortRatioSetting}=0";
        await using var server = new StallingServer(request => request.Contains(withSetting, StringComparison.Ordinal)
            ? Response.Error($"Code: 115. DB::Exception: Setting {ClickHouseEventStore.SortRatioSetting} is neither a builtin setting nor started with the prefix 'custom_' registered for user-defined settings. (UNKNOWN_SETTING)", 115)
            : Response.Stall([]));
        using var store = Connect(server);

        await AssertEndsOnCancellationAsync(server,
            cancel => store.GetServiceMapAsync(new ServiceMapQuery { From = DateTimeOffset.UnixEpoch, To = DateTimeOffset.UtcNow }, cancel),
            e => !e.Request.Contains(withSetting, StringComparison.Ordinal));
        Assert.Single(server.Exchanges, e => !e.IsKill && e.Request.Contains(withSetting, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_read_whose_body_stalls_between_rows_ends_on_cancellation_and_closes_its_connection()
    {
        await using var server = new StallingServer(_ => Response.Stall([.. CountHeader, 42, 0, 0, 0, 0, 0, 0, 0]));
        using var store = Connect(server);

        await AssertEndsOnCancellationAsync(server, cancel =>
            store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select count(*)") }, cancel));
    }

    [Fact]
    public async Task A_compressed_body_that_stalls_between_rows_ends_on_cancellation_and_closes_its_connection()
    {
        await using var server = new StallingServer(_ => Response.StallGzip([.. CountHeader, 42, 0, 0, 0, 0, 0, 0, 0]));
        using var store = Connect(server, compression: true);

        await AssertEndsOnCancellationAsync(server, cancel =>
            store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select count(*)") }, cancel));
    }

    [Fact]
    public async Task A_complete_body_and_a_server_error_read_as_before()
    {
        // Not a hex word ("bad" was): the request also carries a random hex query id.
        await using var server = new StallingServer(request => request.Contains("broken", StringComparison.Ordinal)
            ? Response.Error("Code: 62. DB::Exception: Syntax error. (SYNTAX_ERROR)")
            : Response.Complete([.. CountHeader, 42, 0, 0, 0, 0, 0, 0, 0]));
        using var store = Connect(server);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(Bound);

        var result = await store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select count(*)") }, cancel.Token);
        Assert.Equal(42d, Assert.Single(result.Rows)[0]);

        var error = await Assert.ThrowsAsync<ClickHouseServerException>(() =>
            store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select count(*) where broken = 1") }, cancel.Token));
        Assert.Contains("SYNTAX_ERROR", error.Message, StringComparison.Ordinal);
    }

    private static ClickHouseEventStore Connect(StallingServer server, bool compression = false) =>
        ClickHouseEventStore.Connect($"Host=127.0.0.1;Port={server.Port};Protocol=http;Timeout=600;Compression={compression}");

    // stalled: which of the requests (other than kills) stalls, if not the only one.
    private static async Task AssertEndsOnCancellationAsync(StallingServer server, Func<CancellationToken, Task> read, Func<Exchange, bool>? stalled = null)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(500));
        var started = Stopwatch.StartNew();

        // On the thread pool: before the fix the driver blocked the calling thread on the body.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(() => read(cancel.Token), CancellationToken.None).WaitAsync(Bound, Ct));
        Assert.InRange(started.Elapsed, TimeSpan.FromMilliseconds(400), Bound);

        var exchange = Assert.Single(server.Exchanges, e => !e.IsKill && (stalled?.Invoke(e) ?? true));
        await exchange.Closed.Task.WaitAsync(Bound, Ct);

        // The query is still killed on the server, by its id.
        var at = exchange.Request.IndexOf("query_id=", StringComparison.Ordinal);
        Assert.True(at >= 0);
        var queryId = exchange.Request.Substring(at + "query_id=".Length, 36);
        Assert.True(Guid.TryParse(queryId, out _));
        await WaitForKillAsync(server, queryId).WaitAsync(Bound, Ct);
    }

    private static async Task WaitForKillAsync(StallingServer server, string queryId)
    {
        while (!server.Exchanges.Any(e => e.IsKill && e.Request.Contains(queryId, StringComparison.Ordinal)))
        {
            await Task.Delay(50, Ct);
        }
    }

    private sealed record Response(byte[] Bytes, bool Stalls)
    {
        private static readonly byte[] ChunkedOk =
            "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nTransfer-Encoding: chunked\r\n\r\n"u8.ToArray();

        private static readonly byte[] ChunkedGzip =
            "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Encoding: gzip\r\nTransfer-Encoding: chunked\r\n\r\n"u8.ToArray();

        private static readonly byte[] ChunkedClose =
            "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n"u8.ToArray();

        /// <summary>The headers and <paramref name="body"/> (if any) as one chunk, and then nothing.</summary>
        public static Response Stall(byte[] body) => new([.. ChunkedOk, .. Chunk(body)], true);

        /// <summary>As <see cref="Stall"/>, with <paramref name="body"/> gzip-compressed and flushed but the stream left open.</summary>
        public static Response StallGzip(byte[] body)
        {
            using var compressed = new MemoryStream();
            using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                gzip.Write(body);
                gzip.Flush();
                return new([.. ChunkedGzip, .. Chunk(compressed.ToArray())], true);
            }
        }

        public static Response Complete(byte[] body) => new([.. ChunkedClose, .. Chunk(body), .. "0\r\n\r\n"u8], false);

        public static Response Error(string message, int code = 62)
        {
            var body = Encoding.UTF8.GetBytes(message);
            return new([.. Encoding.ASCII.GetBytes(
                $"HTTP/1.1 500 Internal Server Error\r\nContent-Type: text/plain; charset=UTF-8\r\nX-ClickHouse-Exception-Code: {code}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), .. body], false);
        }

        private static byte[] Chunk(byte[] body) => body.Length == 0
            ? []
            : [.. Encoding.ASCII.GetBytes($"{body.Length:x}\r\n"), .. body, .. "\r\n"u8];
    }

    /// <summary>A request the server has read, and whether its connection has closed since.</summary>
    private sealed class Exchange(string request)
    {
        public string Request { get; } = request;

        public bool IsKill => Request.Contains("KILL", StringComparison.Ordinal);

        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Answers each request (a kill with an empty <c>200</c>, others as <c>respond</c> says) on its own connection,
    /// and notes when the client closes a connection.
    /// </summary>
    private sealed class StallingServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<TcpClient> _clients = [];
        private readonly List<Exchange> _exchanges = [];
        private readonly Func<string, Response> _respond;
        private readonly Task _accepting;

        public StallingServer(Func<string, Response> respond)
        {
            _respond = respond;
            _listener.Start();
            _accepting = AcceptAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public IReadOnlyList<Exchange> Exchanges
        {
            get
            {
                lock (_exchanges)
                {
                    return [.. _exchanges];
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            lock (_clients)
            {
                foreach (var client in _clients)
                {
                    client.Dispose();
                }
            }

            await _accepting.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                lock (_clients)
                {
                    _clients.Add(client);
                }

                _ = AnswerAsync(client);
            }
        }

        // Whether an HTTP/1.1 request (read as Latin-1, one char per byte) has arrived in full.
        private static bool IsComplete(string request)
        {
            var end = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0)
            {
                return false;
            }

            var headers = request[..end].Split("\r\n");
            var body = request.Length - end - 4;
            if (headers.FirstOrDefault(h => h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } length)
            {
                return body >= int.Parse(length["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            }

            return !headers.Any(h => h.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) && h.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                || request.EndsWith("\r\n0\r\n\r\n", StringComparison.Ordinal) || (body == 5 && request.EndsWith("0\r\n\r\n", StringComparison.Ordinal));
        }

        // A request with a gzip body (the driver's with Compression=true), with its body decompressed.
        private static string Decompress(string request)
        {
            var end = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            var headers = request[..end];
            if (!headers.Contains("Content-Encoding: gzip", StringComparison.OrdinalIgnoreCase))
            {
                return request;
            }

            var body = request[(end + 4)..];
            if (headers.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            {
                var joined = new StringBuilder();
                for (var at = 0; ;)
                {
                    var line = body.IndexOf("\r\n", at, StringComparison.Ordinal);
                    var size = int.Parse(body[at..line], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
                    if (size == 0)
                    {
                        break;
                    }

                    joined.Append(body, line + 2, size);
                    at = line + 2 + size + 2;
                }

                body = joined.ToString();
            }

            using var gzip = new GZipStream(new MemoryStream(Encoding.Latin1.GetBytes(body)), CompressionMode.Decompress);
            using var text = new StreamReader(gzip, Encoding.Latin1);
            return headers + "\r\n\r\n" + text.ReadToEnd();
        }

        private async Task AnswerAsync(TcpClient client)
        {
            Exchange? exchange = null;
            try
            {
                var stream = client.GetStream();
                var request = new StringBuilder();
                var buffer = new byte[64 * 1024];
                while (!IsComplete(request.ToString()))
                {
                    var read = await stream.ReadAsync(buffer, _stop.Token);
                    if (read == 0)
                    {
                        return;
                    }

                    request.Append(Encoding.Latin1.GetString(buffer, 0, read));
                }

                // The query text may be URL-encoded (in the URL) or not (in the body).
                exchange = new Exchange(Uri.UnescapeDataString(Decompress(request.ToString()).Replace('+', ' ')));
                lock (_exchanges)
                {
                    _exchanges.Add(exchange);
                }

                var response = exchange.IsKill
                    ? new Response("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), false)
                    : _respond(exchange.Request);
                await stream.WriteAsync(response.Bytes, _stop.Token);
                await stream.FlushAsync(_stop.Token);
                if (!response.Stalls)
                {
                    client.Client.Shutdown(SocketShutdown.Send);
                }

                // Until the client closes the connection.
                while (await stream.ReadAsync(buffer, _stop.Token) > 0)
                {
                }

                exchange.Closed.TrySetResult();
            }
            catch (IOException)
            {
                exchange?.Closed.TrySetResult();
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                // Stopped.
            }
        }
    }
}
