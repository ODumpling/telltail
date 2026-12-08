using System.Buffers;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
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
/// with no recorded value or of a type that isn't stored) still counts. Counting walks the protobuf wire format, skipping
/// everything but the fields on the way to the records, or the JSON tokens (<see cref="OtlpPayload"/>); it allocates
/// nothing.
/// </remarks>
public sealed class OtlpRecords
{
    /// <summary>Log records: <c>resource_logs</c> → <c>scope_logs</c> → <c>log_records</c>.</summary>
    public static readonly OtlpRecords Logs = new(
        "events",
        [Field(ExportLogsServiceRequest.Descriptor, ExportLogsServiceRequest.ResourceLogsFieldNumber)],
        [Field(ResourceLogs.Descriptor, ResourceLogs.ScopeLogsFieldNumber)],
        [Field(ScopeLogs.Descriptor, ScopeLogs.LogRecordsFieldNumber)]);

    /// <summary>Spans: <c>resource_spans</c> → <c>scope_spans</c> → <c>spans</c>.</summary>
    public static readonly OtlpRecords Spans = new(
        "spans",
        [Field(ExportTraceServiceRequest.Descriptor, ExportTraceServiceRequest.ResourceSpansFieldNumber)],
        [Field(ResourceSpans.Descriptor, ResourceSpans.ScopeSpansFieldNumber)],
        [Field(ScopeSpans.Descriptor, ScopeSpans.SpansFieldNumber)]);

    /// <summary>Data points: <c>resource_metrics</c> → <c>scope_metrics</c> → <c>metrics</c> → each kind of data → <c>data_points</c>.</summary>
    public static readonly OtlpRecords DataPoints = new(
        "data points",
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
        // The same field number in each kind of data.
        [Field(Gauge.Descriptor, Gauge.DataPointsFieldNumber)]);

    // Protobuf's own limit on nested groups.
    private const int RecursionLimit = 100;

    private readonly Step[] _steps;

    private OtlpRecords(string what, params FieldDescriptor[][] path)
    {
        What = what;
        _steps = [.. path.Select(fields => new Step(fields))];
    }

    /// <summary>What the records are, plural, as <see cref="TooManyRowsException"/> says.</summary>
    public string What { get; }

    /// <summary>The steps from the request to the records.</summary>
    internal int Depth => _steps.Length;

    /// <summary>The records of an OTLP request type; null for one without a cap here (profiles have their own budget).</summary>
    public static OtlpRecords? For<T>() =>
        typeof(T) == typeof(ExportLogsServiceRequest) ? Logs
        : typeof(T) == typeof(ExportTraceServiceRequest) ? Spans
        : typeof(T) == typeof(ExportMetricsServiceRequest) ? DataPoints
        : null;

    /// <summary>Refuses a protobuf request with more than <paramref name="maxRows"/> records.</summary>
    /// <exception cref="TooManyRowsException">It has more.</exception>
    public void ThrowIfOver(ReadOnlySequence<byte> protobuf, int maxRows)
    {
        if (Count(protobuf, maxRows) > maxRows)
        {
            throw new TooManyRowsException(What, maxRows);
        }
    }

    /// <summary>
    /// The records in a protobuf request, counting no further than one past <paramref name="stopAbove"/>. For malformed
    /// bytes, the records before the fault: parsing fails there, having built only those.
    /// </summary>
    public long Count(ReadOnlySequence<byte> protobuf, long stopAbove = long.MaxValue)
    {
        var reader = new SequenceReader<byte>(protobuf);
        long count = 0;
        Walk(ref reader, protobuf.Length, 0, ref count, stopAbove);
        return count;
    }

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

