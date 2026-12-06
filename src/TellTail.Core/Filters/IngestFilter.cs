namespace TellTail.Core.Filters;

/// <summary>What happens to an event that matches an ingest filter.</summary>
public enum IngestFilterMode
{
    /// <summary>Matching events are discarded.</summary>
    Drop,

    /// <summary>Only matching events are stored: with any keep filter in a list, an event that matches none of them is discarded.</summary>
    Keep,
}

/// <summary>
/// A TQL filter tested on each log event as it arrives (after minimum level and applied properties, before redaction):
/// see <c>IngestFilters</c> in the server. Spans are never filtered.
/// </summary>
public sealed record IngestFilter(string Filter, IngestFilterMode Mode)
{
    /// <summary>Most filters in the global list.</summary>
    public const int MaxGlobalFilters = 50;

    /// <summary>Most filters on one API key.</summary>
    public const int MaxKeyFilters = 20;

    public const int MaxFilterLength = 2000;
}
