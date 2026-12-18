using System.IO.Compression;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Grpc.AspNetCore.Server;
using Grpc.AspNetCore.Server.Model;
using Grpc.Core;
using Grpc.Net.Compression;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Profiles.V1Development;
using OpenTelemetry.Proto.Collector.Trace.V1;
using TellTail.Ingest;
using TellTail.Ingest.Otlp;

namespace TellTail.Server;

/// <summary>
/// OTLP/gRPC ingest: the logs, trace, metrics and profiles <c>Export</c> methods on their own HTTP/2 listener (<see cref="IngestOptions.OtlpGrpcUrl"/>),
/// sharing the mapping, API key auth (the same headers, sent as gRPC metadata) and limits with OTLP/HTTP.
/// </summary>
/// <remarks>
/// Status codes: unparseable request → INVALID_ARGUMENT; too large, or the storage limit is reached → RESOURCE_EXHAUSTED; queue full or shutting down →
/// UNAVAILABLE (exporters retry it); backend without the signal → UNIMPLEMENTED; no/invalid key → UNAUTHENTICATED (HTTP
/// 401), key without ingest permission → PERMISSION_DENIED (HTTP 403).
/// </remarks>
public static class OtlpGrpc
{
    public static readonly Method<ExportLogsServiceRequest, ExportLogsServiceResponse> ExportLogs =
        Export(ExportLogsServiceRequest.Descriptor, ExportLogsServiceRequest.Parser, ExportLogsServiceResponse.Parser);

    public static readonly Method<ExportTraceServiceRequest, ExportTraceServiceResponse> ExportTraces =
        Export(ExportTraceServiceRequest.Descriptor, ExportTraceServiceRequest.Parser, ExportTraceServiceResponse.Parser);

    public static readonly Method<ExportMetricsServiceRequest, ExportMetricsServiceResponse> ExportMetrics =
        Export(ExportMetricsServiceRequest.Descriptor, ExportMetricsServiceRequest.Parser, ExportMetricsServiceResponse.Parser);

    public static readonly Method<ExportProfilesServiceRequest, ExportProfilesServiceResponse> ExportProfiles =
        Export(ExportProfilesServiceRequest.Descriptor, ExportProfilesServiceRequest.Parser, ExportProfilesServiceResponse.Parser);

    public static WebApplicationBuilder AddOtlpGrpc(this WebApplicationBuilder builder)
    {
        builder.Services.AddGrpc();
        builder.Services.AddSingleton<IServiceMethodProvider<OtlpGrpcService>, OtlpGrpcService.Methods>();
        builder.Services.TryAddEnumerable(Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton<MatcherPolicy, UnimplementedPreflightPolicy>());
        // gRPC lifts the request body limit for its calls; apply the same limit as OTLP/HTTP to each message. gRPC checks it
        // on the wire only, so gzip output is bounded too: a small message can't expand without limit.
        builder.Services.AddOptions<GrpcServiceOptions>().Configure<IOptions<KestrelServerOptions>>((grpc, kestrel) =>
        {
            if (kestrel.Value.Limits.MaxRequestBodySize is { } max)
            {
                grpc.MaxReceiveMessageSize = (int)Math.Min(max, int.MaxValue);
                grpc.CompressionProviders.Clear();
                grpc.CompressionProviders.Add(new BoundedGzipProvider(grpc.MaxReceiveMessageSize.Value));
            }
            else
            {
                grpc.MaxReceiveMessageSize = null;
            }
        });

        if (builder.Tenant() is { } tenant)
        {
            // The process listens, for every tenant: the calls come in through TenantFront.
            builder.Services.AddSingleton(tenant.Process.GrpcListener);
            return builder;
        }

        var url = builder.Configuration.GetSection(IngestOptions.SectionName).Get<IngestOptions>()?.OtlpGrpcUrl ?? IngestOptions.DefaultOtlpGrpcUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            return builder;
        }

