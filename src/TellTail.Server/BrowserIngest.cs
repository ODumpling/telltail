using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Threading.RateLimiting;
using Grpc.AspNetCore.Server;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using TellTail.Data.ApiKeys;

namespace TellTail.Server;

/// <summary>
/// Ingest from web pages with public API keys (<see cref="ApiKey.IsPublic"/>): CORS for the HTTP ingest endpoints, and
/// the checks that bind a public key to its pages.
/// </summary>
/// <remarks>
/// <para>
/// A preflight (<c>OPTIONS</c> with <c>Origin</c> and <c>Access-Control-Request-Method</c>) carries no key, so it is
/// answered for an origin any active public key allows (<see cref="PublicKeyOrigins"/>, cached briefly): <c>204</c>
/// allowing <c>POST</c> and the headers ingest clients send, else <c>403</c> without CORS headers. The real check is on
/// the request itself.
/// </para>
/// <para>
/// A request with a public key (<see cref="UsePublicApiKeys"/>) must come from one of the key's origins over HTTP: no
/// <c>Origin</c> header (curl, a server), another origin, or gRPC is <c>403</c>, and so is a read (the other endpoints
/// that take keys), even with sign-in off.
/// Then it gets <c>Access-Control-Allow-Origin</c> (never <c>Allow-Credentials</c>), is rate limited per key and per
/// client (<c>429</c> + <c>Retry-After</c>) and its body is capped (<c>413</c>). Other keys, and requests without one,
/// never get CORS headers.
/// </para>
/// </remarks>
public static class BrowserIngest
{
    /// <summary>The request headers a preflight allows: what OTLP/HTTP, CLEF and JSON clients send.</summary>
    public const string AllowedHeaders = "Authorization, Content-Type, Content-Encoding, " + ApiKeyAuthentication.CompatHeader;

    public static IHostApplicationBuilder AddBrowserIngest(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<BrowserIngestOptions>()
            .BindConfiguration(BrowserIngestOptions.SectionName)
            .Validate(
                o => o.RequestsPerMinute is >= 1 and <= BrowserIngestOptions.MaxRequestsPerMinute
                    && o.ClientRequestsPerMinute is >= 1 and <= BrowserIngestOptions.MaxRequestsPerMinute
                    && o.MaxBodyBytes >= 1024
                    && o.PreflightMaxAge >= TimeSpan.Zero && o.PreflightMaxAge <= TimeSpan.FromDays(1),
                $"Ingest:Browser: RequestsPerMinute and ClientRequestsPerMinute must be 1 to {BrowserIngestOptions.MaxRequestsPerMinute}, MaxBodyBytes at least 1024, PreflightMaxAge 0 to 1 day.")
            .ValidateOnStart();
        builder.Services.AddSingleton<PublicKeyOrigins>();
        builder.Services.AddSingleton<PublicKeyLimits>();
        return builder;
    }

