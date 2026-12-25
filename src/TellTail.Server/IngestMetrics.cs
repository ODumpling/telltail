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
    private readonly Counter<long> _throttled;
    private readonly Counter<long> _tooManyRecords;
    private readonly Counter<long> _tooLargeToParse;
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
    private readonly Counter<long> _fingerprintFailed;
    private readonly Counter<long> _patternFailed;

    public IngestMetrics(IMeterFactory meterFactory)
    {
        _meter = meterFactory.Create(MeterName);
        _committed = _meter.CreateCounter<long>("telltail.ingest.records.committed", "{record}", "Records (events or spans) durably stored.");
        _failed = _meter.CreateCounter<long>("telltail.ingest.records.failed", "{record}", "Records whose batch failed to store.");
        _rejected = _meter.CreateCounter<long>("telltail.ingest.requests.rejected", "{request}", "Requests refused because the queue was full.");
        _throttled = _meter.CreateCounter<long>(
            "telltail.ingest.requests.throttled", "{request}",
            "HTTP and gRPC ingest requests refused (429, gRPC UNAVAILABLE) by Ingest:MaxRecordsPerSecond (limit=records) or Ingest:MaxBytesPerSecond (limit=bytes).");
        _tooManyRecords = _meter.CreateCounter<long>(
            "telltail.ingest.requests.too_many_records", "{request}", "Requests refused (413, gRPC RESOURCE_EXHAUSTED) for more records than the ingest queue holds.");
        _tooLargeToParse = _meter.CreateCounter<long>(
            "telltail.ingest.requests.too_large_to_parse", "{request}", "OTLP requests refused (413, gRPC RESOURCE_EXHAUSTED) for taking more memory once parsed than Ingest:OtlpMaxExpansion allows.");
        _batchSize = _meter.CreateHistogram<long>("telltail.ingest.batch.size", "{record}", "Records per committed batch.");
        _commitDuration = _meter.CreateHistogram<double>("telltail.ingest.commit.duration", "s", "Time to store one batch.");
        Syslog = new ListenerMetrics(_meter, "syslog", "Syslog", truncates: true);
        Gelf = new ListenerMetrics(_meter, "gelf", "GELF", truncates: false);
        Kafka = new KafkaInputMetrics(_meter);
        S3 = new S3InputMetrics(_meter);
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
        _fingerprintFailed = _meter.CreateCounter<long>(
            "telltail.ingest.fingerprint.failed", "{record}", "Events or spans stored without an error group because working out their fingerprint failed.");
        _patternFailed = _meter.CreateCounter<long>(
            "telltail.ingest.pattern.failed", "{event}", "Events stored without a log pattern because working out their pattern failed.");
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

    /// <summary><c>telltail.ingest.kafka.*</c>.</summary>
    internal KafkaInputMetrics Kafka { get; }

    /// <summary><c>telltail.ingest.s3.*</c>.</summary>
    internal S3InputMetrics S3 { get; }

    /// <summary><c>telltail.ingest.kafka.lag</c> and <c>telltail.ingest.s3.objects.pending</c>, per input (tag <c>input</c>).</summary>
    internal void ObserveInputBacklogs(InputStatuses statuses)
    {
        _meter.CreateObservableGauge(
            "telltail.ingest.kafka.lag", () => statuses.Backlogs("kafka"), "{message}",
            "Messages not yet read on the partitions this node reads, per Kafka consumer (from the high watermarks last fetched).");
        _meter.CreateObservableGauge(
            "telltail.ingest.s3.objects.pending", () => statuses.Backlogs("s3"), "{object}",
            "Objects the last poll found to read and not yet read, per object storage input (on the leader).");
    }

    /// <param name="reason"><c>duplicate</c>, <c>invalid</c> or <c>full</c> (no room even with every other message dropped), recorded as the <c>reason</c> tag.</param>
    internal void GelfChunkDropped(string reason) => _gelfChunksDropped.Add(1, new KeyValuePair<string, object?>("reason", reason));

    internal void ObserveQueueDepth(Func<long> depth) =>
        _meter.CreateObservableGauge("telltail.ingest.queue.depth", depth, "{event}", "Events queued or being committed.");

    /// <param name="signal"><c>logs</c>, <c>traces</c>, <c>metrics</c> or <c>profiles</c>, recorded as the <c>signal</c> tag.</param>
    internal void Committed(string signal, int records, TimeSpan duration)
    {
        var tag = new KeyValuePair<string, object?>("signal", signal);
        _committed.Add(records, tag);
        _batchSize.Record(records, tag);
        _commitDuration.Record(duration.TotalSeconds, tag);
    }

    internal void Failed(string signal, int records) => _failed.Add(records, new KeyValuePair<string, object?>("signal", signal));

    internal void Rejected() => _rejected.Add(1);

    /// <param name="limit">
    /// <c>records</c> (<see cref="IngestOptions.MaxRecordsPerSecond"/>) or <c>bytes</c> (<see cref="IngestOptions.MaxBytesPerSecond"/>),
    /// recorded as the <c>limit</c> tag.
    /// </param>
    internal void Throttled(string limit) => _throttled.Add(1, new KeyValuePair<string, object?>("limit", limit));

    internal void TooManyRecords() => _tooManyRecords.Add(1);

    /// <param name="signal"><c>logs</c>, <c>traces</c>, <c>metrics</c> or <c>profiles</c>, recorded as the <c>signal</c> tag.</param>
    internal void TooLargeToParse(string signal) => _tooLargeToParse.Add(1, new KeyValuePair<string, object?>("signal", signal));

    /// <param name="signal"><c>logs</c> or <c>traces</c>, recorded as the <c>signal</c> tag.</param>
    internal void FingerprintFailed(string signal) => _fingerprintFailed.Add(1, new KeyValuePair<string, object?>("signal", signal));

    internal void PatternFailed() => _patternFailed.Add(1);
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

/// <summary>
/// The metrics of the Kafka consumers (<see cref="KafkaInputs"/>), each tagged <c>input</c> (the consumer's name):
/// <c>telltail.ingest.kafka.messages.consumed</c>, <c>.bytes</c>, <c>.records.malformed</c>, <c>.events</c> and
/// <c>.failures</c>; <c>.lag</c> is observed from <see cref="InputStatuses"/>.
/// </summary>
internal sealed class KafkaInputMetrics(Meter meter)
{
    private readonly Counter<long> _consumed = meter.CreateCounter<long>(
        "telltail.ingest.kafka.messages.consumed", "{message}", "Kafka messages read (stored or skipped as malformed).");

    private readonly Counter<long> _bytes = meter.CreateCounter<long>("telltail.ingest.kafka.bytes", "By", "Bytes of the Kafka messages read (their values).");

    private readonly Counter<long> _malformed = meter.CreateCounter<long>(
        "telltail.ingest.kafka.records.malformed", "{record}", "Kafka messages, lines of messages or OTLP log records that couldn't be read, skipped.");

    private readonly Counter<long> _events = meter.CreateCounter<long>(
        "telltail.ingest.kafka.events", "{event}", "Events read from Kafka messages (before ingest filters), counted once stored.");

    private readonly Counter<long> _failures = meter.CreateCounter<long>(
        "telltail.ingest.kafka.failures", "{failure}", "Kafka consumer failures: a batch not stored (read again), an offset commit, or the client.");

    public void Consumed(string input, int messages, long bytes)
    {
        var tag = new KeyValuePair<string, object?>("input", input);
        _consumed.Add(messages, tag);
        _bytes.Add(bytes, tag);
    }

    /// <param name="reason"><c>invalid</c> or <c>too_large</c>, recorded as the <c>reason</c> tag.</param>
    public void Malformed(string input, int records, string reason)
    {
        if (records > 0)
        {
            _malformed.Add(records, new KeyValuePair<string, object?>("input", input), new KeyValuePair<string, object?>("reason", reason));
        }
    }

    public void Stored(string input, int events) => _events.Add(events, new KeyValuePair<string, object?>("input", input));

    /// <param name="operation"><c>store</c>, <c>commit</c> or <c>client</c>, recorded as the <c>operation</c> tag.</param>
    public void Failed(string input, string operation) =>
        _failures.Add(1, new KeyValuePair<string, object?>("input", input), new KeyValuePair<string, object?>("operation", operation));
}

/// <summary>
/// The metrics of the object storage inputs (<see cref="S3Inputs"/>), each tagged <c>input</c> (the input's name):
/// <c>telltail.ingest.s3.objects.read</c>, <c>.objects.failed</c>, <c>.bytes</c>, <c>.records.malformed</c>, <c>.events</c>
/// and <c>.failures</c>; <c>.objects.pending</c> is observed from <see cref="InputStatuses"/>.
/// </summary>
internal sealed class S3InputMetrics(Meter meter)
{
    private readonly Counter<long> _read = meter.CreateCounter<long>("telltail.ingest.s3.objects.read", "{object}", "Objects read to their end.");

    private readonly Counter<long> _failed = meter.CreateCounter<long>(
        "telltail.ingest.s3.objects.failed", "{object}",
        "Objects given up as unreadable (not gzip or corrupt, too large, refused, or failing too often): not read again until they change.");

    private readonly Counter<long> _bytes = meter.CreateCounter<long>("telltail.ingest.s3.bytes", "By", "Bytes of objects read, as stored (compressed when they are).");

    private readonly Counter<long> _malformed = meter.CreateCounter<long>(
        "telltail.ingest.s3.records.malformed", "{line}", "Lines of objects that couldn't be read, skipped.");

    private readonly Counter<long> _events = meter.CreateCounter<long>(
        "telltail.ingest.s3.events", "{event}", "Events read from objects (before ingest filters), counted once stored.");

    private readonly Counter<long> _failures = meter.CreateCounter<long>(
        "telltail.ingest.s3.failures", "{failure}",
        "Object storage input failures: listing the bucket, downloading or reading an object (or deleting or moving it), or storing its events.");

    public void Read(string input, long bytes)
    {
        var tag = new KeyValuePair<string, object?>("input", input);
        _read.Add(1, tag);
        _bytes.Add(bytes, tag);
    }

    /// <param name="reason">
    /// <c>corrupt</c> (not gzip, or corrupt), <c>too_large</c> (over <c>MaxObjectBytes</c>), <c>refused</c> (access denied,
    /// archived) or <c>failures</c> (failing too often), recorded as the <c>reason</c> tag.
    /// </param>
    public void GaveUp(string input, string reason) =>
        _failed.Add(1, new KeyValuePair<string, object?>("input", input), new KeyValuePair<string, object?>("reason", reason));

    /// <param name="reason"><c>invalid</c> or <c>too_long</c>, recorded as the <c>reason</c> tag.</param>
    public void Malformed(string input, int lines, string reason)
    {
        if (lines > 0)
        {
            _malformed.Add(lines, new KeyValuePair<string, object?>("input", input), new KeyValuePair<string, object?>("reason", reason));
        }
    }

    public void Stored(string input, int events) => _events.Add(events, new KeyValuePair<string, object?>("input", input));

    /// <param name="operation"><c>list</c>, <c>read</c> or <c>store</c>, recorded as the <c>operation</c> tag.</param>
    public void Failed(string input, string operation) =>
        _failures.Add(1, new KeyValuePair<string, object?>("input", input), new KeyValuePair<string, object?>("operation", operation));
}
