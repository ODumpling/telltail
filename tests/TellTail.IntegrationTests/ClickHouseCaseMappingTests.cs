using System.Net;
using System.Net.Sockets;
using System.Text;
using TellTail.Core.Events;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>
/// How <see cref="ClickHouseEventStore.CaseMappingAsync"/> fails against a server that never finishes its answer: on its
/// own deadline, and without asking again until the retry delay has passed (a local listener stands in for ClickHouse);
/// and how it reads it again (#432).
/// </summary>
public sealed class ClickHouseCaseMappingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)] // never answers
    [InlineData(true)] // sends the headers, then stalls the body
    public async Task A_stalled_read_fails_on_its_deadline_and_is_not_repeated_until_the_retry_delay(bool sendHeaders)
    {
        await using var server = new SilentServer(sendHeaders);
        using var store = ClickHouseEventStore.Connect($"Host=127.0.0.1;Port={server.Port};Protocol=http;Timeout=600;Compression=false");
        store.CaseMappingTimeout = TimeSpan.FromSeconds(1);
        store.CaseMappingRetryAfter = TimeSpan.FromSeconds(3);

        var first = await Assert.ThrowsAsync<InvalidOperationException>(() => store.CaseMappingAsync(Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Contains("it took longer than 1 s", first.Message, StringComparison.Ordinal);
        Assert.Equal(1, server.MappingReads);

        // Within the retry delay: the same failure, no new read.
        var again = await Assert.ThrowsAsync<InvalidOperationException>(() => store.CaseMappingAsync(Ct));
        Assert.Same(first, again);
        Assert.Equal(1, server.MappingReads);

        await Task.Delay(TimeSpan.FromSeconds(3.5), Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CaseMappingAsync(Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Equal(2, server.MappingReads);
    }

    [Fact]
    public async Task A_caller_that_gives_up_leaves_the_read_to_the_others()
    {
        await using var server = new SilentServer(sendHeaders: false);
        using var store = ClickHouseEventStore.Connect($"Host=127.0.0.1;Port={server.Port};Protocol=http;Timeout=600;Compression=false");
        store.CaseMappingTimeout = TimeSpan.FromSeconds(2);

        using var giveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CaseMappingAsync(giveUp.Token));
        var other = await Assert.ThrowsAsync<InvalidOperationException>(() => store.CaseMappingAsync(Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct));

        Assert.Contains("it took longer than 2 s", other.Message, StringComparison.Ordinal);
        Assert.Equal(1, server.MappingReads);
    }

    [Fact]
    public async Task A_mapping_read_again_replaces_the_one_in_use_only_when_it_changed()
    {
        var reads = new MappingReads(CaseMappingTests.Garay());
        using var store = reads.Store();
        var garay = await store.CaseMappingAsync(Ct);
        Assert.Equal(1, reads.Count);

        // Read again in the background: the same mapping (another instance, listed in another order), a failed read and
        // then another mapping, which only then replaces the one in use.
        async Task<CaseMapping> RefreshAsync()
        {
            store.CaseMappingRefreshAfter = TimeSpan.Zero;
            Assert.Same(garay, await store.CaseMappingAsync(Ct));
            await (store.CaseMappingRefresh ?? Task.CompletedTask);
            store.CaseMappingRefreshAfter = TimeSpan.FromHours(1);
            return await store.CaseMappingAsync(Ct);
        }

        reads.Next = CaseMappingTests.Garay(reversed: true);
        Assert.Same(garay, await RefreshAsync());
        reads.Fails = true;
        Assert.Same(garay, await RefreshAsync());
        (reads.Fails, reads.Next) = (false, CaseMapping.FromCodePoints("clickhouse", [], []));
        Assert.Same(reads.Next, await RefreshAsync());
        Assert.Equal(4, reads.Count);
    }

    [Fact]
    public async Task The_mapping_now_is_read_again_unless_just_read_and_fails_when_that_read_fails()
    {
        var reads = new MappingReads(CaseMappingTests.Garay());
        using var store = reads.Store();
        store.CaseMappingRetryAfter = TimeSpan.FromHours(1);

        // Not read yet: read. Just read: as it is.
        var garay = await store.CaseMappingNowAsync(Ct);
        Assert.Same(garay, await store.CaseMappingNowAsync(Ct));
        Assert.Equal(1, reads.Count);

        // Read a while ago: read again, and another mapping replaces it.
        store.CaseMappingRetryAfter = TimeSpan.Zero;
        reads.Next = CaseMapping.FromCodePoints("clickhouse", [], []);
        Assert.Same(reads.Next, await store.CaseMappingNowAsync(Ct));
        Assert.Same(reads.Next, await store.CaseMappingAsync(Ct));
        Assert.Equal(2, reads.Count);

        // A read again that fails fails it (the mapping in use stays for the rest), and does again, without another read,
        // until the retry delay has passed.
        store.CaseMappingRetryAfter = TimeSpan.FromSeconds(5);
        await Task.Delay(TimeSpan.FromSeconds(5.5), Ct);
        reads.Fails = true;
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => store.CaseMappingNowAsync(Ct));
        Assert.Contains("nope", failed.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CaseMappingNowAsync(Ct));
        Assert.Same(reads.Next, await store.CaseMappingAsync(Ct));
        Assert.Equal(3, reads.Count);

        await Task.Delay(TimeSpan.FromSeconds(5.5), Ct);
        reads.Fails = false;
        Assert.Same(reads.Next, await store.CaseMappingNowAsync(Ct));
        Assert.Equal(4, reads.Count);
    }

    // Reads of the mapping, as a store stands in for its server's.
    private sealed class MappingReads(CaseMapping next)
    {
        private int _count;

        public volatile CaseMapping Next = next;

        public volatile bool Fails;

        public int Count => Volatile.Read(ref _count);

        // A store that reads its mapping here (it never reaches its server).
        public ClickHouseEventStore Store()
        {
            var store = ClickHouseEventStore.Connect("Host=127.0.0.1;Port=1;Protocol=http");
            store.ReadCaseMapping = () =>
            {
                Interlocked.Increment(ref _count);
                return Fails ? Task.FromException<CaseMapping>(new InvalidOperationException("nope")) : Task.FromResult(Next);
            };
            return store;
        }
    }

    /// <summary>Accepts connections and reads the requests, but never finishes an answer (or never starts one).</summary>
    private sealed class SilentServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<TcpClient> _clients = [];
        private readonly Task _accepting;
        private int _mappingReads;

        public SilentServer(bool sendHeaders)
        {
            _listener.Start();
            _accepting = AcceptAsync(sendHeaders);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        /// <summary>Requests for the case mapping (the kill and other requests aren't counted).</summary>
        public int MappingReads => Volatile.Read(ref _mappingReads);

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

        private async Task AcceptAsync(bool sendHeaders)
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                lock (_clients)
                {
                    _clients.Add(client);
                }

                _ = AnswerAsync(client, sendHeaders);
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

        private async Task AnswerAsync(TcpClient client, bool sendHeaders)
        {
            try
            {
                var stream = client.GetStream();
                var request = new StringBuilder();
                var buffer = new byte[64 * 1024];

                // The whole request: its headers, then its body (Content-Length bytes, or chunks up to the last one).
                while (!IsComplete(request.ToString()))
                {
                    var read = await stream.ReadAsync(buffer, _stop.Token);
                    if (read == 0)
                    {
                        return;
                    }

                    request.Append(Encoding.Latin1.GetString(buffer, 0, read));
                }

                if (request.ToString().Contains("lowerUTF8", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _mappingReads);
                }

                if (sendHeaders)
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nTransfer-Encoding: chunked\r\n\r\n"), _stop.Token);
                    await stream.FlushAsync(_stop.Token);
                }

                await Task.Delay(Timeout.Infinite, _stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // Stopped.
            }
        }
    }
}
