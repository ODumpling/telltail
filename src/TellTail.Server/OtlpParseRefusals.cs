using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using TellTail.Ingest;

namespace TellTail.Server;

/// <summary>
/// OTLP requests refused for what they would take parsed (<see cref="TooLargeToParseException"/>,
/// <see cref="IngestOptions.OtlpMaxExpansion"/>), over HTTP or gRPC: each is counted in
/// <c>telltail.ingest.requests.too_large_to_parse</c> (tagged with its signal), and a warning naming the setting is
/// logged at most once a minute, so an operator whose clients are refused finds the remedy.
/// </summary>
public sealed partial class OtlpParseRefusals(IngestMetrics metrics, ILogger<OtlpParseRefusals> logger, TimeProvider time)
{
    private static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(1);

    private long _nextLog = long.MinValue; // when the next warning may be logged: at once, whatever the clock's timestamps start at

    /// <summary>The signal a request type carries: <c>logs</c>, <c>traces</c>, <c>metrics</c> or <c>profiles</c>.</summary>
    public static string Signal<TRequest>() =>
        typeof(TRequest) == typeof(ExportLogsServiceRequest) ? "logs"
        : typeof(TRequest) == typeof(ExportTraceServiceRequest) ? "traces"
        : typeof(TRequest) == typeof(ExportMetricsServiceRequest) ? "metrics"
        : "profiles";

    public void Refused(string signal, TooLargeToParseException exception)
    {
        metrics.TooLargeToParse(signal);
        var now = time.GetTimestamp();
        var next = Interlocked.Read(ref _nextLog);
        if (now >= next && Interlocked.CompareExchange(ref _nextLog, now + (long)(LogInterval.TotalSeconds * time.TimestampFrequency), next) == next)
        {
            LogRefused(logger, signal, exception.Budget / (1024 * 1024));
        }
    }

    [LoggerMessage(LogLevel.Warning,
        "An OTLP {Signal} request was refused: it would take more than {BudgetMiB} MiB once parsed, the most Ingest:OtlpMaxExpansion allows for its size. "
        + "Have the client send smaller requests, or raise Ingest:OtlpMaxExpansion (0 turns the check off). "
        + "Logged at most once a minute; telltail.ingest.requests.too_large_to_parse counts them")]
    private static partial void LogRefused(ILogger logger, string signal, long budgetMiB);
}
