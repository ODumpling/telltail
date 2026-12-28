using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TellTail.Core.Metrics;
using TellTail.Query;

namespace TellTail.Ingest.Tests;

/// <summary><see cref="MetricPoint.SeriesId"/>: what tells series apart, and the ids already stored (#438).</summary>
public sealed class MetricSeriesIdTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private static MetricPoint Point(
        IReadOnlyDictionary<string, string>? resource = null, IReadOnlyDictionary<string, JsonElement>? attributes = null, string name = "requests",
        string? scopeName = null, string? scopeVersion = null) => new()
        {
            Name = name,
            Type = MetricType.Sum,
            Temporality = MetricTemporalities.Cumulative,
            Monotonic = true,
            Timestamp = At,
            IngestedAt = At,
            Value = 1,
            Resource = resource ?? new Dictionary<string, string>(),
            Attributes = attributes ?? new Dictionary<string, JsonElement>(),
            ScopeName = scopeName,
            ScopeVersion = scopeVersion,
        };

    private static Dictionary<string, JsonElement> Attributes(params (string Key, object Value)[] attributes) =>
        attributes.ToDictionary(a => a.Key, a => JsonSerializer.SerializeToElement(a.Value), StringComparer.Ordinal);

    // Ids as stored before #438 (computed by the encoding before it): a series none of whose fields holds a separator
    // (U+0000, U+0001, U+0002) keeps its id byte for byte, so the points already stored need no rewrite.
    public static TheoryData<string, MetricPoint, ulong> StoredIds => new()
    {
        { "bare sum", Point(), 16694108873393509875UL },
        {
            "resource, attributes and scope",
            Point(
                new Dictionary<string, string> { ["service.name"] = "checkout", ["host.name"] = "web-1" },
                Attributes(("route", "/a"), ("code", 200), ("ok", true), ("tags", new[] { "x", "y" }), ("nested", new { a = 1.5 })),
                scopeName: "io.example", scopeVersion: "1.2.3"),
            15962656007567815000UL
        },
        {
            "a gauge",
            Point(attributes: Attributes(("host", "a"))) with { Type = MetricType.Gauge, Temporality = MetricTemporalities.Unspecified, Monotonic = false },
            7087662152430835851UL
        },
        {
            "a delta histogram",
            Point() with { Type = MetricType.Histogram, Temporality = MetricTemporalities.Delta, Value = null, Count = 1, Bounds = [1], BucketCounts = [1, 0] },
            456217666401247822UL
        },
        {
            "other control characters and non-ASCII text",
            Point(
                new Dictionary<string, string> { ["k\u0003\t"] = "v\u001f\n", ["ünï"] = "çødé 🚀" },
                Attributes(("a\u0003b", "c\u0001d"), ("é", "\u0002")),
                name: "näme\u0003", scopeName: "s\u007f"),
            14369594331057185692UL
        },
        { "an empty name", Point(name: ""), 7406453602261034789UL },
    };

    [Theory]
    [MemberData(nameof(StoredIds))]
    public void A_series_without_separators_keeps_the_id_stored_before(string series, MetricPoint point, ulong id)
    {
        Assert.True(id == point.SeriesId, $"{series}: {point.SeriesId}");
        Assert.Equal(JoinedHash(point), point.SeriesId);
    }

    // Ids of series that hold a separator, from the length-prefixed form: stored since #438, so they must not change either.
    public static TheoryData<string, MetricPoint, ulong> PrefixedIds => new()
    {
        { "U+0001 in the name", Point(name: "a\u0001b"), 369072790712798434UL },
        {
            "U+0001 and U+0002 in the resource, U+0000 in an attribute key",
            Point(new Dictionary<string, string> { ["k\u0001"] = "v\u0002", ["host.name"] = "web-1" }, Attributes(("x\0", 1), ("route", "/a")), scopeName: "s", scopeVersion: "1"),
            3701952184762566166UL
        },
        { "no resource, an attribute key holding U+0002", Point(attributes: Attributes(("\u0002", "x"))), 17640546692310076454UL },
    };

    [Theory]
    [MemberData(nameof(PrefixedIds))]
    public void A_series_with_separators_keeps_its_length_prefixed_id(string series, MetricPoint point, ulong id)
    {
        Assert.True(id == point.SeriesId, $"{series}: {point.SeriesId}");
    }

    // Pairs whose fields joined with the separators read the same (#438): a value running into the next key, a value
    // running into the attributes, a scope name into the version, a name into the scope. The second of the attribute
    // pair holds no separator: its id is the one stored before, and the other one's differs from it.
    public static TheoryData<string, MetricPoint, MetricPoint> Collisions => new()
    {
        {
            "a resource value holding U+0001, and a key",
            Point(new Dictionary<string, string> { ["a"] = "b\u0001c" }),
            Point(new Dictionary<string, string> { ["a\u0001b"] = "c" })
        },
        {
            "an attribute key holding U+0001 and U+0000, and two attributes",
            Point(attributes: Attributes(("x\u00011\0y", 2))),
            Point(attributes: Attributes(("x", 1), ("y", 2)))
        },
        {
            "a resource value holding U+0002, and an attribute key",
            Point(new Dictionary<string, string> { ["a"] = "b\0\u0002c" }, Attributes(("k", 1))),
            Point(new Dictionary<string, string> { ["a"] = "b" }, Attributes(("c\0\u0002k", 1)))
        },
        { "a scope name holding U+0000, and a version", Point(scopeName: "a\0b"), Point(scopeName: "a", scopeVersion: "b\0") },
        { "a name holding U+0000, and a scope", Point(name: "a\0Sum\0Cumulative\01"), Point(name: "a", scopeName: "Sum\0Cumulative\01\0") },
    };

    [Theory]
    [MemberData(nameof(Collisions))]
    public void Separators_inside_a_series_text_never_make_two_series_one(string pair, MetricPoint one, MetricPoint other)
    {
        Assert.True(Joined(one) == Joined(other), $"{pair}: not a pair the joined text mixed up");
        Assert.True(one.SeriesId != other.SeriesId, pair);
        foreach (var point in new[] { one, other }.Where(p => !HoldsSeparator(p)))
        {
            Assert.Equal(JoinedHash(point), point.SeriesId);
        }
    }

    private static bool HoldsSeparator(MetricPoint p) =>
        new[] { p.Name, p.ScopeName ?? "", p.ScopeVersion ?? "" }.Concat(p.Resource.Keys).Concat(p.Resource.Values).Concat(p.Attributes.Keys)
            .Any(text => text.AsSpan().IndexOfAny('\0', '\u0001', '\u0002') >= 0);

    // The id stored before #438: the first 8 bytes (little-endian) of the SHA-256 of the joined text.
    private static ulong JoinedHash(MetricPoint p) =>
        BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(Joined(p))));

    // The text hashed before #438.
    private static string Joined(MetricPoint p) =>
        $"{p.Name}\0{p.Type}\0{p.Temporality}\0{(p.Monotonic ? '1' : '0')}\0{p.ScopeName}\0{p.ScopeVersion}\0"
        + string.Concat(p.Resource.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key}\u0001{r.Value}\0"))
        + "\u0002"
        + string.Concat(p.Attributes.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}\u0001{a.Value.GetRawText()}\0"));

    [Fact]
    public void The_same_series_holding_separators_keeps_one_id()
    {
        var resource = new Dictionary<string, string> { ["k\u0001"] = "v\u0002", ["a"] = "b" };
        var reordered = new Dictionary<string, string> { ["a"] = "b", ["k\u0001"] = "v\u0002" };

        Assert.Equal(Point(resource, Attributes(("x\0", 1), ("y", 2))).SeriesId, Point(reordered, Attributes(("y", 2), ("x\0", 1))).SeriesId);
        Assert.NotEqual(Point(resource).SeriesId, Point(reordered, Attributes(("x\0", 1))).SeriesId);
    }

    [Fact]
    public void A_missing_scope_is_an_empty_one_in_either_form()
    {
        Assert.Equal(Point().SeriesId, Point(scopeName: "", scopeVersion: "").SeriesId);
        Assert.Equal(Point(name: "a\u0001").SeriesId, Point(name: "a\u0001", scopeName: "", scopeVersion: "").SeriesId);
    }
}
