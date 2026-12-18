using System.Diagnostics.Metrics;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Net;
using TellTail.Data.Forwarding;

namespace TellTail.Server;

/// <summary>An output's settings as one node uses them (the API key included).</summary>
public sealed record OutputSettings(
    int Id, string Name, ForwardingKind Kind, string Url, string? ApiKey, string? ApiKeyHeader, string? Filter, bool Enabled, int? PluginInstanceId = null)
{
    public static OutputSettings From(ForwardingOutput output) =>
        new(output.Id, output.Name, output.Kind, output.Url, output.ApiKey, output.ApiKeyHeader, output.Filter, output.Enabled, output.PluginInstanceId);

    public ShippingTarget Target => new(Kind == ForwardingKind.Otlp ? ShippingKind.Otlp : ShippingKind.Clef, Url, ApiKey, ApiKeyHeader);
}

/// <summary>
/// POSTs batches of events to forwarding outputs (<see cref="ShippingSender"/>): no redirects, no cookies, a timeout per
/// request (<see cref="ForwardingOptions.RequestTimeout"/>). The connection handler is the keyed
/// <see cref="HttpMessageHandler"/> <see cref="HandlerKey"/> (tests replace it). Plugin outputs get the batch over their
/// connection instead (<see cref="PluginSupervisor.SendEventsAsync"/>).
/// </summary>
public sealed class ForwardingSender(
    [FromKeyedServices(ForwardingSender.HandlerKey)] HttpMessageHandler handler, IOptions<ForwardingOptions> options, PluginSupervisor plugins, TimeProvider time)
    : IDisposable
{
    public const string HandlerKey = "TellTail.Forwarding";

    /// <summary>The header an API key goes in when the output names none (as <c>Bearer &lt;key&gt;</c>).</summary>
    public const string DefaultApiKeyHeader = ShippingSender.DefaultApiKeyHeader;

    private readonly ShippingSender _sender = new(handler, options.Value.RequestTimeout, time, "TellTail-Forwarding/1.0");

    /// <param name="policy">Which addresses outputs may reach (a tenant's), through no proxy; null: any, as the operator's own.</param>
    public static SocketsHttpHandler CreateHandler(OutboundAddressPolicy? policy = null)
    {
        var handler = ShippingSender.CreateHandler();
        if (policy is not null)
        {
            // A proxy would be the one to connect, past the check.
            handler.UseProxy = false;
            handler.ConnectCallback = (context, cancellationToken) => OutboundConnection.ConnectAsync(policy, context, cancellationToken);
        }

        return handler;
    }

    public Task<SendResult> SendAsync(OutputSettings output, IReadOnlyList<LogEvent> events, CancellationToken cancellationToken) =>
        output.Kind == ForwardingKind.Plugin
            ? output.PluginInstanceId is { } instance
                ? plugins.SendEventsAsync(instance, events, cancellationToken)
                : Task.FromResult(new SendResult(SendOutcome.Failed, "The output has no plugin instance."))
            : _sender.SendAsync(output.Target, events, cancellationToken);

    public void Dispose() => _sender.Dispose();
}

/// <summary>
/// Forwarding metrics (meter <see cref="MeterName"/>), tagged <c>output</c> (the output's name): events sent, failed
/// requests, dropped events (<c>reason</c>) and each output's queue on this node.
/// </summary>
public sealed class ForwardingMetrics
{
    public const string MeterName = "TellTail.Forwarding";

    private readonly Meter _meter;
    private readonly Counter<long> _sent;
    private readonly Counter<long> _failed;
    private readonly Counter<long> _dropped;

    public ForwardingMetrics(IMeterFactory meterFactory)
    {
        _meter = meterFactory.Create(MeterName);
        _sent = _meter.CreateCounter<long>("telltail.forwarding.events.sent", "{event}", "Events an output accepted.");
        _failed = _meter.CreateCounter<long>("telltail.forwarding.requests.failed", "{request}", "Requests to an output that failed (retried).");
        _dropped = _meter.CreateCounter<long>("telltail.forwarding.events.dropped", "{event}", "Events not forwarded to an output.");
    }

    internal void Sent(string output, int events) => _sent.Add(events, Tag(output));

    internal void Failed(string output) => _failed.Add(1, Tag(output));

    /// <param name="reason">
    /// <c>queue_full</c> (the queue's size limit, or the hand-off to it: then counted for every enabled output, before its
    /// filter), <c>rejected</c> (413 for a single event, or a batch a plugin output refused for good),
    /// <c>filter_error</c> (the output's filter is invalid or failed on the event), <c>error</c> (the queue couldn't be
    /// written or read) or <c>damaged</c> (a torn or corrupt record in the queue); the <c>reason</c> tag.
    /// </param>
    internal void Dropped(string output, string reason, long events)
    {
        if (events > 0)
        {
            _dropped.Add(events, Tag(output), new KeyValuePair<string, object?>("reason", reason));
        }
    }

    /// <summary>Gauges read from <paramref name="queues"/> (each output's name, queued bytes, queued events and lag in seconds).</summary>
    internal void ObserveQueues(Func<IEnumerable<(string Output, long Bytes, long Events, double Lag)>> queues)
    {
        _meter.CreateObservableGauge(
            "telltail.forwarding.queue.bytes", () => queues().Select(q => new Measurement<long>(q.Bytes, Tag(q.Output))), "By",
            "Disk space of an output's queue on this node.");
        _meter.CreateObservableGauge(
            "telltail.forwarding.queue.events", () => queues().Select(q => new Measurement<long>(q.Events, Tag(q.Output))), "{event}",
            "Events queued for an output on this node.");
        _meter.CreateObservableGauge(
            "telltail.forwarding.lag", () => queues().Select(q => new Measurement<double>(q.Lag, Tag(q.Output))), "s",
            "Age of the oldest event queued for an output on this node (0 when none).");
    }

    private static KeyValuePair<string, object?> Tag(string output) => new("output", output);
}
