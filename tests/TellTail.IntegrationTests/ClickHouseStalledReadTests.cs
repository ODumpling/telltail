using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ClickHouse.Driver;
using TellTail.Core.Events;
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
    public async Task A_read_whose_body_stalls_after_the_headers_ends_on_cancellation_and_closes_its_connection(string read)
    {
        await using var server = new StallingServer(_ => Response.Stall([]));
        using var store = Connect(server);

        await AssertEndsOnCancellationAsync(server, cancel => read switch
        {
            "search" => store.SearchAsync(new EventSearch { Limit = 10 }, cancel),
            "aggregate" => store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select count(*)") }, cancel),
            "trace" => store.GetTraceAsync("0af7651916cd43dd8448eb211c80319c", cancellationToken: cancel),
            _ => store.ListTracesAsync(new TraceSearch { Limit = 10 }, cancel),
        });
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
    public async Task A_complete_body_and_a_server_error_read_as_before()
    {
        await using var server = new StallingServer(request => request.Contains("bad", StringComparison.Ordinal)
            ? Response.Error("Code: 62. DB::Exception: Syntax error. (SYNTAX_ERROR)")
            : Response.Complete([.. CountHeader, 42, 0, 0, 0, 0, 0, 0, 0]));
        using var store = Connect(server);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(Bound);

        var result = await store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select count(*)") }, cancel.Token);
        Assert.Equal(42d, Assert.Single(result.Rows)[0]);

        var error = await Assert.ThrowsAsync<ClickHouseServerException>(() =>
            store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select count(*) where bad = 1") }, cancel.Token));
        Assert.Contains("SYNTAX_ERROR", error.Message, StringComparison.Ordinal);
    }

    private static ClickHouseEventStore Connect(StallingServer server) =>
        ClickHouseEventStore.Connect($"Host=127.0.0.1;Port={server.Port};Protocol=http;Timeout=600;Compression=false");

    private static async Task AssertEndsOnCancellationAsync(StallingServer server, Func<CancellationToken, Task> read)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(500));
        var started = Stopwatch.StartNew();

        // On the thread pool: before the fix the driver blocked the calling thread on the body.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(() => read(cancel.Token), CancellationToken.None).WaitAsync(Bound, Ct));
        Assert.InRange(started.Elapsed, TimeSpan.FromMilliseconds(400), Bound);

        var exchange = Assert.Single(server.Exchanges, e => !e.IsKill);
        await exchange.Closed.Task.WaitAsync(Bound, Ct);

        // The query is still killed on the server, by its id.
        var at = exchange.Request.IndexOf("query_id=", StringComparison.Ordinal);
        Assert.True(at >= 0);
        var queryId = exchange.Request.Substring(at + "query_id=".Length, 36);
        Assert.True(Guid.TryParse(queryId, out _));
        while (!server.Exchanges.Any(e => e.IsKill && e.Request.Contains(queryId, StringComparison.Ordinal)))
        {
            await Task.Delay(50, Ct);
        }
    }

    private sealed record Response(byte[] Bytes, bool Stalls)
    {
        private static readonly byte[] ChunkedOk =
            "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nTransfer-Encoding: chunked\r\n\r\n"u8.ToArray();

        private static readonly byte[] ChunkedClose =
            "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n"u8.ToArray();

        /// <summary>The headers and <paramref name="body"/> (if any) as one chunk, and then nothing.</summary>
        public static Response Stall(byte[] body) => new([.. ChunkedOk, .. Chunk(body)], true);

        public static Response Complete(byte[] body) => new([.. ChunkedClose, .. Chunk(body), .. "0\r\n\r\n"u8], false);

        public static Response Error(string message)
        {
            var body = Encoding.UTF8.GetBytes(message);
            return new([.. Encoding.ASCII.GetBytes(
                $"HTTP/1.1 500 Internal Server Error\r\nContent-Type: text/plain; charset=UTF-8\r\nX-ClickHouse-Exception-Code: 62\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), .. body], false);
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
                exchange = new Exchange(Uri.UnescapeDataString(request.ToString().Replace('+', ' ')));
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
