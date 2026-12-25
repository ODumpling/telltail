using System.IO.Compression;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Profiles.V1Development;
using OpenTelemetry.Proto.Collector.Trace.V1;
using TellTail.Core.Profiles;
using TellTail.Ingest;
using TellTail.Ingest.Otlp;
using TellTail.Ingest.Profiles;

namespace TellTail.Server;

/// <summary>
/// OTLP/HTTP ingest (<c>POST /v1/logs</c>, <c>POST /v1/traces</c>, <c>POST /v1/metrics</c>, <c>POST /v1development/profiles</c>): binary protobuf or OTLP/JSON, optionally gzip-compressed, authenticated
/// like every other ingest endpoint (API key via <c>Authorization: Bearer</c> or the compat header).
/// </summary>
/// <remarks>
/// Responses follow the OTLP/HTTP spec, encoded like the request: 200 + <c>Export*ServiceResponse</c> (with
/// <c>partial_success</c> when records were rejected); errors carry a <c>google.rpc.Status</c> body — 400 malformed,
/// 415 unsupported content type or encoding, 413 too large (the body, more records than the ingest queue holds, or more
/// than the request may take parsed),
/// 429/503 + <c>Retry-After</c> when the ingest queue is full or shutting down.
/// </remarks>
public static class OtlpEndpoints
{
    public const string Prefix = "/v1";

    /// <summary>
    /// Where OTLP profiles go while the signal is in development: the path OTLP/HTTP exporters use for
    /// <c>opentelemetry.proto.collector.profiles.v1development</c> (it moves to <c>/v1/profiles</c> once stable).
    /// </summary>
    public const string ProfilesPrefix = "/v1development";

    private const long DefaultMaxBodyBytes = 30_000_000; // Kestrel's default request body limit

    public static IEndpointRouteBuilder MapOtlpHttp(this IEndpointRouteBuilder app)
    {
        app.MapPost($"{Prefix}/logs", IngestLogs).WithName("OtlpLogs").RequireAuthorization(ApiKeyAuthentication.IngestPolicy);
        app.MapPost($"{Prefix}/traces", IngestTraces).WithName("OtlpTraces").RequireAuthorization(ApiKeyAuthentication.IngestPolicy);
        app.MapPost($"{Prefix}/metrics", IngestMetrics).WithName("OtlpMetrics").RequireAuthorization(ApiKeyAuthentication.IngestPolicy)
            .RefusePublicKeys(); // browsers send logs and traces
        app.MapPost($"{ProfilesPrefix}/profiles", IngestProfiles).WithName("OtlpProfiles").RequireAuthorization(ApiKeyAuthentication.IngestPolicy)
            .RefusePublicKeys();
        return app;
    }

    private static Task<IResult> IngestLogs(HttpContext http, CancellationToken cancellationToken) =>
        IngestAsync<ExportLogsServiceRequest>(http, cancellationToken, async (request, encoding) =>
            Respond(await ExportLogsAsync(http, request, cancellationToken), encoding));

    private static Task<IResult> IngestTraces(HttpContext http, CancellationToken cancellationToken) =>
        IngestAsync<ExportTraceServiceRequest>(http, cancellationToken, async (request, encoding) =>
            Respond(await ExportTracesAsync(http, request, cancellationToken), encoding));

    private static Task<IResult> IngestMetrics(HttpContext http, CancellationToken cancellationToken) =>
        IngestAsync<ExportMetricsServiceRequest>(http, cancellationToken, async (request, encoding) =>
            Respond(await ExportMetricsAsync(http, request, cancellationToken), encoding));

    private static Task<IResult> IngestProfiles(HttpContext http, CancellationToken cancellationToken) =>
        IngestAsync<ExportProfilesServiceRequest>(http, cancellationToken, async (request, encoding) =>
            Respond(await ExportProfilesAsync(http, request, cancellationToken), encoding));

