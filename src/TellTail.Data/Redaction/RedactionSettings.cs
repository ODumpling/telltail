using TellTail.Core.Redaction;

namespace TellTail.Data.Redaction;

/// <summary>The default redaction rules, applied to every ingested event and span; one row, seeded with <see cref="RedactionRule.Defaults"/>.</summary>
public sealed class RedactionSettings
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    public List<RedactionRule> Rules { get; set; } = [];
}
