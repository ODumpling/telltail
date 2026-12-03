using System.Text.Json;
using BenchmarkDotNet.Attributes;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using TellTail.Bench;
using TellTail.Ingest;
using TellTail.Ingest.Otlp;

namespace TellTail.Benchmarks;

/// <summary>Ingest hot paths, reported per event (each invocation handles one <see cref="Batch"/>-event payload).</summary>
[MemoryDiagnoser]
public class IngestBenchmarks
{
    private const int Batch = 100;

    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private byte[] _clef = [];
    private JsonElement[] _clefEvents = [];
    private byte[] _otlpLogsProtobuf = [];
    private byte[] _otlpLogsJson = [];
    private byte[] _otlpTracesProtobuf = [];
    private Dictionary<string, JsonElement> _properties = [];

    [GlobalSetup]
    public void Setup()
    {
        var rng = new Random(42);
        _clef = SampleData.ClefBatch(rng, Batch, Now);
        _clefEvents = [.. new StreamReader(new MemoryStream(_clef)).ReadToEnd()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement)];
        var logs = SampleData.OtlpLogs(rng, Batch, Now);
        _otlpLogsProtobuf = OtlpPayload.Encode(logs, OtlpEncoding.Protobuf);
        _otlpLogsJson = OtlpPayload.Encode(logs, OtlpEncoding.Json);
        _otlpTracesProtobuf = OtlpPayload.Encode(SampleData.OtlpTraces(rng, Batch, Now), OtlpEncoding.Protobuf);
        _properties = _clefEvents[0].EnumerateObject()
            .Where(p => !p.Name.StartsWith('@'))
            .ToDictionary(p => p.Name, p => p.Value);
    }

    [Benchmark(OperationsPerInvoke = Batch, Description = "CLEF read (parse + normalize)")]
    public Task<ClefBatch> ClefRead() => ClefReader.ReadAsync(new MemoryStream(_clef), Now);

    [Benchmark(OperationsPerInvoke = Batch, Description = "CLEF normalize (pre-parsed)")]
    public object? ClefNormalize()
    {
        object? last = null;
        foreach (var e in _clefEvents)
        {
            last = EventNormalizer.NormalizeClef(e, Now);
        }

        return last;
    }

    [Benchmark(OperationsPerInvoke = Batch, Description = "OTLP logs protobuf (parse + map)")]
    public OtlpLogBatch OtlpLogsProtobuf() =>
        OtlpLogNormalizer.Normalize(OtlpPayload.Parse<ExportLogsServiceRequest>(_otlpLogsProtobuf, OtlpEncoding.Protobuf), Now);

    [Benchmark(OperationsPerInvoke = Batch, Description = "OTLP logs JSON (parse + map)")]
    public OtlpLogBatch OtlpLogsJson() =>
        OtlpLogNormalizer.Normalize(OtlpPayload.Parse<ExportLogsServiceRequest>(_otlpLogsJson, OtlpEncoding.Json), Now);

    [Benchmark(OperationsPerInvoke = Batch, Description = "OTLP spans protobuf (parse + map)")]
    public OtlpSpanBatch OtlpSpansProtobuf() =>
        OtlpSpanNormalizer.Normalize(OtlpPayload.Parse<ExportTraceServiceRequest>(_otlpTracesProtobuf, OtlpEncoding.Protobuf), Now);

    [Benchmark(Description = "Message template render")]
    public string Render() => MessageTemplates.Render(SampleData.Template, _properties);
}
