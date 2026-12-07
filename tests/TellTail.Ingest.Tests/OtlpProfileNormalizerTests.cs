using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Profiles.V1Development;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Profiles.V1Development;
using OpenTelemetry.Proto.Resource.V1;
using TellTail.Ingest.Otlp;

namespace TellTail.Ingest.Tests;

public sealed class OtlpProfileNormalizerTests
{
    private static readonly DateTimeOffset IngestedAt = new(2026, 12, 3, 13, 0, 0, TimeSpan.Zero);
    private const ulong T = 1_796_299_200_000_000_000; // 2026-12-03T12:00:00Z
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string SpanId = "00f067aa0ba902b7";

    [Fact]
    public void Samples_resolve_stacks_links_and_attributes_through_the_dictionary()
    {
        var batch = OtlpProfileNormalizer.Normalize(Request(Profile()), IngestedAt);

        Assert.Equal((1, 0, null), (batch.Profiles, batch.Rejected, batch.Error));
        Assert.Equal(
            [
                ("main;app.so 0xabc", 7L, null, null, "region=eu"),
                ("main;work", 150L, TraceId, SpanId, "region=eu,thread=t-1"),
                ("main;work;leaf", 3L, null, null, "region=eu"),
            ],
            batch.Samples.Select(s => (string.Join(";", s.Stack), s.Value, s.TraceId, s.SpanId, string.Join(",", s.Labels.OrderBy(l => l.Key).Select(l => $"{l.Key}={l.Value}"))))
                .OrderBy(s => s.Item1, StringComparer.Ordinal));
        var sample = batch.Samples[0];
        var start = DateTimeOffset.UnixEpoch.AddTicks((long)(T / 100));
        Assert.Equal(("cpu", "nanoseconds", start, start.AddSeconds(5)), (sample.Type, sample.Unit, sample.Timestamp, sample.EndTime));
        Assert.Equal(("checkout", "prod", "0102030405060708090a0b0c0d0e0f10"), (sample.Service, sample.Environment, sample.ProfileId));
        Assert.Equal("checkout", sample.Resource["service.name"]);
    }

    [Fact]
    public void A_profile_with_a_reference_past_its_table_is_rejected_and_the_others_kept()
    {
        var broken = Profile();
        broken.Samples[0].StackIndex = 99;

        var batch = OtlpProfileNormalizer.Normalize(Request(Profile(), broken), IngestedAt);

        Assert.Equal((2, 1), (batch.Profiles, batch.Rejected));
        Assert.Contains("stack_index", batch.Error, StringComparison.Ordinal);
        Assert.Equal(3, batch.Samples.Count);
    }

    [Fact]
    public void A_profile_without_samples_is_read_from_its_original_pprof_payload()
    {
        var profile = new Profile
        {
            OriginalPayloadFormat = "pprof",
            OriginalPayload = ByteString.CopyFrom(PprofFixture.Gzipped(PprofFixture.Build())),
        };

        var batch = OtlpProfileNormalizer.Normalize(Request(profile), IngestedAt);

        Assert.Equal(0, batch.Rejected);
        Assert.Equal(PprofFixture.TotalCpu, batch.Samples.Where(s => s.Type == "cpu").Sum(s => s.Value));
        Assert.All(batch.Samples, s => Assert.Equal(("checkout", "prod"), (s.Service, s.Environment)));
        Assert.Contains(batch.Samples, s => s.SpanId == PprofFixture.SpanId);
    }

    [Fact]
    public void A_profile_without_a_sample_type_or_time_is_rejected_or_stamped()
    {
        var untyped = Profile();
        untyped.SampleType = null;
        var untimed = Profile();
        untimed.TimeUnixNano = 0;

        var batch = OtlpProfileNormalizer.Normalize(Request(untyped, untimed), IngestedAt);

        Assert.Equal(1, batch.Rejected);
        Assert.Contains("sample type", batch.Error, StringComparison.Ordinal);
        Assert.All(batch.Samples, s => Assert.Equal(IngestedAt, s.Timestamp));
    }

    /// <summary>
    /// main → work 150 (two samples, linked to a span, thread=t-1), main → work → leaf (inlined into work; three
    /// timestamps), main → <c>app.so 0xabc</c> 7; profile attribute region=eu.
    /// </summary>
    private static Profile Profile()
    {
        var profile = new Profile
        {
            SampleType = new OpenTelemetry.Proto.Profiles.V1Development.ValueType { TypeStrindex = 1, UnitStrindex = 2 },
            TimeUnixNano = T,
            DurationNano = 5_000_000_000,
            ProfileId = ByteString.CopyFrom(Enumerable.Range(1, 16).Select(i => (byte)i).ToArray()),
            AttributeIndices = { 2 },
        };
        profile.Samples.Add(new Sample { StackIndex = 1, Values = { 100 }, LinkIndex = 1, AttributeIndices = { 1 } });
        profile.Samples.Add(new Sample { StackIndex = 2, TimestampsUnixNano = { T, T + 1, T + 2 } });
        profile.Samples.Add(new Sample { StackIndex = 3, Values = { 7 } });
        profile.Samples.Add(new Sample { StackIndex = 1, Values = { 50 }, LinkIndex = 1, AttributeIndices = { 1 } });
        return profile;
    }

    private static ExportProfilesServiceRequest Request(params Profile[] profiles)
    {
        var dictionary = new ProfilesDictionary
        {
            StringTable = { "", "cpu", "nanoseconds", "main", "work", "leaf", "/opt/app.so", "thread", "region" },
            FunctionTable = { new Function(), new Function { NameStrindex = 3 }, new Function { NameStrindex = 4 }, new Function { NameStrindex = 5 } },
            MappingTable = { new Mapping(), new Mapping { FilenameStrindex = 6 } },
            LocationTable =
            {
                new Location(),
                new Location { Lines = { new Line { FunctionIndex = 1 } } },
                new Location { Lines = { new Line { FunctionIndex = 2 } } },
                new Location { Lines = { new Line { FunctionIndex = 3 }, new Line { FunctionIndex = 2 } } },
                new Location { MappingIndex = 1, Address = 0xabc },
            },
            StackTable =
            {
                new Stack(),
                new Stack { LocationIndices = { 2, 1 } },
                new Stack { LocationIndices = { 3, 1 } },
                new Stack { LocationIndices = { 4, 1 } },
            },
            LinkTable =
            {
                new Link(),
                new Link { TraceId = ByteString.CopyFrom(Convert.FromHexString(TraceId)), SpanId = ByteString.CopyFrom(Convert.FromHexString(SpanId)) },
            },
            AttributeTable =
            {
                new KeyValueAndUnit(),
                new KeyValueAndUnit { KeyStrindex = 7, Value = new AnyValue { StringValue = "t-1" } },
                new KeyValueAndUnit { KeyStrindex = 8, Value = new AnyValue { StringValue = "eu" } },
            },
        };
        var scope = new ScopeProfiles();
        scope.Profiles.Add(profiles);
        var resource = new ResourceProfiles
        {
            Resource = new Resource { Attributes = { Kv("service.name", "checkout"), Kv("deployment.environment.name", "prod") } },
            ScopeProfiles = { scope },
        };
        return new ExportProfilesServiceRequest { ResourceProfiles = { resource }, Dictionary = dictionary };
    }

    private static KeyValue Kv(string key, string value) => new() { Key = key, Value = new AnyValue { StringValue = value } };
}