        // Explicit Kestrel endpoints replace the URLs, so the gRPC listener joins them as one more endpoint.
        var endpoints = builder.Configuration.GetSection(KestrelEndpoints);
        var own = !endpoints.Exists() || AddEndpoint(builder, endpoints, url.Trim());
        if (!endpoints.Exists())
        {
            Listen(builder, url.Trim());
        }

        builder.Services.AddSingleton(new OtlpGrpcListener(own ? BindingAddress.Parse(url.Trim()).Port : null));
        return builder;
    }

    public static IEndpointRouteBuilder MapOtlpGrpc(this IEndpointRouteBuilder app)
    {
        // Off means off: not served on other HTTP/2 endpoints either.
        if (string.IsNullOrWhiteSpace(app.ServiceProvider.GetRequiredService<IOptions<IngestOptions>>().Value.OtlpGrpcUrl))
        {
            return app;
        }

        app.MapGrpcService<OtlpGrpcService>()
            .RequireAuthorization(ApiKeyAuthentication.IngestPolicy)
            .Add(endpoint =>
            {
                // gRPC's catch-alls for unknown services and methods; see UnimplementedPreflightPolicy. gRPC adds the
                // global {unimplementedService}/{unimplementedMethod} catch-all with the first MapGrpcService call only,
                // so it gets this convention (and the ingest policy) only while OtlpGrpcService is mapped first: map any
                // other gRPC service (health, reflection) after this one. UnknownPathTests checks the marker.
                if (!endpoint.Metadata.OfType<GrpcMethodMetadata>().Any())
                {
                    endpoint.Metadata.Add(UnimplementedPreflightPolicy.Unimplemented.Instance);
                }
            });
        return app;
    }

    /// <summary>Keeps CORS preflights off gRPC's catch-all endpoints for unknown services and methods.</summary>
    /// <remarks>
    /// gRPC maps <c>{unimplementedService}/{unimplementedMethod}</c> (and <c>{service}/{unimplementedMethod}</c> per
    /// service) to answer UNIMPLEMENTED, and its route constraint takes any CORS preflight (<c>OPTIONS</c> with
    /// <c>Access-Control-Request-Method</c>, with or without <c>Origin</c>). Those endpoints carry the ingest policy, so
    /// a preflight to any two-segment path (<c>/api/nope</c>, <c>/v1/unknown</c>, <c>/hubs/nope</c>) beat the 404
    /// fallbacks (<see cref="SpaHosting.MapSpa"/>) and was challenged with 401 when keys are required and it carried no
    /// valid key (none, or a cookie), or in either mode when it carried an invalid key; a valid key got 404. No gRPC
    /// call preflights (gRPC-Web isn't served), so without them a preflight routes like any other request.
    /// </remarks>
    internal sealed class UnimplementedPreflightPolicy : MatcherPolicy, IEndpointSelectorPolicy
    {
        public override int Order => 0;

        public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) => endpoints.Any(IsUnimplemented);

        public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
        {
            var request = httpContext.Request;
            // No Origin needed: gRPC's catch-all takes OPTIONS with Access-Control-Request-Method
            // as a preflight without one.
            if (!HttpMethods.IsOptions(request.Method) || !request.Headers.ContainsKey(HeaderNames.AccessControlRequestMethod))
            {
                return Task.CompletedTask;
            }

            for (var i = 0; i < candidates.Count; i++)
            {
                if (IsUnimplemented(candidates[i].Endpoint))
                {
                    candidates.SetValidity(i, false);
                }
            }

            return Task.CompletedTask;
        }

        private static bool IsUnimplemented(Endpoint endpoint) => endpoint.Metadata.GetMetadata<Unimplemented>() is not null;

        /// <summary>Marks gRPC's endpoints for unknown services and methods.</summary>
        internal sealed class Unimplemented
        {
            public static readonly Unimplemented Instance = new();
        }
    }

    private const string KestrelEndpoints = "Kestrel:Endpoints";

    // The name of the endpoint added to Kestrel:Endpoints; unlikely to clash with one configured by hand.
    internal const string EndpointName = "TellTailOtlpGrpc";

    /// <summary>
    /// Adds <paramref name="url"/> to the configured Kestrel endpoints as an HTTP/2-only endpoint (Kestrel binds it like
    /// the others, also for an https URL with the default certificate). A configured endpoint on its port serves gRPC
    /// instead when it can (the same scheme, and HTTP/2 without HTTP/1 over http, or offered over https), on its own address.
    /// </summary>
    /// <returns>Whether the endpoint was added (else a configured one serves gRPC).</returns>
    private static bool AddEndpoint(WebApplicationBuilder builder, IConfigurationSection endpoints, string url)
    {
        var address = BindingAddress.Parse(url);
        foreach (var endpoint in endpoints.GetChildren())
        {
            if (endpoint["Url"] is not { } other || address.Port == 0 || BindingAddress.Parse(other.Trim()) is not { } configured
                || configured.Port != address.Port)
            {
                continue;
            }

            var protocols = endpoint["Protocols"] ?? builder.Configuration["Kestrel:EndpointDefaults:Protocols"];
            var http2 = Enum.TryParse<HttpProtocols>(protocols ?? nameof(HttpProtocols.Http1AndHttp2), ignoreCase: true, out var parsed)
                && parsed.HasFlag(HttpProtocols.Http2) && (IsHttps(configured) || !parsed.HasFlag(HttpProtocols.Http1));
            if (http2 && IsHttps(configured) == IsHttps(address))
            {
                return false;
            }

            throw new InvalidOperationException(
                $"{IngestOptions.SectionName}:{nameof(IngestOptions.OtlpGrpcUrl)} '{url}' uses the port of {KestrelEndpoints}:{endpoint.Key}, "
                + $"which can't serve it ({(IsHttps(address) ? "https" : "http")} with HTTP/2{(IsHttps(address) ? "" : " only")}); "
                + "pick another port, make that endpoint serve gRPC, or set it empty to turn OTLP/gRPC off.");
        }

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{KestrelEndpoints}:{EndpointName}:Url"] = url,
            [$"{KestrelEndpoints}:{EndpointName}:Protocols"] = nameof(HttpProtocols.Http2),
        });
        return true;
    }

    /// <summary>
    /// Adds <paramref name="url"/> to the HTTP URLs (the <c>urls</c> setting, else <c>http_ports</c>/<c>https_ports</c>, else
    /// Kestrel's default) and makes it HTTP/2 only: cleartext gRPC needs HTTP/2 without negotiation.
    /// </summary>
    private static void Listen(WebApplicationBuilder builder, string url)
    {
        var config = builder.Configuration;
        var port = BindingAddress.Parse(url).Port;
        List<string> urls = [.. Split(config[WebHostDefaults.ServerUrlsKey])];
        if (urls.Count == 0)
        {
            urls.AddRange(Split(config[WebHostDefaults.HttpPortsKey]).Select(p => $"http://*:{p}"));
            urls.AddRange(Split(config[WebHostDefaults.HttpsPortsKey]).Select(p => $"https://*:{p}"));
        }

        if (urls.Count == 0)
        {
            urls.Add("http://localhost:5000");
        }

        if (urls.Any(u => BindingAddress.Parse(u).Port == port))
        {
            throw new InvalidOperationException(
                $"{IngestOptions.SectionName}:{nameof(IngestOptions.OtlpGrpcUrl)} '{url}' uses an HTTP port; pick another port or set it empty to turn OTLP/gRPC off.");
        }

        // The ports are folded into the URLs; cleared so the host doesn't warn that the URLs override them.
        builder.WebHost.UseSetting(WebHostDefaults.HttpPortsKey, "");
        builder.WebHost.UseSetting(WebHostDefaults.HttpsPortsKey, "");
        builder.WebHost.UseUrls([.. urls, url]);
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ConfigureEndpointDefaults(endpoint =>
        {
            if (endpoint.IPEndPoint?.Port == port)
            {
                endpoint.Protocols = HttpProtocols.Http2;
            }
        }));
    }

    /// <summary>The port of the listener TellTail added for OTLP/gRPC (null when none: off, or served by a configured endpoint).</summary>
    internal sealed record OtlpGrpcListener(int? Port);

    internal static bool IsHttps(BindingAddress address) => string.Equals(address.Scheme, "https", StringComparison.OrdinalIgnoreCase);

    private static string[] Split(string? value) =>
        value?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    private static Method<TRequest, TResponse> Export<TRequest, TResponse>(
        MessageDescriptor request, MessageParser<TRequest> requests, MessageParser<TResponse> responses)
        where TRequest : class, IMessage<TRequest>
        where TResponse : class, IMessage<TResponse>
    {
        var service = request.File.Services.Single();
        return new(MethodType.Unary, service.FullName, service.Methods.Single().Name, Marshaller(requests), Marshaller(responses));
    }

    private static Marshaller<T> Marshaller<T>(MessageParser<T> parser)
        where T : class, IMessage<T> =>
        Marshallers.Create<T>(
            (message, context) =>
            {
                context.SetPayloadLength(message.CalculateSize());
                message.WriteTo(context.GetBufferWriter());
                context.Complete();
            },
            context =>
            {
                try
                {
                    return parser.ParseFrom(context.PayloadAsReadOnlySequence());
                }
                catch (InvalidProtocolBufferException ex)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
                }
            });

    /// <summary>
    /// <paramref name="method"/> as the server takes it: a request with more records than <paramref name="maxRows"/> (the
    /// ingest queue's capacity), or that would take more than <paramref name="maxExpansion"/> times its size parsed
    /// (<see cref="IngestOptions.OtlpMaxExpansion"/>), is refused with RESOURCE_EXHAUSTED on its bytes, before it is parsed
    /// (parsing builds every record; <see cref="OtlpRecords"/>, <see cref="OtlpParseCost"/>), and fields this version
    /// doesn't know are dropped rather than kept.
    /// </summary>
    internal static Method<TRequest, TResponse> Capped<TRequest, TResponse>(
        Method<TRequest, TResponse> method, int maxRows, int maxExpansion, IngestMetrics metrics, OtlpParseRefusals refusals)
        where TRequest : class, IMessage<TRequest>, new()
        where TResponse : class, IMessage<TResponse> =>
        new(method.Type, method.ServiceName, method.Name, Marshallers.Create<TRequest>(
            method.RequestMarshaller.ContextualSerializer,
            context =>
            {
                try
                {
                    return OtlpPayload.ParseProtobuf<TRequest>(context.PayloadAsReadOnlySequence(), maxRows, maxExpansion);
                }
                catch (InvalidEventException ex)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
                }
                catch (TooManyRowsException ex)
                {
                    metrics.TooManyRecords();
                    throw new RpcException(new Status(StatusCode.ResourceExhausted, ex.Message));
                }
                catch (TooLargeToParseException ex)
                {
                    refusals.Refused(OtlpParseRefusals.Signal<TRequest>(), ex);
                    throw new RpcException(new Status(StatusCode.ResourceExhausted, ex.Message));
                }
            }), method.ResponseMarshaller);

    private static RpcException TooLarge() => new(new Status(StatusCode.ResourceExhausted, "Received message exceeds the maximum configured message size."));

    private sealed class BoundedGzipProvider(int limit) : ICompressionProvider
    {
        public string EncodingName => "gzip";

        public Stream CreateCompressionStream(Stream stream, CompressionLevel? compressionLevel) =>
            new GZipStream(stream, compressionLevel ?? CompressionLevel.Fastest, leaveOpen: true);

        public Stream CreateDecompressionStream(Stream stream) => new BoundedReadStream(new GZipStream(stream, CompressionMode.Decompress), limit);
    }

    /// <summary>Reads <paramref name="inner"/>, failing with RESOURCE_EXHAUSTED past <paramref name="limit"/> bytes and INVALID_ARGUMENT on bad gzip.</summary>
    private sealed class BoundedReadStream(Stream inner, long limit) : Stream
    {
        private long _read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            try
            {
                return Count(inner.Read(buffer));
            }
            catch (InvalidDataException ex)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return Count(await inner.ReadAsync(buffer, cancellationToken));
            }
            catch (InvalidDataException ex)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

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

        private int Count(int read) => (_read += read) > limit ? throw TooLarge() : read;
    }
}

