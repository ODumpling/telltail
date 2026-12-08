namespace TellTail.Ingest;

/// <summary>
/// An ingest request builds more rows (events, spans or metric data points) than the ingest queue holds: it could never be
/// queued, so it is refused as a whole (413; gRPC <c>RESOURCE_EXHAUSTED</c>) at the first row past the cap, before the rest
/// are built (OTLP requests on their bytes, before they are parsed: <see cref="Otlp.OtlpRecords"/>). Rows count before an
/// API key's minimum level or ingest filters drop any.
/// </summary>
/// <param name="what">What the rows are, plural (<c>events</c>, <c>spans</c>, ...).</param>
/// <param name="maxRows">Most rows the request may build (the ingest queue's capacity).</param>
public sealed class TooManyRowsException(string what, int maxRows) : Exception(Describe(what, maxRows))
{
    /// <summary>Most rows the request could build.</summary>
    public int MaxRows => maxRows;

    /// <summary>Why a request of more than <paramref name="maxRows"/> rows was refused; the ingest queue says the same.</summary>
    public static string Describe(string what, int maxRows) => $"Too many {what} in one request; send at most {maxRows} per request.";

    /// <summary>Throws when a request that has built <paramref name="rows"/> rows would build one more past <paramref name="maxRows"/>.</summary>
    /// <exception cref="TooManyRowsException"><paramref name="rows"/> is <paramref name="maxRows"/> or more.</exception>
    public static void ThrowIfFull(int rows, int maxRows, string what)
    {
        if (rows >= maxRows)
        {
            throw new TooManyRowsException(what, maxRows);
        }
    }
}
