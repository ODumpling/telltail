using System.Buffers;
using System.Net;
using System.Net.Security;
using ClickHouse.Driver.ADO;

namespace TellTail.Storage.ClickHouse;

/// <summary>
/// The store's HTTP client, set up as the driver sets up its own (no automatic decompression, idle connections closed
/// after 5 s, the connection string's <c>Timeout</c> and certificate setting), except that the response body of a read
/// is read with the read's cancellation token (<see cref="ReadBodiesWith"/>).
/// </summary>
/// <remarks>
/// The driver reads a response body with blocking reads, which no token reaches: the column header before it hands back
/// the reader, then each row (its <c>ReadAsync</c> calls <c>Read</c>). A body that stalls after the headers (at a proxy,
/// say) would hold the reading thread and the connection until the connection closes, long after the read's deadline
/// and the kill of its query. Here each of those reads waits for an asynchronous read that the token cancels, and the
/// HTTP handler closes the connection when it does, so the read fails at once, on its own thread. The driver's reader
/// (whose pooled buffer another thread mustn't release) is still disposed there, after the read has ended.
/// <para>
/// The cost: a blocking read whose data hasn't arrived yet now blocks its thread on a task that another pool thread
/// completes, where the driver's own read blocked on the socket. The driver reads in 64 KiB chunks, so this is once per
/// chunk at most, and the pool adds threads for blocked waits; many large reads at once can still add latency while it
/// does. Disposing the response from another thread instead isn't safe while a read is draining it.
/// </para>
/// </remarks>
internal static class ClickHouseHttp
{
    private static readonly AsyncLocal<CancellationToken> ReadToken = new();

    /// <summary>
    /// An <see cref="HttpClient"/> for <paramref name="settings"/>; the caller disposes it after the driver's client.
    /// <paramref name="sending"/> (tests) sees each request before it is sent.
    /// </summary>
    public static HttpClient CreateClient(ClickHouseClientSettings settings, Action<HttpRequestMessage>? sending = null)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(5),
        };
        if (settings.SkipServerCertificateValidation)
        {
            handler.SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = static (_, _, _, _) => true };
        }

        return new HttpClient(new BodyCancellation(handler, sending), disposeHandler: true) { Timeout = settings.Timeout };
    }

    /// <summary>
    /// Has the responses to requests sent from the calling async flow (its callees, until the calling async method
    /// returns) read their bodies with <paramref name="cancellationToken"/>. Only clients from <see cref="CreateClient"/>
    /// honor it.
    /// </summary>
    public static void ReadBodiesWith(CancellationToken cancellationToken) => ReadToken.Value = cancellationToken;

    private sealed class BodyCancellation(HttpMessageHandler inner, Action<HttpRequestMessage>? sending) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sending?.Invoke(request);
            var token = ReadToken.Value;
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (token.CanBeCanceled)
            {
                response.Content = new BodyContent(response.Content, token);
            }

            return response;
        }
    }

    /// <summary>A response's content, read through a <see cref="BodyStream"/>; its headers are the original's.</summary>
    private sealed class BodyContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly CancellationToken _token;

        public BodyContent(HttpContent inner, CancellationToken token)
        {
            _inner = inner;
            _token = token;
            foreach (var header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            new BodyStream(await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), _token);

        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);

        protected override Stream CreateContentReadStream(CancellationToken cancellationToken) =>
            new BodyStream(_inner.ReadAsStream(cancellationToken), _token);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var body = new BodyStream(await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), _token);
            await body.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// A response body whose reads, blocking ones too, end when <c>token</c> cancels: each waits for an asynchronous
    /// read of the body with the token, and cancelling that read closes the connection.
    /// </summary>
    private sealed class BodyStream(Stream inner, CancellationToken token) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            var read = inner.ReadAsync(buffer.AsMemory(offset, count), token);
            return read.IsCompleted ? read.GetAwaiter().GetResult() : read.AsTask().GetAwaiter().GetResult();
        }

        public override int Read(Span<byte> buffer)
        {
            var rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
            try
            {
                var read = Read(rented, 0, buffer.Length);
                rented.AsSpan(0, read).CopyTo(buffer);
                return read;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!cancellationToken.CanBeCanceled)
            {
                return await inner.ReadAsync(buffer, token).ConfigureAwait(false);
            }

            using var both = CancellationTokenSource.CreateLinkedTokenSource(token, cancellationToken);
            return await inner.ReadAsync(buffer, both.Token).ConfigureAwait(false);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