/// <summary>The OTLP/gRPC service; its methods are bound by <see cref="Methods"/> (no generated base class).</summary>
public sealed class OtlpGrpcService
{
    private static async Task<ExportLogsServiceResponse> ExportLogsAsync(ExportLogsServiceRequest request, ServerCallContext call)
    {
        var (response, failure) = await OtlpEndpoints.ExportLogsAsync(call.GetHttpContext(), request, call.CancellationToken);
        return response ?? throw Error(failure!);
    }

    private static async Task<ExportTraceServiceResponse> ExportTracesAsync(ExportTraceServiceRequest request, ServerCallContext call)
    {
        var (response, failure) = await OtlpEndpoints.ExportTracesAsync(call.GetHttpContext(), request, call.CancellationToken);
        return response ?? throw Error(failure!);
    }

    private static async Task<ExportMetricsServiceResponse> ExportMetricsAsync(ExportMetricsServiceRequest request, ServerCallContext call)
    {
        var (response, failure) = await OtlpEndpoints.ExportMetricsAsync(call.GetHttpContext(), request, call.CancellationToken);
        return response ?? throw Error(failure!);
    }

    private static async Task<ExportProfilesServiceResponse> ExportProfilesAsync(ExportProfilesServiceRequest request, ServerCallContext call)
    {
        var (response, failure) = await OtlpEndpoints.ExportProfilesAsync(call.GetHttpContext(), request, call.CancellationToken);
        return response ?? throw Error(failure!);
    }

