using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Profiles.V1Development;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Resource.V1;
using Perftools.Profiles;
using TellTail.Core.Profiles;
using TellTail.Core.Redaction;
using TellTail.Ingest.Otlp;
using TellTail.Ingest.Pprof;
using TellTail.Ingest.Profiles;
using TellTail.Ingest.Redaction;
using OtlpProfile = OpenTelemetry.Proto.Profiles.V1Development.Profile;
using ProfilesDictionary = OpenTelemetry.Proto.Profiles.V1Development.ProfilesDictionary;

namespace TellTail.Ingest.Tests;

/// <summary>
/// What a profile may expand to: stacks built from the root and cut at 1024 frames, rows identified by hashes, the
/// per-request budget of stack and label characters and of decompressed payloads, label bounds and sample values.
/// </summary>
public sealed class ProfileLimitsTests
{
    private static readonly DateTimeOffset IngestedAt = new(2026, 12, 3, 13, 0, 0, TimeSpan.Zero);
    private const long Megabyte = 1024 * 1024;

    // A location of many lines referred to many times expanded to lines × ids frames before the cut (a 25 KB body
    // allocated 656 MB): the stack is now read from the root end and stops at 1024 frames.
    [Theory]
    [InlineData(3000, 3000)] // many lines per location, repeated ids
    [InlineData(20_000, 50)] // a location of very many lines
    [InlineData(1, 100_000)] // one line, one id repeated very often
    public void A_deep_stack_is_cut_from_the_root_without_being_built_in_full(int lines, int repeats)
    {
        var profile = Pprof(out var s);
        var location = new Location { Id = 1 };
        for (var i = 0; i < lines; i++)
        {
            profile.Function.Add(new Function { Id = (ulong)i + 1, Name = s($"f{i}") });
            location.Line.Add(new Line { FunctionId = (ulong)i + 1 });
        }

        profile.Location.Add(location);
        for (var sample = 0; sample < 10; sample++)
        {
            var added = new Sample { Value = { 1 }, Label = { new Label { Key = s("n"), Num = sample } } };
            added.LocationId.AddRange(Enumerable.Repeat(1UL, repeats));
            profile.Sample.Add(added);
        }

        var bytes = profile.ToByteArray();
        var (batch, allocated) = Measure(() => PprofParser.Parse(bytes, new PprofOptions(), IngestedAt));

        Assert.Equal(10, batch.Samples.Count);
        Assert.All(batch.Samples, row =>
        {
            Assert.Equal(ProfileSampleBuilder.MaxFrames, row.Stack.Count);
            // Root first: the outermost line of the outermost location (pprof lists both leaf first).
            Assert.Equal($"f{lines - 1}", row.Stack[0]);
        });
        Assert.True(allocated < 64 * Megabyte, $"Allocated {allocated / Megabyte} MB.");
    }

    // Each distinct row may hold 1024 frames of 512 characters: 58 KB of gzip became 500 rows and 2 GB. Rows past the
    // request's budget of stack and label characters refuse the profile instead.
    [Fact]
    public void Many_distinct_deep_stacks_refuse_the_profile_past_the_budget()
    {
        var profile = Pprof(out var s);
        var name = new string('x', 2000);
        for (var i = 0; i < 1600; i++)
        {
            profile.Function.Add(new Function { Id = (ulong)i + 1, Name = s($"{i}{name}") });
            profile.Location.Add(new Location { Id = (ulong)i + 1, Line = { new Line { FunctionId = (ulong)i + 1 } } });
        }

        for (var i = 0; i < 500; i++)
        {
            var sample = new Sample { Value = { 1 } };
            sample.LocationId.Add((ulong)i + 1); // a distinct leaf
            sample.LocationId.AddRange(Enumerable.Range(501, 1023).Select(id => (ulong)id));
            profile.Sample.Add(sample);
        }

        var bytes = profile.ToByteArray();
        var (exception, allocated) = Measure(() => Assert.Throws<ProfileTooLargeException>(() => PprofParser.Parse(bytes, new PprofOptions(), IngestedAt)));

        Assert.Contains("64 Mi characters", exception.Message, StringComparison.Ordinal);
        Assert.True(allocated < 64 * Megabyte, $"Allocated {allocated / Megabyte} MB.");
    }

