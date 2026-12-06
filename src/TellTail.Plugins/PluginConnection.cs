using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TellTail.Plugins;

/// <summary>A JSON-RPC error: from the other side, or to send back from a request handler.</summary>
/// <param name="retry">Whether trying again may succeed (sent as <c>error.data.retry</c>).</param>
/// <param name="tooLarge">
/// The request was too large to take (sent as <c>error.data.tooLarge</c>): sending less at once may succeed. An output
/// answering it has the forwarding batch split in half, as an HTTP output answering 413 does.
/// </param>
public sealed class PluginRpcException(int code, string message, bool retry = true, bool tooLarge = false) : Exception(message)
{
    public int Code { get; } = code;

    public bool Retry { get; } = retry;

    public bool TooLarge { get; } = tooLarge;
}

/// <summary>The other side closed its stream (or the connection was disposed or broken) before replying.</summary>
public sealed class PluginConnectionClosedException() : Exception("The plugin connection closed.");

/// <summary>
/// Newline-delimited JSON-RPC 2.0 over a pair of streams, used by both sides of <see cref="PluginProtocol"/>: requests
/// with a numeric <c>id</c> and their responses, and notifications. Lines longer than the limit, lines that aren't JSON
/// objects, messages that can't be handled and responses to unknown requests are reported to
/// <see cref="OnProtocolError"/> and skipped; they never end the connection. A request that was too long is answered with
/// an error (<c>data.tooLarge</c>) when its <c>id</c> is in the part of the line that was read, and a response that was
/// too long fails its request. Incoming requests run concurrently: at most <see cref="MaxConcurrentRequests"/>, and as
/// many again wait their turn while reading goes on (so responses to this side's requests still arrive); beyond that
/// reading waits, so the other side's writes block. Notifications are handled in order, on the reading loop.
/// </summary>
/// <remarks>
/// Each write gets its own time from when it starts (a request's timeout, or <see cref="WriteTimeout"/>), however long it
/// waited for the writes before it. A write that doesn't finish in time leaves the stream with part of a message in it:
/// the connection is then <see cref="IsBroken">broken</see> and <see cref="Closed"/>, and every later write fails. Only
/// ending the other side (killing the process) gets a stuck pipe write going again.
/// </remarks>
public sealed class PluginConnection : IAsyncDisposable
{
    /// <summary>Handles an incoming request; returns its result (null: <c>{}</c>) or throws (a <see cref="PluginRpcException"/> sets the code).</summary>
    public delegate Task<JsonNode?> RequestHandler(string method, JsonElement parameters, CancellationToken cancellationToken);

    /// <summary>Handles an incoming notification; must return quickly.</summary>
    public delegate void NotificationHandler(string method, JsonElement parameters);

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly int _maxLineBytes;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly Lock _inboundLock = new();
    private readonly Queue<InboundRequest> _waiting = new();
    private int _running;
    private TaskCompletionSource? _room;
    private long _nextId;
    private int _disposed;
    private int _broken;

