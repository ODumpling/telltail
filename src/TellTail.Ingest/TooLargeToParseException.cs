namespace TellTail.Ingest;

/// <summary>
/// An OTLP request would take more memory once parsed than a request of its size may
/// (<see cref="Otlp.OtlpParseCost.Budget"/>): worked out on its bytes, before it is parsed, it is refused as a whole (413;
/// gRPC <c>RESOURCE_EXHAUSTED</c>). Real telemetry takes a few times its size; many tiny nested values (empty attributes,
/// events, array values, ...) take tens of times it.
/// </summary>
/// <param name="budget">Most the request could take parsed, in bytes.</param>
public sealed class TooLargeToParseException(long budget) : Exception(
    $"The request would take more than {budget / (1024 * 1024)} MiB once parsed, the most a request of its size may take; send it in smaller requests.")
{
    /// <summary>Most the request could take parsed, in bytes.</summary>
    public long Budget => budget;
}