    /// <summary>
    /// Normalizes a logs request, applies the request's API key and stores the events: the response (with
    /// <c>partial_success</c> when records were rejected), or why they weren't stored. Shared by OTLP/HTTP and OTLP/gRPC.
    /// A request that builds more events than the ingest queue holds is refused (413) as soon as it does, before the rest
    /// are built.
    /// </summary>
    internal static async Task<(ExportLogsServiceResponse? Response, StoreFailure? Failure)> ExportLogsAsync(
        HttpContext http, ExportLogsServiceRequest request, CancellationToken cancellationToken)
    {
        OtlpLogBatch batch;
        try
        {
            batch = OtlpLogNormalizer.Normalize(request, DateTimeOffset.UtcNow, http.MaxIngestRows());
        }
        catch (TooManyRowsException ex)
        {
            return (null, http.TooManyRows(ex.Message));
        }

        var key = http.GetApiKey();
        var accepted = key is null ? batch.Events : ApiKeyIngest.Apply(batch.Events, key);
        if (await http.TryStoreAsync(accepted, cancellationToken) is { } failure)
        {
            return (null, failure);
        }

        var response = new ExportLogsServiceResponse();
        if (batch.Rejected > 0)
        {
            response.PartialSuccess = new ExportLogsPartialSuccess { RejectedLogRecords = batch.Rejected, ErrorMessage = batch.Error ?? "" };
        }

        return (response, null);
    }

    /// <summary><see cref="ExportLogsAsync"/> for spans.</summary>
    internal static async Task<(ExportTraceServiceResponse? Response, StoreFailure? Failure)> ExportTracesAsync(
        HttpContext http, ExportTraceServiceRequest request, CancellationToken cancellationToken)
    {
        OtlpSpanBatch batch;
        try
        {
            batch = OtlpSpanNormalizer.Normalize(request, DateTimeOffset.UtcNow, http.MaxIngestRows());
        }
        catch (TooManyRowsException ex)
        {
            return (null, http.TooManyRows(ex.Message));
        }

        var key = http.GetApiKey();
        var accepted = key is null ? batch.Spans : ApiKeyIngest.Apply(batch.Spans, key);
        if (await http.TryStoreAsync(accepted, cancellationToken) is { } failure)
        {
            return (null, failure);
        }

        var response = new ExportTraceServiceResponse();
        if (batch.Rejected > 0)
        {
            response.PartialSuccess = new ExportTracePartialSuccess { RejectedSpans = batch.Rejected, ErrorMessage = batch.Error ?? "" };
        }

        return (response, null);
    }

    /// <summary><see cref="ExportLogsAsync"/> for metric data points (gauges, sums and histograms; see <see cref="OtlpMetricNormalizer"/>).</summary>
    internal static async Task<(ExportMetricsServiceResponse? Response, StoreFailure? Failure)> ExportMetricsAsync(
        HttpContext http, ExportMetricsServiceRequest request, CancellationToken cancellationToken)
    {
        OtlpMetricBatch batch;
        try
        {
            batch = OtlpMetricNormalizer.Normalize(request, DateTimeOffset.UtcNow, http.MaxIngestRows());
        }
        catch (TooManyRowsException ex)
        {
            return (null, http.TooManyRows(ex.Message));
        }

        var key = http.GetApiKey();
        var accepted = key is null ? batch.Points : ApiKeyIngest.Apply(batch.Points, key);
        if (await http.TryStoreAsync(accepted, cancellationToken) is { } failure)
        {
            return (null, failure);
        }

        var response = new ExportMetricsServiceResponse();
        if (batch.Rejected > 0)
        {
            response.PartialSuccess = new ExportMetricsPartialSuccess { RejectedDataPoints = batch.Rejected, ErrorMessage = batch.Error ?? "" };
        }

        return (response, null);
    }