    [Fact]
    public void Frame_names_are_cut_and_rows_stay_within_the_budget()
    {
        var profile = Pprof(out var s);
        profile.Function.Add(new Function { Id = 1, Name = s(new string('f', 5000)) });
        profile.Location.Add(new Location { Id = 1, Line = { new Line { FunctionId = 1 } } });
        profile.Sample.Add(new Sample { LocationId = { 1 }, Value = { 1 } });

        var row = Assert.Single(PprofParser.Parse(profile.ToByteArray(), new PprofOptions(), IngestedAt).Samples);

        Assert.Equal(ProfileSampleBuilder.MaxFrameLength, Assert.Single(row.Stack).Length);
    }

    // OTLP samples share stacks by stack_index: each was rebuilt for every sample that had it.
    [Fact]
    public void An_otlp_stack_shared_by_many_samples_is_built_once()
    {
        var dictionary = new ProfilesDictionary { StringTable = { "", "cpu", "nanoseconds" } };
        dictionary.FunctionTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Function());
        var location = new OpenTelemetry.Proto.Profiles.V1Development.Location();
        for (var i = 0; i < 2000; i++)
        {
            dictionary.StringTable.Add($"f{i}");
            dictionary.FunctionTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Function { NameStrindex = dictionary.StringTable.Count - 1 });
            location.Lines.Add(new OpenTelemetry.Proto.Profiles.V1Development.Line { FunctionIndex = dictionary.FunctionTable.Count - 1 });
        }

        dictionary.LocationTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Location());
        dictionary.LocationTable.Add(location);
        var stack = new OpenTelemetry.Proto.Profiles.V1Development.Stack();
        stack.LocationIndices.AddRange(Enumerable.Repeat(1, 2000));
        dictionary.StackTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Stack());
        dictionary.StackTable.Add(stack);
        var profile = OtlpCpu();
        for (var i = 0; i < 20_000; i++)
        {
            profile.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { StackIndex = 1, Values = { 1 } });
        }

        var request = Otlp(dictionary, profile);
        var (batch, allocated) = Measure(() => OtlpProfileNormalizer.Normalize(request, IngestedAt));

        var row = Assert.Single(batch.Samples);
        Assert.Equal((20_000L, ProfileSampleBuilder.MaxFrames), (row.Value, row.Stack.Count));
        Assert.True(allocated < 64 * Megabyte, $"Allocated {allocated / Megabyte} MB.");
    }

    [Fact]
    public void An_otlp_profile_past_the_budget_is_rejected_and_gives_back_what_it_used()
    {
        var dictionary = new ProfilesDictionary { StringTable = { "", "cpu", "nanoseconds" } };
        dictionary.FunctionTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Function());
        dictionary.LocationTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Location());
        dictionary.StackTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Stack());
        for (var i = 0; i < 1600; i++)
        {
            dictionary.StringTable.Add(i + new string('x', 600));
            dictionary.FunctionTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Function { NameStrindex = dictionary.StringTable.Count - 1 });
            dictionary.LocationTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Location { Lines = { new OpenTelemetry.Proto.Profiles.V1Development.Line { FunctionIndex = i + 1 } } });
        }

        var big = OtlpCpu();
        for (var i = 0; i < 300; i++)
        {
            var stack = new OpenTelemetry.Proto.Profiles.V1Development.Stack { LocationIndices = { i + 1 } };
            stack.LocationIndices.AddRange(Enumerable.Range(501, 1023));
            dictionary.StackTable.Add(stack);
            big.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { StackIndex = dictionary.StackTable.Count - 1, Values = { 1 } });
        }

        var small = OtlpCpu();
        small.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { StackIndex = 1, Values = { 5 } });

        var batch = OtlpProfileNormalizer.Normalize(Otlp(dictionary, big, small), IngestedAt);

        Assert.Equal((2, 1), (batch.Profiles, batch.Rejected));
        Assert.Contains("64 Mi characters", batch.Error, StringComparison.Ordinal);
        Assert.Equal(5, Assert.Single(batch.Samples).Value);
    }

    // Each original payload had its own 64 MiB: one request could carry hundreds of gzip bombs.
    [Fact]
    public void Original_pprof_payloads_share_one_decompression_budget_per_request()
    {
        var padded = PprofFixture.Build();
        padded.StringTable.Add(new string('a', 1_000_000));
        var payload = ByteString.CopyFrom(PprofFixture.Gzipped(padded));
        var profiles = Enumerable.Range(0, 3).Select(_ => new OtlpProfile { OriginalPayloadFormat = "pprof", OriginalPayload = payload }).ToArray();

        var batch = OtlpProfileNormalizer.Normalize(Otlp(new ProfilesDictionary(), profiles), IngestedAt, maxDecompressedBytes: 2_500_000);

        Assert.Equal((3, 1), (batch.Profiles, batch.Rejected));
        Assert.Contains("decompress past the request body limit", batch.Error, StringComparison.Ordinal);
        Assert.Equal(2 * PprofFixture.TotalCpu, batch.Samples.Where(s => s.Type == "cpu").Sum(s => s.Value));
    }

    [Fact]
    public void Values_that_are_negative_or_past_2_pow_53_are_dropped_and_counted()
    {
        var profile = Pprof(out var s);
        profile.Function.Add(new Function { Id = 1, Name = s("main") });
        profile.Location.Add(new Location { Id = 1, Line = { new Line { FunctionId = 1 } } });
        foreach (var value in new[] { 7, -1, ProfileSample.MaxValue + 1, ProfileSample.MaxValue - 7 })
        {
            profile.Sample.Add(new Sample { LocationId = { 1 }, Value = { value } });
        }

        var batch = PprofParser.Parse(profile.ToByteArray(), new PprofOptions(), IngestedAt);

        Assert.Equal(2, batch.Dropped);
        Assert.Equal(ProfileSample.MaxValue, Assert.Single(batch.Samples).Value);

        var otlp = OtlpCpu();
        var dictionary = new ProfilesDictionary { StringTable = { "", "cpu", "nanoseconds" } };
        otlp.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { Values = { 3 } });
        otlp.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { Values = { 3, -1 } });
        otlp.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { Values = { ProfileSample.MaxValue, 1 } });
        otlp.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { Values = { long.MaxValue, long.MaxValue } });
        var normalized = OtlpProfileNormalizer.Normalize(Otlp(dictionary, otlp), IngestedAt);
        Assert.Equal((0, 3, 3L), (normalized.Rejected, normalized.Dropped, Assert.Single(normalized.Samples).Value));
    }

    [Fact]
    public void A_stack_whose_values_sum_past_2_pow_53_rejects_the_profile()
    {
        var profile = Pprof(out var s);
        profile.Function.Add(new Function { Id = 1, Name = s("main") });
        profile.Location.Add(new Location { Id = 1, Line = { new Line { FunctionId = 1 } } });
        profile.Sample.Add(new Sample { LocationId = { 1 }, Value = { ProfileSample.MaxValue } });
        profile.Sample.Add(new Sample { LocationId = { 1 }, Value = { 1 } });

        var ex = Assert.Throws<InvalidEventException>(() => PprofParser.Parse(profile.ToByteArray(), new PprofOptions(), IngestedAt));

        Assert.Contains("sum past 2^53", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Labels_are_bounded_in_number_key_and_value_length()
    {
        var profile = Pprof(out var s);
        profile.Function.Add(new Function { Id = 1, Name = s("main") });
        profile.Location.Add(new Location { Id = 1, Line = { new Line { FunctionId = 1 } } });
        var sample = new Sample { LocationId = { 1 }, Value = { 1 } };
        for (var i = 0; i < 100; i++)
        {
            sample.Label.Add(new Label { Key = s($"k{i:D3}"), Str = s($"v{i}") });
        }

        sample.Label.Add(new Label { Key = s(new string('k', ProfileSampleBuilder.MaxLabelKeyLength + 1)), Str = s("dropped") });
        sample.Label.Add(new Label { Key = s("a-long"), Str = s(new string('v', 5000)) });
        profile.Sample.Add(sample);

        var labels = Assert.Single(PprofParser.Parse(profile.ToByteArray(), new PprofOptions(), IngestedAt).Samples).Labels;

        Assert.Equal(ProfileSampleBuilder.MaxLabels, labels.Count);
        Assert.Equal(ProfileSampleBuilder.MaxLabelValueLength, labels["a-long"].Length);
        Assert.DoesNotContain(labels, l => l.Key.Length > ProfileSampleBuilder.MaxLabelKeyLength);
        Assert.Equal(["a-long", "k000", "k062"], labels.Keys.Order(StringComparer.Ordinal).Where((_, i) => i is 0 or 1 or 63));
    }

    [Theory]
    [InlineData("/usr/lib/libc.so.6", "libc.so.6 0x1234")]
    [InlineData(@"C:\Windows\System32\ntdll.dll", "ntdll.dll 0x1234")]
    [InlineData("app", "app 0x1234")]
    public void A_location_without_lines_is_its_file_name_and_address_on_any_os(string file, string frame)
    {
        var profile = Pprof(out var s);
        profile.Mapping.Add(new Mapping { Id = 1, Filename = s(file) });
        profile.Location.Add(new Location { Id = 1, MappingId = 1, Address = 0x1234 });
        profile.Sample.Add(new Sample { LocationId = { 1 }, Value = { 1 } });

        Assert.Equal([frame], Assert.Single(PprofParser.Parse(profile.ToByteArray(), new PprofOptions(), IngestedAt).Samples).Stack);
    }

    [Fact]
    public void Rows_that_redaction_makes_the_same_are_merged()
    {
        var redactor = new Redactor(RedactionRuleSet.Empty, new RedactionRuleSet([new("token", RedactionAction.Mask), new("service.name", RedactionAction.Mask)]));
        ProfileSample Row(string token, long value) => new()
        {
            Timestamp = IngestedAt,
            EndTime = IngestedAt,
            Service = "from-label",
            Type = "cpu",
            Unit = "nanoseconds",
            Stack = ["main"],
            Value = value,
            Labels = new Dictionary<string, string> { ["token"] = token, ["service.name"] = "from-label" },
            ProfileId = "p",
            IngestedAt = IngestedAt,
        };

        var redacted = redactor.Apply([Row("secret-1", 2), Row("secret-2", 3)]);
        var merged = ProfileSample.Merge(redacted);

        // The service taken from the service.name label is redacted with it.
        Assert.All(redacted, r => Assert.Equal(RedactionRule.MaskText, r.Service));
        var row = Assert.Single(merged);
        Assert.Equal((5L, RedactionRule.MaskText), (row.Value, row.Labels["token"]));
    }

    private static (T Result, long Allocated) Measure<T>(Func<T> action)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = action();
        return (result, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // A cpu profile without samples; s adds a string and returns its index.
    private static Perftools.Profiles.Profile Pprof(out Func<string, long> s)
    {
        var profile = new Perftools.Profiles.Profile { TimeNanos = IngestedAt.ToUnixTimeMilliseconds() * 1_000_000 };
        profile.StringTable.Add("");
        var strings = profile.StringTable;
        s = text =>
        {
            strings.Add(text);
            return strings.Count - 1;
        };
        profile.SampleType.Add(new Perftools.Profiles.ValueType { Type = s("cpu"), Unit = s("nanoseconds") });
        return profile;
    }

    private static OtlpProfile OtlpCpu() => new()
    {
        SampleType = new OpenTelemetry.Proto.Profiles.V1Development.ValueType { TypeStrindex = 1, UnitStrindex = 2 },
        TimeUnixNano = (ulong)IngestedAt.ToUnixTimeMilliseconds() * 1_000_000,
    };

    private static ExportProfilesServiceRequest Otlp(ProfilesDictionary dictionary, params OtlpProfile[] profiles) => new()
    {
        Dictionary = dictionary,
        ResourceProfiles =
        {
            new OpenTelemetry.Proto.Profiles.V1Development.ResourceProfiles
            {
                Resource = new Resource { Attributes = { new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "checkout" } } } },
                ScopeProfiles = { new OpenTelemetry.Proto.Profiles.V1Development.ScopeProfiles { Profiles = { profiles } } },
            },
        },
    };
}
