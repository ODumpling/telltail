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
        _committed = _meter.CreateCounter<long>("telltail.ingest.events.committed", "{event}", "Events durably stored.");
        _failed = _meter.CreateCounter<long>("telltail.ingest.events.failed", "{event}", "Events whose batch failed to store.");
        _rejected = _meter.CreateCounter<long>("telltail.ingest.requests.rejected", "{request}", "Requests refused because the queue was full.");
        _batchSize = _meter.CreateHistogram<long>("telltail.ingest.batch.size", "{event}", "Events per committed batch.");
        _commitDuration = _meter.CreateHistogram<double>("telltail.ingest.commit.duration", "s", "Time to store one batch.");
    }

    internal void ObserveQueueDepth(Func<long> depth) =>
        _meter.CreateObservableGauge("telltail.ingest.queue.depth", depth, "{event}", "Events queued or being committed.");

    internal void Committed(int events, TimeSpan duration)
    {
        _committed.Add(events);
        _batchSize.Record(events);
        _commitDuration.Record(duration.TotalSeconds);
    }

    internal void Failed(int events) => _failed.Add(events);

    internal void Rejected() => _rejected.Add(1);
}