    /// <summary>Answers CORS preflights for the HTTP ingest endpoints. Before authentication: a preflight has no key.</summary>
    public static WebApplication UseBrowserIngestPreflight(this WebApplication app)
    {
        var paths = new Lazy<FrozenSet<string>>(() => IngestPaths(app.Services.GetRequiredService<EndpointDataSource>()));
        app.Use(async (http, next) =>
        {
            var request = http.Request;
            if (!HttpMethods.IsOptions(request.Method)
                || !request.Headers.ContainsKey(HeaderNames.Origin)
                || !request.Headers.ContainsKey(HeaderNames.AccessControlRequestMethod)
                || !paths.Value.Contains(TrimSlash(request.Path.Value)))
            {
                await next(http);
                return;
            }

            var origin = request.Headers.Origin.ToString();
            var response = http.Response;
            response.Headers.Vary = "Origin, Access-Control-Request-Method, Access-Control-Request-Headers";
            response.Headers.CacheControl = "no-store";
            var origins = http.RequestServices.GetRequiredService<PublicKeyOrigins>();
            if (!HttpMethods.IsPost(request.Headers.AccessControlRequestMethod.ToString())
                || !await origins.AnyAllowsAsync(origin, http.RequestAborted))
            {
                response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var options = http.RequestServices.GetRequiredService<IOptionsMonitor<BrowserIngestOptions>>().CurrentValue;
            response.StatusCode = StatusCodes.Status204NoContent;
            response.Headers.AccessControlAllowOrigin = origin;
            response.Headers.AccessControlAllowMethods = HttpMethods.Post;
            response.Headers.AccessControlAllowHeaders = AllowedHeaders;
            response.Headers.AccessControlMaxAge = ((long)options.PreflightMaxAge.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        });
        return app;
    }

    /// <summary>
    /// Binds public keys to their pages (see <see cref="BrowserIngest"/>). After authorization, which resolved the
    /// request's key, and before the endpoint reads the body.
    /// </summary>
    public static WebApplication UsePublicApiKeys(this WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            if (http.GetApiKey() is { IsPublic: true } key && Check(http, key) is { } refusal)
            {
                await refusal.ExecuteAsync(http);
                return;
            }

            await next(http);
        });
        return app;
    }

    private static IResult? Check(HttpContext http, ApiKey key)
    {
        var endpoint = http.GetEndpoint();
        if (!ApiKeyAuthentication.IsIngestEndpoint(http))
        {
            return Refuse(StatusCodes.Status403Forbidden, "A public key only sends events.", "Public (browser) keys can't read or manage anything.");
        }

        if (endpoint?.Metadata.GetMetadata<RefusesPublicKeys>() is not null)
        {
            return Refuse(StatusCodes.Status403Forbidden, "A public key only sends logs and traces.", "Use a secret key for this endpoint.");
        }

        if (endpoint?.Metadata.GetMetadata<GrpcMethodMetadata>() is not null)
        {
            return Refuse(StatusCodes.Status403Forbidden, "A public key only sends events over HTTP.", "Use OTLP/HTTP (/v1/logs, /v1/traces) from the browser.");
        }

        var origin = http.Request.Headers.Origin.ToString();
        if (origin.Length == 0)
        {
            return Refuse(
                StatusCodes.Status403Forbidden,
                "A public key only sends events from a web page.",
                "The request has no Origin header. Public keys are for browsers; use a secret key from servers and scripts.");
        }

        if (!http.RequestServices.GetRequiredService<PublicKeyOrigins>().KeyAllows(key, origin))
        {
            return Refuse(StatusCodes.Status403Forbidden, "This origin isn't allowed for the key.", "Add the page's origin to the key's allowed origins.");
        }

        // From here on the page may read the response, errors included (Retry-After too). Never with credentials.
        var headers = http.Response.Headers;
        headers.AccessControlAllowOrigin = origin;
        headers.AccessControlExposeHeaders = HeaderNames.RetryAfter;
        headers.Append(HeaderNames.Vary, HeaderNames.Origin);

        var options = http.RequestServices.GetRequiredService<IOptionsMonitor<BrowserIngestOptions>>().CurrentValue;
        var address = http.Connection.RemoteIpAddress;
        var client = ExternalSignIn.ClientNetwork(address) ?? ExternalSignIn.ClientPartition(address);
        using (var lease = http.RequestServices.GetRequiredService<PublicKeyLimits>().Acquire(
            key.Id, key.RequestsPerMinute ?? options.RequestsPerMinute, key.ClientRequestsPerMinute ?? options.ClientRequestsPerMinute, client))
        {
            if (!lease.IsAcquired)
            {
                var retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : TimeSpan.FromMinutes(1);
                headers.RetryAfter = Math.Max(1, (long)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                return Refuse(StatusCodes.Status429TooManyRequests, "Too many requests for this key.", "Retry after the given seconds.");
            }
        }

        if (http.Request.ContentLength > options.MaxBodyBytes)
        {
            return Refuse(StatusCodes.Status413PayloadTooLarge, "Request body is too large.", $"A public key sends at most {options.MaxBodyBytes} bytes a request.");
        }

        // Also bounds a body without a length (chunked), on any host: the server's own limit where it has one (Kestrel),
        // and the body stream itself, as other hosts (the test server, ...) have none. The endpoints that decompress
        // bound what the body decompresses to by it too (BodyLimit).
        http.Features.Set<IPublicKeyBodyCap>(new BodyCap(options.MaxBodyBytes));
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit
            && (limit.MaxRequestBodySize is null || limit.MaxRequestBodySize > options.MaxBodyBytes))
        {
            limit.MaxRequestBodySize = options.MaxBodyBytes;
        }

        http.Request.Body = new CappedBodyStream(http.Request.Body, options.MaxBodyBytes);
        return null;
    }

