using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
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

    /// <summary>
    /// Most <see cref="ProfileSample.StackSize"/> of a stack (its names' UTF-8 bytes plus
    /// <see cref="FlameGraph.FrameOverhead"/> a frame): 128 KiB, 1024 frames of 96 bytes. Deeper frames are cut off, as past
    /// <see cref="MaxFrames"/>. It bounds what a read of the stored stacks holds at once: the embedded store decompresses
    /// a stack column 2048 rows at a time, whichever of them the read needs.
    /// </summary>
    public const int MaxStackSize = 128 * 1024;

    /// <summary>Labels kept per sample (the first by key, ordinal); the rest are dropped.</summary>
    public const int MaxLabels = 64;

    /// <summary>Longest label key kept; a label with a longer key is dropped.</summary>
    public const int MaxLabelKeyLength = 256;

    /// <summary>Characters kept of a label value.</summary>
    public const int MaxLabelValueLength = 1024;

    /// <summary>Label keys whose values link a sample to a trace or span (when valid hex ids).</summary>
    public const string TraceIdLabel = "trace_id";

    public const string SpanIdLabel = "span_id";

    /// <summary>Longest sample type or unit; a longer one rejects the profile.</summary>
    public const int MaxTypeLength = 256;

    private readonly Dictionary<RowKey, ProfileSample> _samples = [];

    // What every row of the profile stores again (its resource, profile id, service and environment), charged with each.
    private readonly long _rowCost =
        profile.Resource.Sum(r => (long)ProfileBudget.ItemOverhead + r.Key.Length + r.Value.Length)
        + ProfileBudget.ItemOverhead * 3 + profile.ProfileId.Length + (profile.Service?.Length ?? 0) + (profile.Environment?.Length ?? 0);

    /// <summary>What every sample of a profile shares.</summary>
    public sealed record Profile(
        DateTimeOffset Timestamp, DateTimeOffset EndTime, string? Service, string? Environment, IReadOnlyDictionary<string, string> Resource,
        string ProfileId, DateTimeOffset IngestedAt);

    public int Count => _samples.Count;

    /// <summary>Rejects a sample type or unit longer than <see cref="MaxTypeLength"/>: every row stores them.</summary>
    /// <exception cref="InvalidEventException">One is too long.</exception>
    public static void CheckType(string type, string unit)
    {
        if (type.Length > MaxTypeLength || unit.Length > MaxTypeLength)
        {
            throw new InvalidEventException($"A sample type and its unit must be at most {MaxTypeLength} characters each.");
        }
    }

    /// <summary>
    /// The labels of a whole profile (added to each of its samples) that can be among a sample's kept labels: those with a
    /// key of at most <see cref="MaxLabelKeyLength"/>, and of the rest the <see cref="TraceIdLabel"/> and
    /// <see cref="SpanIdLabel"/> ones and the first <see cref="MaxLabels"/> by key. A sample's own labels only add keys or
    /// replace values, and only those two keys are ever taken out (as the link), so a label past that rank always has
    /// <see cref="MaxLabels"/> kept keys before it and is never kept: trimmed once per profile, not once per sample.
    /// </summary>
    public static IReadOnlyDictionary<string, string> TrimProfileLabels(IReadOnlyDictionary<string, string> labels)
    {
        if (labels.Count <= MaxLabels && labels.Keys.All(k => k.Length <= MaxLabelKeyLength))
        {
            return labels;
        }

        var trimmed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in labels)
        {
            if (key is TraceIdLabel or SpanIdLabel)
            {
                trimmed[key] = value;
            }
        }

        foreach (var (key, value) in labels.Where(l => l.Key.Length <= MaxLabelKeyLength && l.Key is not (TraceIdLabel or SpanIdLabel))
            .OrderBy(l => l.Key, StringComparer.Ordinal).Take(MaxLabels))
        {
            trimmed[key] = value;
        }

        return trimmed;
    }

    /// <summary>Samples dropped for a value that is negative or past <see cref="ProfileSample.MaxValue"/>.</summary>
    public int Dropped { get; private set; }

    /// <summary>Whether <see cref="Add"/> keeps <paramref name="value"/>: it is positive and at most <see cref="ProfileSample.MaxValue"/>.</summary>
    public static bool Counts(long value) => value is > 0 and <= ProfileSample.MaxValue;

    /// <summary>
    /// What <see cref="Add"/> does with values none of which <see cref="Counts"/>, without their stack: zeros are skipped,
    /// the rest counted in <see cref="Dropped"/>.
    /// </summary>
    internal void Drop(IEnumerable<long> values) => Dropped += values.Count(v => v != 0);

    /// <summary>What <see cref="Add"/> does with a <paramref name="value"/> that <see cref="Counts"/> doesn't, without its stack.</summary>
    internal void Drop(long value) => Dropped += value != 0 ? 1 : 0;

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

        budget.ChargeRow();
        var row = new Dictionary<string, string>(stored, StringComparer.Ordinal);
        budget.Charge(stack.Cost + row.Sum(l => (long)ProfileBudget.ItemOverhead + l.Key.Length + l.Value.Length)
            + _rowCost + type.Length + unit.Length + (traceId?.Length ?? 0) + (spanId?.Length ?? 0));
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
    private ProfileStack(string[] frames, UInt128 hash, long cost)
    {
        Frames = frames;
        Hash = hash;
        Cost = cost;
    }

    public string[] Frames { get; }

    /// <summary>
    /// The first 128 bits of the stack's hash, as <see cref="ProfileSample.HashStack(IReadOnlyList{string}, Span{byte}, Func{string, UInt128})"/>
    /// gives it (the first 64 are its <see cref="ProfileSample.StackId"/>).
    /// </summary>
    public UInt128 Hash { get; }

    /// <summary>Its frames' characters plus <see cref="ProfileBudget.ItemOverhead"/> each.</summary>
    public long Cost { get; }

    /// <summary>
    /// The stack of <paramref name="locations"/> given leaf first, each a run of frames leaf first (<paramref name="runOf"/>):
    /// read from the root end and stopped at <see cref="ProfileSampleBuilder.MaxFrames"/>, or before the frame that would
    /// take its <see cref="ProfileSample.StackSize"/> past <see cref="ProfileSampleBuilder.MaxStackSize"/>, so a deep or
    /// repetitive stack costs no more than the frames kept. Each frame's hash and size come from its run, worked out once
    /// per location, so a stack costs one SHA-256 over 16 bytes a frame; a stack with the same frames as one the request
    /// built before is that one (<see cref="ProfileBudget"/>), not a copy.
    /// </summary>
    public static ProfileStack FromLeafFirst<T>(IReadOnlyList<T> locations, Func<T, FrameRun> runOf, ProfileBudget budget)
    {
        var frames = budget.Frames;
        var hashes = budget.FrameHashes;
        frames.Clear();
        long size = 0, cost = 0;
        for (var i = locations.Count - 1; i >= 0; i--)
        {
            var run = runOf(locations[i]);
            if (frames.Count + run.Frames.Length <= ProfileSampleBuilder.MaxFrames && size + run.Size <= ProfileSampleBuilder.MaxStackSize)
            {
                run.Hashes.CopyTo(hashes.AsSpan(frames.Count * FrameRun.HashSize));
                for (var j = run.Frames.Length - 1; j >= 0; j--)
                {
                    frames.Add(run.Frames[j]);
                }

                size += run.Size;
                cost += run.Cost;
                continue;
            }

            // The run doesn't fit whole: its frames up to the one that doesn't, root end first, and no more.
            for (var j = run.Frames.Length - 1; j >= 0; j--)
            {
                var frameSize = run.Sizes[j];
                if (frames.Count == ProfileSampleBuilder.MaxFrames || size + frameSize > ProfileSampleBuilder.MaxStackSize)
                {
                    break;
                }

                run.Hashes.AsSpan((run.Frames.Length - 1 - j) * FrameRun.HashSize, FrameRun.HashSize).CopyTo(hashes.AsSpan(frames.Count * FrameRun.HashSize));
                frames.Add(run.Frames[j]);
                size += frameSize;
                cost += run.Frames[j].Length + ProfileBudget.ItemOverhead;
            }

            break;
        }

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(hashes.AsSpan(0, frames.Count * FrameRun.HashSize), hash);
        var id = BinaryPrimitives.ReadUInt128LittleEndian(hash);
        return budget.Stacks.TryGetValue(id, out var same) ? same : budget.Stacks[id] = new ProfileStack([.. frames], id, cost);
    }
}

