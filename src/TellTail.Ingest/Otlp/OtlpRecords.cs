using System.Buffers;
using System.Text;
using System.Text.Json;
using Google.Protobuf.Reflection;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Trace.V1;

namespace TellTail.Ingest.Otlp;

/// <summary>
/// Where an OTLP request's records (log records, spans or metric data points) sit in its message, to count them on the
/// encoded request before it is parsed (<see cref="OtlpPayload.Parse{T}"/>). Parsing builds every record (an empty log
/// record is 2 bytes of protobuf and about 150 bytes parsed), so a request with more records than the ingest queue holds
/// is refused on its bytes, before any is built.
/// </summary>
/// <remarks>
/// Records are counted as sent: one the conversion then rejects (invalid, a span repeated in the request, a data point
/// with no recorded value or of a type that isn't stored) still counts. Counting walks the protobuf wire format by the
/// request's descriptors (<see cref="OtlpWire"/>), or the JSON tokens (<see cref="OtlpPayload"/>); it allocates nothing.
/// </remarks>
public sealed class OtlpRecords
{
    /// <summary>Log records: <c>resource_logs</c> → <c>scope_logs</c> → <c>log_records</c>.</summary>
    public static readonly OtlpRecords Logs = new(
        "events",
        ExportLogsServiceRequest.Descriptor,
        [Field(ExportLogsServiceRequest.Descriptor, ExportLogsServiceRequest.ResourceLogsFieldNumber)],
        [Field(ResourceLogs.Descriptor, ResourceLogs.ScopeLogsFieldNumber)],
        [Field(ScopeLogs.Descriptor, ScopeLogs.LogRecordsFieldNumber)]);

    /// <summary>Spans: <c>resource_spans</c> → <c>scope_spans</c> → <c>spans</c>.</summary>
    public static readonly OtlpRecords Spans = new(
        "spans",
        ExportTraceServiceRequest.Descriptor,
        [Field(ExportTraceServiceRequest.Descriptor, ExportTraceServiceRequest.ResourceSpansFieldNumber)],
        [Field(ResourceSpans.Descriptor, ResourceSpans.ScopeSpansFieldNumber)],
        [Field(ScopeSpans.Descriptor, ScopeSpans.SpansFieldNumber)]);

    /// <summary>Data points: <c>resource_metrics</c> → <c>scope_metrics</c> → <c>metrics</c> → each kind of data → <c>data_points</c>.</summary>
    public static readonly OtlpRecords DataPoints = new(
        "data points",
        ExportMetricsServiceRequest.Descriptor,
        [Field(ExportMetricsServiceRequest.Descriptor, ExportMetricsServiceRequest.ResourceMetricsFieldNumber)],
        [Field(ResourceMetrics.Descriptor, ResourceMetrics.ScopeMetricsFieldNumber)],
        [Field(ScopeMetrics.Descriptor, ScopeMetrics.MetricsFieldNumber)],
        [
            Field(Metric.Descriptor, Metric.GaugeFieldNumber),
            Field(Metric.Descriptor, Metric.SumFieldNumber),
            Field(Metric.Descriptor, Metric.HistogramFieldNumber),
            Field(Metric.Descriptor, Metric.ExponentialHistogramFieldNumber),
            Field(Metric.Descriptor, Metric.SummaryFieldNumber),
        ],
        [
            Field(Gauge.Descriptor, Gauge.DataPointsFieldNumber),
            Field(Sum.Descriptor, Sum.DataPointsFieldNumber),
            Field(Histogram.Descriptor, Histogram.DataPointsFieldNumber),
            Field(ExponentialHistogram.Descriptor, ExponentialHistogram.DataPointsFieldNumber),
            Field(Summary.Descriptor, Summary.DataPointsFieldNumber),
        ]);

    private readonly Step[] _steps;

    private OtlpRecords(string what, MessageDescriptor request, params FieldDescriptor[][] path)
    {
        What = what;
        _steps = [.. path.Select(fields => new Step(fields))];
        Wire = new OtlpWire(request, path[^1]);
    }

    /// <summary>What the records are, plural, as <see cref="TooManyRowsException"/> says.</summary>
    public string What { get; }

    /// <summary>The steps from the request to the records.</summary>
    internal int Depth => _steps.Length;

    /// <summary>The walk of the request's protobuf, counting these records.</summary>
    internal OtlpWire Wire { get; }

    /// <summary>The records of an OTLP request type; null for one without a cap here (profiles have their own budget).</summary>
    public static OtlpRecords? For<T>() =>
        typeof(T) == typeof(ExportLogsServiceRequest) ? Logs
        : typeof(T) == typeof(ExportTraceServiceRequest) ? Spans
        : typeof(T) == typeof(ExportMetricsServiceRequest) ? DataPoints
        : null;

    /// <summary>
    /// The records in a protobuf request, counting no further than one past <paramref name="stopAbove"/>
    /// (<see cref="OtlpWire"/>).
    /// </summary>
    /// <exception cref="InvalidEventException">The bytes don't read as the request.</exception>
    public long Count(ReadOnlySequence<byte> protobuf, long stopAbove = long.MaxValue) => Wire.Count(protobuf, stopAbove);

    /// <summary>For a JSON property of an object at <paramref name="step"/>: the next step when it leads to the records, else -1.</summary>
    internal int Match(ref Utf8JsonReader reader, int step)
    {
        foreach (var name in _steps[step].JsonNames)
        {
            if (reader.ValueTextEquals(name))
            {
                return step + 1;
            }
        }

        return -1;
    }

    /// <summary>Whether the field of <paramref name="step"/> is repeated (a JSON array) rather than one message.</summary>
    internal bool IsRepeated(int step) => _steps[step].Repeated;

    private static FieldDescriptor Field(MessageDescriptor message, int number) => message.FindFieldByNumber(number);

    /// <summary>The fields one step leads through (more than one for a metric's kinds of data).</summary>
    private sealed class Step(FieldDescriptor[] fields)
    {
        // OTLP/JSON takes the JSON name or the proto name.
        public byte[][] JsonNames { get; } = [.. fields.SelectMany(f => new[] { f.JsonName, f.Name }).Distinct().Select(Encoding.UTF8.GetBytes)];

        public bool Repeated { get; } = fields[0].IsRepeated;
    }
}
