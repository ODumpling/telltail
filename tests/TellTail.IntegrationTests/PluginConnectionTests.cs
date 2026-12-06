using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TellTail.Plugins;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// <see cref="PluginConnection"/> against a hand-written other side (in-memory pipes): answers it can't read, inbound
/// requests beyond the limit (back-pressure), writes that never finish; and <see cref="PluginInstanceSettings.Shown"/>.
/// </summary>
public sealed class PluginConnectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Error_answers_of_any_shape_fail_the_request_and_never_end_the_connection()
    {
        await using var peer = Peer.Create();
        var errors = new ConcurrentQueue<string>();
        await using var connection = peer.Connect(errors.Enqueue);

        // A string error is a failure with that message (not a success).
        var stringError = connection.RequestAsync("events", (JsonNode?)null, TimeSpan.FromSeconds(10), Ct);
        await peer.AnswerAsync("""{"jsonrpc":"2.0","id":ID,"error":"boom"}""");
        var failed = await Assert.ThrowsAsync<PluginRpcException>(() => stringError);
        Assert.Equal(("boom", PluginErrorCodes.Failed, true), (failed.Message, failed.Code, failed.Retry));

        // Members of the wrong type are ignored, not thrown on.
        var oddError = connection.RequestAsync("events", (JsonNode?)null, TimeSpan.FromSeconds(10), Ct);
        await peer.AnswerAsync("""{"jsonrpc":"2.0","id":ID,"error":{"code":"E42","message":7,"data":{"retry":false}}}""");
        failed = await Assert.ThrowsAsync<PluginRpcException>(() => oddError);
        Assert.Equal(("Failed.", PluginErrorCodes.Failed, false), (failed.Message, failed.Code, failed.Retry));

        var numberError = connection.RequestAsync("events", (JsonNode?)null, TimeSpan.FromSeconds(10), Ct);
        await peer.AnswerAsync("""{"jsonrpc":"2.0","id":ID,"error":42}""");
        Assert.Equal("Failed.", (await Assert.ThrowsAsync<PluginRpcException>(() => numberError)).Message);

        // Still connected: the next request is answered.
        var ok = connection.RequestAsync("events", (JsonNode?)null, TimeSpan.FromSeconds(10), Ct);
        await peer.AnswerAsync("""{"jsonrpc":"2.0","id":ID,"error":null,"result":{"done":true}}""");
        Assert.True((await ok).GetProperty("done").GetBoolean());
        Assert.False(connection.Closed.IsCancellationRequested);
    }

    [Fact]
    public async Task Inbound_requests_beyond_the_limit_wait_and_reading_stops_until_one_is_answered()
    {
        await using var peer = Peer.Create();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        var started = 0;
        var notified = 0;
        var maxRunning = 0;
        await using var connection = peer.Connect(
            _ => { },
            async (_, _, ct) =>
            {
                var now = Interlocked.Increment(ref running);
                Interlocked.Increment(ref started);
                InterlockedMax(ref maxRunning, now);
                await release.Task.WaitAsync(ct);
                Interlocked.Decrement(ref running);
                return null;
            },
            (_, _) => Interlocked.Increment(ref notified),
            maxConcurrentRequests: 2);

        for (var i = 1; i <= 6; i++)
        {
            await peer.WriteAsync($$$"""{"jsonrpc":"2.0","id":{{{i}}},"method":"events","params":{}}""");
        }

        await peer.WriteAsync("""{"jsonrpc":"2.0","method":"log","params":{}}""");
        await WaitUntilAsync(() => Volatile.Read(ref started) == 2);
        await Task.Delay(300, Ct);

        // Two run; the third waits, so the notification after it isn't read yet.
        Assert.Equal((2, 0), (Volatile.Read(ref started), Volatile.Read(ref notified)));

        release.SetResult();
        await WaitUntilAsync(() => Volatile.Read(ref started) == 6 && Volatile.Read(ref notified) == 1);
        Assert.Equal(2, Volatile.Read(ref maxRunning));
        for (var i = 0; i < 6; i++)
        {
            Assert.Contains("\"result\"", await peer.ReadLineAsync(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_message_that_cant_be_handled_is_skipped()
    {
        await using var peer = Peer.Create();
        var errors = new ConcurrentQueue<string>();
        await using var connection = peer.Connect(errors.Enqueue, notification: (_, _) => throw new InvalidOperationException("handler bug"));

        await peer.WriteAsync("""{"jsonrpc":"2.0","method":"log","params":{}}""");
        var request = connection.RequestAsync("events", (JsonNode?)null, TimeSpan.FromSeconds(10), Ct);
        await peer.AnswerAsync("""{"jsonrpc":"2.0","id":ID,"result":{}}""");
        await request;
        Assert.Contains(errors, e => e.Contains("notification failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_write_that_never_finishes_times_out_and_breaks_the_connection()
    {
        // Writes that never complete and ignore cancellation, like a full pipe on Windows.
        var toPeer = new Pipe();
        await using var connection = new PluginConnection(toPeer.Reader.AsStream(), new StuckStream(), 64 * 1024);
        _ = Task.Run(() => connection.RunAsync(CancellationToken.None), Ct);

        var started = DateTime.UtcNow;
        var timeout = await Assert.ThrowsAsync<TimeoutException>(() =>
            connection.RequestAsync("events", new JsonObject { ["events"] = new JsonArray() }, TimeSpan.FromMilliseconds(300), Ct));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        Assert.Contains("isn't reading", timeout.Message, StringComparison.Ordinal);
        Assert.True(connection.IsBroken);
        Assert.True(connection.Closed.IsCancellationRequested);

        // Nothing more is written after part of a message.
        await Assert.ThrowsAsync<PluginConnectionClosedException>(() =>
            connection.RequestAsync("events", (JsonNode?)null, TimeSpan.FromSeconds(1), Ct));
    }

    [Fact]
    public void Shown_settings_are_only_those_the_manifest_declares_and_not_as_secrets()
    {
        var manifest = PluginManifest.TryParse(
            """
            { "id": "p", "protocol": 1, "capabilities": ["output"], "command": "dotnet",
              "settings": [ { "name": "url" }, { "name": "apiKey", "type": "secret" }, { "name": "wasSecret" } ] }
            """u8,
            out var error)!;
        Assert.Null(error);

        // Saved with an older version: "token" was a secret it no longer has, "wasSecret" was a secret and is a string now.
        var saved = $$"""{ "url": "https://example.test", "apiKey": "k-123", "token": "t-456", "wasSecret": "w-789", "{{PluginInstanceSettings.SecretsKey}}": ["apiKey", "token", "wasSecret"] }""";
        var (values, secrets) = PluginInstanceSettings.Shown(manifest, saved);
        Assert.Equal(["url"], values.Select(p => p.Key));
        Assert.Equal(["apiKey"], secrets);

        // Without the manifest: nothing.
        var (none, noSecrets) = PluginInstanceSettings.Shown(null, saved);
        Assert.Empty(none);
        Assert.Empty(noSecrets);

        // Saving records which settings are secrets.
        var errors = new Dictionary<string, string[]>();
        var input = JsonDocument.Parse("""{ "url": "https://example.test", "apiKey": "k" }""").RootElement;
        var result = PluginInstanceSettings.Validate(manifest, input, [], errors)!;
        Assert.Empty(errors);
        Assert.Equal("""["apiKey"]""", result[PluginInstanceSettings.SecretsKey]!.ToJsonString());
        Assert.Equal(["url"], PluginInstanceSettings.Shown(manifest, result.ToJsonString()).Values.Select(p => p.Key));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the condition.");
            await Task.Delay(20, Ct);
        }
    }

    /// <summary>The other side: writes lines to the connection and reads what it sends.</summary>
    private sealed class Peer : IAsyncDisposable
    {
        private readonly Pipe _toConnection = new();
        private readonly Pipe _fromConnection = new();
        private readonly StreamReader _reader;
        private readonly Stream _writer;

        private Peer()
        {
            _reader = new StreamReader(_fromConnection.Reader.AsStream(), Encoding.UTF8);
            _writer = _toConnection.Writer.AsStream();
        }

        public static Peer Create() => new();

        public PluginConnection Connect(
            Action<string> protocolError,
            PluginConnection.RequestHandler? request = null,
            PluginConnection.NotificationHandler? notification = null,
            int maxConcurrentRequests = 0)
        {
            var connection = new PluginConnection(_toConnection.Reader.AsStream(), _fromConnection.Writer.AsStream(), 64 * 1024)
            {
                OnProtocolError = protocolError,
                OnRequest = request,
                OnNotification = notification,
                MaxConcurrentRequests = maxConcurrentRequests,
            };
            _ = Task.Run(() => connection.RunAsync(CancellationToken.None));
            return connection;
        }

        public async Task<string> ReadLineAsync() =>
            await _reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct) ?? throw new EndOfStreamException();

        public async Task WriteAsync(string line)
        {
            await _writer.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), Ct);
            await _writer.FlushAsync(Ct);
        }

        /// <summary>Reads the next request and writes <paramref name="answer"/> with <c>ID</c> replaced by its id.</summary>
        public async Task AnswerAsync(string answer)
        {
            var id = JsonDocument.Parse(await ReadLineAsync()).RootElement.GetProperty("id").GetInt64();
            await WriteAsync(answer.Replace("ID", id.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
        }

        public async ValueTask DisposeAsync()
        {
            await _toConnection.Writer.CompleteAsync();
            await _fromConnection.Reader.CompleteAsync();
        }
    }

    /// <summary>A stream whose writes never complete, cancelled or not.</summary>
    private sealed class StuckStream : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(new TaskCompletionSource().Task);

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
