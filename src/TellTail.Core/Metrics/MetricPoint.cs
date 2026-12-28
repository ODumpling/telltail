using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TellTail.Query;

namespace TellTail.Core.Metrics;

/// <summary>
/// A normalized metric data point: the internal record every metric ingest format maps to and every store persists.
/// Mirrors the logical metric points schema shared by all storage backends. A gauge or sum point has a
/// <see cref="Value"/>; a histogram point has <see cref="Count"/>, <see cref="Sum"/>, <see cref="Min"/>,
/// <see cref="Max"/>, <see cref="Bounds"/> and <see cref="BucketCounts"/>.
/// </summary>
public sealed record MetricPoint
{
    public required string Name { get; init; }

    public string? Description { get; init; }

    public string? Unit { get; init; }

    public required MetricType Type { get; init; }

    /// <summary>See <see cref="MetricTemporalities"/>; <see cref="MetricTemporalities.Unspecified"/> for gauges.</summary>
    public string Temporality { get; init; } = MetricTemporalities.Unspecified;

    /// <summary>A sum that only goes up (a counter); histograms' counts always are.</summary>
    public bool Monotonic { get; init; }

    /// <summary>When the point was recorded (UTC).</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>When the point's cumulative (or delta) interval started; <see cref="DateTimeOffset.UnixEpoch"/> when not given.</summary>
    public DateTimeOffset StartTime { get; init; } = DateTimeOffset.UnixEpoch;

    /// <summary>A gauge's or sum's value (integers as doubles); null for a histogram.</summary>
    public double? Value { get; init; }

    /// <summary>A histogram's number of observations.</summary>
    public long? Count { get; init; }

    /// <summary>A histogram's sum of observations, when given.</summary>
    public double? Sum { get; init; }

    public double? Min { get; init; }

    public double? Max { get; init; }

    /// <summary>A histogram's bucket upper bounds (inclusive), ascending; <see cref="BucketCounts"/> has one more.</summary>
    public IReadOnlyList<double> Bounds { get; init; } = [];

    public IReadOnlyList<long> BucketCounts { get; init; } = [];

    public string? Service { get; init; }

    public string? Environment { get; init; }

    /// <summary>The data point's own attributes: with the resource, scope and name, what tells its series apart.</summary>
    public IReadOnlyDictionary<string, JsonElement> Attributes { get; init; } = EmptyAttributes;

    /// <summary>Attributes of the emitting process/host (e.g. host.name).</summary>
    public IReadOnlyDictionary<string, string> Resource { get; init; } = EmptyResource;

    public string? ScopeName { get; init; }

    public string? ScopeVersion { get; init; }

    /// <summary>When the server accepted the point (UTC).</summary>
    public required DateTimeOffset IngestedAt { get; init; }

    /// <summary>API key the point was ingested with, if any.</summary>
    public uint? ApiKeyId { get; init; }

    /// <summary>
    /// The point's series: a 64-bit hash of its name, type, temporality, whether monotonic, resource, scope and attributes
    /// (as stored), so points of one series share it and increases can be taken between them (a monotonic sum and one
    /// that isn't, under one name, are two instruments: their points are never compared). A missing scope name or version
    /// is the same as an empty one.
    /// </summary>
    /// <remarks>
    /// The hashed text joins the fields with U+0000, a key and its value with U+0001, and the resource and the attributes
    /// with U+0002. Those characters can be in a series' own text (OTLP takes U+0001 and U+0002 in names, scopes and
    /// resource keys and values, and all three in attribute keys), and joined text would then not tell two series apart
    /// (#438), so a series whose text holds any of them is hashed from length-prefixed fields instead (lengths in UTF-16
    /// code units), after a leading U+0002. That keeps every other series' id as it was stored before, and the two forms
    /// never meet: joined text starts with the name, which then holds no U+0002. Each form gives every series text of
    /// its own. Both forms' ids are stored, so neither may change (MetricSeriesIdTests pins them).
    /// </remarks>
    public ulong SeriesId
    {
        get
        {
            string[] fields = [Name, Type.ToString(), Temporality, Monotonic ? "1" : "0", ScopeName ?? "", ScopeVersion ?? ""];
            var resource = Resource.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => (r.Key, r.Value)).ToList();
            var attributes = Attributes.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => (a.Key, Value: a.Value.GetRawText())).ToList();
            var text = new StringBuilder();
            if (fields.Any(HoldsSeparator) || resource.Any(r => HoldsSeparator(r.Key) || HoldsSeparator(r.Value))
                || attributes.Any(a => HoldsSeparator(a.Key) || HoldsSeparator(a.Value)))
            {
                text.Append('\u0002');
                foreach (var part in fields)
                {
                    Prefixed(text, part);
                }

                foreach (var entries in (IReadOnlyList<(string Key, string Value)>[])[resource, attributes])
                {
                    text.Append(entries.Count).Append(';');
                    foreach (var (key, value) in entries)
                    {
                        Prefixed(text, key);
                        Prefixed(text, value);
                    }
                }
            }
            else
            {
                foreach (var part in fields)
                {
                    text.Append(part).Append('\0');
                }

                foreach (var (key, value) in resource)
                {
                    text.Append(key).Append('\u0001').Append(value).Append('\0');
                }

                text.Append('\u0002');
                foreach (var (key, value) in attributes)
                {
                    text.Append(key).Append('\u0001').Append(value).Append('\0');
                }
            }

            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()), hash);
            return BinaryPrimitives.ReadUInt64LittleEndian(hash);
        }
    }

    private static readonly SearchValues<char> Separators = SearchValues.Create("\0\u0001\u0002");

    private static bool HoldsSeparator(string text) => text.AsSpan().ContainsAny(Separators);

    private static void Prefixed(StringBuilder text, string field) => text.Append(field.Length).Append(':').Append(field);

    private static readonly IReadOnlyDictionary<string, JsonElement> EmptyAttributes = new Dictionary<string, JsonElement>();
    private static readonly IReadOnlyDictionary<string, string> EmptyResource = new Dictionary<string, string>();
}

/// <summary>Canonical aggregation temporality names.</summary>
public static class MetricTemporalities
{
    public const string Unspecified = "Unspecified";
    public const string Delta = "Delta";
    public const string Cumulative = "Cumulative";
}
