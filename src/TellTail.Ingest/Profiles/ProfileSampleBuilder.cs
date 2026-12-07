using System.Buffers.Binary;
using System.Security.Cryptography;
using TellTail.Core.Profiles;

namespace TellTail.Ingest.Profiles;

/// <summary>
/// Collects one profile's samples, summing those with the same sample type, stack, labels and trace link, so a stored
/// row is one distinct stack of a profile. Shared by the pprof and OTLP profile formats.
/// </summary>
/// <remarks>
/// A row is identified by 128-bit hashes of its stack and labels, never by their text, and each new row is charged to
/// the request's <see cref="ProfileBudget"/>. A sample whose value is negative or past <see cref="ProfileSample.MaxValue"/>
/// is dropped and counted in <see cref="Dropped"/>; a row whose samples sum past it rejects the profile.
/// </remarks>
public sealed class ProfileSampleBuilder(ProfileSampleBuilder.Profile profile, ProfileBudget budget)
{
    /// <summary>Frames kept per stack (outermost first); deeper frames are cut off.</summary>
    public const int MaxFrames = 1024;

    /// <summary>Characters kept of a frame name.</summary>
    public const int MaxFrameLength = 512;

    /// <summary>Labels kept per sample (the first by key, ordinal); the rest are dropped.</summary>
    public const int MaxLabels = 64;

    /// <summary>Longest label key kept; a label with a longer key is dropped.</summary>
    public const int MaxLabelKeyLength = 256;

    /// <summary>Characters kept of a label value.</summary>
    public const int MaxLabelValueLength = 1024;

    /// <summary>Label keys whose values link a sample to a trace or span (when valid hex ids).</summary>
    public const string TraceIdLabel = "trace_id";

    public const string SpanIdLabel = "span_id";

    private readonly Dictionary<RowKey, ProfileSample> _samples = [];

    /// <summary>What every sample of a profile shares.</summary>
    public sealed record Profile(
        DateTimeOffset Timestamp, DateTimeOffset EndTime, string? Service, string? Environment, IReadOnlyDictionary<string, string> Resource,
        string ProfileId, DateTimeOffset IngestedAt);

    public int Count => _samples.Count;

    /// <summary>Samples dropped for a value that is negative or past <see cref="ProfileSample.MaxValue"/>.</summary>
    public int Dropped { get; private set; }

    /// <summary>
    /// Adds <paramref name="value"/> for <paramref name="stack"/>. A zero value is skipped; a negative one or one past
    /// <see cref="ProfileSample.MaxValue"/> is dropped. A <see cref="TraceIdLabel"/> or <see cref="SpanIdLabel"/> label
    /// that is a valid id (32 or 16 hex digits) sets the link when <paramref name="traceId"/> / <paramref name="spanId"/>
    /// aren't given, and is then left out of the labels. Of the others, those with a key longer than
    /// <see cref="MaxLabelKeyLength"/> are dropped, values are cut to <see cref="MaxLabelValueLength"/> and the first
    /// <see cref="MaxLabels"/> by key are kept. A <c>service.name</c> label sets the service of a profile sent without one.
    /// </summary>
    /// <exception cref="InvalidEventException">The row's values sum past <see cref="ProfileSample.MaxValue"/>.</exception>
    /// <exception cref="ProfileTooLargeException">The request's <see cref="ProfileBudget"/> is spent.</exception>
    internal void Add(
        string type, string unit, ProfileStack stack, long value, IReadOnlyDictionary<string, string> labels,
        string? traceId = null, string? spanId = null)
    {
        if (value == 0)
        {
            return;
        }

        if (value is < 0 or > ProfileSample.MaxValue)
        {
            Dropped++;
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
            else if (key.Length <= MaxLabelKeyLength)
            {
                kept[key] = budget.Truncate(text, MaxLabelValueLength);
            }
        }

        IEnumerable<KeyValuePair<string, string>> stored = kept.Count > MaxLabels ? kept.Take(MaxLabels) : kept;
        var identity = new RowKey(type, unit, traceId, spanId, stack.Hash, ProfileSample.HashLabels(stored, budget.HashText));
        if (_samples.TryGetValue(identity, out var existing))
        {
            var sum = existing.Value + value; // both at most 2^53: no overflow
            _samples[identity] = sum > ProfileSample.MaxValue
                ? throw new InvalidEventException($"A stack's '{type}' values sum past 2^53.")
                : existing with { Value = sum };
            return;
        }

        var row = new Dictionary<string, string>(stored, StringComparer.Ordinal);
        budget.Charge(stack.Cost + row.Sum(l => (long)ProfileBudget.ItemOverhead + l.Key.Length + l.Value.Length));
        _samples[identity] = new ProfileSample
        {
            Timestamp = profile.Timestamp,
            EndTime = profile.EndTime,
            Service = profile.Service ?? row.GetValueOrDefault("service.name"),
            Environment = profile.Environment,
            Type = type,
            Unit = unit,
            Stack = stack.Frames,
            Value = value,
            TraceId = traceId,
            SpanId = spanId,
            Labels = row,
            Resource = profile.Resource,
            ProfileId = profile.ProfileId,
            IngestedAt = profile.IngestedAt,
        };
    }

    public IEnumerable<ProfileSample> Samples => _samples.Values;

    /// <summary>A new profile id: 16 random bytes as hex.</summary>
    public static string NewProfileId() => Guid.NewGuid().ToString("N");

    /// <summary>The last segment of a file path, split at <c>/</c> and <c>\</c> whatever the server's OS.</summary>
    public static string FileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    private readonly record struct RowKey(string Type, string Unit, string? TraceId, string? SpanId, UInt128 Stack, UInt128 Labels);
}