    /// <summary>
    /// <see cref="ExportLogsAsync"/> for profiles (see <see cref="OtlpProfileNormalizer"/>): <c>rejected_profiles</c> counts
    /// whole profiles; samples dropped for their value are reported in <c>error_message</c>. Original pprof payloads are
    /// decompressed under one budget, the request body limit, for the whole request. A request that builds more rows than
    /// the ingest queue holds is refused (413) as soon as it does, before the rest are built.
    /// </summary>
    internal static async Task<(ExportProfilesServiceResponse? Response, StoreFailure? Failure)> ExportProfilesAsync(
        HttpContext http, ExportProfilesServiceRequest request, CancellationToken cancellationToken)
    {
        // gRPC lifts the request's own limit (it bounds each message instead): fall back to Kestrel's.
        var limit = BrowserIngest.BodyLimit(http)
            ?? http.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>>().Value.Limits.MaxRequestBodySize
            ?? DefaultMaxBodyBytes;
        ProfileBatch batch;
        try
        {
            batch = OtlpProfileNormalizer.Normalize(request, DateTimeOffset.UtcNow, limit, http.MaxIngestRows());
        }
        catch (ProfileTooLargeException ex) when (ex.WholeRequest)
        {
            return (null, http.TooManyRows(ex.Message));
        }

        var key = http.GetApiKey();
        var accepted = key is null ? batch.Samples : ApiKeyIngest.Apply(batch.Samples, key);
        if (await http.TryStoreAsync(accepted, cancellationToken) is { } failure)
        {
            return (null, failure);
        }

        var response = new ExportProfilesServiceResponse();
        if (batch.Rejected > 0 || batch.Dropped > 0)
        {
            // A dropped sample isn't a rejected profile: with none rejected, the message alone is a warning.
            var dropped = batch.Dropped > 0 ? $"{batch.Dropped} samples with a value that is negative or past 2^53 were dropped." : null;
            response.PartialSuccess = new ExportProfilesPartialSuccess
            {
                RejectedProfiles = batch.Rejected,
                ErrorMessage = string.Join(" ", new[] { batch.Error, dropped }.Where(m => m is not null)),
            };
        }

        return (response, null);
    }

    private static IResult Respond<T>((T? Response, StoreFailure? Failure) result, OtlpEncoding encoding)
        where T : class, IMessage =>
        result.Failure is { } failure
            ? Error(encoding, failure.StatusCode, failure.Title)
            : new OtlpResult(result.Response!, encoding, StatusCodes.Status200OK);

    /// <summary>
    /// Decodes the request body, mapping transport failures to OTLP errors, then hands it to <paramref name="store"/>. A
    /// request with more records than the ingest queue holds, or that would take more than its budget parsed
    /// (<see cref="IngestOptions.OtlpMaxExpansion"/>), is refused (413) on its bytes, before it is parsed
    /// (<see cref="OtlpRecords"/>, <see cref="OtlpParseCost"/>).
    /// </summary>
    private static async Task<IResult> IngestAsync<TRequest>(
        HttpContext http, CancellationToken cancellationToken, Func<TRequest, OtlpEncoding, Task<IResult>> store)
        where TRequest : IMessage<TRequest>, new()
    {
        if (OtlpPayload.FromContentType(http.Request.ContentType) is not { } encoding)
        {
            return Error(OtlpEncoding.Protobuf, StatusCodes.Status415UnsupportedMediaType,
                $"Content-Type must be {OtlpPayload.ProtobufContentType} or {OtlpPayload.JsonContentType}.");
        }

        TRequest request;
        try
        {
            if (await ReadBodyAsync(http, encoding, cancellationToken) is not { } body)
            {
                return Error(encoding, StatusCodes.Status413PayloadTooLarge, "Request body is too large.");
            }

            request = OtlpPayload.Parse<TRequest>(body, encoding, http.MaxIngestRows(), http.OtlpMaxExpansion());
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Error(encoding, StatusCodes.Status413PayloadTooLarge, "Request body is too large.");
        }
        catch (TooManyRowsException ex)
        {
            // Counted on the body before it is parsed: parsing builds every record.
            return Error(encoding, StatusCodes.Status413PayloadTooLarge, http.TooManyRows(ex.Message).Title);
        }
        catch (TooLargeToParseException ex)
        {
            // Worked out on the body before it is parsed: many tiny nested values take far more parsed than sent.
            http.RequestServices.GetRequiredService<OtlpParseRefusals>().Refused(OtlpParseRefusals.Signal<TRequest>(), ex);
            return Error(encoding, StatusCodes.Status413PayloadTooLarge, ex.Message);
        }
        catch (UnsupportedEncodingException ex)
        {
            return Error(encoding, StatusCodes.Status415UnsupportedMediaType, ex.Message);
        }
        catch (Exception ex) when (ex is InvalidEventException or InvalidDataException)
        {
            return Error(encoding, StatusCodes.Status400BadRequest, ex.Message);
        }

        return await store(request, encoding);
    }

