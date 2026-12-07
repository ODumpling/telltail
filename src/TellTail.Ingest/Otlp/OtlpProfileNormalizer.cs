using Google.Protobuf.Collections;
using OpenTelemetry.Proto.Collector.Profiles.V1Development;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Profiles.V1Development;
using TellTail.Core.Profiles;
using TellTail.Ingest.Pprof;
using TellTail.Ingest.Profiles;

namespace TellTail.Ingest.Otlp;

/// <summary>
/// Maps OTLP profiles (<c>opentelemetry.proto.profiles.v1development</c>, as vendored: opentelemetry-proto v1.11.1) to
/// <see cref="ProfileSample"/>s. Shared by every OTLP transport.
/// </summary>
/// <remarks>
/// Every reference goes through the request's dictionary; an index past its table rejects the profile (counted in
/// <c>rejected_profiles</c>, the first reason in the message), as does a time after 2149-06-06, a stack whose values sum
/// past 2^53, or a profile past the request's <see cref="ProfileBudget"/>. A sample's value is the sum of its
/// <c>values</c>, or the number of its timestamps when it has none; one that is negative (or has a negative value) or
/// past 2^53 is dropped (<see cref="ProfileBatch.Dropped"/>). Its stack is its locations' lines, leaf first, inlined
/// functions innermost first (each stack built once per request, from the root, keeping
/// <see cref="ProfileSampleBuilder.MaxFrames"/> frames); its labels are the profile's attributes then its own; its link
/// sets the trace and span ids. Resource attributes → resource, with <c>service.name</c> → service and
/// <c>deployment.environment(.name)</c> → environment. A <c>profile_id</c> that isn't 16 bytes (or is all zero) is replaced by
/// a new one; a sample type or unit past <see cref="ProfileSampleBuilder.MaxTypeLength"/> rejects the profile. A profile
/// without samples that carries its original pprof payload
/// (<c>original_payload_format</c> <c>pprof</c>) is read from that payload; the request's payloads are decompressed
/// under one budget of <c>maxDecompressedBytes</c> in all. The signal is still in development: a request built from
/// another version of the proto may be rejected or misread, so pprof is the stable way in.
/// </remarks>
public static class OtlpProfileNormalizer
{
    /// <summary>Kestrel's default request body limit: what <see cref="Normalize"/> decompresses at most when not told.</summary>
    public const long DefaultMaxDecompressedBytes = 30_000_000;

    private const int ProfileIdBytes = 16;

    /// <param name="maxDecompressedBytes">Most bytes of original pprof payloads decompressed for the whole request: the request body limit.</param>
    /// <param name="maxRows">Most rows the request may build (the ingest queue's capacity): past it the whole request is refused.</param>
    /// <exception cref="ProfileTooLargeException">The request builds more than <paramref name="maxRows"/> rows (<see cref="ProfileTooLargeException.WholeRequest"/>).</exception>
    public static ProfileBatch Normalize(
        ExportProfilesServiceRequest request, DateTimeOffset ingestedAt, long maxDecompressedBytes = DefaultMaxDecompressedBytes, int maxRows = int.MaxValue)
    {
        var budget = new ProfileBudget(maxDecompressedBytes, request.CalculateSize(), maxRows);
        var tables = new Tables(request.Dictionary ?? new ProfilesDictionary(), budget);
        var samples = new List<ProfileSample>();
        var profiles = 0;
        var rejected = 0;
        var dropped = 0;
        string? error = null;

        foreach (var resourceProfiles in request.ResourceProfiles)
        {
            Dictionary<string, string> resource = [];
            string? service = null, environment = null, resourceError = null;
            try
            {
                resource = OtlpValues.ToResource(resourceProfiles.Resource);
                service = resource.GetValueOrDefault("service.name");
                environment = OtlpValues.Environment(resource);
            }
            catch (Exception ex) when (ex is InvalidEventException or ArgumentException)
            {
                resourceError = ex.Message;
            }

            foreach (var profile in resourceProfiles.ScopeProfiles.SelectMany(s => s.Profiles))
            {
                profiles++;
                var (charged, rows) = (budget.ExpandedChars, budget.Rows);
                try
                {
                    if (resourceError is not null)
                    {
                        throw new InvalidEventException(resourceError);
                    }

                    var batch = Read(profile, tables, resource, service, environment, ingestedAt, budget);
                    samples.AddRange(batch.Samples);
                    dropped += batch.Dropped;
                }
                catch (Exception ex) when (ex is InvalidEventException or ArgumentException or InvalidDataException or ProfileTooLargeException { WholeRequest: false })
                {
                    budget.RefundTo(charged, rows);
                    rejected++;
                    error ??= ex.Message;
                }
            }
        }

        return new ProfileBatch(samples, profiles, rejected, error, dropped);
    }

