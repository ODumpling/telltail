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

    // Each distinct row could hold 1024 frames of 512 characters (now 128 KiB): 58 KB of gzip became 500 rows and 2 GB. Rows past the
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

        for (var i = 0; i < 700; i++)
        {
            var sample = new Sample { Value = { 1 } };
            sample.LocationId.AddRange(Enumerable.Range(501, 1023).Select(id => (ulong)id));
            sample.LocationId.Add((ulong)i + 1); // a distinct root (stacks are kept from the root)
            profile.Sample.Add(sample);
        }

        var bytes = profile.ToByteArray();
        var (exception, allocated) = Measure(() => Assert.Throws<ProfileTooLargeException>(() => PprofParser.Parse(bytes, new PprofOptions(), IngestedAt)));

        Assert.Contains("characters of stacks, labels and resource attributes", exception.Message, StringComparison.Ordinal);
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

    // The embedded store decompresses a stack column 2048 rows at a time, whichever of them a read needs: rows of
    // 1024 frames of 512 characters made that 1 GB. A stack now stops before the frame that takes it past 128 KiB
    // (its names' UTF-8 bytes plus 32 a frame), from the root, as past 1024 frames; OTLP alike.
    [Theory]
    [InlineData("f", 240)] // 512 + 32 bytes a frame
    [InlineData("é", 124)] // 4 + 2 × 508 + 32
    public void A_stack_is_cut_from_the_root_at_its_size_limit(string letter, int kept)
    {
        var profile = Pprof(out var s);
        for (var i = 1; i <= 1024; i++)
        {
            profile.Function.Add(new Function { Id = (ulong)i, Name = s($"{i:D4}{string.Concat(Enumerable.Repeat(letter, 508))}") });
            profile.Location.Add(new Location { Id = (ulong)i, Line = { new Line { FunctionId = (ulong)i } } });
        }

        profile.Sample.Add(new Sample { Value = { 1 }, LocationId = { Enumerable.Range(1, 1024).Select(i => (ulong)i) } });

        var row = Assert.Single(PprofParser.Parse(profile.ToByteArray(), new PprofOptions(), IngestedAt).Samples);

        Assert.Equal(kept, row.Stack.Count);
        Assert.StartsWith("1024", row.Stack[0], StringComparison.Ordinal); // the root: pprof lists the leaf first
        Assert.InRange(row.StackSize, (uint)ProfileSampleBuilder.MaxStackSize - 1100, (uint)ProfileSampleBuilder.MaxStackSize);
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
        for (var i = 0; i < 700; i++)
        {
            var stack = new OpenTelemetry.Proto.Profiles.V1Development.Stack();
            stack.LocationIndices.AddRange(Enumerable.Range(501, 1023));
            stack.LocationIndices.Add(i + 1); // a distinct root
            dictionary.StackTable.Add(stack);
            big.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { StackIndex = dictionary.StackTable.Count - 1, Values = { 1 } });
        }

        var small = OtlpCpu();
        small.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { StackIndex = 1, Values = { 5 } });

        var batch = OtlpProfileNormalizer.Normalize(Otlp(dictionary, big, small), IngestedAt);

        Assert.Equal((2, 1), (batch.Profiles, batch.Rejected));
        Assert.Contains("characters of stacks, labels and resource attributes", batch.Error, StringComparison.Ordinal);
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

    // Every row stores its own copy of the profile's resource: a 290 KB request (a 200 KB resource, 3000 stacks) was
    // stored as 573 MB. Each row is now charged its resource, type, unit and profile id too.
    [Fact]
    public void The_resource_counts_toward_the_budget_on_every_row()
    {
        var dictionary = new ProfilesDictionary { StringTable = { "", "cpu", "nanoseconds" } };
        dictionary.FunctionTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Function());
        dictionary.LocationTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Location());
        dictionary.StackTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Stack());
        var profile = OtlpCpu();
        for (var i = 0; i < 3000; i++)
        {
            dictionary.StringTable.Add($"f{i}");
            dictionary.FunctionTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Function { NameStrindex = dictionary.StringTable.Count - 1 });
            dictionary.LocationTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Location { Lines = { new OpenTelemetry.Proto.Profiles.V1Development.Line { FunctionIndex = i + 1 } } });
            dictionary.StackTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Stack { LocationIndices = { i + 1 } });
            profile.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { StackIndex = i + 1, Values = { 1 } });
        }

        var request = Otlp(dictionary, profile);
        var resource = request.ResourceProfiles[0].Resource;
        for (var i = 0; i < 20; i++)
        {
            resource.Attributes.Add(new KeyValue { Key = $"pad.{i}", Value = new AnyValue { StringValue = new string('r', 10_000) } });
        }

        Assert.InRange(request.CalculateSize(), 200_000, 300_000);
        var (batch, allocated) = Measure(() => OtlpProfileNormalizer.Normalize(request, IngestedAt));

        Assert.Equal((1, 1), (batch.Profiles, batch.Rejected));
        Assert.Contains("characters of stacks, labels and resource attributes", batch.Error, StringComparison.Ordinal);
        Assert.Empty(batch.Samples);
        Assert.True(allocated < 64 * Megabyte, $"Allocated {allocated / Megabyte} MB.");

        // A few stacks fit: each charged about the 200 KB resource.
        var pprof = Pprof(out var s);
        pprof.Function.Add(new Function { Id = 1, Name = s("main") });
        pprof.Location.Add(new Location { Id = 1, Line = { new Line { FunctionId = 1 } } });
        pprof.Sample.Add(new Sample { LocationId = { 1 }, Value = { 1 } });
        var budget = new ProfileBudget(0, pprof.CalculateSize());
        PprofParser.Parse(pprof.ToByteArray(), new PprofOptions { Resource = new Dictionary<string, string> { ["k"] = new string('r', 200_000) } }, IngestedAt, budget);
        Assert.InRange(budget.ExpandedChars, 200_000, 200_200);
    }

    [Fact]
    public void A_sample_type_or_unit_past_256_characters_rejects_the_profile()
    {
        var profile = Pprof(out var s);
        profile.Function.Add(new Function { Id = 1, Name = s("main") });
        profile.Location.Add(new Location { Id = 1, Line = { new Line { FunctionId = 1 } } });
        profile.Sample.Add(new Sample { LocationId = { 1 }, Value = { 1, 1 } });
        profile.SampleType.Add(new Perftools.Profiles.ValueType { Type = s("alloc"), Unit = s(new string('u', ProfileSampleBuilder.MaxTypeLength + 1)) });

        var ex = Assert.Throws<InvalidEventException>(() => PprofParser.Parse(profile.ToByteArray(), new PprofOptions(), IngestedAt));
        Assert.Contains("at most 256 characters", ex.Message, StringComparison.Ordinal);

        var dictionary = new ProfilesDictionary { StringTable = { "", new string('t', ProfileSampleBuilder.MaxTypeLength + 1), "nanoseconds", "cpu" } };
        var tooLong = OtlpCpu();
        tooLong.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { Values = { 1 } });
        var fits = OtlpCpu();
        fits.SampleType = new OpenTelemetry.Proto.Profiles.V1Development.ValueType { TypeStrindex = 3, UnitStrindex = 2 };
        fits.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { Values = { 1 } });
        var batch = OtlpProfileNormalizer.Normalize(Otlp(dictionary, tooLong, fits), IngestedAt);
        Assert.Equal((2, 1), (batch.Profiles, batch.Rejected));
        Assert.Equal("cpu", Assert.Single(batch.Samples).Type);
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(64, false)]
    [InlineData(16, true)]
    public void An_otlp_profile_id_is_kept_only_when_it_is_16_bytes(int length, bool kept)
    {
        var id = Enumerable.Range(1, length).Select(i => (byte)i).ToArray();
        var profile = OtlpCpu();
        profile.ProfileId = ByteString.CopyFrom(id);
        profile.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { Values = { 1 } });

        var row = Assert.Single(OtlpProfileNormalizer.Normalize(Otlp(new ProfilesDictionary { StringTable = { "", "cpu", "nanoseconds" } }, profile), IngestedAt).Samples);

        Assert.Equal(32, row.ProfileId.Length);
        Assert.Equal(kept, row.ProfileId == Convert.ToHexStringLower(id));
    }

    // Profile-level labels were copied into every sample, then sorted for each: they are trimmed once per profile to the
    // labels that can be kept, which keeps exactly the labels the per-sample selection keeps.
    [Fact]
    public void Profile_level_labels_are_trimmed_once_to_those_a_sample_can_keep()
    {
        var dictionary = new ProfilesDictionary { StringTable = { "", "cpu", "nanoseconds" } };
        dictionary.AttributeTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.KeyValueAndUnit());
        int Attribute(string key, string value)
        {
            dictionary.StringTable.Add(key);
            dictionary.AttributeTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.KeyValueAndUnit
            {
                KeyStrindex = dictionary.StringTable.Count - 1,
                Value = new AnyValue { StringValue = value },
            });
            return dictionary.AttributeTable.Count - 1;
        }

        var profile = OtlpCpu();
        for (var i = 0; i < 2000; i++)
        {
            profile.AttributeIndices.Add(Attribute($"k{i:D4}", $"v{i}"));
        }

        profile.AttributeIndices.Add(Attribute(new string('a', ProfileSampleBuilder.MaxLabelKeyLength + 1), "dropped"));
        profile.AttributeIndices.Add(Attribute("trace_id", P0Trace)); // ranks last, still links
        var own = Attribute("a", "own");
        var overrides = Attribute("k0001", "sample");
        for (var i = 0; i < 5000; i++)
        {
            profile.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { Values = { 1 }, AttributeIndices = { own, overrides } });
        }

        profile.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { Values = { 0 }, AttributeIndices = { own } });
        var request = Otlp(dictionary, profile);
        var (batch, allocated) = Measure(() => OtlpProfileNormalizer.Normalize(request, IngestedAt));

        var row = Assert.Single(batch.Samples);
        Assert.Equal((5000L, P0Trace), (row.Value, row.TraceId));
        Assert.Equal(
            ["a", .. Enumerable.Range(0, ProfileSampleBuilder.MaxLabels - 1).Select(i => $"k{i:D4}")],
            row.Labels.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("sample", row.Labels["k0001"]);
        Assert.True(allocated < 64 * Megabyte, $"Allocated {allocated / Megabyte} MB.");

        var trimmed = ProfileSampleBuilder.TrimProfileLabels(new Dictionary<string, string>
        {
            ["span_id"] = "x",
            ["b"] = "1",
            [new string('b', ProfileSampleBuilder.MaxLabelKeyLength + 1)] = "2",
        });
        Assert.Equal(["b", "span_id"], trimmed.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_pprof_label_with_neither_a_string_nor_a_number_is_the_empty_string()
    {
        var profile = Pprof(out var s);
        profile.Function.Add(new Function { Id = 1, Name = s("main") });
        profile.Location.Add(new Location { Id = 1, Line = { new Line { FunctionId = 1 } } });
        profile.Sample.Add(new Sample
        {
            LocationId = { 1 },
            Value = { 1 },
            Label =
            {
                new Label { Key = s("empty") },
                new Label { Key = s("zero"), NumUnit = s("bytes") },
                new Label { Key = s("size"), Num = 42 },
                new Label { Key = s("name"), Str = s("x") },
            },
        });

        var labels = Assert.Single(PprofParser.Parse(profile.ToByteArray(), new PprofOptions(), IngestedAt).Samples).Labels;

        Assert.Equal(("", "0", "42", "x"), (labels["empty"], labels["zero"], labels["size"], labels["name"]));
    }

    [Fact]
    public void A_sample_of_zero_values_is_skipped_but_its_references_are_checked()
    {
        var profile = Pprof(out var s);
        profile.Function.Add(new Function { Id = 1, Name = s("main") });
        profile.Location.Add(new Location { Id = 1, Line = { new Line { FunctionId = 1 } } });
        profile.Sample.Add(new Sample { LocationId = { 1 }, Value = { 0 }, Label = { new Label { Key = s("k"), Str = 999 } } });

        Assert.Throws<InvalidEventException>(() => PprofParser.Parse(profile.ToByteArray(), new PprofOptions(), IngestedAt));
    }

    // A profile's rows share its resource: it is redacted (and scrubbed of its own secrets) once, and the secrets of
    // either side still scrub the other.
    [Fact]
    public void A_resource_shared_by_a_profiles_rows_is_redacted_once()
    {
        var redactor = new Redactor(RedactionRuleSet.Empty, new RedactionRuleSet([new("password", RedactionAction.Mask), new("token", RedactionAction.Mask)]));
        var resource = new Dictionary<string, string> { ["password"] = "hunter22", ["note"] = "uses hunter22 and tok-123", ["host"] = "a" };
        ProfileSample Row(string frame, Dictionary<string, string> labels) => new()
        {
            Timestamp = IngestedAt,
            EndTime = IngestedAt,
            Type = "cpu",
            Unit = "nanoseconds",
            Stack = [frame],
            Value = 1,
            Labels = labels,
            Resource = resource,
            ProfileId = "p",
            IngestedAt = IngestedAt,
        };

        var rows = redactor.Apply([
            Row("a", new() { ["user"] = "hunter22" }),
            Row("b", new() { ["k"] = "v" }),
            Row("c", new() { ["token"] = "tok-123" }),
        ]);

        Assert.Same(rows[0].Resource, rows[1].Resource);
        const string Mask = RedactionRule.MaskText;
        Assert.Equal((Mask, $"uses {Mask} and tok-123"), (rows[0].Resource["password"], rows[0].Resource["note"]));
        Assert.Equal(Mask, rows[0].Labels["user"]);
        Assert.Equal($"uses {Mask} and {Mask}", rows[2].Resource["note"]);
        Assert.Equal("hunter22", resource["password"]); // the shared dictionary isn't changed
    }

    [Fact]
    public void Rows_of_two_profiles_sent_with_one_id_are_not_merged()
    {
        ProfileSample Row(DateTimeOffset start) => new()
        {
            Timestamp = start,
            EndTime = start,
            Type = "cpu",
            Unit = "nanoseconds",
            Stack = ["main"],
            Value = 1,
            ProfileId = "same",
            IngestedAt = IngestedAt,
        };

        Assert.Equal(2, ProfileSample.Merge([Row(IngestedAt), Row(IngestedAt.AddMinutes(1))]).Count);
    }

    // An 884 B gzip pprof (125 KB raw): one 512-character function recursing 1024 deep, in 120 samples that differ by
    // one numeric label. Each is a row of 1024 frames: it stored 62.9M characters, 29,000 times what it sent. The budget
    // is now in proportion to what a request sends.
    [Fact]
    public void A_small_profile_of_deep_repeated_stacks_is_refused_past_a_budget_in_proportion_to_its_size()
    {
        var profile = Pprof(out var s);
        profile.Function.Add(new Function { Id = 1, Name = s(new string('f', 512)) });
        profile.Location.Add(new Location { Id = 1, Line = { new Line { FunctionId = 1 } } });
        for (var i = 0; i < 120; i++)
        {
            var sample = new Sample { Value = { 1 }, Label = { new Label { Key = s("n"), Num = i } } };
            sample.LocationId.AddRange(Enumerable.Repeat(1UL, 1024));
            profile.Sample.Add(sample);
        }

        var bytes = profile.ToByteArray();
        Assert.InRange(bytes.Length, 120_000, 130_000);
        var budget = new ProfileBudget(0, bytes.Length);
        Assert.Equal(ProfileBudget.BaseChars + (ProfileBudget.CharsPerByte * bytes.Length), budget.MaxChars);

        var (exception, allocated) = Measure(() => Assert.Throws<ProfileTooLargeException>(() => PprofParser.Parse(bytes, new PprofOptions(), IngestedAt, budget)));

        Assert.Contains("characters of stacks, labels and resource attributes", exception.Message, StringComparison.Ordinal);
        Assert.False(exception.WholeRequest);
        Assert.InRange(budget.ExpandedChars, budget.MaxChars, budget.MaxChars + (1024 * 600));
        Assert.True(allocated < 16 * Megabyte, $"Allocated {allocated / Megabyte} MB.");

        // One such sample fits: a request may always store BaseChars.
        var one = Pprof(out s);
        one.Function.Add(new Function { Id = 1, Name = s(new string('f', 512)) });
        one.Location.Add(new Location { Id = 1, Line = { new Line { FunctionId = 1 } } });
        one.Sample.Add(new Sample { Value = { 1 }, LocationId = { Enumerable.Repeat(1UL, 1024) } });
        Assert.Single(PprofParser.Parse(one.ToByteArray(), new PprofOptions(), IngestedAt).Samples);
    }

    // A real profile stores far less than its budget: CharsPerByte leaves room for deeper stacks and longer names.
    [Fact]
    public void A_real_profile_stays_well_within_its_budget()
    {
        var bytes = PprofParser.Decompress(File.ReadAllBytes(PprofFixture.Path()), long.MaxValue)!.Value;
        var budget = new ProfileBudget(0, bytes.Length);

        var batch = PprofParser.Parse(bytes, new PprofOptions(), IngestedAt, budget);

        Assert.NotEmpty(batch.Samples);
        Assert.True(budget.ExpandedChars < (ProfileBudget.CharsPerByte / 2) * bytes.Length, $"{budget.ExpandedChars} characters from {bytes.Length} bytes.");
    }

    // 29,000 samples of one 1024-deep stack (67 KB of gzip) took 3 s and allocated 948 MB: each sample's stack was
    // rebuilt and rehashed. A location sequence is now built once per request, and sequences of the same frames share it.
    [Fact]
    public void A_pprof_stack_shared_by_many_samples_is_built_once()
    {
        var profile = Pprof(out var s);
        for (var i = 1; i <= 1024; i++)
        {
            profile.Function.Add(new Function { Id = (ulong)i, Name = s($"function{i}") });
            profile.Location.Add(new Location { Id = (ulong)i, Line = { new Line { FunctionId = (ulong)i } } });
        }

        // Location 1025 is another copy of 1024's frame: a sequence ending in it has the same stack.
        profile.Location.Add(new Location { Id = 1025, Line = { new Line { FunctionId = 1024 } } });
        var deep = Enumerable.Range(1, 1024).Select(i => (ulong)i).ToArray();
        for (var i = 0; i < 5000; i++)
        {
            profile.Sample.Add(new Sample { Value = { 1 }, LocationId = { deep } });
        }

        profile.Sample.Add(new Sample { Value = { 1 }, LocationId = { deep[..^1].Append(1025UL) } });
        profile.Sample.Add(new Sample { Value = { -1 }, LocationId = { 2, 3 } }); // dropped: its stack never built
        var bytes = profile.ToByteArray();
        var parsed = Perftools.Profiles.Profile.Parser.ParseFrom(bytes);
        var parse = Measure(() => Perftools.Profiles.Profile.Parser.ParseFrom(bytes)).Allocated;

        var (batch, allocated) = Measure(() => PprofParser.Parse(bytes, new PprofOptions(), IngestedAt));

        var row = Assert.Single(batch.Samples);
        Assert.Equal((5001L, 1024, 1), (row.Value, row.Stack.Count, batch.Dropped));
        Assert.Equal("function1024", row.Stack[0]);
        // Beyond parsing the protobuf (its location ids alone are 40 MB), a few megabytes.
        Assert.True(allocated - parse < 8 * Megabyte, $"Allocated {(allocated - parse) / Megabyte} MB beyond the {parse / Megabyte} MB parse.");
        Assert.NotNull(parsed);
    }

    // The probe: 29,000 samples of 1000 location ids differing only in their first two (other addresses of one function),
    // every frame the same name, 216 KB of gzip: one row, but 5.4 s and 1.17 GB, each sequence's stack rebuilt, its
    // ids copied and every frame's name hashed again. A location's frame hashes and sizes are now worked out once, a
    // sequence is the sample's own, and a stack of the same frames as one built is that one, never copied.
    [Fact]
    public void Location_sequences_with_the_same_frames_are_hashed_from_their_locations_and_never_copied()
    {
        var profile = Pprof(out var s);
        profile.Function.Add(new Function { Id = 1, Name = s("f") });
        for (var i = 1; i <= 1100; i++)
        {
            profile.Location.Add(new Location { Id = (ulong)i, Address = (ulong)i, Line = { new Line { FunctionId = 1, Line_ = i } } });
        }

        var shared = Enumerable.Range(101, 998).Select(i => (ulong)i).ToArray();
        for (var i = 0; i < 4000; i++)
        {
            profile.Sample.Add(new Sample { Value = { 1 }, LocationId = { (ulong)(i % 100) + 1, (ulong)(i / 100) + 1001, shared } });
        }

        var bytes = profile.ToByteArray();
        var parse = Measure(() => Perftools.Profiles.Profile.Parser.ParseFrom(bytes)).Allocated;

        var (batch, allocated) = Measure(() => PprofParser.Parse(bytes, new PprofOptions(), IngestedAt));

        var row = Assert.Single(batch.Samples);
        Assert.Equal((4000L, 1000), (row.Value, row.Stack.Count));
        // Beyond parsing the protobuf: no copy of each sequence's ids (8 KB) nor of its frames (16 KB).
        Assert.True(allocated - parse < 4 * Megabyte, $"Allocated {(allocated - parse) / Megabyte} MB beyond the {parse / Megabyte} MB parse.");
    }

    // A frame name or label value is cut at 512 or 1024 characters, one fewer rather than split a surrogate pair.
    [Fact]
    public void A_cut_never_splits_a_surrogate_pair()
    {
        var profile = Pprof(out var s);
        profile.Function.Add(new Function { Id = 1, Name = s(new string('f', 511) + "\U0001F600" + "tail") });
        profile.Location.Add(new Location { Id = 1, Line = { new Line { FunctionId = 1 } } });
        profile.Sample.Add(new Sample { LocationId = { 1 }, Value = { 1 }, Label = { new Label { Key = s("k"), Str = s(new string('v', 1023) + "\U0001F600") } } });

        var row = Assert.Single(PprofParser.Parse(profile.ToByteArray(), new PprofOptions(), IngestedAt).Samples);

        Assert.Equal(new string('f', 511), Assert.Single(row.Stack));
        Assert.Equal(new string('v', 1023), row.Labels["k"]);
    }

    // 600,000 one-sample profiles in 17.6 KB of gzip built 476,000 rows (467 MB) before the queue refused them. A
    // request is now refused at the first row past the queue's capacity, the whole of it.
    [Fact]
    public void A_request_with_more_rows_than_the_queue_holds_is_refused_at_the_first_row_past_it()
    {
        var dictionary = new ProfilesDictionary { StringTable = { "", "cpu", "nanoseconds", "main" } };
        dictionary.FunctionTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Function());
        dictionary.FunctionTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Function { NameStrindex = 3 });
        dictionary.LocationTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Location());
        dictionary.LocationTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Location { Lines = { new OpenTelemetry.Proto.Profiles.V1Development.Line { FunctionIndex = 1 } } });
        dictionary.StackTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Stack());
        dictionary.StackTable.Add(new OpenTelemetry.Proto.Profiles.V1Development.Stack { LocationIndices = { 1 } });
        var profiles = Enumerable.Range(0, 50_000).Select(_ =>
        {
            var profile = OtlpCpu();
            profile.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { StackIndex = 1, Values = { 1 } });
            return profile;
        }).ToArray();
        var request = Otlp(dictionary, profiles);

        var (exception, allocated) = Measure(() => Assert.Throws<ProfileTooLargeException>(() => OtlpProfileNormalizer.Normalize(request, IngestedAt, maxRows: 1000)));

        Assert.True(exception.WholeRequest);
        Assert.Contains("at most 1000", exception.Message, StringComparison.Ordinal);
        Assert.True(allocated < 16 * Megabyte, $"Allocated {allocated / Megabyte} MB.");
        Assert.Equal(1000, OtlpProfileNormalizer.Normalize(Otlp(dictionary, profiles[..1000]), IngestedAt, maxRows: 1000).Samples.Count);

        // A rejected profile gives back its rows: here one, before its values summed past 2^53.
        var broken = OtlpCpu();
        broken.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { StackIndex = 1, Values = { ProfileSample.MaxValue } });
        broken.Samples.Add(new OpenTelemetry.Proto.Profiles.V1Development.Sample { StackIndex = 1, Values = { ProfileSample.MaxValue } });
        var kept = Assert.Single(OtlpProfileNormalizer.Normalize(Otlp(dictionary, broken, profiles[0]), IngestedAt, maxRows: 1).Samples);
        Assert.Equal(1, kept.Value);

        // pprof too.
        var pprof = Pprof(out var s);
        pprof.Function.Add(new Function { Id = 1, Name = s("main") });
        pprof.Location.Add(new Location { Id = 1, Line = { new Line { FunctionId = 1 } } });
        for (var i = 0; i < 11; i++)
        {
            pprof.Sample.Add(new Sample { Value = { 1 }, LocationId = { 1 }, Label = { new Label { Key = s("n"), Num = i } } });
        }

        Assert.True(Assert.Throws<ProfileTooLargeException>(() => PprofParser.Parse(pprof.ToByteArray(), new PprofOptions(), IngestedAt, maxRows: 10)).WholeRequest);
        Assert.Equal(11, PprofParser.Parse(pprof.ToByteArray(), new PprofOptions(), IngestedAt, maxRows: 11).Samples.Count);
    }

    private const string P0Trace = "4bf92f3577b34da6a3ce929d0e0e4736";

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
