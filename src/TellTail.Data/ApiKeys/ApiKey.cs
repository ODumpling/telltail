using TellTail.Core.Filters;
using TellTail.Core.Pipelines;
using TellTail.Core.Redaction;

namespace TellTail.Data.ApiKeys;

[Flags]
public enum ApiKeyPermissions
{
    None = 0,

    /// <summary>May send events to the ingest endpoints.</summary>
    Ingest = 1,

    /// <summary>May query events (enforced once API reads require auth).</summary>
    Read = 2,
}

/// <summary>An API key. Only a hash of the token is stored; the token itself is shown once on creation.</summary>
public sealed class ApiKey
{
    public const int MaxTitleLength = 200;

    public int Id { get; set; }

    public required string Title { get; set; }

    /// <summary>Lowercase hex SHA-256 of the token.</summary>
    public required string TokenHash { get; set; }

    /// <summary>Leading characters of the token, safe to display so keys can be told apart.</summary>
    public required string TokenPrefix { get; set; }

    /// <summary>Canonical level name; events below it are dropped at ingest. Null keeps every level.</summary>
    public string? MinimumLevel { get; set; }

    /// <summary>Properties added to (and overriding) every event ingested with this key.</summary>
    public Dictionary<string, string> AppliedProperties { get; set; } = [];

    /// <summary>Redaction rules for events ingested with this key; they override the default rules for the names they match.</summary>
    public List<RedactionRule> RedactionRules { get; set; } = [];

    /// <summary>Ingest filters for events ingested with this key, tested after the global filters.</summary>
    public List<IngestFilter> IngestFilters { get; set; } = [];

    /// <summary>Parsing pipeline for events ingested with this key, run after the global pipeline.</summary>
    public List<PipelineProcessor> Pipeline { get; set; } = [];

    public ApiKeyPermissions Permissions { get; set; } = ApiKeyPermissions.Ingest;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    public bool IsRevoked => RevokedAt is not null;
}
