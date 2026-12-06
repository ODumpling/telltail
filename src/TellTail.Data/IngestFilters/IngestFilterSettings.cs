using TellTail.Core.Filters;

namespace TellTail.Data.IngestFilters;

/// <summary>The global ingest filters, tested on every ingested event whatever its format or key; one row, empty on a new server.</summary>
public sealed class IngestFilterSettings
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    public List<IngestFilter> Filters { get; set; } = [];
}