    private static ProfileBatch Read(
        Profile profile, Tables tables, Dictionary<string, string> resource, string? service, string? environment,
        DateTimeOffset ingestedAt, ProfileBudget budget)
    {
        var labels = tables.Attributes(profile.AttributeIndices);
        if (profile.Samples.Count == 0 && profile.OriginalPayloadFormat == "pprof" && !profile.OriginalPayload.IsEmpty)
        {
            var payload = profile.OriginalPayload.Memory;
            var body = PprofParser.Decompress(payload, budget.DecompressedBytesLeft)
                ?? throw new ProfileTooLargeException("The request's original pprof payloads decompress past the request body limit.");
            if (PprofParser.IsGzip(payload.Span))
            {
                budget.Decompressed(body.Length);
            }

            return PprofParser.Parse(body, new PprofOptions { Service = service, Environment = environment, Labels = labels, Resource = resource }, ingestedAt, budget);
        }

        var type = tables.Str(profile.SampleType?.TypeStrindex ?? 0, "sample_type");
        var unit = tables.Str(profile.SampleType?.UnitStrindex ?? 0, "sample_type");
        if (type.Length == 0)
        {
            throw new InvalidEventException("A profile must have a sample type.");
        }

        ProfileSampleBuilder.CheckType(type, unit);
        var start = profile.TimeUnixNano == 0 ? ingestedAt : OtlpValues.RecordTime(profile.TimeUnixNano, "time_unix_nano");
        var end = start.AddTicks((long)Math.Min(profile.DurationNano / 100, (ulong)(EventNormalizer.MaxTimestamp - start).Ticks));

        // A profile id is 16 bytes (all zero: none); any other length is made up anew, as a missing one is.
        var id = profile.ProfileId.Length != ProfileIdBytes || profile.ProfileId.Span.IndexOfAnyExcept((byte)0) < 0
            ? ProfileSampleBuilder.NewProfileId()
            : Convert.ToHexStringLower(profile.ProfileId.Span);
        var builder = new ProfileSampleBuilder(new ProfileSampleBuilder.Profile(start, end, service, environment, resource, id, ingestedAt), budget);
        var profileLabels = ProfileSampleBuilder.TrimProfileLabels(labels);

        foreach (var sample in profile.Samples)
        {
            tables.CheckStack(sample.StackIndex);
            string? traceId = null, spanId = null;
            if (sample.LinkIndex != 0)
            {
                var link = At(tables.Dictionary.LinkTable, sample.LinkIndex, "link_index");
                traceId = OtlpValues.Id(link.TraceId, OtlpValues.TraceIdBytes, "trace_id");
                spanId = OtlpValues.Id(link.SpanId, OtlpValues.SpanIdBytes, "span_id");
            }

            var sampleAttributes = tables.Attributes(sample.AttributeIndices);
            var value = Value(sample);
            if (!ProfileSampleBuilder.Counts(value))
            {
                // Adds nothing (as in pprof): its references are checked and its value dropped, its stack and labels never built.
                builder.Drop([value]);
                continue;
            }

            var stack = tables.Stack(sample.StackIndex);
            var sampleLabels = new Dictionary<string, string>(profileLabels, StringComparer.Ordinal);
            foreach (var (key, text) in sampleAttributes)
            {
                sampleLabels[key] = text;
            }

            builder.Add(type, unit, stack, value, sampleLabels, traceId, spanId);
        }

        return new ProfileBatch([.. builder.Samples], 1, Dropped: builder.Dropped);
    }

    // The sum of the values (or the number of timestamps): -1 when one is negative, past 2^53 when the sum is (never overflowing).
    private static long Value(Sample sample)
    {
        if (sample.Values.Count == 0)
        {
            return sample.TimestampsUnixNano.Count;
        }

        var sum = 0L;
        foreach (var value in sample.Values)
        {
            if (value < 0)
            {
                return -1;
            }

            sum += Math.Min(value, ProfileSample.MaxValue + 1);
            if (sum > ProfileSample.MaxValue)
            {
                return sum;
            }
        }

        return sum;
    }

    // Index 0 is the zero value ("not set"); a sender that leaves a table empty gets that too.
    private static T At<T>(RepeatedField<T> table, int index, string field)
        where T : new() => index >= 0 && index < table.Count
        ? table[index]
        : index == 0 && table.Count == 0
            ? new T()
            : throw new InvalidEventException($"'{field}' {index} is past its dictionary table.");

