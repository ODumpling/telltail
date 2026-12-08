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

    /// <summary>
    /// What reading <see cref="Stack"/> costs a flame graph (<see cref="SizeOf"/>), stored beside it: a read stops at its
    /// budget (<see cref="FlameGraph.MaxStackSize"/>) from the stored sizes, before reading any frames.
    /// </summary>
    public uint StackSize => SizeOf(Stack);

    /// <summary>
    /// The largest value a sample, a stack's sum or a total may have: 2^53, the largest integer a JSON reader (a browser)
    /// holds exactly. Ingest drops samples past it; reads clamp sums to it.
    /// </summary>
    public const long MaxValue = 1L << 53;

    /// <summary>
    /// The <see cref="StackSize"/> of <paramref name="stack"/>: its frames' UTF-8 bytes (a lone surrogate counts as the
    /// replacement character's 3) plus <see cref="FlameGraph.FrameOverhead"/> each. Ingest cuts a stack (from the root)
    /// before the frame that would take it past 128 KiB, or past 1024 frames.
    /// </summary>
    public static uint SizeOf(IReadOnlyList<string> stack)
    {
        long size = 0;
        foreach (var frame in stack)
        {
            size += Encoding.UTF8.GetByteCount(frame) + FlameGraph.FrameOverhead;
        }

        return (uint)Math.Min(size, uint.MaxValue);
    }

    /// <summary>The <see cref="StackId"/> of <paramref name="stack"/> (frames root first).</summary>
    public static ulong HashStack(IReadOnlyList<string> stack)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        HashStack(stack, hash, HashText);
        return BinaryPrimitives.ReadUInt64LittleEndian(hash);
    }

    /// <summary>
    /// SHA-256 over each frame's <see cref="HashText"/> in turn, into <paramref name="hash"/>: its first 8 bytes are the
    /// <see cref="StackId"/>. Frames are hashed one by one, so <paramref name="hashText"/> may remember a frame shared
    /// by many stacks and a deep stack is never copied into one string.
    /// </summary>
    public static void HashStack(IReadOnlyList<string> stack, Span<byte> hash, Func<string, UInt128> hashText)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> item = stackalloc byte[16];
        foreach (var frame in stack)
        {
            BinaryPrimitives.WriteUInt128LittleEndian(item, hashText(frame));
            sha.AppendData(item);
        }

        sha.GetHashAndReset(hash);
    }

    /// <summary>
    /// The id of a frame name where a store keeps stacks as lists of ids and names apart (the embedded store): the first
    /// 8 bytes of the SHA-256 of its UTF-8, big-endian, so SQL computes the same one from the name's hex digest (DuckDB:
    /// <c>('0x' || left(sha256(name), 16))::UBIGINT</c>). The same in every segment and table: merging needs no remapping.
    /// </summary>
    public static ulong FrameId(string name) => BinaryPrimitives.ReverseEndianness((ulong)HashText(name));

    /// <summary>A 128-bit hash of a label set (each key and value by <paramref name="hashText"/>), the same in any order.</summary>
    public static UInt128 HashLabels(IEnumerable<KeyValuePair<string, string>> labels, Func<string, UInt128> hashText)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> item = stackalloc byte[32];
        foreach (var (key, value) in labels.OrderBy(l => l.Key, StringComparer.Ordinal))
        {
            BinaryPrimitives.WriteUInt128LittleEndian(item, hashText(key));
            BinaryPrimitives.WriteUInt128LittleEndian(item[16..], hashText(value));
            sha.AppendData(item);
        }

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        sha.GetHashAndReset(hash);
        return BinaryPrimitives.ReadUInt128LittleEndian(hash);
    }

    /// <summary>The first 128 bits of the SHA-256 of <paramref name="text"/>'s UTF-8.</summary>
    public static UInt128 HashText(string text)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        var size = Encoding.UTF8.GetMaxByteCount(text.Length);
        if (size <= 1024)
        {
            Span<byte> bytes = stackalloc byte[size];
            SHA256.HashData(bytes[..Encoding.UTF8.GetBytes(text, bytes)], hash);
        }
        else
        {
            SHA256.HashData(Encoding.UTF8.GetBytes(text), hash);
        }

        return BinaryPrimitives.ReadUInt128LittleEndian(hash);
    }

    /// <summary>
    /// Sums the samples that are the same row (profile and its start, type, unit, service, environment, trace link, stack and labels),
    /// keeping the first's order: what a profile's rows become when applied properties or redaction make two label sets
    /// equal, so no two stored rows of a profile differ only in their value. Sums clamp at <see cref="MaxValue"/>.
    /// </summary>
    public static IReadOnlyList<ProfileSample> Merge(IReadOnlyList<ProfileSample> samples)
    {
        var rows = new Dictionary<(string, DateTimeOffset, string, string, string?, string?, string?, string?, ulong, UInt128), int>();
        var merged = new List<ProfileSample>(samples.Count);
        foreach (var sample in samples)
        {
            var key = (sample.ProfileId, sample.Timestamp, sample.Type, sample.Unit, sample.Service, sample.Environment, sample.TraceId, sample.SpanId, sample.StackId, HashLabels(sample.Labels, HashText));
            if (rows.TryGetValue(key, out var at))
            {
                merged[at] = merged[at] with { Value = Math.Min(MaxValue, merged[at].Value + Math.Min(sample.Value, MaxValue)) };
                continue;
            }

            rows[key] = merged.Count;
            merged.Add(sample);
        }

        return merged.Count == samples.Count ? samples : merged;
    }

    /// <summary><paramref name="text"/> as a lower-case hex id of <paramref name="digits"/> digits (32: a trace, 16: a span), or null if it isn't one (or is all zero).</summary>
    public static string? HexId(string text, int digits) =>
        text.Length == digits && text.All(char.IsAsciiHexDigit) && text.Any(c => c != '0') ? text.ToLowerInvariant() : null;

    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();
}

/// <summary>Samples from one ingest request, how many profiles in it were refused (with the first reason) and how many samples were dropped.</summary>
/// <param name="Dropped">Samples dropped for a value that is negative or past <see cref="ProfileSample.MaxValue"/>.</param>
public sealed record ProfileBatch(IReadOnlyList<ProfileSample> Samples, int Profiles, int Rejected = 0, string? Error = null, int Dropped = 0);