    /// <param name="input">Where messages from the other side are read.</param>
    /// <param name="output">Where messages to the other side are written.</param>
    /// <param name="maxLineBytes">Longest line read; longer ones are skipped.</param>
    public PluginConnection(Stream input, Stream output, int maxLineBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLineBytes, 1024);
        _input = input;
        _output = output;
        _maxLineBytes = maxLineBytes;
    }

    public RequestHandler? OnRequest { get; init; }

    public NotificationHandler? OnNotification { get; init; }

    /// <summary>A line that was skipped, and why (never its content).</summary>
    public Action<string>? OnProtocolError { get; init; }

    /// <summary>
    /// Most incoming requests handled at once; while that many are, as many more wait their turn (reading goes on, so
    /// responses and notifications are still handled), and beyond those reading stops until one is answered
    /// (back-pressure through the stream). 0 (the default): no limit.
    /// </summary>
    public int MaxConcurrentRequests { get; init; }

    /// <summary>
    /// Longest a write that isn't part of a request (an answer, a notification) may take, from when it starts, before the
    /// connection is broken; infinite by default.
    /// </summary>
    public TimeSpan WriteTimeout { get; init; } = Timeout.InfiniteTimeSpan;

    /// <summary>Cancelled once reading has ended (the other side closed its stream), the connection broke or was disposed.</summary>
    public CancellationToken Closed => _closed.Token;

    /// <summary>Whether a write didn't finish in time: the stream may hold part of a message, so nothing more can be sent.</summary>
    public bool IsBroken => Volatile.Read(ref _broken) == 1;

    /// <summary>Reads and handles messages until the input ends or <paramref name="cancellationToken"/> fires.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(64 * 1024, _maxLineBytes + 1));
        int start = 0, end = 0;
        var discarding = false;
        try
        {
            while (true)
            {
                var newline = Array.IndexOf(buffer, (byte)'\n', start, end - start);
                if (newline >= 0)
                {
                    var request = discarding ? null : TryHandle(buffer.AsSpan(start, newline - start));
                    discarding = false;
                    start = newline + 1;
                    if (request is { } r && !await DispatchAsync(r, cancellationToken))
                    {
                        return;
                    }

                    continue;
                }

                if (end - start > _maxLineBytes)
                {
                    if (!discarding)
                    {
                        OnProtocolError?.Invoke($"A line longer than {_maxLineBytes} bytes was skipped.");
                        Overlong(buffer.AsSpan(start, end - start));
                    }

                    discarding = true;
                    start = end = 0;
                }

                if (start > 0)
                {
                    Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                    end -= start;
                    start = 0;
                }

                if (end == buffer.Length)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(Math.Min(buffer.Length * 2, _maxLineBytes + 1));
                    Buffer.BlockCopy(buffer, 0, larger, 0, end);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }

                var read = await _input.ReadAsync(buffer.AsMemory(end, Math.Min(buffer.Length, _maxLineBytes + 1) - end), cancellationToken);
                if (read == 0)
                {
                    if (!discarding && end > start && TryHandle(buffer.AsSpan(start, end - start)) is { } last)
                    {
                        await DispatchAsync(last, cancellationToken);
                    }

                    return;
                }

                end += read;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The other side went away.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            Close();
        }
    }

    /// <summary>
    /// Sends a request and waits for its result. <paramref name="timeout"/> limits waiting for the writes before it (then
    /// it fails unsent and the connection is fine), and, from when its own write starts, writing it (a write cut short
    /// breaks the connection) and waiting for the reply.
    /// </summary>
    /// <exception cref="PluginRpcException">The other side replied with an error.</exception>
    /// <exception cref="TimeoutException">Not sent, taken or answered within <paramref name="timeout"/>.</exception>
    /// <exception cref="PluginConnectionClosedException">The connection closed first.</exception>
    public Task<JsonElement> RequestAsync(string method, JsonNode? parameters, TimeSpan timeout, CancellationToken cancellationToken) =>
        RequestAsync(method, parameters is null ? null : writer => parameters.WriteTo(writer), timeout, cancellationToken);

    /// <inheritdoc cref="RequestAsync(string, JsonNode?, TimeSpan, CancellationToken)"/>
    /// <param name="writeParameters">Writes the <c>params</c> value (an object); null sends none.</param>
    public async Task<JsonElement> RequestAsync(
        string method, Action<Utf8JsonWriter>? writeParameters, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = reply;
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout != Timeout.InfiniteTimeSpan)
        {
            turn.CancelAfter(timeout);
        }

        // Started when this request's write starts: covers writing it and the reply.
        using var budget = new CancellationTokenSource();
        try
        {
            if (_closed.IsCancellationRequested)
            {
                throw new PluginConnectionClosedException();
            }

            await WriteAsync(
                writer =>
                {
                    writer.WriteString("jsonrpc", "2.0");
                    writer.WriteNumber("id", id);
                    writer.WriteString("method", method);
                    if (writeParameters is not null)
                    {
                        writer.WritePropertyName("params");
                        writeParameters(writer);
                    }
                },
                turn.Token,
                budget,
                timeout);
            using var answer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
            return await reply.Task.WaitAsync(answer.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(IsBroken
                ? $"The request wasn't taken within {timeout}: the other side isn't reading."
                : budget.IsCancellationRequested
                    ? $"No answer within {timeout}."
                    : $"Not sent within {timeout}: the messages before it weren't taken.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Sends a notification (no reply); <see cref="WriteTimeout"/> applies from when its write starts.</summary>
    public async Task NotifyAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        using var budget = new CancellationTokenSource();
        await WriteAsync(
            writer =>
            {
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteString("method", method);
                if (parameters is not null)
                {
                    writer.WritePropertyName("params");
                    parameters.WriteTo(writer);
                }
            },
            cancellationToken,
            budget,
            WriteTimeout);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        Close();

        // Lets a write in progress finish; a stuck one (the other side isn't reading) is left behind.
        if (await _writeLock.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            _writeLock.Release();
        }
    }

    private void Close()
    {
        try
        {
            _closed.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        foreach (var (id, reply) in _pending)
        {
            if (_pending.TryRemove(id, out _))
            {
                reply.TrySetException(new PluginConnectionClosedException());
            }
        }
    }

    /// <summary>
    /// Writes one message (the members of its object) and a newline, then flushes; messages never interleave. Waits for its
    /// turn until <paramref name="turn"/> fires (then nothing was written); once it is its turn, starts
    /// <paramref name="budget"/> (<paramref name="time"/>), and when that fires before the write is done the connection
    /// breaks.
    /// </summary>
    private async Task WriteAsync(Action<Utf8JsonWriter> writeMembers, CancellationToken turn, CancellationTokenSource budget, TimeSpan time)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writeMembers(writer);
            writer.WriteEndObject();
        }

        buffer.Write("\n"u8);
        await _writeLock.WaitAsync(turn);
        try
        {
            if (IsBroken || (_closed.IsCancellationRequested && Volatile.Read(ref _disposed) == 1))
            {
                throw new PluginConnectionClosedException();
            }

            turn.ThrowIfCancellationRequested();
            if (time != Timeout.InfiniteTimeSpan)
            {
                budget.CancelAfter(time);
            }

            // Not every stream gives up a write in progress when cancelled (a pipe on Windows doesn't): it is waited for
            // with the budget, and abandoned (the connection broken) when that fires first. Nothing else cuts it short:
            // part of a message on the stream breaks the connection for every request.
            var write = WriteAndFlushAsync(buffer.WrittenMemory, budget.Token);
            try
            {
                await write.WaitAsync(budget.Token);
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                _ = write.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                Interlocked.Exchange(ref _broken, 1);
                Close();
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            Close();
            throw new PluginConnectionClosedException();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task WriteAndFlushAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        await _output.WriteAsync(bytes, cancellationToken);
        await _output.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// Starts answering a request, or queues it while <see cref="MaxConcurrentRequests"/> are being answered; waits while as
    /// many are queued too. False when the connection closed meanwhile.
    /// </summary>
    private async Task<bool> DispatchAsync(InboundRequest request, CancellationToken cancellationToken)
    {
        if (MaxConcurrentRequests <= 0)
        {
            Start(request);
            return true;
        }

        while (true)
        {
            Task room;
            lock (_inboundLock)
            {
                if (_running < MaxConcurrentRequests)
                {
                    _running++;
                    break;
                }

                if (_waiting.Count < MaxConcurrentRequests)
                {
                    _waiting.Enqueue(request);
                    return true;
                }

                _room ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                room = _room.Task;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
            try
            {
                await room.WaitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (_closed.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        Start(request);
        return true;
    }

    /// <summary>Answers <paramref name="request"/>, then (with a limit) the requests queued meanwhile, in order.</summary>
    private void Start(InboundRequest request) => _ = Task.Run(async () =>
    {
        var next = request;
        while (true)
        {
            await AnswerAsync(next.Id, next.Method, next.Parameters);
            if (MaxConcurrentRequests <= 0)
            {
                return;
            }

            lock (_inboundLock)
            {
                var more = _waiting.TryDequeue(out next);
                if (!more)
                {
                    _running--;
                }

                _room?.TrySetResult();
                _room = null;
                if (!more)
                {
                    return;
                }
            }
        }
    });

    /// <summary>
    /// A line too long to read: the part read (<paramref name="prefix"/>) is scanned for the top-level <c>id</c>, so a
    /// request is answered with an error (<c>data.retry</c> false, <c>data.tooLarge</c> true) instead of never, and a
    /// response fails its request at once.
    /// </summary>
    private void Overlong(ReadOnlySpan<byte> prefix)
    {
        long? number = null;
        JsonElement? id = null;
        bool request = false, response = false;
        try
        {
            var reader = new Utf8JsonReader(prefix, isFinalBlock: false, new JsonReaderState(new JsonReaderOptions { MaxDepth = 512 }));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return;
            }

            while ((id is null || !(request || response)) && reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                {
                    continue;
                }

                if (reader.ValueTextEquals("method"u8))
                {
                    request = true;
                }
                else if (reader.ValueTextEquals("result"u8) || reader.ValueTextEquals("error"u8))
                {
                    response = true;
                }
                else if (reader.ValueTextEquals("id"u8) && reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var n))
                    {
                        number = n;
                        id = Element(writer => writer.WriteNumberValue(n));
                    }
                    else if (reader.TokenType == JsonTokenType.String)
                    {
                        var text = reader.GetString();
                        id = Element(writer => writer.WriteStringValue(text));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Not JSON as far as it goes: nothing to answer.
        }

        if (id is not { } requestId)
        {
            return;
        }

        var limit = _maxLineBytes.ToString(CultureInfo.InvariantCulture);
        if (request && !response)
        {
            var failure = new PluginRpcException(
                PluginErrorCodes.InvalidRequest, $"The message is longer than {limit} bytes, the most read here; send less at once.", retry: false, tooLarge: true);
            _ = Task.Run(() => WriteResponseAsync(requestId, null, failure));
        }
        else if (response && number is { } responseId && _pending.TryRemove(responseId, out var reply))
        {
            reply.TrySetException(new PluginRpcException(PluginErrorCodes.Failed, $"The answer is longer than {limit} bytes, the most read here."));
        }

        static JsonElement Element(Action<Utf8JsonWriter> write)
        {
            var bytes = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(bytes))
            {
                write(writer);
            }

            using var document = JsonDocument.Parse(bytes.WrittenMemory);
            return document.RootElement.Clone();
        }
    }

    /// <summary><see cref="Handle"/>, but a message that can't be handled is reported and skipped.</summary>
    private InboundRequest? TryHandle(ReadOnlySpan<byte> line)
    {
        try
        {
            return Handle(line);
        }
        catch (Exception ex)
        {
            OnProtocolError?.Invoke($"A message that couldn't be handled was skipped ({ex.GetType().Name}).");
            return null;
        }
    }

    /// <summary>Handles a response or notification; returns a request, to be answered.</summary>
    private InboundRequest? Handle(ReadOnlySpan<byte> line)
    {
        if (line.Length > 0 && line[^1] == (byte)'\r')
        {
            line = line[..^1];
        }

        if (line.Trim(" \t"u8).IsEmpty)
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line.ToArray(), new JsonDocumentOptions { MaxDepth = 512 });
        }
        catch (JsonException)
        {
            OnProtocolError?.Invoke("A line that isn't JSON was skipped.");
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                OnProtocolError?.Invoke("A line that isn't a JSON object was skipped.");
                return null;
            }

            var hasId = root.TryGetProperty("id", out var id) && id.ValueKind is JsonValueKind.Number or JsonValueKind.String;
            if (root.TryGetProperty("method", out var methodElement))
            {
                if (methodElement.ValueKind != JsonValueKind.String || methodElement.GetString() is not { Length: > 0 } method)
                {
                    OnProtocolError?.Invoke("A message with an invalid method was skipped.");
                    return null;
                }

                var parameters = root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object ? p.Clone() : EmptyObject;
                if (hasId)
                {
                    return new InboundRequest(id.Clone(), method, parameters);
                }

                try
                {
                    OnNotification?.Invoke(method, parameters);
                }
                catch (Exception ex)
                {
                    OnProtocolError?.Invoke($"Handling a {method} notification failed: {ex.Message}");
                }

                return null;
            }

            if (!hasId || !id.TryInt64(out var responseId))
            {
                OnProtocolError?.Invoke("A message that is neither a request, a notification nor a response was skipped.");
                return null;
            }

            if (!_pending.TryRemove(responseId, out var reply))
            {
                OnProtocolError?.Invoke("A response to an unknown (or timed out) request was skipped.");
                return null;
            }

            try
            {
                Complete(reply, root);
            }
            catch (Exception)
            {
                // Never left waiting: the request fails (and may be retried).
                reply.TrySetException(new PluginRpcException(PluginErrorCodes.Failed, "The answer couldn't be read."));
                throw;
            }

            return null;
        }
    }

    /// <summary>
    /// Completes a request with its response: any <c>error</c> other than null fails it (an object's <c>code</c>,
    /// <c>message</c>, <c>data.retry</c> and <c>data.tooLarge</c> are read when they have the right type; a string is the
    /// message).
    /// </summary>
    private static void Complete(TaskCompletionSource<JsonElement> reply, JsonElement response)
    {
        if (response.TryGetProperty("error", out var error) && error.ValueKind is not JsonValueKind.Null)
        {
            var code = error.TryMember("code", out var c) && c.TryInt32(out var n) ? n : PluginErrorCodes.Failed;
            var message = error.ValueKind == JsonValueKind.String
                ? error.GetString()!
                : error.TryMember("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : "Failed.";
            var hasData = error.TryMember("data", out var data);
            var retry = !(hasData && data.TryMember("retry", out var r) && r.ValueKind == JsonValueKind.False);
            var tooLarge = hasData && data.TryMember("tooLarge", out var t) && t.ValueKind == JsonValueKind.True;
            reply.TrySetException(new PluginRpcException(code, message.Length == 0 ? "Failed." : message, retry, tooLarge));
            return;
        }

        reply.TrySetResult(response.TryGetProperty("result", out var result) ? result.Clone() : EmptyObject);
    }

    private async Task AnswerAsync(JsonElement id, string method, JsonElement parameters)
    {
        JsonNode? result = null;
        PluginRpcException? failure = null;
        if (OnRequest is not { } handler)
        {
            failure = new PluginRpcException(PluginErrorCodes.MethodNotFound, $"Unknown method {method}.", retry: false);
        }
        else
        {
            try
            {
                result = await handler(method, parameters, _closed.Token);
            }
            catch (PluginRpcException ex)
            {
                failure = ex;
            }
            catch (Exception ex)
            {
                failure = new PluginRpcException(PluginErrorCodes.Failed, ex.Message);
            }
        }

        await WriteResponseAsync(id, result, failure);
    }

    /// <summary>Writes a response: <paramref name="failure"/> as its error, else <paramref name="result"/> (null: <c>{}</c>).</summary>
    private async Task WriteResponseAsync(JsonElement id, JsonNode? result, PluginRpcException? failure)
    {
        try
        {
            using var budget = new CancellationTokenSource();
            await WriteAsync(
                writer =>
                {
                    writer.WriteString("jsonrpc", "2.0");
                    writer.WritePropertyName("id");
                    id.WriteTo(writer);
                    if (failure is null)
                    {
                        writer.WritePropertyName("result");
                        if (result is null)
                        {
                            writer.WriteStartObject();
                            writer.WriteEndObject();
                        }
                        else
                        {
                            result.WriteTo(writer);
                        }
                    }
                    else
                    {
                        writer.WriteStartObject("error");
                        writer.WriteNumber("code", failure.Code);
                        writer.WriteString("message", failure.Message);
                        writer.WriteStartObject("data");
                        writer.WriteBoolean("retry", failure.Retry);
                        if (failure.TooLarge)
                        {
                            writer.WriteBoolean("tooLarge", true);
                        }

                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    }
                },
                CancellationToken.None,
                budget,
                WriteTimeout);
        }
        catch (Exception ex) when (ex is PluginConnectionClosedException or OperationCanceledException)
        {
            // Gone, or not reading (then broken): nobody to answer.
        }
    }

    /// <summary>A request from the other side, to answer.</summary>
    private readonly record struct InboundRequest(JsonElement Id, string Method, JsonElement Parameters);
}
