using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using TellTail.Core.Pipelines;
using TellTail.Ingest.Pipelines;

namespace TellTail.Server;

/// <summary>Ingest throughput and queue metrics (meter <see cref="MeterName"/>).</summary>
public sealed class IngestMetrics
{
    public const string MeterName = "TellTail.Ingest";

    private readonly Meter _meter;
    private readonly Counter<long> _committed;
    private readonly Counter<long> _failed;
    private readonly Counter<long> _rejected;
    private readonly Histogram<long> _batchSize;
    private readonly Histogram<double> _commitDuration;
    private readonly Counter<long> _gelfChunksDropped;
    private readonly Counter<long> _filtered;
    private readonly Counter<long> _processorRuns;
    private readonly Counter<long> _processorMatches;
    private readonly Counter<long> _processorFailures;
    private readonly Histogram<double> _processorDuration;
    private readonly Counter<long> _processorTimeouts;
    private readonly Counter<long> _pipelineOutOfTime;

    public IngestMetrics(IMeterFactory meterFactory)
    {
        _meter = meterFactory.Create(MeterName);
        _committed = _meter.CreateCounter<long>("telltail.ingest.records.committed", "{record}", "Records (events or spans) durably stored.");
        _failed = _meter.CreateCounter<long>("telltail.ingest.records.failed", "{record}", "Records whose batch failed to store.");
        _rejected = _meter.CreateCounter<long>("telltail.ingest.requests.rejected", "{request}", "Requests refused because the queue was full.");
        _batchSize = _meter.CreateHistogram<long>("telltail.ingest.batch.size", "{record}", "Records per committed batch.");
        _commitDuration = _meter.CreateHistogram<double>("telltail.ingest.commit.duration", "s", "Time to store one batch.");
        Syslog = new ListenerMetrics(_meter, "syslog", "Syslog", truncates: true);
        Gelf = new ListenerMetrics(_meter, "gelf", "GELF", truncates: false);
        _gelfChunksDropped = _meter.CreateCounter<long>(
            "telltail.ingest.gelf.chunks.dropped", "{chunk}", "Chunks of chunked GELF UDP messages ignored while reassembling.");
        _filtered = _meter.CreateCounter<long>(
            "telltail.ingest.events.filtered", "{event}", "Events dropped at ingest by the global or an API key's ingest filters.");
        _processorRuns = _meter.CreateCounter<long>(
            "telltail.ingest.pipeline.processor.runs", "{event}", "Events a parsing pipeline processor ran on (its condition matched, or it has none).");
        _processorMatches = _meter.CreateCounter<long>(
            "telltail.ingest.pipeline.processor.matches", "{event}", "Events a parsing pipeline processor changed as asked (its pattern matched, its JSON parsed, ...).");
        _processorFailures = _meter.CreateCounter<long>(
            "telltail.ingest.pipeline.processor.failures", "{event}", "Events a parsing pipeline processor failed on (the event is kept and tagged).");
        _processorDuration = _meter.CreateHistogram<double>(
            "telltail.ingest.pipeline.processor.duration", "s", "Time a parsing pipeline processor took on one batch, its condition included.");
        _processorTimeouts = _meter.CreateCounter<long>(
            "telltail.ingest.pipeline.processor.timeouts", "{event}", "Events on which a parsing pipeline processor's pattern took too long (counted as failures too).");
        _pipelineOutOfTime = _meter.CreateCounter<long>(
            "telltail.ingest.pipeline.budget_exceeded", "{event}", "Events whose parsing pipeline time budget ran out: the processors left didn't run on them.");
    }

    /// <param name="scope"><c>global</c> or <c>key</c> (the list that dropped them), recorded as the <c>scope</c> tag.</param>
    /// <param name="mode">
    /// <c>drop</c> (a drop filter matched) or <c>keep</c> (keep filters exist and none matched), recorded as the <c>mode</c> tag.
    /// </param>
    internal void Filtered(string scope, string mode, int events) =>
        _filtered.Add(events, new KeyValuePair<string, object?>("scope", scope), new KeyValuePair<string, object?>("mode", mode));

    /// <summary>
    /// Records one batch's counts for each processor of <paramref name="pipeline"/>, tagged <c>pipeline</c> (<c>global</c> or
    /// <c>key</c>), <c>processor</c> (its position) and <c>type</c>; <c>key</c> series add up every key's pipeline (no key id,
    /// to keep the number of series bounded).
    /// </summary>
    internal void PipelineRan(CompiledPipeline pipeline, PipelineCounters counters)
    {
        if (counters.OutOfTime > 0)
        {
            _pipelineOutOfTime.Add(counters.OutOfTime, new KeyValuePair<string, object?>("pipeline", pipeline.Name));
        }

        for (var i = 0; i < pipeline.Processors.Count; i++)
        {
            if (counters.Ticks[i] == 0 && counters.Runs[i] == 0)
            {
                continue;
            }

            var processor = pipeline.Processors[i];
            var tags = new TagList
            {
                { "pipeline", pipeline.Name },
                { "processor", Position(processor.Index) },
                { "type", processor.Type },
            };
            if (counters.Runs[i] > 0)
            {
                _processorRuns.Add(counters.Runs[i], tags);
            }

            if (counters.Matches[i] > 0)
            {
                _processorMatches.Add(counters.Matches[i], tags);
            }

            if (counters.Failures[i] > 0)
            {
                _processorFailures.Add(counters.Failures[i], tags);
            }

            if (counters.Timeouts[i] > 0)
            {
                _processorTimeouts.Add(counters.Timeouts[i], tags);
            }

            _processorDuration.Record(Stopwatch.GetElapsedTime(0, counters.Ticks[i]).TotalSeconds, tags);
        }

        static string Position(int index) => index < Positions.Length ? Positions[index] : index.ToString(CultureInfo.InvariantCulture);
    }