    /// <summary>
    /// The request's dictionary, with what its profiles share resolved once: function names (cut to
    /// <see cref="ProfileSampleBuilder.MaxFrameLength"/>), each location's frames, each stack and each attribute. A
    /// reference that fails isn't remembered, so it rejects every profile using it.
    /// </summary>
    private sealed class Tables(ProfilesDictionary dictionary, ProfileBudget budget)
    {
        private readonly Dictionary<int, string> _functions = [];
        private readonly Dictionary<int, string[]> _locations = [];
        private readonly Dictionary<int, FrameRun> _runs = [];
        private readonly Dictionary<int, ProfileStack> _stacks = [];
        private readonly HashSet<int> _checkedStacks = [];
        private readonly Dictionary<int, (string Key, string Value)?> _attributes = [];

        // Each string is checked for NUL once, however many profiles and references use it.
        private readonly bool[] _checked = new bool[dictionary.StringTable.Count];

        public ProfilesDictionary Dictionary => dictionary;

        public string Str(int index, string field)
        {
            if (index == 0 && dictionary.StringTable.Count == 0)
            {
                return "";
            }

            if (index < 0 || index >= dictionary.StringTable.Count)
            {
                throw new InvalidEventException($"'{field}' {index} is past the string table.");
            }

            var text = dictionary.StringTable[index];
            if (!_checked[index])
            {
                OtlpValues.NoNul(text, field);
                _checked[index] = true;
            }

            return text;
        }

        /// <summary>Checks stack <paramref name="index"/>'s references (its locations, their functions and mappings) without building it.</summary>
        public void CheckStack(int index)
        {
            if (_checkedStacks.Contains(index))
            {
                return;
            }

            foreach (var location in At(dictionary.StackTable, index, "stack_index").LocationIndices)
            {
                Location(location);
            }

            _checkedStacks.Add(index);
        }

        public ProfileStack Stack(int index)
        {
            if (!_stacks.TryGetValue(index, out var stack))
            {
                CheckStack(index);
                stack = ProfileStack.FromLeafFirst(At(dictionary.StackTable, index, "stack_index").LocationIndices, Run, budget);
                _stacks[index] = stack;
            }

            return stack;
        }

        public Dictionary<string, string> Attributes(RepeatedField<int> indices)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var index in indices)
            {
                if (Attribute(index) is { } attribute)
                {
                    result[attribute.Key] = attribute.Value;
                }
            }

            return result;
        }

        // A location's frames, leaf first.
        private string[] Location(int index)
        {
            if (_locations.TryGetValue(index, out var frames))
            {
                return frames;
            }

            var location = At(dictionary.LocationTable, index, "location_indices");
            if (location.Lines.Count == 0)
            {
                var mapping = At(dictionary.MappingTable, location.MappingIndex, "mapping_index");
                var file = Str(mapping.FilenameStrindex, "filename_strindex");
                var address = "0x" + location.Address.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
                frames = [budget.Truncate(file.Length > 0 ? $"{ProfileSampleBuilder.FileName(file)} {address}" : address, ProfileSampleBuilder.MaxFrameLength)];
            }
            else
            {
                frames = [.. location.Lines.Select(line => Function(line.FunctionIndex))];
            }

            _locations[index] = frames;
            return frames;
        }

        // A location's frames with their hashes and sizes, worked out when a stack first holds it.
        private FrameRun Run(int index)
        {
            if (!_runs.TryGetValue(index, out var run))
            {
                run = new FrameRun(Location(index), budget);
                _runs[index] = run;
            }

            return run;
        }

        private string Function(int index)
        {
            if (!_functions.TryGetValue(index, out var name))
            {
                var function = At(dictionary.FunctionTable, index, "function_index");
                var text = Str(function.NameStrindex, "name_strindex");
                name = budget.Truncate(
                    text.Length > 0 ? text : Str(function.SystemNameStrindex, "system_name_strindex") is { Length: > 0 } system ? system : "(unknown)",
                    ProfileSampleBuilder.MaxFrameLength);
                _functions[index] = name;
            }

            return name;
        }

        private (string Key, string Value)? Attribute(int index)
        {
            if (!_attributes.TryGetValue(index, out var attribute))
            {
                var entry = At(dictionary.AttributeTable, index, "attribute_indices");
                var key = Str(entry.KeyStrindex, "key_strindex");
                attribute = key.Length == 0
                    ? null
                    : (key, OtlpValues.NoNul(
                        entry.Value?.ValueCase == AnyValue.ValueOneofCase.StringValue ? entry.Value.StringValue : OtlpValues.ToJsonText(entry.Value),
                        "attribute"));
                _attributes[index] = attribute;
            }

            return attribute;
        }
    }
}
