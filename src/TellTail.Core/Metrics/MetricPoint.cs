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
    /// that isn't, under one name, are two instruments: their points are never compared).
    /// </summary>
    public ulong SeriesId
    {
        get
        {
            var text = new StringBuilder();
            text.Append(Name).Append('\0').Append(Type).Append('\0').Append(Temporality).Append('\0').Append(Monotonic ? '1' : '0').Append('\0')
                .Append(ScopeName).Append('\0').Append(ScopeVersion).Append('\0');
            foreach (var (key, value) in Resource.OrderBy(r => r.Key, StringComparer.Ordinal))
            {
                text.Append(key).Append('\u0001').Append(value).Append('\0');
            }

            text.Append('\u0002');
            foreach (var (key, value) in Attributes.OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                text.Append(key).Append('\u0001').Append(value.GetRawText()).Append('\0');
            }

            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()), hash);
            return BinaryPrimitives.ReadUInt64LittleEndian(hash);
        }
    }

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
