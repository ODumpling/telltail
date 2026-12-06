using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TellTail.Plugins;

/// <summary>A JSON-RPC error: from the other side, or to send back from a request handler.</summary>
/// <param name="retry">Whether trying again may succeed (sent as <c>error.data.retry</c>).</param>
public sealed class PluginRpcException(int code, string message, bool retry = true) : Exception(message)
{
    public int Code { get; } = code;

    public bool Retry { get; } = retry;
}

/// <summary>The other side closed its stream (or the connection was disposed or broken) before replying.</summary>
public sealed class PluginConnectionClosedException() : Exception("The plugin connection closed.");

/// <summary>
/// Newline-delimited JSON-RPC 2.0 over a pair of streams, used by both sides of <see cref="PluginProtocol"/>: requests
/// with a numeric <c>id</c> and their responses, and notifications. Lines longer than the limit, lines that aren't JSON
/// objects, messages that can't be handled and responses to unknown requests are reported to
/// <see cref="OnProtocolError"/> and skipped; they never end the connection. Incoming requests run concurrently (at most
/// <see cref="MaxConcurrentRequests"/>: beyond it reading waits, so the other side's writes block); notifications are
/// handled in order, on the reading loop.
/// </summary>
/// <remarks>
/// A write that doesn't finish in time (a request's timeout, or <see cref="WriteTimeout"/>) leaves the stream with part of
/// a message in it: the connection is then <see cref="IsBroken">broken</see> and <see cref="Closed"/>, and every later
/// write fails. Only ending the other side (killing the process) gets a stuck pipe write going again.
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
    private SemaphoreSlim? _inbound;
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
    /// Most incoming requests handled at once; while that many are, the next one waits and reading stops (back-pressure
    /// through the stream). 0 (the default): no limit.
    /// </summary>
    public int MaxConcurrentRequests { get; init; }

    /// <summary>Longest a write that isn't part of a request (an answer, a notification) may take before the connection is broken; infinite by default.</summary>
    public TimeSpan WriteTimeout { get; init; } = Timeout.InfiniteTimeSpan;

    /// <summary>Cancelled once reading has ended (the other side closed its stream), the connection broke or was disposed.</summary>
    public CancellationToken Closed => _closed.Token;

    /// <summary>Whether a write didn't finish in time: the stream may hold part of a message, so nothing more can be sent.</summary>
    public bool IsBroken => Volatile.Read(ref _broken) == 1;

    /// <summary>Reads and handles messages until the input ends or <paramref name="cancellationToken"/> fires.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (MaxConcurrentRequests > 0)
        {
            _inbound = new SemaphoreSlim(MaxConcurrentRequests, MaxConcurrentRequests);
        }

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
    /// Sends a request and waits for its result. <paramref name="timeout"/> covers all of it: waiting to write, writing
    /// (a write cut short breaks the connection) and the reply.
    /// </summary>
    /// <exception cref="PluginRpcException">The other side replied with an error.</exception>
    /// <exception cref="TimeoutException">Not sent and answered within <paramref name="timeout"/>.</exception>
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
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout != Timeout.InfiniteTimeSpan)
        {
            deadline.CancelAfter(timeout);
        }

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
                deadline.Token);
            return await reply.Task.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(IsBroken
                ? $"The request wasn't taken within {timeout}: the other side isn't reading."
                : $"No answer within {timeout}.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Sends a notification (no reply); <see cref="WriteTimeout"/> applies.</summary>
    public async Task NotifyAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        using var timeout = WriteDeadline(cancellationToken);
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
            timeout.Token);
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

    private CancellationTokenSource WriteDeadline(CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (WriteTimeout != Timeout.InfiniteTimeSpan)
        {
            source.CancelAfter(WriteTimeout);
        }

        return source;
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
    /// Writes one message (the members of its object) and a newline, then flushes; messages never interleave. Cancelled
    /// while waiting for its turn: nothing was written. Cancelled while writing: the connection breaks.
    /// </summary>
    private async Task WriteAsync(Action<Utf8JsonWriter> writeMembers, CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writeMembers(writer);
            writer.WriteEndObject();
        }

        buffer.Write("\n"u8);
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (IsBroken || (_closed.IsCancellationRequested && Volatile.Read(ref _disposed) == 1))
            {
                throw new PluginConnectionClosedException();
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Not every stream gives up a write in progress when cancelled (a pipe on Windows doesn't): it is waited for
            // with the token, and abandoned (the connection broken) when that fires first.
            var write = WriteAndFlushAsync(buffer.WrittenMemory, cancellationToken);
            try
            {
                await write.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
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

    /// <summary>Starts answering a request once fewer than <see cref="MaxConcurrentRequests"/> are; false when the connection closed meanwhile.</summary>
    private async Task<bool> DispatchAsync(InboundRequest request, CancellationToken cancellationToken)
    {
        var gate = _inbound;
        if (gate is not null)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
            try
            {
                await gate.WaitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (_closed.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await AnswerAsync(request.Id, request.Method, request.Parameters);
            }
            finally
            {
                gate?.Release();
            }
        });
        return true;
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
    /// <c>message</c> and <c>data.retry</c> are read when they have the right type; a string is the message).
    /// </summary>
    private static void Complete(TaskCompletionSource<JsonElement> reply, JsonElement response)
    {
        if (response.TryGetProperty("error", out var error) && error.ValueKind is not JsonValueKind.Null)
        {
            var code = error.TryMember("code", out var c) && c.TryInt32(out var n) ? n : PluginErrorCodes.Failed;
            var message = error.ValueKind == JsonValueKind.String
                ? error.GetString()!
                : error.TryMember("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : "Failed.";
            var retry = !(error.TryMember("data", out var data) && data.TryMember("retry", out var r) && r.ValueKind == JsonValueKind.False);
            reply.TrySetException(new PluginRpcException(code, message.Length == 0 ? "Failed." : message, retry));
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

        try
        {
            using var timeout = WriteDeadline(CancellationToken.None);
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
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    }
                },
                timeout.Token);
        }
        catch (Exception ex) when (ex is PluginConnectionClosedException or OperationCanceledException)
        {
            // Gone, or not reading (then broken): nobody to answer.
        }
    }

    /// <summary>A request from the other side, to answer.</summary>
    private readonly record struct InboundRequest(JsonElement Id, string Method, JsonElement Parameters);
}
