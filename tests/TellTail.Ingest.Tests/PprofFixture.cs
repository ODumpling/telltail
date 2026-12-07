using System.IO.Compression;
using System.Runtime.CompilerServices;
using Google.Protobuf;
using Perftools.Profiles;

namespace TellTail.Ingest.Tests;

/// <summary>
/// <c>Fixtures/cpu.pb.gz</c>: a small CPU profile laid out like the Go runtime writes one (sample types
/// <c>samples/count</c> and <c>cpu/nanoseconds</c>, a 10 ms period, gzip), built here so its structure is known.
/// <c>UPDATE_GOLDEN=1</c> rewrites the file; <see cref="PprofParserTests"/> checks it still matches.
/// </summary>
/// <remarks>
/// Stacks (root first) and their cpu nanoseconds: main.main → main.handle → main.parse 60 ms in span
/// <see cref="SpanId"/> of trace <see cref="TraceId"/> (two samples) and 20 ms without; → main.parse →
/// runtime.mallocgc 10 ms; → main.parse → main.inlinedHelper (inlined into main.parse) 30 ms; main.main →
/// <c>libc.so.6 0x1234</c> (a location without symbols) 10 ms, labelled region=eu and bytes=42; a sample of zeros.
/// </remarks>
public static class PprofFixture
{
    public const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
    public const string SpanId = "00f067aa0ba902b7";
    public static readonly DateTimeOffset Time = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(10);
    public const long TotalCpu = 130_000_000;
    public const long TotalSamples = 13;

    public static Profile Build()
    {
        var strings = new List<string> { "" };
        long S(string s)
        {
            var i = strings.IndexOf(s);
            if (i < 0)
            {
                strings.Add(s);
                i = strings.Count - 1;
            }

            return i;
        }

        var profile = new Profile
        {
            TimeNanos = Time.ToUnixTimeMilliseconds() * 1_000_000,
            DurationNanos = (long)Duration.TotalMilliseconds * 1_000_000,
            Period = 10_000_000,
        };
        profile.SampleType.Add(new Perftools.Profiles.ValueType { Type = S("samples"), Unit = S("count") });
        profile.SampleType.Add(new Perftools.Profiles.ValueType { Type = S("cpu"), Unit = S("nanoseconds") });
        profile.PeriodType = new Perftools.Profiles.ValueType { Type = S("cpu"), Unit = S("nanoseconds") };
        profile.Mapping.Add(new Mapping { Id = 1, MemoryStart = 0x1000, MemoryLimit = 0x9000, Filename = S("/usr/lib/libc.so.6") });

        string[] names = ["main.main", "main.handle", "main.parse", "runtime.mallocgc", "main.inlinedHelper"];
        for (var i = 0; i < names.Length; i++)
        {
            profile.Function.Add(new Function { Id = (ulong)i + 1, Name = S(names[i]), SystemName = S(names[i]), Filename = S("main.go"), StartLine = 10 * (i + 1) });
        }

        for (ulong id = 1; id <= 4; id++)
        {
            profile.Location.Add(new Location { Id = id, Address = 0x4000 + id, Line = { new Line { FunctionId = id, Line_ = (long)id * 10 + 1 } } });
        }

        // main.inlinedHelper inlined into main.parse: innermost first.
        profile.Location.Add(new Location { Id = 5, Address = 0x4005, Line = { new Line { FunctionId = 5, Line_ = 51 }, new Line { FunctionId = 3, Line_ = 33 } } });
        profile.Location.Add(new Location { Id = 6, MappingId = 1, Address = 0x1234 });

        Label Str(string key, string value) => new() { Key = S(key), Str = S(value) };
        Label[] span = [Str("trace_id", TraceId), Str("span_id", SpanId)];
        Sample(profile, [3, 2, 1], [5, 50_000_000], span);
        Sample(profile, [3, 2, 1], [2, 20_000_000]);
        Sample(profile, [4, 3, 2, 1], [1, 10_000_000]);
        Sample(profile, [5, 2, 1], [3, 30_000_000]);
        Sample(profile, [6, 1], [1, 10_000_000], Str("region", "eu"), new Label { Key = S("bytes"), Num = 42 });
        Sample(profile, [2, 1], [0, 0]);
        Sample(profile, [3, 2, 1], [1, 10_000_000], span);

        profile.StringTable.AddRange(strings);
        return profile;
    }

    /// <summary>The profile's bytes, gzip-compressed as Go writes them.</summary>
    public static byte[] Gzipped(Profile profile)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            profile.WriteTo(gzip);
        }

        return output.ToArray();
    }

    /// <summary>The checked-in fixture.</summary>
    public static string Path([CallerFilePath] string source = "") => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(source)!, "Fixtures", "cpu.pb.gz");

    private static void Sample(Profile profile, ulong[] locations, long[] values, params Label[] labels)
    {
        var sample = new Sample();
        sample.LocationId.AddRange(locations);
        sample.Value.AddRange(values);
        sample.Label.AddRange(labels);
        profile.Sample.Add(sample);
    }
}