    // Returns false on malformed bytes, and once past stopAbove.
    private bool Walk(ref SequenceReader<byte> reader, long end, int step, ref long count, long stopAbove)
    {
        var records = step == _steps.Length - 1;
        while (reader.Consumed < end)
        {
            if (!TryReadTag(ref reader, end, out var field, out var wireType))
            {
                return false;
            }

            if (wireType != WireFormat.WireType.LengthDelimited || !_steps[step].Has(field))
            {
                // As parsing does: another field, or one of these with another wire type (kept as an unknown field).
                if (!Skip(ref reader, end, field, wireType, 0))
                {
                    return false;
                }

                continue;
            }

            if (!TryReadLength(ref reader, end, out var length))
            {
                return false;
            }

            // A length past its parent's end: parsing reads on until the bytes run out, so what is there counts.
            var fieldEnd = Math.Min(end, reader.Consumed + length);
            if (records)
            {
                if (++count > stopAbove)
                {
                    return false;
                }

                reader.Advance(fieldEnd - reader.Consumed);
            }
            else if (!Walk(ref reader, fieldEnd, step + 1, ref count, stopAbove))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Skip(ref SequenceReader<byte> reader, long end, int field, WireFormat.WireType wireType, int depth)
    {
        switch (wireType)
        {
            case WireFormat.WireType.Varint:
                return TryReadVarint(ref reader, end, out _);
            case WireFormat.WireType.Fixed64:
                return TryAdvance(ref reader, end, 8);
            case WireFormat.WireType.Fixed32:
                return TryAdvance(ref reader, end, 4);
            case WireFormat.WireType.LengthDelimited:
                return TryReadLength(ref reader, end, out var length) && TryAdvance(ref reader, end, length);
            case WireFormat.WireType.StartGroup:
                if (++depth > RecursionLimit)
                {
                    return false;
                }

                while (TryReadTag(ref reader, end, out var inner, out var innerType))
                {
                    if (innerType == WireFormat.WireType.EndGroup)
                    {
                        return inner == field;
                    }

                    if (!Skip(ref reader, end, inner, innerType, depth))
                    {
                        return false;
                    }
                }

                return false;
            default:
                return false; // an end-group tag without its start, or no wire type at all: parsing fails
        }
    }

    // Tags are 32-bit varints (longer ones are cut to 32 bits, as parsing does); field 0 is invalid.
    private static bool TryReadTag(ref SequenceReader<byte> reader, long end, out int field, out WireFormat.WireType wireType)
    {
        field = 0;
        wireType = default;
        if (!TryReadVarint(ref reader, end, out var value))
        {
            return false;
        }

        var tag = (uint)value;
        field = WireFormat.GetTagFieldNumber(tag);
        wireType = WireFormat.GetTagWireType(tag);
        return field != 0;
    }

    // Lengths are 32-bit varints; a negative one is invalid.
    private static bool TryReadLength(ref SequenceReader<byte> reader, long end, out int length)
    {
        length = 0;
        if (!TryReadVarint(ref reader, end, out var value))
        {
            return false;
        }

        length = (int)(uint)value;
        return length >= 0;
    }

    private static bool TryReadVarint(ref SequenceReader<byte> reader, long end, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (reader.Consumed >= end || !reader.TryRead(out var b))
            {
                return false;
            }

            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80)
            {
                return true;
            }
        }

        return false; // more than 10 bytes
    }

    private static bool TryAdvance(ref SequenceReader<byte> reader, long end, long count)
    {
        if (end - reader.Consumed < count)
        {
            return false;
        }

        reader.Advance(count);
        return true;
    }

    private static FieldDescriptor Field(MessageDescriptor message, int number) => message.FindFieldByNumber(number);

    /// <summary>The fields one step leads through (more than one for a metric's kinds of data).</summary>
    private sealed class Step(FieldDescriptor[] fields)
    {
        private readonly int[] _numbers = [.. fields.Select(f => f.FieldNumber)];

        // OTLP/JSON takes the JSON name or the proto name.
        public byte[][] JsonNames { get; } = [.. fields.SelectMany(f => new[] { f.JsonName, f.Name }).Distinct().Select(Encoding.UTF8.GetBytes)];

        public bool Repeated { get; } = fields[0].IsRepeated;

        public bool Has(int field) => Array.IndexOf(_numbers, field) >= 0;
    }
}