/// <summary>
/// A location's frames, leaf first as pprof and OTLP list them (already cut to <see cref="ProfileSampleBuilder.MaxFrameLength"/>),
/// with what a stack needs of each: its <see cref="ProfileSample.HashText"/> and its share of
/// <see cref="ProfileSample.StackSize"/>. Worked out once per location, however many stacks hold it.
/// </summary>
internal sealed class FrameRun
{
    public const int HashSize = 16;

    public FrameRun(string[] frames, ProfileBudget budget)
    {
        Frames = frames;
        Hashes = new byte[frames.Length * HashSize];
        Sizes = new int[frames.Length];
        for (var j = 0; j < frames.Length; j++)
        {
            Sizes[j] = Encoding.UTF8.GetByteCount(frames[j]) + FlameGraph.FrameOverhead;
            Size += Sizes[j];
            Cost += frames[j].Length + ProfileBudget.ItemOverhead;

            // Root end first, the order a stack hashes them in.
            BinaryPrimitives.WriteUInt128LittleEndian(Hashes.AsSpan((frames.Length - 1 - j) * HashSize), budget.HashFrame(frames[j]));
        }
    }

    /// <summary>Leaf first.</summary>
    public string[] Frames { get; }

    /// <summary>Each frame's <see cref="ProfileSample.HashText"/>, root end first.</summary>
    public byte[] Hashes { get; }

