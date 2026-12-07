using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Traces;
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
        var applied = AppliedProperties(key);

        var result = new List<LogEvent>(events.Count);
        foreach (var e in events)
        {
            if (minimumRank is { } min && LogLevels.Rank(e.Level) is { } rank && rank < min)
            {
                continue;
            }

            result.Add(e with { Attributes = Merge(e.Attributes, applied), ApiKeyId = (uint)key.Id });
        }

        return result;
    }

    /// <summary>Adds the key's applied properties to each span's attributes and stamps the key id (minimum level doesn't apply).</summary>
    public static IReadOnlyList<Span> Apply(IReadOnlyList<Span> spans, ApiKey key)
    {
        var applied = AppliedProperties(key);
        return [.. spans.Select(s => s with { Attributes = Merge(s.Attributes, applied), ApiKeyId = (uint)key.Id })];
    }

    /// <summary>Adds the key's applied properties to each metric data point's attributes and stamps the key id (minimum level doesn't apply).</summary>
    public static IReadOnlyList<MetricPoint> Apply(IReadOnlyList<MetricPoint> points, ApiKey key)
    {
        var applied = AppliedProperties(key);
        return [.. points.Select(p => p with { Attributes = Merge(p.Attributes, applied), ApiKeyId = (uint)key.Id })];
    }

    /// <summary>
    /// Adds the key's applied properties to each profile sample's labels (as text, overriding labels of the same name) and
    /// stamps the key id; rows whose labels then match are merged (<see cref="ProfileSample.Merge"/>).
    /// </summary>
    public static IReadOnlyList<ProfileSample> Apply(IReadOnlyList<ProfileSample> samples, ApiKey key)
    {
        var applied = key.AppliedProperties;
        IReadOnlyList<ProfileSample> stamped = [.. samples.Select(s => s with
        {
            Labels = applied.Count == 0 ? s.Labels : applied.Aggregate(new Dictionary<string, string>(s.Labels, StringComparer.Ordinal), (labels, p) =>
            {
                labels[p.Key] = p.Value;
                return labels;
            }),
            ApiKeyId = (uint)key.Id,
        })];
        return applied.Count == 0 ? stamped : ProfileSample.Merge(stamped);
    }

    private static List<(string Key, JsonElement Value)> AppliedProperties(ApiKey key) =>
        [.. key.AppliedProperties.Select(p => (p.Key, JsonSerializer.SerializeToElement(p.Value)))];

    private static IReadOnlyDictionary<string, JsonElement> Merge(
        IReadOnlyDictionary<string, JsonElement> attributes, List<(string Key, JsonElement Value)> applied)
    {
        if (applied.Count == 0)
        {
            return attributes;
        }

        var merged = new Dictionary<string, JsonElement>(attributes, StringComparer.Ordinal);
        foreach (var (name, value) in applied)
        {
            merged[name] = value;
        }

        return merged;
    }
}
