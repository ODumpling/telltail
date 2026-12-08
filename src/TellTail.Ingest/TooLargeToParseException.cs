namespace TellTail.Ingest;

/// <summary>
/// An OTLP request would take more memory once parsed than a request of its size may
/// (<see cref="Otlp.OtlpParseCost.Budget"/>, <c>Ingest:OtlpMaxExpansion</c>): worked out on its bytes, before it is
/// parsed, it is refused as a whole (413; gRPC <c>RESOURCE_EXHAUSTED</c>). Many tiny nested values (empty attributes,
/// events, array values, ...) take tens of times their size.
/// </summary>
/// <param name="budget">Most the request could take parsed, in bytes.</param>
/// <param name="maxExpansion">The multiple of its size that budget is (<c>Ingest:OtlpMaxExpansion</c>).</param>
public sealed class TooLargeToParseException(long budget, int maxExpansion) : Exception(
    $"The request would take more than {budget / (1024 * 1024)} MiB once parsed, the most a request of its size may take "
    + $"(Ingest:OtlpMaxExpansion, {maxExpansion} times its size, at least {Otlp.OtlpParseCost.MinBudget / (1024 * 1024)} MiB); send it in smaller requests.")
{
    /// <summary>Most the request could take parsed, in bytes.</summary>
    public long Budget => budget;
}