    /// <summary>Each frame's UTF-8 bytes plus <see cref="FlameGraph.FrameOverhead"/>, leaf first.</summary>
    public int[] Sizes { get; }

    public long Size { get; }

    /// <summary>The frames' characters plus <see cref="ProfileBudget.ItemOverhead"/> each.</summary>
    public long Cost { get; }
}

/// <summary>
/// What one ingest request may expand to, shared by all its profiles: the characters of the stacks, labels and the rest of the
/// rows it stores (<see cref="MaxChars"/>: in proportion to the bytes it sent, at most <see cref="MaxExpandedChars"/>), the
/// rows it builds (<paramref name="maxRows"/>, the ingest queue's capacity), and the bytes of original pprof payloads it
/// decompresses (the request body limit). Past the characters or payload bytes the profile is refused
/// (<see cref="ProfileTooLargeException"/>), so a small request can't expand into far more than it sent; past the rows the
/// whole request is (<see cref="ProfileTooLargeException.WholeRequest"/>): it could never be queued. It also remembers the
/// hashes and cut copies of long strings the request repeats.
/// </summary>
/// <param name="maxDecompressedBytes">Bytes of gzip payloads that may be decompressed in all.</param>
/// <param name="requestBytes">The request's own bytes, uncompressed (a pprof profile, or an OTLP request as protobuf).</param>
/// <param name="maxRows">Most rows the request may build.</param>
public sealed class ProfileBudget(long maxDecompressedBytes, long requestBytes, int maxRows = int.MaxValue)
{
    /// <summary>
    /// Most characters one request may store across all its rows, however large: 64 Mi. A row costs its frames and labels, and
    /// also its own copy of its profile's resource attributes, sample type, unit, profile id, service and environment; each
    /// frame, label and resource attribute counts <see cref="ItemOverhead"/> more than its text.
    /// </summary>
    public const long MaxExpandedChars = 64L * 1024 * 1024;

    /// <summary>Characters any request may store (1 Mi), before <see cref="CharsPerByte"/> for each byte it sent.</summary>
    public const long BaseChars = 1024 * 1024;

    /// <summary>
    /// Characters a request may store per uncompressed byte it sent (or original pprof payload byte it had decompressed):
    /// real profiles store 30 to 40 per byte.
    /// </summary>
    public const int CharsPerByte = 64;

    /// <summary>What a frame, label or resource attribute costs on top of its characters (its reference and separators).</summary>
    public const int ItemOverhead = 16;

    // Strings at least this long have their hash and cut copy remembered (by reference: a request's frames and label
    // values come from its string tables); shorter ones cost little to hash again.
    private const int RememberedLength = 32;

