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
/// <c>rejected_profiles</c>, the first reason in the message), as does a time after 2149-06-06. A sample's value is the
/// sum of its <c>values</c>, or the number of its timestamps when it has none. Its stack is its locations' lines, leaf
/// first, inlined functions innermost first; its labels are the profile's attributes then its own; its link sets the
/// trace and span ids. Resource attributes → resource, with <c>service.name</c> → service and
/// <c>deployment.environment(.name)</c> → environment. A profile without samples that carries its original pprof payload
/// (<c>original_payload_format</c> <c>pprof</c>) is read from that payload. The signal is still in development: a
/// request built from another version of the proto may be rejected or misread, so pprof is the stable way in.
/// </remarks>
public static class OtlpProfileNormalizer
{
    /// <summary>Most decompressed bytes of an original pprof payload read.</summary>
    public const long MaxOriginalPayloadBytes = 64 * 1024 * 1024;

    public static ProfileBatch Normalize(ExportProfilesServiceRequest request, DateTimeOffset ingestedAt)
    {
        var dictionary = request.Dictionary ?? new ProfilesDictionary();
        var samples = new List<ProfileSample>();
        var profiles = 0;
        var rejected = 0;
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
                try
                {
                    if (resourceError is not null)
                    {
                        throw new InvalidEventException(resourceError);
                    }

                    samples.AddRange(Read(profile, dictionary, resource, service, environment, ingestedAt));
                }
                catch (Exception ex) when (ex is InvalidEventException or ArgumentException or InvalidDataException or OverflowException)
                {
                    rejected++;
                    error ??= ex.Message;
                }
            }
        }

        return new ProfileBatch(samples, profiles, rejected, error);
    }

    private static IEnumerable<ProfileSample> Read(
        Profile profile, ProfilesDictionary dictionary, Dictionary<string, string> resource, string? service, string? environment,
        DateTimeOffset ingestedAt)
    {
        var labels = Attributes(profile.AttributeIndices, dictionary);
        if (profile.Samples.Count == 0 && profile.OriginalPayloadFormat == "pprof" && !profile.OriginalPayload.IsEmpty)
        {
            var body = PprofParser.Decompress(profile.OriginalPayload.Memory, MaxOriginalPayloadBytes)
                ?? throw new InvalidEventException("The original pprof payload is too large.");
            return PprofParser.Parse(body, new PprofOptions { Service = service, Environment = environment, Labels = labels, Resource = resource }, ingestedAt).Samples;
        }

        var type = Str(dictionary, profile.SampleType?.TypeStrindex ?? 0, "sample_type");
        var unit = Str(dictionary, profile.SampleType?.UnitStrindex ?? 0, "sample_type");
        if (type.Length == 0)
        {
            throw new InvalidEventException("A profile must have a sample type.");
        }

        var start = profile.TimeUnixNano == 0 ? ingestedAt : OtlpValues.RecordTime(profile.TimeUnixNano, "time_unix_nano");
        var end = start.AddTicks((long)Math.Min(profile.DurationNano / 100, (ulong)(EventNormalizer.MaxTimestamp - start).Ticks));
        var id = profile.ProfileId.IsEmpty || profile.ProfileId.Span.IndexOfAnyExcept((byte)0) < 0
            ? ProfileSampleBuilder.NewProfileId()
            : Convert.ToHexStringLower(profile.ProfileId.Span);
        var builder = new ProfileSampleBuilder(new ProfileSampleBuilder.Profile(start, end, service, environment, resource, id, ingestedAt));

        foreach (var sample in profile.Samples)
        {
            var stack = new List<string>();
            foreach (var locationIndex in At(dictionary.StackTable, sample.StackIndex, "stack_index").LocationIndices)
            {
                var location = At(dictionary.LocationTable, locationIndex, "location_indices");
                if (location.Lines.Count == 0)
                {
                    var mapping = At(dictionary.MappingTable, location.MappingIndex, "mapping_index");
                    var file = Str(dictionary, mapping.FilenameStrindex, "filename_strindex");
                    var address = "0x" + location.Address.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
                    stack.Add(file.Length > 0 ? $"{Path.GetFileName(file)} {address}" : address);
                    continue;
                }

                foreach (var line in location.Lines)
                {
                    var function = At(dictionary.FunctionTable, line.FunctionIndex, "function_index");
                    var name = Str(dictionary, function.NameStrindex, "name_strindex");
                    stack.Add(name.Length > 0 ? name : Str(dictionary, function.SystemNameStrindex, "system_name_strindex") is { Length: > 0 } system ? system : "(unknown)");
                }
            }

            var value = sample.Values.Count > 0 ? sample.Values.Aggregate(0L, (sum, v) => checked(sum + v)) : sample.TimestampsUnixNano.Count;
            var sampleLabels = new Dictionary<string, string>(labels, StringComparer.Ordinal);
            foreach (var (key, text) in Attributes(sample.AttributeIndices, dictionary))
            {
                sampleLabels[key] = text;
            }

            string? traceId = null, spanId = null;
            if (sample.LinkIndex != 0)
            {
                var link = At(dictionary.LinkTable, sample.LinkIndex, "link_index");
                traceId = OtlpValues.Id(link.TraceId, OtlpValues.TraceIdBytes, "trace_id");
                spanId = OtlpValues.Id(link.SpanId, OtlpValues.SpanIdBytes, "span_id");
            }

            builder.Add(type, unit, stack, value, sampleLabels, traceId, spanId);
        }

        return builder.Samples;
    }

    private static Dictionary<string, string> Attributes(RepeatedField<int> indices, ProfilesDictionary dictionary)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var index in indices)
        {
            var attribute = At(dictionary.AttributeTable, index, "attribute_indices");
            var key = Str(dictionary, attribute.KeyStrindex, "key_strindex");
            if (key.Length == 0)
            {
                continue;
            }

            result[key] = OtlpValues.NoNul(
                attribute.Value?.ValueCase == AnyValue.ValueOneofCase.StringValue ? attribute.Value.StringValue : OtlpValues.ToJsonText(attribute.Value),
                "attribute");
        }

        return result;
    }

    // Index 0 is the zero value ("not set"); a sender that leaves a table empty gets that too.
    private static T At<T>(RepeatedField<T> table, int index, string field)
        where T : new() => index >= 0 && index < table.Count
        ? table[index]
        : index == 0 && table.Count == 0
            ? new T()
            : throw new InvalidEventException($"'{field}' {index} is past its dictionary table.");

    private static string Str(ProfilesDictionary dictionary, int index, string field) =>
        index == 0 && dictionary.StringTable.Count == 0 ? ""
        : index >= 0 && index < dictionary.StringTable.Count ? OtlpValues.NoNul(dictionary.StringTable[index], field)
        : throw new InvalidEventException($"'{field}' {index} is past the string table.");
}
