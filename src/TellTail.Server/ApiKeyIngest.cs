using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Data.ApiKeys;

namespace TellTail.Server;

/// <summary>Applies an ingest key's settings to a normalized batch.</summary>
public static class ApiKeyIngest
{
    /// <summary>
    /// Drops events below the key's minimum level (unrecognized levels are kept), adds the key's applied
    /// properties (overriding event properties of the same name) and stamps the key id.
    /// </summary>
    public static IReadOnlyList<LogEvent> Apply(IReadOnlyList<LogEvent> events, ApiKey key)
    {
        var minimumRank = key.MinimumLevel is null ? null : LogLevels.Rank(key.MinimumLevel);
        var applied = key.AppliedProperties.Select(p => (p.Key, Value: JsonSerializer.SerializeToElement(p.Value))).ToList();

        var result = new List<LogEvent>(events.Count);
        foreach (var e in events)
        {
            if (minimumRank is { } min && LogLevels.Rank(e.Level) is { } rank && rank < min)
            {
                continue;
            }

            var attributes = e.Attributes;
            if (applied.Count > 0)
            {
                var merged = new Dictionary<string, JsonElement>(e.Attributes, StringComparer.Ordinal);
                foreach (var (name, value) in applied)
                {
                    merged[name] = value;
                }

                attributes = merged;
            }

            result.Add(e with { Attributes = attributes, ApiKeyId = (uint)key.Id });
        }

        return result;
    }
}