    /// <summary>
    /// The most bytes an ingest endpoint reads from the request body, raw or decompressed: the server's request body
    /// limit, lowered for a public key to its cap (<see cref="PublicKeyBodyCap"/>); null when neither applies.
    /// </summary>
    public static long? BodyLimit(HttpContext http)
    {
        var server = http.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize;
        return PublicKeyBodyCap(http) is { } cap ? Math.Min(cap, server ?? long.MaxValue) : server;
    }

    /// <summary>
    /// A public key's body cap for this request (<see cref="BrowserIngestOptions.MaxBodyBytes"/>, raw and decompressed),
    /// or null for other requests.
    /// </summary>
    public static long? PublicKeyBodyCap(HttpContext http) => http.Features.Get<IPublicKeyBodyCap>()?.MaxBodyBytes;

    private static IResult Refuse(int status, string title, string detail) =>
        TypedResults.Problem(statusCode: status, title: title, detail: detail);

    /// <summary>An ingest endpoint public keys can't send to (<c>403</c>, and no preflight answer): OTLP metrics, profiles.</summary>
    public static TBuilder RefusePublicKeys<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(RefusesPublicKeys.Instance);

    /// <summary>
    /// The paths of the HTTP ingest endpoints public keys send to (those requiring the ingest policy, not gRPC's, not
    /// <see cref="RefusePublicKeys{TBuilder}"/>).
    /// </summary>
    private static FrozenSet<string> IngestPaths(EndpointDataSource endpoints) =>
        endpoints.Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => a.Policy == ApiKeyAuthentication.IngestPolicy)
                && e.Metadata.GetMetadata<GrpcMethodMetadata>() is null
                && e.Metadata.GetMetadata<RefusesPublicKeys>() is null
                && e.RoutePattern.Parameters.Count == 0)
            .Select(e => TrimSlash("/" + e.RoutePattern.RawText!.TrimStart('/')))
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static string TrimSlash(string? path) => path is { Length: > 1 } && path.EndsWith('/') ? path[..^1] : path ?? "";

    private sealed record BodyCap(long MaxBodyBytes) : IPublicKeyBodyCap;

    private sealed class RefusesPublicKeys
    {
        public static readonly RefusesPublicKeys Instance = new();
    }

    /// <summary>
    /// The request body, throwing <see cref="BadHttpRequestException"/> (413, as Kestrel's own limit does) once more than
    /// <paramref name="max"/> bytes were read. Leaves the body it wraps (the server's) open.
    /// </summary>
    private sealed class CappedBodyStream(Stream inner, long max) : Stream
    {
        private long _read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer, cancellationToken));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Count(int read)
        {
            _read += read;
            return _read > max
                ? throw new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge)
                : read;
        }
    }
}