    private static readonly string[] Positions =
        [.. Enumerable.Range(0, Pipeline.MaxGlobalProcessors).Select(i => i.ToString(CultureInfo.InvariantCulture))];

    /// <summary><c>telltail.ingest.syslog.*</c>.</summary>
    internal ListenerMetrics Syslog { get; }

    /// <summary><c>telltail.ingest.gelf.*</c>.</summary>
    internal ListenerMetrics Gelf { get; }

    /// <param name="reason"><c>duplicate</c>, <c>invalid</c> or <c>full</c> (no room even with every other message dropped), recorded as the <c>reason</c> tag.</param>
    internal void GelfChunkDropped(string reason) => _gelfChunksDropped.Add(1, new KeyValuePair<string, object?>("reason", reason));

    internal void ObserveQueueDepth(Func<long> depth) =>
        _meter.CreateObservableGauge("telltail.ingest.queue.depth", depth, "{event}", "Events queued or being committed.");

    /// <param name="signal"><c>logs</c>, <c>traces</c> or <c>metrics</c>, recorded as the <c>signal</c> tag.</param>
    internal void Committed(string signal, int records, TimeSpan duration)
    {
        var tag = new KeyValuePair<string, object?>("signal", signal);
        _committed.Add(records, tag);
        _batchSize.Record(records, tag);
        _commitDuration.Record(duration.TotalSeconds, tag);
    }

    internal void Failed(string signal, int records) => _failed.Add(records, new KeyValuePair<string, object?>("signal", signal));

    internal void Rejected() => _rejected.Add(1);
}

/// <summary>
/// The metrics of one network ingest format (<see cref="NetworkListeners{TOptions}"/>):
/// <c>telltail.ingest.&lt;format&gt;.messages.received</c>, <c>.messages.truncated</c> (formats that cut long messages),
/// <c>.messages.dropped</c>, <c>.connections</c> and <c>.connections.refused</c>.
/// </summary>
internal sealed class ListenerMetrics
{
    private readonly Counter<long> _received;
    private readonly Counter<long>? _truncated;
    private readonly Counter<long> _dropped;
    private readonly UpDownCounter<long> _connections;
    private readonly Counter<long> _refused;

    public ListenerMetrics(Meter meter, string format, string label, bool truncates)
    {
        var prefix = $"telltail.ingest.{format}";
        _received = meter.CreateCounter<long>($"{prefix}.messages.received", "{message}", $"{label} messages received.");
        if (truncates)
        {
            _truncated = meter.CreateCounter<long>($"{prefix}.messages.truncated", "{message}", $"{label} messages cut to the listener's MaxMessageSize.");
        }

        _dropped = meter.CreateCounter<long>($"{prefix}.messages.dropped", "{message}", $"{label} messages received but not stored.");
        _connections = meter.CreateUpDownCounter<long>($"{prefix}.connections", "{connection}", $"Open {label} TCP and TLS connections.");
        _refused = meter.CreateCounter<long>(
            $"{prefix}.connections.refused", "{connection}", $"{label} connections closed on arrival because the listener had MaxConnections open.");
    }

    /// <param name="protocol"><c>udp</c>, <c>tcp</c> or <c>tls</c>, recorded as the <c>protocol</c> tag.</param>
    public void Received(string protocol, bool truncated = false)
    {
        var tag = new KeyValuePair<string, object?>("protocol", protocol);
        _received.Add(1, tag);
        if (truncated)
        {
            _truncated?.Add(1, tag);
        }
    }

    /// <summary>Several messages received at once (e.g. chunked messages dropped incomplete).</summary>
    public void Received(string protocol, int messages) => _received.Add(messages, new KeyValuePair<string, object?>("protocol", protocol));

    /// <param name="reason">Why (<c>queue_full</c>, <c>error</c>, <c>shutdown</c>, or the format's own), recorded as the <c>reason</c> tag.</param>
    public void Dropped(string reason, int messages) => _dropped.Add(messages, new KeyValuePair<string, object?>("reason", reason));

    public void Connection(string protocol, int delta) => _connections.Add(delta, new KeyValuePair<string, object?>("protocol", protocol));

    public void Refused(string protocol) => _refused.Add(1, new KeyValuePair<string, object?>("protocol", protocol));
}
