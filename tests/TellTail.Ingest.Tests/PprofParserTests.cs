using Google.Protobuf;
using Perftools.Profiles;
using TellTail.Core.Profiles;
using TellTail.Ingest.Pprof;

namespace TellTail.Ingest.Tests;

public sealed class PprofParserTests
{
    private static readonly DateTimeOffset IngestedAt = new(2026, 12, 3, 13, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_checked_in_fixture_is_the_one_the_builder_makes()
    {
        var built = PprofFixture.Build().ToByteArray();
        if (Environment.GetEnvironmentVariable("UPDATE_GOLDEN") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PprofFixture.Path())!);
            File.WriteAllBytes(PprofFixture.Path(), PprofFixture.Gzipped(PprofFixture.Build()));
        }

        var file = File.ReadAllBytes(PprofFixture.Path());
        Assert.True(PprofParser.IsGzip(file));
        Assert.Equal(built, PprofParser.Decompress(file, long.MaxValue)!.Value.ToArray());
    }

    [Fact]
    public void A_cpu_profile_becomes_one_row_per_sample_type_and_distinct_stack()
    {
        var batch = Parse(File.ReadAllBytes(PprofFixture.Path()), new PprofOptions { Service = "checkout", Environment = "prod" });

        Assert.Equal((1, 0), (batch.Profiles, batch.Rejected));
        var cpu = batch.Samples.Where(s => s.Type == "cpu").ToList();
        Assert.All(cpu, s => Assert.Equal("nanoseconds", s.Unit));
        Assert.All(batch.Samples, s => Assert.Equal(
            (PprofFixture.Time, PprofFixture.Time + PprofFixture.Duration, "checkout", "prod", IngestedAt),
            (s.Timestamp, s.EndTime, s.Service, s.Environment, s.IngestedAt)));
        Assert.Single(batch.Samples.Select(s => s.ProfileId).Distinct());
        Assert.Equal(PprofFixture.TotalCpu, cpu.Sum(s => s.Value));
        Assert.Equal(PprofFixture.TotalSamples, batch.Samples.Where(s => s.Type == "samples").Sum(s => s.Value));
        Assert.All(batch.Samples.Where(s => s.Type == "samples"), s => Assert.Equal("count", s.Unit));

        Assert.Equal(
            [
                ("main.main;libc.so.6 0x1234", 10_000_000L, null, null, "bytes=42,region=eu"),
                ("main.main;main.handle;main.parse", 20_000_000L, null, null, ""),
                ("main.main;main.handle;main.parse", 60_000_000L, PprofFixture.TraceId, PprofFixture.SpanId, ""),
                ("main.main;main.handle;main.parse;main.inlinedHelper", 30_000_000L, null, null, ""),
                ("main.main;main.handle;main.parse;runtime.mallocgc", 10_000_000L, null, null, ""),
            ],
            cpu.Select(s => (string.Join(";", s.Stack), s.Value, s.TraceId, s.SpanId, string.Join(",", s.Labels.OrderBy(l => l.Key).Select(l => $"{l.Key}={l.Value}"))))
                .OrderBy(s => s.Item1, StringComparer.Ordinal).ThenBy(s => s.Value));
        Assert.Equal(ProfileSample.HashStack(cpu[0].Stack), cpu[0].StackId);
    }

    [Fact]
    public void Raw_and_gzipped_profiles_read_alike_and_query_parameters_win()
    {
        var raw = PprofFixture.Build().ToByteArray();
        var time = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var options = new PprofOptions
        {
            Time = time,
            Duration = TimeSpan.FromSeconds(30),
            Labels = new Dictionary<string, string> { ["region"] = "us", ["pod"] = "p-1" },
        };

        var fromRaw = Parse(raw, options);
        var fromGzip = Parse(PprofFixture.Gzipped(PprofFixture.Build()), options);

        Assert.Equal(fromRaw.Samples.Count, fromGzip.Samples.Count);
        Assert.All(fromRaw.Samples, s => Assert.Equal((time, time.AddSeconds(30), null), (s.Timestamp, s.EndTime, s.Service)));
        // A sample's own label wins over one given for every sample.
        Assert.Contains(fromRaw.Samples, s => s.Labels.GetValueOrDefault("region") == "eu" && s.Labels["pod"] == "p-1");
        Assert.Contains(fromRaw.Samples, s => s.Labels.GetValueOrDefault("region") == "us");
    }

    [Fact]
    public void A_profile_without_a_time_started_its_duration_before_ingest_and_a_service_label_names_the_service()
    {
        var profile = PprofFixture.Build();
        profile.TimeNanos = 0;
        var labelled = profile.Sample[1];
        labelled.Label.Add(new Label { Key = profile.StringTable.Count, Str = profile.StringTable.Count + 1 });
        profile.StringTable.Add("service.name");
        profile.StringTable.Add("from-label");

        var batch = Parse(profile.ToByteArray(), new PprofOptions());

        Assert.All(batch.Samples, s => Assert.Equal(IngestedAt - PprofFixture.Duration, s.Timestamp));
        Assert.Contains(batch.Samples, s => s.Service == "from-label");
        Assert.Contains(batch.Samples, s => s.Service is null);
    }

    public static TheoryData<string, Action<Profile>, string> Malformed => new()
    {
        { "no string table", p => p.StringTable.Clear(), "string table must start with an empty string" },
        { "no sample types", p => p.SampleType.Clear(), "has no sample types" },
        { "unknown location", p => p.Sample[0].LocationId.Add(99), "location 99" },
        { "unknown function", p => p.Location[0].Line[0].FunctionId = 77, "function 77" },
        { "value count", p => p.Sample[0].Value.Add(1), "3 values for 2 sample types" },
        { "string index", p => p.Function[0].Name = 999, "string 999" },
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public void A_malformed_profile_is_rejected(string name, Action<Profile> breakIt, string message)
    {
        var profile = PprofFixture.Build();
        breakIt(profile);

        var ex = Assert.Throws<InvalidEventException>(() => Parse(profile.ToByteArray(), new PprofOptions()));

        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
        Assert.NotEmpty(name);
    }

    [Fact]
    public void Bytes_that_arent_a_profile_are_rejected()
    {
        Assert.Throws<InvalidEventException>(() => Parse("not a profile, just text"u8.ToArray(), new PprofOptions()));
    }

    [Fact]
    public void Decompression_stops_at_the_limit()
    {
        var gzipped = PprofFixture.Gzipped(PprofFixture.Build());
        var size = PprofFixture.Build().CalculateSize();

        Assert.Null(PprofParser.Decompress(gzipped, size - 1));
        Assert.Equal(size, PprofParser.Decompress(gzipped, size)!.Value.Length);
        Assert.Throws<InvalidDataException>(() => PprofParser.Decompress(new byte[] { 0x1f, 0x8b, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, 1000));
    }

    private static ProfileBatch Parse(byte[] body, PprofOptions options) =>
        PprofParser.Parse(PprofParser.Decompress(body, long.MaxValue)!.Value, options, IngestedAt);
}