/// <summary>
/// A request feature carrying a public key's body cap (<see cref="BrowserIngestOptions.MaxBodyBytes"/>), set by
/// <see cref="BrowserIngest.UsePublicApiKeys"/> on its requests only; read with <see cref="BrowserIngest.PublicKeyBodyCap"/>.
/// </summary>
public interface IPublicKeyBodyCap
{
    long MaxBodyBytes { get; }
}

/// <summary>
/// The allowed origins of all active public keys, for preflights (which carry no key), and each key's own origins parsed
/// once (<see cref="KeyAllows"/>).
/// </summary>
/// <remarks>
/// Cached for <see cref="Lifetime"/>. Past it, the cache still answers while one request's background reload reads the
/// store; a reload that fails keeps the last origins (logged) and is tried again once <see cref="Lifetime"/> has passed
/// again. A key change on this node drops the cache at once (<see cref="Invalidate"/>): the next preflight reads the store
/// before answering (keeping the last origins only if that read fails). One on another node shows within
/// <see cref="Lifetime"/>. The very first load, with nothing to answer from yet, is always waited for.
/// </remarks>
public sealed class PublicKeyOrigins
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);

    private readonly Func<CancellationToken, Task<IReadOnlyList<string>>> _load;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    // One load at a time; requests that need one wait for it rather than each querying the store. Never disposed: it
    // holds no unmanaged resources (no AvailableWaitHandle), and a background reload may still release it at shutdown.
    private readonly SemaphoreSlim _reload = new(1, 1);

    // Each key's origins parsed, for its requests: by key id, the matcher remembering the stored list it was made from.
    private readonly ConcurrentDictionary<int, KeyMatcher> _keys = new();
    private Snapshot? _snapshot;
    private long _generation;

    public PublicKeyOrigins(IServiceScopeFactory scopes, TimeProvider time, ILogger<PublicKeyOrigins> logger)
        : this(
            async cancellationToken =>
            {
                await using var scope = scopes.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<ApiKeyService>().ListPublicOriginsAsync(cancellationToken);
            },
            time,
            logger)
    {
    }

    /// <summary>For tests: origins read by <paramref name="load"/>.</summary>
    internal PublicKeyOrigins(Func<CancellationToken, Task<IReadOnlyList<string>>> load, TimeProvider time, ILogger logger)
    {
        _load = load;
        _time = time;
        _logger = logger;
    }

    /// <summary>Whether any active public key allows <paramref name="origin"/>.</summary>
    public async Task<bool> AnyAllowsAsync(string origin, CancellationToken cancellationToken)
    {
        var snapshot = Volatile.Read(ref _snapshot);
        if (snapshot is null || snapshot.Generation != Interlocked.Read(ref _generation))
        {
            // Nothing loaded yet, or a key changed here: read the store before answering.
            snapshot = await LoadAsync(cancellationToken);
        }
        else if (_time.GetElapsedTime(snapshot.At) > Lifetime && _reload.Wait(0))
        {
            // Expired: answer from it while one request reloads in the background.
            _ = Task.Run(async () =>
            {
                try
                {
                    await ReloadAsync();
                }
                finally
                {
                    _reload.Release();
                }
            });
        }

        return snapshot.Origins.Allows(origin);
    }

    /// <summary>
    /// Whether <paramref name="key"/>'s own origins allow <paramref name="origin"/>; parsed once per key and list of
    /// origins.
    /// </summary>
    public bool KeyAllows(ApiKey key, string origin)
    {
        var origins = key.AllowedOrigins;
        if (!_keys.TryGetValue(key.Id, out var cached) || !cached.Origins.SequenceEqual(origins, StringComparer.Ordinal))
        {
            cached = new KeyMatcher([.. origins], AllowedOrigins.Matcher.Create(origins));
            _keys[key.Id] = cached;
        }

        return cached.Matcher.Allows(origin);
    }

    /// <summary>Drops the cache: after a public key was created, changed or revoked here, or the metadata restored.</summary>
    public void Invalidate()
    {
        Interlocked.Increment(ref _generation);
        _keys.Clear();
    }

    private async Task<Snapshot> LoadAsync(CancellationToken cancellationToken)
    {
        await _reload.WaitAsync(cancellationToken);
        try
        {
            // Loaded by another request (or kept after its load failed) while this one waited.
            var current = Volatile.Read(ref _snapshot);
            if (current is not null && current.Generation == Interlocked.Read(ref _generation))
            {
                return current;
            }

            return await ReloadAsync();
        }
        finally
        {
            _reload.Release();
        }
    }

    /// <summary>
    /// Reads the store (under <see cref="_reload"/>). On failure keeps the last origins, stamped now so the store is tried
    /// again once they expire; throws only when there are none to keep.
    /// </summary>
    private async Task<Snapshot> ReloadAsync()
    {
        // Read first: a key changed during the load leaves this snapshot stale, so the next request reloads.
        var generation = Interlocked.Read(ref _generation);
        Snapshot snapshot;
        try
        {
            // Not the request's token: the load is shared, so one request going away mustn't fail it for the others.
            var origins = await _load(CancellationToken.None);
            snapshot = new Snapshot(AllowedOrigins.Matcher.Create(origins), _time.GetTimestamp(), generation);
        }
        catch (Exception ex) when (Volatile.Read(ref _snapshot) is { } last)
        {
            _logger.LogWarning(ex, "Couldn't read the public API keys' origins; preflights use the last ones read, tried again in {Lifetime}.", Lifetime);
            snapshot = last with { At = _time.GetTimestamp(), Generation = generation };
        }

        Volatile.Write(ref _snapshot, snapshot);
        return snapshot;
    }

    private sealed record Snapshot(AllowedOrigins.Matcher Origins, long At, long Generation);

    private sealed record KeyMatcher(string[] Origins, AllowedOrigins.Matcher Matcher);
}

