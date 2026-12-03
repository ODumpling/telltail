using BenchmarkDotNet.Attributes;
using TellTail.Bench;
using TellTail.Core.Events;
using TellTail.Core.Redaction;
using TellTail.Ingest;
using TellTail.Ingest.Redaction;

namespace TellTail.Benchmarks;

/// <summary>Ingest redaction with the default rules, per event: no property matches vs. a secret that is masked and scrubbed.</summary>
[MemoryDiagnoser]
public class RedactionBenchmarks
{
    private const int Batch = 100;

    private readonly Redactor _redactor = new(RedactionRuleSet.Empty, new RedactionRuleSet([.. RedactionRule.Defaults]));
    private LogEvent[] _clean = [];
    private LogEvent[] _secret = [];

    [GlobalSetup]
    public void Setup()
    {
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        _clean = Read(SampleData.ClefBatch(new Random(42), Batch, now), now);
        _secret = Read(SampleData.ClefBatch(new Random(42), Batch, now, withSecrets: true), now);
    }

    [Benchmark(OperationsPerInvoke = Batch, Description = "Redact, no match")]
    public IReadOnlyList<LogEvent> NoMatch() => _redactor.Apply(_clean);

    [Benchmark(OperationsPerInvoke = Batch, Description = "Redact, match (mask + re-render + scrub)")]
    public IReadOnlyList<LogEvent> Match() => _redactor.Apply(_secret);

    private static LogEvent[] Read(byte[] clef, DateTimeOffset now) =>
        [.. ClefReader.ReadAsync(new MemoryStream(clef), now).Result.Events];
}