    private readonly Dictionary<string, UInt128> _hashes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(string, int), string> _cut = new(CutComparer.Instance);
    private long _chars;
    private long _decompressed;
    private int _rows;

    /// <summary>Characters charged so far.</summary>
    public long ExpandedChars => _chars;

    /// <summary>Rows charged so far.</summary>
    public int Rows => _rows;

    /// <summary>
    /// Characters the request may store: <see cref="BaseChars"/> plus <see cref="CharsPerByte"/> for each byte it sent or had
    /// decompressed, at most <see cref="MaxExpandedChars"/>.
    /// </summary>
    public long MaxChars => Math.Min(MaxExpandedChars, BaseChars + (CharsPerByte * Math.Min(requestBytes + _decompressed, MaxExpandedChars)));

    /// <summary>Bytes that may still be decompressed.</summary>
    public long DecompressedBytesLeft => Math.Max(0, maxDecompressedBytes - _decompressed);

    internal void Charge(long chars)
    {
        _chars += chars;
        if (_chars > MaxChars)
        {
            throw new ProfileTooLargeException(
                $"The profiles expand past {MaxChars} characters of stacks, labels and resource attributes (every row stores its own copy; "
                + $"a request may store {BaseChars / 1024 / 1024} Mi plus {CharsPerByte} per byte it sends, at most {MaxExpandedChars / 1024 / 1024} Mi); "
                + "send fewer distinct stacks, labels or resource attributes per request.");
        }
    }

    /// <summary>Charges a new row: past <paramref name="maxRows"/> the whole request is refused.</summary>
    internal void ChargeRow()
    {
        if (++_rows > maxRows)
        {
            throw new ProfileTooLargeException($"Too many profile samples in one request; send at most {maxRows} per request.") { WholeRequest = true };
        }
    }

    /// <summary>
    /// Gives back what a refused profile charged (to <paramref name="chars"/> and <paramref name="rows"/>), so the request's
    /// other profiles may use it.
    /// </summary>
    internal void RefundTo(long chars, int rows)
    {
        _chars = Math.Min(_chars, chars);
        _rows = Math.Min(_rows, rows);
    }

    internal void Decompressed(long bytes) => _decompressed += bytes;

    /// <summary>
    /// The stacks the request has built, by hash: a stack of the same frames as one built before is that one, however
    /// different the locations it came from (the addresses or lines of one function).
    /// </summary>
    internal Dictionary<UInt128, ProfileStack> Stacks { get; } = [];

    /// <summary>Where <see cref="ProfileStack.FromLeafFirst"/> gathers a stack's frames.</summary>
    internal List<string> Frames { get; } = new(ProfileSampleBuilder.MaxFrames);

    /// <summary>Where <see cref="ProfileStack.FromLeafFirst"/> gathers a stack's frame hashes.</summary>
    internal byte[] FrameHashes { get; } = new byte[ProfileSampleBuilder.MaxFrames * FrameRun.HashSize];

    /// <summary>
    /// <see cref="ProfileSample.HashText"/> of a frame name, remembered (by reference) however short: frame names come
    /// from the request's string tables, so there are no more of them than it sent.
    /// </summary>
    internal UInt128 HashFrame(string frame)
    {
        if (!_hashes.TryGetValue(frame, out var hash))
        {
            hash = ProfileSample.HashText(frame);
            _hashes[frame] = hash;
        }

        return hash;
    }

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

    /// <summary>
    /// <paramref name="text"/> cut to <paramref name="max"/> characters (one fewer rather than split a surrogate pair), the
    /// same copy each time it is cut.
    /// </summary>
    internal string Truncate(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        if (!_cut.TryGetValue((text, max), out var cut))
        {
            cut = text[..(max > 0 && char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];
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

/// <summary>
/// A profile (or the request it is in) expands past its <see cref="ProfileBudget"/>: 413 for pprof, a rejected profile for
/// OTLP (413 when <see cref="WholeRequest"/>).
/// </summary>
public sealed class ProfileTooLargeException(string message) : Exception(message)
{
    /// <summary>The request has more rows than the ingest queue holds: no part of it can be stored.</summary>
    public bool WholeRequest { get; init; }
}
