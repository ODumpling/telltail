using System.Text;
using TellTail.Core.Profiles;

namespace TellTail.Ingest.Profiles;

/// <summary>
/// Collects one profile's samples, summing those with the same sample type, stack, labels and trace link, so a stored
/// row is one distinct stack of a profile. Shared by the pprof and OTLP profile formats.
/// </summary>
internal sealed class ProfileSampleBuilder(ProfileSampleBuilder.Profile profile)
{
    /// <summary>Frames kept per stack (outermost first); deeper frames are cut off.</summary>
    public const int MaxFrames = 1024;

    /// <summary>Characters kept of a frame name.</summary>
    public const int MaxFrameLength = 1024;

    /// <summary>Label keys whose values link a sample to a trace or span (when valid hex ids).</summary>
    public const string TraceIdLabel = "trace_id";

    public const string SpanIdLabel = "span_id";

    private readonly Dictionary<string, ProfileSample> _samples = new(StringComparer.Ordinal);

    /// <summary>What every sample of a profile shares.</summary>
    public sealed record Profile(
        DateTimeOffset Timestamp, DateTimeOffset EndTime, string? Service, string? Environment, IReadOnlyDictionary<string, string> Resource,
        string ProfileId, DateTimeOffset IngestedAt);

    public int Count => _samples.Count;

    /// <summary>
    /// Adds <paramref name="value"/> for a stack given leaf first (as both formats list it). A zero value is skipped. A
    /// <see cref="TraceIdLabel"/> or <see cref="SpanIdLabel"/> label that is a valid id (32 or 16 hex digits) sets the
    /// link when <paramref name="traceId"/> / <paramref name="spanId"/> aren't given, and is then left out of the labels.
    /// A <c>service.name</c> label sets the service of a profile sent without one.
    /// </summary>
    public void Add(
        string type, string unit, IReadOnlyList<string> leafFirst, long value, IReadOnlyDictionary<string, string> labels,
        string? traceId = null, string? spanId = null)
    {
        if (value == 0)
        {
            return;
        }

        var kept = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, text) in labels)
        {
            if (key == TraceIdLabel && traceId is null && ProfileSample.HexId(text, 32) is { } trace)
            {
                traceId = trace;
            }
            else if (key == SpanIdLabel && spanId is null && ProfileSample.HexId(text, 16) is { } span)
            {
                spanId = span;
            }
            else
            {
                kept[key] = text;
            }
        }

        var count = Math.Min(leafFirst.Count, MaxFrames);
        var stack = new string[count];
        for (var i = 0; i < count; i++)
        {
            var frame = leafFirst[leafFirst.Count - 1 - i];
            stack[i] = frame.Length > MaxFrameLength ? frame[..MaxFrameLength] : frame;
        }

        var id = new StringBuilder().Append(type).Append('\0').Append(unit).Append('\0').Append(traceId).Append('\0').Append(spanId).Append('\u0001');
        foreach (var frame in stack)
        {
            id.Append(frame).Append('\0');
        }

        id.Append('\u0002');
        foreach (var (k, v) in kept)
        {
            id.Append(k).Append('\u0001').Append(v).Append('\0');
        }

        var identity = id.ToString();
        if (_samples.TryGetValue(identity, out var existing))
        {
            _samples[identity] = existing with { Value = checked(existing.Value + value) };
            return;
        }

        _samples[identity] = new ProfileSample
        {
            Timestamp = profile.Timestamp,
            EndTime = profile.EndTime,
            Service = profile.Service ?? kept.GetValueOrDefault("service.name"),
            Environment = profile.Environment,
            Type = type,
            Unit = unit,
            Stack = stack,
            Value = value,
            TraceId = traceId,
            SpanId = spanId,
            Labels = new Dictionary<string, string>(kept, StringComparer.Ordinal),
            Resource = profile.Resource,
            ProfileId = profile.ProfileId,
            IngestedAt = profile.IngestedAt,
        };
    }

    public IEnumerable<ProfileSample> Samples => _samples.Values;

    /// <summary>A new profile id: 16 random bytes as hex.</summary>
    public static string NewProfileId() => Guid.NewGuid().ToString("N");
}
