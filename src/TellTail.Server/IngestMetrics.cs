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

    public IngestMetrics(IMeterFactory meterFactory)
    {
        _meter = meterFactory.Create(MeterName);
        _committed = _meter.CreateCounter<long>("telltail.ingest.records.committed", "{record}", "Records (events or spans) durably stored.");
        _failed = _meter.CreateCounter<long>("telltail.ingest.records.failed", "{record}", "Records whose batch failed to store.");
        _rejected = _meter.CreateCounter<long>("telltail.ingest.requests.rejected", "{request}", "Requests refused because the queue was full.");
        _batchSize = _meter.CreateHistogram<long>("telltail.ingest.batch.size", "{record}", "Records per committed batch.");
        _commitDuration = _meter.CreateHistogram<double>("telltail.ingest.commit.duration", "s", "Time to store one batch.");
    }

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