/// <summary>
/// The public keys' rate limits: a fixed one-minute window per key, and one per key and client (an IPv4 address, or an
/// IPv6 client's /64, which one host usually has all of). A request must pass both; one its client's window turns down
/// takes nothing from the key's. Counted on this node.
/// </summary>
public sealed class PublicKeyLimits : IDisposable
{
    private readonly PartitionedRateLimiter<Bucket> _keys = Create();
    private readonly PartitionedRateLimiter<Bucket> _clients = Create();
    private readonly Lock _gate = new();

    /// <summary>A lease for one request of key <paramref name="keyId"/> from <paramref name="client"/>; not acquired when over a limit.</summary>
    public RateLimitLease Acquire(int keyId, int perMinute, int clientPerMinute, string client)
    {
        // A changed limit starts a new window (the old one idles out).
        var key = new Bucket(keyId, perMinute, null);
        var clientBucket = new Bucket(keyId, clientPerMinute, client);
        lock (_gate)
        {
            if (_keys.GetStatistics(key) is { CurrentAvailablePermits: < 1 })
            {
                return _keys.AttemptAcquire(key);
            }

            var lease = _clients.AttemptAcquire(clientBucket);
            if (!lease.IsAcquired)
            {
                return lease;
            }

            // Can't fail: the key had a permit and nothing else takes one under the lock.
            var keyLease = _keys.AttemptAcquire(key);
            if (keyLease.IsAcquired)
            {
                keyLease.Dispose();
                return lease;
            }

            lease.Dispose();
            return keyLease;
        }
    }

    public void Dispose()
    {
        _keys.Dispose();
        _clients.Dispose();
    }

    private static PartitionedRateLimiter<Bucket> Create() =>
        PartitionedRateLimiter.Create<Bucket, Bucket>(bucket => RateLimitPartition.GetFixedWindowLimiter(bucket, b => new FixedWindowRateLimiterOptions
        {
            PermitLimit = b.Limit,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));

    private readonly record struct Bucket(int KeyId, int Limit, string? Client);
}
