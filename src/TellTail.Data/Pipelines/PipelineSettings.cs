using TellTail.Core.Pipelines;

namespace TellTail.Data.Pipelines;

/// <summary>The global parsing pipeline, run on every ingested log event whatever its format or key; one row, empty on a new server.</summary>
public sealed class PipelineSettings
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    public List<PipelineProcessor> Processors { get; set; } = [];
}
