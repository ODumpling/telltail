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

/// <summary>The other side closed its stream (or the connection was disposed) before replying.</summary>
public sealed class PluginConnectionClosedException() : Exception("The plugin connection closed.");

/// <summary>
/// Newline-delimited JSON-RPC 2.0 over a pair of streams, used by both sides of <see cref="PluginProtocol"/>: requests
/// with a numeric <c>id</c> and their responses, and notifications. Lines longer than the limit, lines that aren't JSON
/// objects and responses to unknown requests are reported to <see cref="OnProtocolError"/> and skipped; they never end
/// the connection. Incoming requests run concurrently; notifications are handled in order, on the reading loop.
/// </summary>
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
    private long _nextId;
    private int _disposed;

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

    /// <summary>Cancelled once reading has ended (the other side closed its stream) or the connection was disposed.</summary>
    public CancellationToken Closed => _closed.Token;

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
                    if (!discarding)
                    {
                        Handle(buffer.AsSpan(start, newline - start));
                    }

                    discarding = false;
                    start = newline + 1;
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
                    if (!discarding && end > start)
                    {
                        Handle(buffer.AsSpan(start, end - start));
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

    /// <summary>Sends a request and waits for its result.</summary>
    /// <exception cref="PluginRpcException">The other side replied with an error.</exception>
    /// <exception cref="TimeoutException">No reply within <paramref name="timeout"/>.</exception>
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
                cancellationToken);
            return await reply.Task.WaitAsync(timeout, cancellationToken);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Sends a notification (no reply).</summary>
    public Task NotifyAsync(string method, JsonNode? parameters, CancellationToken cancellationToken) =>
        WriteAsync(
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
            cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        Close();
        await _writeLock.WaitAsync();
        _writeLock.Release();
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

    /// <summary>Writes one message (the members of its object) and a newline, then flushes; messages never interleave.</summary>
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
            if (_closed.IsCancellationRequested && Volatile.Read(ref _disposed) == 1)
            {
                throw new PluginConnectionClosedException();
            }

            await _output.WriteAsync(buffer.WrittenMemory, cancellationToken);
            await _output.FlushAsync(cancellationToken);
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

    private void Handle(ReadOnlySpan<byte> line)
    {
        if (line.Length > 0 && line[^1] == (byte)'\r')
        {
            line = line[..^1];
        }

        if (line.Trim(" \t"u8).IsEmpty)
        {
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line.ToArray(), new JsonDocumentOptions { MaxDepth = 512 });
        }
        catch (JsonException)
        {
            OnProtocolError?.Invoke("A line that isn't JSON was skipped.");
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                OnProtocolError?.Invoke("A line that isn't a JSON object was skipped.");
                return;
            }

            var hasId = root.TryGetProperty("id", out var id) && id.ValueKind is JsonValueKind.Number or JsonValueKind.String;
            if (root.TryGetProperty("method", out var methodElement))
            {
                if (methodElement.ValueKind != JsonValueKind.String || methodElement.GetString() is not { Length: > 0 } method)
                {
                    OnProtocolError?.Invoke("A message with an invalid method was skipped.");
                    return;
                }

                var parameters = root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object ? p.Clone() : EmptyObject;
                if (hasId)
                {
                    var requestId = id.Clone();
                    _ = Task.Run(() => AnswerAsync(requestId, method, parameters));
                }
                else
                {
                    try
                    {
                        OnNotification?.Invoke(method, parameters);
                    }
                    catch (Exception ex)
                    {
                        OnProtocolError?.Invoke($"Handling a {method} notification failed: {ex.Message}");
                    }
                }

                return;
            }

            if (!hasId || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var responseId))
            {
                OnProtocolError?.Invoke("A message that is neither a request, a notification nor a response was skipped.");
                return;
            }

            if (!_pending.TryRemove(responseId, out var reply))
            {
                OnProtocolError?.Invoke("A response to an unknown (or timed out) request was skipped.");
                return;
            }

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out var n) ? n : PluginErrorCodes.Failed;
                var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : "Failed.";
                var retry = !(error.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("retry", out var r) && r.ValueKind == JsonValueKind.False);
                reply.TrySetException(new PluginRpcException(code, message, retry));
            }
            else
            {
                reply.TrySetResult(root.TryGetProperty("result", out var result) ? result.Clone() : EmptyObject);
            }
        }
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
                CancellationToken.None);
        }
        catch (PluginConnectionClosedException)
        {
        }
    }
}
