using System.Globalization;

namespace TellTail.Server;

/// <summary>
/// One of the ingest rate limits (<see cref="IngestOptions.MaxRecordsPerSecond"/>, <see cref="IngestOptions.MaxBytesPerSecond"/>):
/// a token bucket that holds at most one second's allowance and may go negative. A request is let in while the balance
/// is positive and then takes its whole size from it, so a request larger than a second's allowance is never starved;
/// the ones after it wait until the balance is positive again (<see cref="RetryAfter"/>). Each node, and each tenant (its
/// own container), has its own.
/// </summary>
public sealed class IngestRateLimit
{
    /// <summary>The title of the 429 a request past either limit gets.</summary>
    public const string Title = "Ingest rate limit reached";

    /// <summary>The longest <c>Retry-After</c> sent, however far the balance is below zero.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private double _balance;
    private long _at;

    public IngestRateLimit(long perSecond, TimeProvider time)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(perSecond);
        PerSecond = perSecond;
        _time = time;
        _balance = perSecond;
        _at = time.GetTimestamp();
    }

    /// <summary>The allowance: what the balance gains each second, and the most it holds.</summary>
    public long PerSecond { get; }

    /// <summary>Whether a request may come in now: the balance is above zero.</summary>
    public bool TryAdmit()
    {
        lock (_lock)
        {
            Refill();
            return _balance > 0;
        }
    }

    /// <summary>
    /// <see cref="TryAdmit"/> and <see cref="Debit"/> at once: requests that arrive together don't all see the same
    /// positive balance and all get in.
    /// </summary>
    public bool TryTake(long amount)
    {
        lock (_lock)
        {
            Refill();
            if (_balance <= 0)
            {
                return false;
            }

            _balance -= Math.Max(0, amount);
            return true;
        }
    }

    /// <summary>Gives back what <see cref="TryTake"/> took for a request that then wasn't taken after all.</summary>
    public void Refund(long amount)
    {
        lock (_lock)
        {
            Refill();
            _balance = Math.Min(PerSecond, _balance + Math.Max(0, amount));
        }
    }

    /// <summary>Takes <paramref name="amount"/> from the balance, which may go below zero.</summary>
    public void Debit(long amount)
    {
        if (amount <= 0)
        {
            return;
        }

        lock (_lock)
        {
            Refill();
            _balance -= amount;
        }
    }

    /// <summary>
    /// When to try again: the first whole second at which the balance is back above zero (a request is let in only then,
    /// not at zero), 1 to 60.
    /// </summary>
    public TimeSpan RetryAfter()
    {
        lock (_lock)
        {
            Refill();
            var seconds = Math.Floor(Math.Max(0, -_balance) / PerSecond) + 1;
            return TimeSpan.FromSeconds(Math.Clamp(seconds, 1, MaxRetryAfter.TotalSeconds));
        }
    }



    private void Refill()
    {
        var now = _time.GetTimestamp();
        var elapsed = _time.GetElapsedTime(_at, now).TotalSeconds;
        _at = now;
        if (elapsed > 0)
        {
            _balance = Math.Min(PerSecond, _balance + (elapsed * PerSecond));
        }
    }
}

/// <summary>
/// <see cref="IngestOptions.MaxBytesPerSecond"/> on the HTTP and gRPC ingest endpoints: a request is refused before its
/// body is read while the allowance is used up, and what is read of its body (as sent: compressed, and for gRPC with its
/// framing) is taken from the allowance as it is read, so before the response is sent. While the
/// <see cref="IngestOptions.MaxRecordsPerSecond"/> allowance is used up, a request is refused here too, before it is read
/// and parsed (a client that ignores <c>Retry-After</c> costs no parsing); records are still counted, and checked again,
/// as the queue takes them (<see cref="EnqueueResult.Throttled"/>).
/// </summary>
internal static class IngestRateLimits
{
    /// <summary>After authorization (only accepted keys use the allowance, and the endpoint is known) and before the endpoint reads the body.</summary>
    public static WebApplication UseIngestRateLimits(this WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            var queue = http.RequestServices.GetRequiredService<IngestQueue>();
            if ((queue.Bytes is null && queue.Records is null) || !ApiKeyAuthentication.IsIngestEndpoint(http))
            {
                await next(http);
                return;
            }

            if (queue.Records is { } records && !records.TryAdmit())
            {
                http.RequestServices.GetRequiredService<IngestMetrics>().Throttled("records");
                await RefuseAsync(http, queue);
                return;
            }

            if (queue.Bytes is not { } bytes)
            {
                await next(http);
                return;
            }

            if (!bytes.TryAdmit())
            {
                http.RequestServices.GetRequiredService<IngestMetrics>().Throttled("bytes");
                await RefuseAsync(http, queue);
                return;
            }

            var body = http.Request.Body;
            http.Request.Body = new CountingStream(body, bytes);
            try
            {
                await next(http);
            }
            finally
            {
                http.Request.Body = body;
            }
        });
        return app;
    }

    // In the form each kind of client reads: gRPC's status (UNAVAILABLE, as for a full queue: exporters retry it), an OTLP
    // Status body, or problem details.
    private static Task RefuseAsync(HttpContext http, IngestQueue queue)
    {
        var response = http.Response;
        response.Headers.RetryAfter = queue.RateRetryAfterHeader();
        if (http.Request.ContentType is { } type && type.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase))
        {
            // Trailers-only: the status in the headers, and no message.
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "application/grpc";
            response.Headers["grpc-status"] = ((int)Grpc.Core.StatusCode.Unavailable).ToString(CultureInfo.InvariantCulture);
            response.Headers["grpc-message"] = IngestRateLimit.Title;
            return Task.CompletedTask;
        }

        if (OtlpEndpoints.IsOtlpPath(http.Request.Path))
        {
            return OtlpEndpoints.Error(http.Request.ContentType, StatusCodes.Status429TooManyRequests, IngestRateLimit.Title).ExecuteAsync(http);
        }

        return TypedResults.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: IngestRateLimit.Title).ExecuteAsync(http);
    }

    /// <summary>Reads <paramref name="inner"/>, taking what it reads from <paramref name="bytes"/>.</summary>
    private sealed class CountingStream(Stream inner, IngestRateLimit bytes) : Stream
    {
        private long _read;

        public long BytesRead => Interlocked.Read(ref _read);

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer, cancellationToken));

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Count(await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Count(int read)
        {
            Interlocked.Add(ref _read, read);
            bytes.Debit(read);
            return read;
        }
    }
}
