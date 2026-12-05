using System.Diagnostics.Metrics;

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
    private readonly Counter<long> _syslogReceived;
    private readonly Counter<long> _syslogTruncated;
    private readonly Counter<long> _syslogDropped;
    private readonly UpDownCounter<long> _syslogConnections;
    private readonly Counter<long> _syslogRefused;

    public IngestMetrics(IMeterFactory meterFactory)
    {
        _meter = meterFactory.Create(MeterName);
        _committed = _meter.CreateCounter<long>("telltail.ingest.records.committed", "{record}", "Records (events or spans) durably stored.");
        _failed = _meter.CreateCounter<long>("telltail.ingest.records.failed", "{record}", "Records whose batch failed to store.");
        _rejected = _meter.CreateCounter<long>("telltail.ingest.requests.rejected", "{request}", "Requests refused because the queue was full.");
        _batchSize = _meter.CreateHistogram<long>("telltail.ingest.batch.size", "{record}", "Records per committed batch.");
        _commitDuration = _meter.CreateHistogram<double>("telltail.ingest.commit.duration", "s", "Time to store one batch.");
        _syslogReceived = _meter.CreateCounter<long>("telltail.ingest.syslog.messages.received", "{message}", "Syslog messages received.");
        _syslogTruncated = _meter.CreateCounter<long>("telltail.ingest.syslog.messages.truncated", "{message}", "Syslog messages cut to the listener's MaxMessageSize.");
        _syslogDropped = _meter.CreateCounter<long>("telltail.ingest.syslog.messages.dropped", "{message}", "Syslog messages received but not stored.");
        _syslogConnections = _meter.CreateUpDownCounter<long>("telltail.ingest.syslog.connections", "{connection}", "Open syslog TCP and TLS connections.");
        _syslogRefused = _meter.CreateCounter<long>("telltail.ingest.syslog.connections.refused", "{connection}", "Syslog connections closed on arrival because the listener had MaxConnections open.");
    }

    /// <param name="protocol"><c>udp</c>, <c>tcp</c> or <c>tls</c>, recorded as the <c>protocol</c> tag.</param>
    internal void SyslogReceived(string protocol, bool truncated)
    {
        var tag = new KeyValuePair<string, object?>("protocol", protocol);
        _syslogReceived.Add(1, tag);
        if (truncated)
        {
            _syslogTruncated.Add(1, tag);
        }
    }

    /// <param name="reason"><c>queue_full</c>, <c>error</c> or <c>shutdown</c>, recorded as the <c>reason</c> tag.</param>
    internal void SyslogDropped(string reason, int messages) =>
        _syslogDropped.Add(messages, new KeyValuePair<string, object?>("reason", reason));

    internal void SyslogConnection(string protocol, int delta) =>
        _syslogConnections.Add(delta, new KeyValuePair<string, object?>("protocol", protocol));

    internal void SyslogRefused(string protocol) => _syslogRefused.Add(1, new KeyValuePair<string, object?>("protocol", protocol));

    internal void ObserveQueueDepth(Func<long> depth) =>
        _meter.CreateObservableGauge("telltail.ingest.queue.depth", depth, "{event}", "Events queued or being committed.");

    /// <param name="signal"><c>logs</c> or <c>traces</c>, recorded as the <c>signal</c> tag.</param>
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