/// <summary>
/// A stack as stored: at most <see cref="ProfileSampleBuilder.MaxFrames"/> frames, root first, with its hash and what
/// it costs a <see cref="ProfileBudget"/> per row. Built once and shared by the sample types and samples that have it.
/// </summary>
internal sealed class ProfileStack
{
    private ProfileStack(string[] frames, ProfileBudget budget)
    {
        Frames = frames;
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        ProfileSample.HashStack(frames, hash, budget.HashText);
        Hash = BinaryPrimitives.ReadUInt128LittleEndian(hash);
        Cost = frames.Sum(f => (long)f.Length + ProfileBudget.ItemOverhead);
    }

    public string[] Frames { get; }

    /// <summary>The first 128 bits of the stack's hash (the first 64 are its <see cref="ProfileSample.StackId"/>).</summary>
    public UInt128 Hash { get; }

    /// <summary>Its frames' characters plus <see cref="ProfileBudget.ItemOverhead"/> each.</summary>
    public long Cost { get; }

    /// <summary>
    /// The stack of <paramref name="locations"/> given leaf first, each a run of frames leaf first
    /// (<paramref name="framesOf"/>, already cut to <see cref="ProfileSampleBuilder.MaxFrameLength"/>): read from the
    /// root end and stopped at <see cref="ProfileSampleBuilder.MaxFrames"/>, so a deep or repetitive stack costs no more
    /// than the frames kept.
    /// </summary>
    public static ProfileStack FromLeafFirst<T>(IReadOnlyList<T> locations, Func<T, IReadOnlyList<string>> framesOf, ProfileBudget budget)
    {
        var frames = new List<string>(Math.Min(locations.Count, ProfileSampleBuilder.MaxFrames));
        for (var i = locations.Count - 1; i >= 0 && frames.Count < ProfileSampleBuilder.MaxFrames; i--)
        {
            var lines = framesOf(locations[i]);
            for (var j = lines.Count - 1; j >= 0 && frames.Count < ProfileSampleBuilder.MaxFrames; j--)
            {
                frames.Add(lines[j]);
            }
        }

        return new ProfileStack([.. frames], budget);
    }
}

/// <summary>
/// What one ingest request may expand to, shared by all its profiles: the characters of the stacks and labels of the
/// rows it stores (<see cref="MaxExpandedChars"/>), and the bytes of original pprof payloads it decompresses (the request
/// body limit). Past either, the profile is refused (<see cref="ProfileTooLargeException"/>), so a small request can't
/// expand into far more than it sent. It also remembers the hashes and cut copies of long strings the request repeats.
/// </summary>
/// <param name="maxDecompressedBytes">Bytes of gzip payloads that may be decompressed in all.</param>
public sealed class ProfileBudget(long maxDecompressedBytes)
{
    /// <summary>
    /// Characters of stack frames and labels one request may store across all its rows: 64 Mi, each frame and label
    /// counting <see cref="ItemOverhead"/> more than its text.
    /// </summary>
    public const long MaxExpandedChars = 64L * 1024 * 1024;

    /// <summary>What a frame or label costs on top of its characters (its reference and separators).</summary>
    public const int ItemOverhead = 16;

    // Strings at least this long have their hash and cut copy remembered (by reference: a request's frames and label
    // values come from its string tables); shorter ones cost little to hash again.
    private const int RememberedLength = 32;

    private readonly Dictionary<string, UInt128> _hashes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(string, int), string> _cut = new(CutComparer.Instance);
    private long _chars;
    private long _decompressed;

    /// <summary>Characters charged so far.</summary>
    public long ExpandedChars => _chars;

    /// <summary>Bytes that may still be decompressed.</summary>
    public long DecompressedBytesLeft => Math.Max(0, maxDecompressedBytes - _decompressed);

    internal void Charge(long chars)
    {
        _chars += chars;
        if (_chars > MaxExpandedChars)
        {
            throw new ProfileTooLargeException(
                $"The profiles expand past {MaxExpandedChars / (1024 * 1024)} Mi characters of stacks and labels; send fewer distinct stacks or labels per request.");
        }
    }

    /// <summary>Gives back what a refused profile charged (to <paramref name="chars"/>), so the request's other profiles may use it.</summary>
    internal void RefundTo(long chars) => _chars = Math.Min(_chars, chars);

    internal void Decompressed(long bytes) => _decompressed += bytes;

    /// <summary><see cref="ProfileSample.HashText"/>, remembered for long strings.</summary>
    internal UInt128 HashText(string text)
    {
        if (text.Length < RememberedLength)
        {
            return ProfileSample.HashText(text);
        }

        if (!_hashes.TryGetValue(text, out var hash))
        {
            hash = ProfileSample.HashText(text);
            _hashes[text] = hash;
        }

        return hash;
    }

    /// <summary><paramref name="text"/> cut to <paramref name="max"/> characters, the same copy each time it is cut.</summary>
    internal string Truncate(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        if (!_cut.TryGetValue((text, max), out var cut))
        {
            cut = text[..max];
            _cut[(text, max)] = cut;
        }

        return cut;
    }

    private sealed class CutComparer : IEqualityComparer<(string Text, int Max)>
    {
        public static readonly CutComparer Instance = new();

        public bool Equals((string Text, int Max) x, (string Text, int Max) y) => ReferenceEquals(x.Text, y.Text) && x.Max == y.Max;

        public int GetHashCode((string Text, int Max) obj) => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Text), obj.Max);
    }
}

/// <summary>A profile (or the request it is in) expands past its <see cref="ProfileBudget"/>: 413 for pprof, a rejected profile for OTLP.</summary>
public sealed class ProfileTooLargeException(string message) : Exception(message);
