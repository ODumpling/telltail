using Microsoft.Extensions.Options;
using System.Globalization;
using TellTail.Alerts;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Net;
using TellTail.Core.Profiles;
using TellTail.Core.Traces;
using TellTail.Ingest.Pipelines;

namespace TellTail.Server;

/// <summary>
/// Ingest endpoints → bounded <see cref="IngestQueue"/> → <see cref="BatchWriter"/> → <see cref="IEventStore"/> /
/// <see cref="ISpanStore"/> / <see cref="IMetricStore"/> / <see cref="IProfileStore"/>.
/// </summary>
public static class IngestPipeline
{
    public static IHostApplicationBuilder AddIngestPipeline(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<IngestOptions>()
            .BindConfiguration(IngestOptions.SectionName)
            .Validate(
                o => o.QueueCapacity > 0 && o.BatchSize > 0 && o.BatchDelay >= TimeSpan.Zero
                    && o.BatchDelay <= TimeSpan.FromMinutes(1) && o.RetryAfter >= TimeSpan.Zero && o.OtlpMaxExpansion >= 0
                    && o.MaxRecordsPerSecond >= 0 && o.MaxBytesPerSecond >= 0,
                "Ingest: QueueCapacity and BatchSize must be positive, BatchDelay within 0..1 minute, RetryAfter, OtlpMaxExpansion, MaxRecordsPerSecond and MaxBytesPerSecond not negative.")
            .ValidateOnStart();
        builder.Services.AddMetrics();
        builder.Services.AddSingleton<IngestMetrics>();
        builder.Services.AddSingleton<OtlpParseRefusals>();
        builder.Services.AddSingleton<IngestQueue>();
        builder.Services.AddSingleton<IngestRedaction>();
        builder.Services.AddSingleton<IngestFilters>();
        builder.Services.AddOptions<EnrichmentOptions>()
            .BindConfiguration(EnrichmentOptions.SectionName)
            .Validate(
                o => o.GeoIp.CheckInterval >= TimeSpan.FromSeconds(1) && o.GeoIp.CheckInterval <= TimeSpan.FromDays(1),
                "Enrichment: GeoIp:CheckInterval must be 1 second to 1 day.")
            .ValidateOnStart();
        builder.Services.AddSingleton<GeoIpDatabases>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<GeoIpDatabases>());
        builder.Services.AddSingleton<UserAgents>();
        builder.Services.AddSingleton<LookupTableCache>();
        builder.Services.AddSingleton(sp => new PipelineServices(
            sp.GetRequiredService<GeoIpDatabases>(), sp.GetRequiredService<UserAgents>(), sp.GetRequiredService<LookupTableCache>()));
        builder.Services.AddSingleton<ParsingPipelines>();
        // The pull inputs (Kafka, object storage): where they store, and how they are doing.
        builder.Services.AddSingleton<IInputSink, InputSink>();
        builder.Services.AddSingleton<InputStatuses>();
        builder.Services.AddHealthChecks().AddCheck<InputHealthCheck>("inputs");
        builder.Services.AddScoped<PipelineEnrichment>();
        builder.AddEventForwarding();
        builder.Services.AddSingleton<ErrorGroupTracker>();
        builder.Services.AddSingleton<ICommittedEventsListener>(sp => sp.GetRequiredService<ErrorGroupTracker>());
        builder.Services.AddSingleton<ICommittedSpansListener>(sp => sp.GetRequiredService<ErrorGroupTracker>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ErrorGroupTracker>());
        builder.Services.AddHostedService<BatchWriter>();
        builder.ExportMeter(IngestMetrics.MeterName);
        return builder;
    }

    /// <summary>
    /// <see cref="EventForwarder"/>, registered before the <see cref="BatchWriter"/> so it stops after it: the last batches
    /// the writer commits while stopping are still queued for forwarding.
    /// </summary>
    private static void AddEventForwarding(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<ForwardingOptions>()
            .BindConfiguration(ForwardingOptions.SectionName)
            .Validate(
                o => o.MaxQueueBytes >= ForwardingOptions.MinQueueBytes && o.MaxBatchEvents > 0 && o.MaxBatchBytes > 0
                    && o.RequestTimeout > TimeSpan.Zero && o.RetryDelay > TimeSpan.Zero && o.MaxRetryDelay >= o.RetryDelay,
                "Forwarding: MaxQueueBytes must be at least 1048576 (1 MiB); MaxBatchEvents, MaxBatchBytes, RequestTimeout and RetryDelay positive; and MaxRetryDelay at least RetryDelay.")
            .ValidateOnStart();
        // A tenant's Admin may be someone the operator doesn't trust with the server's network: its outputs reach what its
        // webhooks may (Alerts:Webhook), and no proxy of the server's.
        var guarded = builder.Tenant() is not null;
        builder.Services.AddKeyedSingleton<HttpMessageHandler>(ForwardingSender.HandlerKey, (sp, _) => ForwardingSender.CreateHandler(
            guarded ? new OutboundAddressPolicy(sp.GetRequiredService<IOptions<AlertOptions>>().Value.Webhook, "Alerts:Webhook", "webhooks and forwarding") : null));
        builder.Services.AddSingleton<ForwardingSender>();
        builder.Services.AddSingleton<ForwardingMetrics>();
        builder.Services.AddSingleton<EventForwarder>();
        builder.Services.AddSingleton<ICommittedEventsListener>(sp => sp.GetRequiredService<EventForwarder>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<EventForwarder>());
        builder.ExportMeter(ForwardingMetrics.MeterName);
    }

    /// <summary>
    /// Queues <paramref name="events"/> and waits until they are durably stored. Returns <c>null</c> once stored
    /// (or when there is nothing to store), else the error response: 429 + <c>Retry-After</c> when the queue is full or
    /// <c>Ingest:MaxRecordsPerSecond</c> is used up,
    /// 413 when the request alone exceeds the queue, 503 when shutting down, 507 past <c>Storage:MaxBytes</c>, 500 when
    /// storing failed.
    /// </summary>
    public static async Task<IResult?> StoreAsync(
        this HttpContext http, IReadOnlyList<LogEvent> events, CancellationToken cancellationToken) =>
        await http.TryStoreAsync(events, cancellationToken) is { } failure
            ? TypedResults.Problem(statusCode: failure.StatusCode, title: failure.Title)
            : null;

    /// <summary>
    /// <see cref="StoreAsync"/> for endpoints with their own error format: returns the failure's status and title
    /// (<c>Retry-After</c> is already set), or <c>null</c> once stored.
    /// </summary>
    /// <remarks>
    /// Parsing pipelines (<see cref="ParsingPipelines"/>), ingest filters (<see cref="IngestFilters"/>) and then redaction
    /// rules (<see cref="IngestRedaction"/>) are applied here, so every ingest format and live tail see parsed, filtered,
    /// redacted events; filtered events still count as accepted. The syslog and GELF listeners and plugins, which have no
    /// request, apply the global pipeline, filters and default rules themselves (<see cref="NetworkListeners{TOptions}"/>).
    /// </remarks>
    public static async Task<StoreFailure?> TryStoreAsync(
        this HttpContext http, IReadOnlyList<LogEvent> events, CancellationToken cancellationToken)
    {
        if (events.Count == 0)
        {
            return null;
        }

        var key = http.GetApiKey();
        events = await http.RequestServices.GetRequiredService<ParsingPipelines>().ApplyAsync(events, key, cancellationToken);
        events = await http.RequestServices.GetRequiredService<IngestFilters>().ApplyAsync(events, key, cancellationToken);
        if (events.Count == 0)
        {
            return null;
        }

        var redacted = (await http.RedactorAsync(cancellationToken)).Apply(events);
        return await http.TryStoreAsync(queue => (queue.TryEnqueue(redacted, out var committed), committed), "events", cancellationToken);
    }

    /// <summary><see cref="TryStoreAsync(HttpContext, IReadOnlyList{LogEvent}, CancellationToken)"/> for spans.</summary>
    public static async Task<StoreFailure?> TryStoreAsync(
        this HttpContext http, IReadOnlyList<Span> spans, CancellationToken cancellationToken)
    {
        if (spans.Count == 0)
        {
            return null;
        }

        var redacted = (await http.RedactorAsync(cancellationToken)).Apply(spans);
        return await http.TryStoreAsync(queue => (queue.TryEnqueue(redacted, out var committed), committed), "spans", cancellationToken);
    }

    /// <summary><see cref="TryStoreAsync(HttpContext, IReadOnlyList{LogEvent}, CancellationToken)"/> for metric data points.</summary>
    public static async Task<StoreFailure?> TryStoreAsync(
        this HttpContext http, IReadOnlyList<MetricPoint> points, CancellationToken cancellationToken)
    {
        if (points.Count == 0)
        {
            return null;
        }

        var redacted = (await http.RedactorAsync(cancellationToken)).Apply(points);
        return await http.TryStoreAsync(queue => (queue.TryEnqueue(redacted, out var committed), committed), "data points", cancellationToken);
    }

    /// <summary>
    /// <see cref="TryStoreAsync(HttpContext, IReadOnlyList{LogEvent}, CancellationToken)"/> for profile samples (redaction
    /// applies to their labels and resource); rows that redaction makes the same are merged (<see cref="ProfileSample.Merge"/>).
    /// </summary>
    public static async Task<StoreFailure?> TryStoreAsync(
        this HttpContext http, IReadOnlyList<ProfileSample> samples, CancellationToken cancellationToken)
    {
        if (samples.Count == 0)
        {
            return null;
        }

        var redacted = (await http.RedactorAsync(cancellationToken)).Apply(samples);
        var rows = ReferenceEquals(redacted, samples) ? samples : ProfileSample.Merge(redacted);
        return await http.TryStoreAsync(queue => (queue.TryEnqueue(rows, out var committed), committed), "profile samples", cancellationToken);
    }

    /// <summary>
    /// Most rows one request may build: the ingest queue's capacity, as a larger request could never be queued. Ingest
    /// parsers refuse a request at the first row past it (<see cref="Ingest.TooManyRowsException"/>), before the rest are built;
    /// OTLP requests are counted on their bytes, before they are parsed (<see cref="Ingest.Otlp.OtlpRecords"/>).
    /// </summary>
    public static int MaxIngestRows(this HttpContext http) => http.RequestServices.GetRequiredService<IngestQueue>().Capacity;

    /// <summary>
    /// Most an OTLP request may take parsed, as a multiple of its size (<see cref="IngestOptions.OtlpMaxExpansion"/>; 0 for no
    /// limit): a request past it is refused on its bytes, before it is parsed (<see cref="Ingest.Otlp.OtlpParseCost"/>).
    /// </summary>
    public static int OtlpMaxExpansion(this HttpContext http) => http.RequestServices.GetRequiredService<IOptions<IngestOptions>>().Value.OtlpMaxExpansion;

    /// <summary>
    /// A request refused for more than <see cref="MaxIngestRows"/> rows: 413, as when the queue refuses it, counted in
    /// <c>telltail.ingest.requests.too_many_records</c>.
    /// </summary>
    public static StoreFailure TooManyRows(this HttpContext http, string message)
    {
        http.RequestServices.GetRequiredService<IngestMetrics>().TooManyRecords();
        return new(StatusCodes.Status413PayloadTooLarge, message);
    }

    private static ValueTask<Ingest.Redaction.Redactor> RedactorAsync(this HttpContext http, CancellationToken cancellationToken) =>
        http.RequestServices.GetRequiredService<IngestRedaction>().GetAsync(http.GetApiKey(), cancellationToken);

    private static async Task<StoreFailure?> TryStoreAsync(
        this HttpContext http, Func<IngestQueue, (EnqueueResult, Task)> enqueue, string what, CancellationToken cancellationToken)
    {
        var services = http.RequestServices;
        var queue = services.GetRequiredService<IngestQueue>();
        var (result, committed) = enqueue(queue);
        switch (result)
        {
            case EnqueueResult.Full:
                services.GetRequiredService<IngestMetrics>().Rejected();
                SetRetryAfter(http);
                return new(StatusCodes.Status429TooManyRequests, "Ingest queue is full; retry later.");
            case EnqueueResult.Throttled:
                services.GetRequiredService<IngestMetrics>().Throttled("records");
                http.Response.Headers.RetryAfter = queue.Records!.RetryAfterHeader();
                return new(StatusCodes.Status429TooManyRequests, IngestRateLimit.Title);
            case EnqueueResult.OverLimit:
                return new(StatusCodes.Status507InsufficientStorage, StorageQuota.Message);
            case EnqueueResult.TooLarge:
                return http.TooManyRows(Ingest.TooManyRowsException.Describe(what, queue.Capacity));
            case EnqueueResult.Closed:
                SetRetryAfter(http);
                return new(StatusCodes.Status503ServiceUnavailable, "Server is shutting down.");
        }

        try
        {
            // The records are stored even if the client goes away; only the wait is cancelled.
            await committed.WaitAsync(cancellationToken);
            return null;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new(StatusCodes.Status500InternalServerError, $"The {what} could not be stored.");
        }
    }

    private static void SetRetryAfter(HttpContext http)
    {
        var retryAfter = http.RequestServices.GetRequiredService<IOptions<IngestOptions>>().Value.RetryAfter;
        var seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
        http.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>Why a batch was not stored: the HTTP status and a short title.</summary>
public sealed record StoreFailure(int StatusCode, string Title);
