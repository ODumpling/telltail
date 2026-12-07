using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace TellTail.Core.Profiles;

/// <summary>
/// A normalized profile sample: one stack and its value in one profile, for one sample type. The internal record every
/// profile ingest format (pprof, OTLP profiles) maps to and every store persists: samples of a profile with the same
/// stack, labels and trace link are summed at ingest, so a row is a distinct stack of a profile. A flame graph sums the
/// values of every row matching its filter by stack.
/// </summary>
public sealed record ProfileSample
{
    /// <summary>When the profile started (UTC).</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>When the profile ended: <see cref="Timestamp"/> plus its duration (equal for a snapshot such as a heap profile).</summary>
    public required DateTimeOffset EndTime { get; init; }

    public string? Service { get; init; }

    public string? Environment { get; init; }

    /// <summary>The sample type, e.g. <c>cpu</c>, <c>wall</c>, <c>alloc_space</c>, <c>inuse_objects</c>.</summary>
    public required string Type { get; init; }

    /// <summary>The unit of <see cref="Value"/>, e.g. <c>nanoseconds</c>, <c>bytes</c>, <c>count</c>.</summary>
    public required string Unit { get; init; }

    /// <summary>Function names, root (outermost caller) first, leaf last.</summary>
    public required IReadOnlyList<string> Stack { get; init; }

    public required long Value { get; init; }

    /// <summary>Lower-case hex trace id the sample was taken in, from an OTLP link or a <c>trace_id</c> label.</summary>
    public string? TraceId { get; init; }

    /// <summary>Lower-case hex span id the sample was taken in, from an OTLP link or a <c>span_id</c> label.</summary>
    public string? SpanId { get; init; }

    /// <summary>The sample's labels (pprof labels, OTLP sample and profile attributes) as text.</summary>
    public IReadOnlyDictionary<string, string> Labels { get; init; } = Empty;

    /// <summary>Attributes of the profiled process/host (e.g. host.name).</summary>
    public IReadOnlyDictionary<string, string> Resource { get; init; } = Empty;

    /// <summary>The profile the sample is from (OTLP profile id, or one made up at ingest), lower-case hex.</summary>
    public required string ProfileId { get; init; }

    /// <summary>When the server accepted the profile (UTC).</summary>
    public required DateTimeOffset IngestedAt { get; init; }

    /// <summary>API key the profile was ingested with, if any.</summary>
    public uint? ApiKeyId { get; init; }

    /// <summary>A 64-bit hash of <see cref="Stack"/>: what a flame graph groups samples by.</summary>
    public ulong StackId => HashStack(Stack);

    /// <summary>The <see cref="StackId"/> of <paramref name="stack"/> (frames root first).</summary>
    public static ulong HashStack(IReadOnlyList<string> stack)
    {
        var text = new StringBuilder();
        foreach (var frame in stack)
        {
            text.Append(frame).Append('\0');
        }

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()), hash);
        return BinaryPrimitives.ReadUInt64LittleEndian(hash);
    }

    /// <summary><paramref name="text"/> as a lower-case hex id of <paramref name="digits"/> digits (32: a trace, 16: a span), or null if it isn't one (or is all zero).</summary>
    public static string? HexId(string text, int digits) =>
        text.Length == digits && text.All(char.IsAsciiHexDigit) && text.Any(c => c != '0') ? text.ToLowerInvariant() : null;

    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();
}

/// <summary>Samples from one ingest request, and how many profiles in it were refused (with the first reason).</summary>
public sealed record ProfileBatch(IReadOnlyList<ProfileSample> Samples, int Profiles, int Rejected = 0, string? Error = null);