    /// <summary>
    /// The (decompressed) body, or null when it exceeds the request body limit (a public key's cap when lower,
    /// <see cref="BrowserIngest.BodyLimit"/>).
    /// </summary>
    private static async Task<ReadOnlyMemory<byte>?> ReadBodyAsync(HttpContext http, OtlpEncoding encoding, CancellationToken cancellationToken)
    {
        var limit = BrowserIngest.BodyLimit(http) ?? DefaultMaxBodyBytes;
        var contentEncoding = http.Request.Headers.ContentEncoding.ToString().Trim();
        await using var body = contentEncoding.ToLowerInvariant() switch
        {
            "" or "identity" => http.Request.Body,
            "gzip" => new GZipStream(http.Request.Body, CompressionMode.Decompress, leaveOpen: true),
            _ => throw new UnsupportedEncodingException($"Content-Encoding '{contentEncoding}' is not supported; use gzip or none."),
        };

        // Bounds decompressed size too, so a small compressed body can't expand without limit.
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
    }

    /// <summary>Whether <paramref name="path"/> is under one of the OTLP/HTTP prefixes.</summary>
    internal static bool IsOtlpPath(PathString path) => path.StartsWithSegments(Prefix) || path.StartsWithSegments(ProfilesPrefix);

    /// <summary>An OTLP/HTTP error for a request of <paramref name="contentType"/> (protobuf when it is neither OTLP encoding).</summary>
    internal static IResult Error(string? contentType, int statusCode, string message) =>
        Error(OtlpPayload.FromContentType(contentType) ?? OtlpEncoding.Protobuf, statusCode, message);

    private static OtlpResult Error(OtlpEncoding encoding, int statusCode, string message) =>
        new(new Google.Rpc.Status { Code = GrpcCode(statusCode), Message = message }, encoding, statusCode);

    // gRPC status codes for the Status body, as OTLP/gRPC would report the same failure.
    private static int GrpcCode(int httpStatus) => httpStatus switch
    {
        StatusCodes.Status400BadRequest or StatusCodes.Status415UnsupportedMediaType => 3, // INVALID_ARGUMENT
        StatusCodes.Status413PayloadTooLarge or StatusCodes.Status429TooManyRequests or StatusCodes.Status507InsufficientStorage => 8, // RESOURCE_EXHAUSTED
        StatusCodes.Status503ServiceUnavailable => 14, // UNAVAILABLE
        _ => 13, // INTERNAL
    };

    private sealed class UnsupportedEncodingException(string message) : Exception(message);

    private sealed class OtlpResult(IMessage message, OtlpEncoding encoding, int statusCode) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = statusCode;
            httpContext.Response.ContentType = OtlpPayload.ContentType(encoding);
            return httpContext.Response.Body.WriteAsync(OtlpPayload.EncodeResponse(message, encoding)).AsTask();
        }
    }
}