    private static RpcException Error(StoreFailure failure) => new(new Status(
        failure.StatusCode switch
        {
            StatusCodes.Status413PayloadTooLarge or StatusCodes.Status507InsufficientStorage => StatusCode.ResourceExhausted,
            // Not RESOURCE_EXHAUSTED: without RetryInfo, exporters treat that as permanent and drop the data.
            StatusCodes.Status429TooManyRequests or StatusCodes.Status503ServiceUnavailable => StatusCode.Unavailable,
            _ => StatusCode.Internal,
        },
        failure.Title));

    internal sealed class Methods(IngestQueue queue, IOptions<IngestOptions> options, IngestMetrics metrics, OtlpParseRefusals refusals) : IServiceMethodProvider<OtlpGrpcService>
    {
        public void OnServiceMethodDiscovery(ServiceMethodProviderContext<OtlpGrpcService> context)
        {
            var expansion = options.Value.OtlpMaxExpansion;
            context.AddUnaryMethod(OtlpGrpc.Capped(OtlpGrpc.ExportLogs, queue.Capacity, expansion, metrics, refusals), [], (_, request, call) => ExportLogsAsync(request, call));
            context.AddUnaryMethod(OtlpGrpc.Capped(OtlpGrpc.ExportTraces, queue.Capacity, expansion, metrics, refusals), [], (_, request, call) => ExportTracesAsync(request, call));
            context.AddUnaryMethod(OtlpGrpc.Capped(OtlpGrpc.ExportMetrics, queue.Capacity, expansion, metrics, refusals), [], (_, request, call) => ExportMetricsAsync(request, call));
            context.AddUnaryMethod(OtlpGrpc.Capped(OtlpGrpc.ExportProfiles, queue.Capacity, expansion, metrics, refusals), [], (_, request, call) => ExportProfilesAsync(request, call));
        }
    }
}
