using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Google.Protobuf;
using Google.Protobuf.Collections;
using Perftools.Profiles;
using TellTail.Core.Profiles;
using TellTail.Ingest.Profiles;

namespace TellTail.Ingest.Pprof;

/// <summary>What a pprof upload doesn't say about itself: given as query parameters, they win over the profile's own.</summary>
public sealed record PprofOptions
{
    public string? Service { get; init; }

    public string? Environment { get; init; }

    /// <summary>When the profile started; else its <c>time_nanos</c>, else the ingest time less its duration.</summary>
    public DateTimeOffset? Time { get; init; }

    /// <summary>How long it ran; else its <c>duration_nanos</c>.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>Labels added to every sample (a sample's own label of the same key wins).</summary>
    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    public IReadOnlyDictionary<string, string> Resource { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// Reads a pprof <c>profile.proto</c> (gzip-compressed, as Go and most agents write it, or not) into
/// <see cref="ProfileSample"/>s: one per sample type of each distinct stack and label set, values summed.
/// </summary>
/// <remarks>
/// A frame is its function's name (else its system name; a location without lines is its address in hex, after its
/// mapping's file name when known); inlined functions are frames of their own, innermost first, as pprof lists them.
/// A stack keeps its outermost <see cref="ProfileSampleBuilder.MaxFrames"/> frames, each cut to
/// <see cref="ProfileSampleBuilder.MaxFrameLength"/> characters. String labels are kept as they are, numeric ones as
/// decimal text (bounded as <see cref="ProfileSampleBuilder.Add"/> says). <c>trace_id</c> and <c>span_id</c> labels holding
/// hex ids link a sample to a trace (see <see cref="ProfileSampleBuilder"/>). <c>drop_frames</c>/<c>keep_frames</c>
/// are ignored. Rejected (<see cref="InvalidEventException"/>): bytes that aren't a profile, a string table not starting
/// with "", an index or id that refers to nothing, a sample whose value count differs from the sample types', no sample
/// types, a time after 2149-06-06, or a stack whose values sum past 2^53; a sample value that is negative or past 2^53
/// is dropped (<see cref="ProfileBatch.Dropped"/>).
/// </remarks>
public static class PprofParser
{
    private static readonly byte[] GzipMagic = [0x1f, 0x8b];

    /// <summary>Whether <paramref name="body"/> starts like a gzip stream.</summary>
    public static bool IsGzip(ReadOnlySpan<byte> body) => body.StartsWith(GzipMagic);

    /// <summary>
    /// Gunzips <paramref name="body"/> if it is gzip, refusing more than <paramref name="maxBytes"/> decompressed:
    /// <c>null</c> then. Throws <see cref="InvalidDataException"/> on a corrupt stream.
    /// </summary>
    public static ReadOnlyMemory<byte>? Decompress(ReadOnlyMemory<byte> body, long maxBytes)
    {
        if (!IsGzip(body.Span))
        {
            return body.Length > maxBytes ? null : body;
        }

        using var input = new MemoryStream(body.ToArray(), writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = gzip.Read(chunk)) > 0)
        {
            if (output.Length + read > maxBytes)
            {
                return null;
            }

            output.Write(chunk, 0, read);
        }

        return output.GetBuffer().AsMemory(0, (int)output.Length);
    }

    /// <summary>
    /// Parses an uncompressed profile (see <see cref="Decompress"/>) on its own budget: <see cref="ProfileBudget.MaxChars"/>
    /// for its size, and at most <paramref name="maxRows"/> rows.
    /// </summary>
    /// <exception cref="InvalidEventException">The profile is malformed.</exception>
    /// <exception cref="ProfileTooLargeException">Its rows (stacks, labels, resource) expand past its budget, or are more than <paramref name="maxRows"/>.</exception>
    public static ProfileBatch Parse(ReadOnlyMemory<byte> profileBytes, PprofOptions options, DateTimeOffset ingestedAt, int maxRows = int.MaxValue) =>
        Parse(profileBytes, options, ingestedAt, new ProfileBudget(0, profileBytes.Length, maxRows));

    /// <summary>Parses an uncompressed profile, charging what it stores to <paramref name="budget"/> (shared with the rest of its request).</summary>
    public static ProfileBatch Parse(ReadOnlyMemory<byte> profileBytes, PprofOptions options, DateTimeOffset ingestedAt, ProfileBudget budget)
    {
        Profile profile;
        try
        {
            profile = Profile.Parser.ParseFrom(profileBytes.Span);
        }
        catch (InvalidProtocolBufferException ex)
        {
            throw new InvalidEventException($"The body is not a pprof profile: {ex.Message}");
        }

        var builder = Read(profile, options, ingestedAt, budget);
        return new ProfileBatch([.. builder.Samples], 1, Dropped: builder.Dropped);
    }

    private static ProfileSampleBuilder Read(Profile profile, PprofOptions options, DateTimeOffset ingestedAt, ProfileBudget budget)
    {
        var strings = profile.StringTable;
        if (strings.Count == 0 || strings[0] != "")
        {
            throw new InvalidEventException("The profile's string table must start with an empty string.");
        }

        // Each string is checked for NUL once, however many labels and lines refer to it.
        var checkedStrings = new bool[strings.Count];
        string Str(long index, string field)
        {
            if (index < 0 || index >= strings.Count)
            {
                throw new InvalidEventException($"'{field}' refers to string {index}, past the string table.");
            }

            var text = strings[(int)index];
            if (!checkedStrings[index])
            {
                Otlp.OtlpValues.NoNul(text, field);
                checkedStrings[index] = true;
            }

            return text;
        }

        if (profile.SampleType.Count == 0)
        {
            throw new InvalidEventException("The profile has no sample types.");
        }

        var types = profile.SampleType.Select(t => (Type: Str(t.Type, "sample_type.type"), Unit: Str(t.Unit, "sample_type.unit"))).ToList();
        if (types.Any(t => t.Type.Length == 0))
        {
            throw new InvalidEventException("Every sample type must have a name.");
        }

        foreach (var (type, unit) in types)
        {
            ProfileSampleBuilder.CheckType(type, unit);
        }

        var profileLabels = ProfileSampleBuilder.TrimProfileLabels(options.Labels);

        var functions = new Dictionary<ulong, Function>();
        foreach (var function in profile.Function)
        {
            functions[function.Id] = function;
        }

        // Each function's frame name, cut once: lines refer to them many times.
        var names = new Dictionary<ulong, string>();
        string FunctionName(ulong id)
        {
            if (names.TryGetValue(id, out var frame))
            {
                return frame;
            }

            if (!functions.TryGetValue(id, out var function))
            {
                throw new InvalidEventException($"A line refers to function {id}, which the profile doesn't have.");
            }

            var name = Str(function.Name, "function.name");
            frame = budget.Truncate(
                name.Length > 0 ? name : Str(function.SystemName, "function.system_name") is { Length: > 0 } system ? system : "(unknown)",
                ProfileSampleBuilder.MaxFrameLength);
            names[id] = frame;
            return frame;
        }

        var mappings = new Dictionary<ulong, Mapping>();
        foreach (var mapping in profile.Mapping)
        {
            mappings[mapping.Id] = mapping;
        }

        // Each location's frames, leaf first (inlined functions innermost first): every line is resolved once here.
        var locations = new Dictionary<ulong, string[]>();
        foreach (var location in profile.Location)
        {
            locations[location.Id] = Frames(location);
        }

        string[] Frames(Location location)
        {
            if (location.Line.Count == 0)
            {
                var file = location.MappingId != 0 && mappings.TryGetValue(location.MappingId, out var mapping) ? Str(mapping.Filename, "mapping.filename") : "";
                var address = "0x" + location.Address.ToString("x", CultureInfo.InvariantCulture);
                return [budget.Truncate(file.Length > 0 ? $"{ProfileSampleBuilder.FileName(file)} {address}" : address, ProfileSampleBuilder.MaxFrameLength)];
            }

            return [.. location.Line.Select(line => FunctionName(line.FunctionId))];
        }

        var duration = options.Duration ?? TimeSpan.FromTicks(Math.Max(0, profile.DurationNanos) / 100);
        var start = options.Time
            ?? (profile.TimeNanos > 0 ? DateTimeOffset.UnixEpoch.AddTicks(profile.TimeNanos / 100) : ingestedAt - duration);
        if (start > EventNormalizer.MaxTimestamp || start + duration > EventNormalizer.MaxTimestamp || start < DateTimeOffset.UnixEpoch)
        {
            throw new InvalidEventException("The profile's time must be between 1970 and 2149-06-06.");
        }

        var builder = new ProfileSampleBuilder(
            new ProfileSampleBuilder.Profile(start, start + duration, options.Service, options.Environment, options.Resource, ProfileSampleBuilder.NewProfileId(), ingestedAt),
            budget);

        // Each location's frame hashes and sizes are worked out once, when a stack first holds it.
        var runs = new Dictionary<ulong, FrameRun>();
        FrameRun Run(ulong id) => runs.TryGetValue(id, out var run) ? run : runs[id] = new FrameRun(locations[id], budget);

        // Each distinct location sequence is checked and its stack built (and hashed) once, however many samples have it;
        // the sequence is the sample's own (no copy is kept).
        var stacks = new Dictionary<RepeatedField<ulong>, ProfileStack?>(new LocationsComparer());
        var known = stacks.GetAlternateLookup<ReadOnlySpan<ulong>>();
        var ids = new ulong[16];
        foreach (var sample in profile.Sample)
        {
            if (sample.Value.Count != types.Count)
            {
                throw new InvalidEventException($"A sample has {sample.Value.Count} values for {types.Count} sample types.");
            }

            if (ids.Length < sample.LocationId.Count)
            {
                ids = new ulong[Math.Max(sample.LocationId.Count, ids.Length * 2)];
            }

            sample.LocationId.CopyTo(ids, 0);
            var sequence = ids.AsSpan(0, sample.LocationId.Count);
            if (!known.TryGetValue(sequence, out var stack))
            {
                foreach (var id in sequence)
                {
                    if (!locations.ContainsKey(id))
                    {
                        throw new InvalidEventException($"A sample refers to location {id}, which the profile doesn't have.");
                    }
                }

                stacks[sample.LocationId] = null;
            }

            // A sample without a value that counts (only zero, negative or past 2^53) adds nothing: its references are
            // checked and its values dropped, its stack and labels never built. So every stack built is in a row, charged
            // to the budget when it is new.
            var counts = sample.Value.Any(ProfileSampleBuilder.Counts);
            foreach (var label in sample.Label)
            {
                Str(label.Key, "label.key");
                Str(label.Str, "label.str");
            }

            if (!counts)
            {
                builder.Drop(sample.Value);
                continue;
            }

            if (stack is null)
            {
                // Two location sequences with the same frames share one stack (the budget keeps the request's stacks).
                stack = ProfileStack.FromLeafFirst(sample.LocationId, Run, budget);
                stacks[sample.LocationId] = stack;
            }

            var labels = new Dictionary<string, string>(profileLabels, StringComparer.Ordinal);
            foreach (var label in sample.Label)
            {
                // A string label, else a numeric one (as decimal text); with neither set, the empty string (index 0).
                labels[Str(label.Key, "label.key")] = label.Str != 0 || (label.Num == 0 && label.NumUnit == 0)
                    ? Str(label.Str, "label.str")
                    : label.Num.ToString(CultureInfo.InvariantCulture);
            }

            for (var i = 0; i < types.Count; i++)
            {
                builder.Add(types[i].Type, types[i].Unit, stack, sample.Value[i], labels);
            }
        }

        return builder;
    }

    /// <summary>
    /// Location id sequences (the samples' own fields) by value: the hash over their bytes (seeded per process), looked up
    /// by span. Keys are added as fields, never made from a span.
    /// </summary>
    private sealed class LocationsComparer : IEqualityComparer<RepeatedField<ulong>>, IAlternateEqualityComparer<ReadOnlySpan<ulong>, RepeatedField<ulong>>
    {
        private ulong[] _ids = new ulong[16];

        public bool Equals(RepeatedField<ulong>? x, RepeatedField<ulong>? y) => ReferenceEquals(x, y) || (x is not null && y is not null && x.SequenceEqual(y));

        public int GetHashCode(RepeatedField<ulong> obj)
        {
            if (_ids.Length < obj.Count)
            {
                _ids = new ulong[Math.Max(obj.Count, _ids.Length * 2)];
            }

            obj.CopyTo(_ids, 0);
            return GetHashCode(_ids.AsSpan(0, obj.Count));
        }

        public bool Equals(ReadOnlySpan<ulong> alternate, RepeatedField<ulong> other)
        {
            if (alternate.Length != other.Count)
            {
                return false;
            }

            for (var i = 0; i < alternate.Length; i++)
            {
                if (alternate[i] != other[i])
                {
                    return false;
                }
            }

            return true;
        }

        public int GetHashCode(ReadOnlySpan<ulong> alternate)
        {
            var hash = default(HashCode);
            hash.AddBytes(MemoryMarshal.AsBytes(alternate));
            return hash.ToHashCode();
        }

        public RepeatedField<ulong> Create(ReadOnlySpan<ulong> alternate) => throw new NotSupportedException();
    }
}
