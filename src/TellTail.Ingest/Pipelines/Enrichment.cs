using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace TellTail.Ingest.Pipelines;

/// <summary>
/// What enrichment processors look things up in (the server's GeoIP databases, user agent parser and lookup tables), passed
/// to <see cref="PipelineCompiler.Compile"/>, and how long an extraction pattern may run. A missing service makes its
/// processors do nothing. Each is called on the ingest path, once per event a processor runs on: it must be fast,
/// thread-safe, and never throw.
/// </summary>
/// <param name="matchTimeout">How long an <c>extract</c> pattern may run on one value: <see cref="PipelineCompiler.MatchTimeout"/> by default (tests give a busy machine longer).</param>
public sealed class PipelineServices(
    IGeoIpLookup? geoIp = null, IUserAgentParser? userAgents = null, ILookupTableSource? lookupTables = null, TimeSpan? matchTimeout = null)
{
    /// <summary>No services: enrichment processors do nothing (they still compile, so they can be validated).</summary>
    public static PipelineServices None { get; } = new();

    public IGeoIpLookup? GeoIp { get; } = geoIp;

    public IUserAgentParser? UserAgents { get; } = userAgents;

    public ILookupTableSource? LookupTables { get; } = lookupTables;

    /// <summary>How long an <c>extract</c> pattern may run on one value before the run fails (counted as a timeout).</summary>
    public TimeSpan MatchTimeout { get; } = matchTimeout ?? PipelineCompiler.MatchTimeout;
}

/// <summary>Looks IP addresses up in the GeoIP databases loaded now.</summary>
public interface IGeoIpLookup
{
    /// <summary>What the databases know of a public address, or null (none loaded, or nothing known).</summary>
    GeoIpResult? Find(IPAddress address);
}

/// <summary>Parses user agent strings.</summary>
public interface IUserAgentParser
{
    /// <summary>What the string names; null or <see cref="UserAgentInfo.IsEmpty"/> when nothing.</summary>
    UserAgentInfo? Parse(string userAgent);
}

/// <summary>The lookup tables loaded now, by name.</summary>
public interface ILookupTableSource
{
    /// <summary>The table, or null when there is none of that name (yet).</summary>
    LookupTableData? Find(string name);

    /// <summary>
    /// A lookup in the table <see cref="Find"/> returned found no index for its key column (a pipeline saved elsewhere
    /// started using it before the tables here were refreshed): the event went without, and the source should build the
    /// index, never on the caller's thread.
    /// </summary>
    void NotIndexed(string name, string keyColumn, bool ignoreCase)
    {
    }
}

/// <summary>What the GeoIP databases know of an address; every part may be missing.</summary>
public sealed record GeoIpResult(
    string? CountryCode = null,
    string? Country = null,
    string? RegionCode = null,
    string? Region = null,
    string? City = null,
    double? Latitude = null,
    double? Longitude = null,
    long? Asn = null,
    string? AsOrganization = null)
{
    public bool IsEmpty => this == Empty;

    private static readonly GeoIpResult Empty = new();

    /// <summary>
    /// The object a geoip processor stores: <c>country_code</c>, <c>country</c>, <c>region_code</c>, <c>region</c>,
    /// <c>city</c>, <c>latitude</c>, <c>longitude</c>, <c>asn</c> and <c>as_org</c>, each only when known.
    /// </summary>
    public JsonElement ToJson()
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            Text(writer, "country_code", CountryCode);
            Text(writer, "country", Country);
            Text(writer, "region_code", RegionCode);
            Text(writer, "region", Region);
            Text(writer, "city", City);
            if (Latitude is { } latitude && double.IsFinite(latitude) && Longitude is { } longitude && double.IsFinite(longitude))
            {
                writer.WriteNumber("latitude", latitude);
                writer.WriteNumber("longitude", longitude);
            }

            if (Asn is { } asn)
            {
                writer.WriteNumber("asn", asn);
            }

            Text(writer, "as_org", AsOrganization);
            writer.WriteEndObject();
        }

        return JsonSerializer.Deserialize<JsonElement>(buffer.WrittenSpan);
    }

    private static void Text(Utf8JsonWriter writer, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value) && !value.Contains('\0'))
        {
            writer.WriteString(name, value);
        }
    }
}

/// <summary>
/// What a user agent string names; each part is null when it can't be told. <see cref="Json"/> is built once, so a cached
/// instance costs nothing more to store again.
/// </summary>
public sealed class UserAgentInfo(
    string? browser = null,
    string? browserVersion = null,
    string? os = null,
    string? osVersion = null,
    string? deviceType = null,
    string? deviceBrand = null,
    string? deviceModel = null)
{
    private JsonElement? _json;

    public string? Browser { get; } = browser;

    public string? BrowserVersion { get; } = browserVersion;

    public string? Os { get; } = os;

    public string? OsVersion { get; } = osVersion;

    /// <summary><c>desktop</c>, <c>mobile</c>, <c>tablet</c>, <c>tv</c> or <c>bot</c>.</summary>
    public string? DeviceType { get; } = deviceType;

    public string? DeviceBrand { get; } = deviceBrand;

    public string? DeviceModel { get; } = deviceModel;

    public bool IsEmpty => Browser is null && Os is null && DeviceType is null && DeviceBrand is null && DeviceModel is null;

    /// <summary>
    /// The object a useragent processor stores: <c>browser</c>, <c>browser_version</c>, <c>os</c>, <c>os_version</c>,
    /// <c>device_type</c>, <c>device_brand</c> and <c>device_model</c>, each only when known.
    /// </summary>
    public JsonElement Json => _json ??= Build();

    private JsonElement Build()
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            Text(writer, "browser", Browser);
            Text(writer, "browser_version", BrowserVersion);
            Text(writer, "os", Os);
            Text(writer, "os_version", OsVersion);
            Text(writer, "device_type", DeviceType);
            Text(writer, "device_brand", DeviceBrand);
            Text(writer, "device_model", DeviceModel);
            writer.WriteEndObject();
        }

        return JsonSerializer.Deserialize<JsonElement>(buffer.WrittenSpan);
    }

    private static void Text(Utf8JsonWriter writer, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value) && !value.Contains('\0'))
        {
            writer.WriteString(name, value);
        }
    }
}

/// <summary>Reads IP addresses as log lines write them, and tells public ones from the rest.</summary>
public static class IpAddresses
{
    /// <summary>Longest text read as an address (an IPv6 address with a zone and a port fits).</summary>
    private const int MaxLength = 100;

    /// <summary>
    /// Reads an IPv4 address (four decimal numbers, each 0–255; leading zeros are decimal too, so <c>010.0.0.1</c> is
    /// <c>10.0.0.1</c>; <c>1</c> or <c>0x7f.1</c> aren't addresses here), optionally with a port 0–65535
    /// (<c>203.0.113.9:443</c>), or an IPv6 address, optionally in brackets with a port (<c>[2001:db8::1]:443</c>). White
    /// space around it is ignored; an IPv4-mapped IPv6 address (<c>::ffff:203.0.113.9</c>) is read as its IPv4 address.
    /// A comma-separated list (an <c>X-Forwarded-For</c> header: <c>203.0.113.9, 10.0.0.1</c>) is read as its first
    /// entry, the client as the proxies report it.
    /// </summary>
    public static bool TryParse(string text, out IPAddress address)
    {
        address = IPAddress.None;
        var span = text.AsSpan();
        if (span[..Math.Min(span.Length, MaxLength + 1)].IndexOf(',') is var comma and >= 0)
        {
            span = span[..comma];
        }

        span = span.Trim();
        if (span.Length is 0 or > MaxLength)
        {
            return false;
        }

        if (span[0] == '[')
        {
            var close = span.IndexOf(']');
            if (close < 0 || (close < span.Length - 1 && !IsPort(span[(close + 1)..])))
            {
                return false;
            }

            span = span[1..close];
            return span.Contains(':') && Parse(span, out address);
        }

        var colons = span.Count(':');
        if (colons == 0)
        {
            return TryParseV4(span, out address);
        }

        if (colons == 1)
        {
            var at = span.IndexOf(':');
            return IsPort(span[at..]) && TryParseV4(span[..at], out address);
        }

        return Parse(span, out address);
    }

    private static bool Parse(ReadOnlySpan<char> text, out IPAddress address)
    {
        if (!IPAddress.TryParse(text, out var parsed))
        {
            address = IPAddress.None;
            return false;
        }

        address = parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed;
        return true;
    }

    /// <summary><c>:</c> and a number 0–65535 (1–5 digits).</summary>
    private static bool IsPort(ReadOnlySpan<char> text) =>
        text.Length is >= 2 and <= 6 && text[0] == ':' && text[1..].IndexOfAnyExceptInRange('0', '9') < 0
        && int.Parse(text[1..], NumberStyles.None, CultureInfo.InvariantCulture) <= ushort.MaxValue;

    /// <summary>
    /// Four decimal numbers 0–255 of 1–3 digits, separated by dots, built byte by byte (the system's parser reads a leading
    /// zero as octal: <c>010</c> would be 8).
    /// </summary>
    private static bool TryParseV4(ReadOnlySpan<char> text, out IPAddress address)
    {
        address = IPAddress.None;
        Span<byte> bytes = stackalloc byte[4];
        var parts = 0;
        foreach (var range in text.Split('.'))
        {
            var part = text[range];
            if (parts == 4 || part.Length is 0 or > 3 || part.IndexOfAnyExceptInRange('0', '9') >= 0)
            {
                return false;
            }

            var value = int.Parse(part, NumberStyles.None, CultureInfo.InvariantCulture);
            if (value > 255)
            {
                return false;
            }

            bytes[parts++] = (byte)value;
        }

        if (parts != 4)
        {
            return false;
        }

        address = new IPAddress(bytes);
        return true;
    }

    /// <summary>
    /// Whether the address is a public one: not private, loopback, link-local, shared (CGNAT), documentation,
    /// benchmarking, multicast, reserved or unspecified (IPv4 and IPv6 special-purpose ranges).
    /// </summary>
    public static bool IsPublic(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out var written))
        {
            return false;
        }

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork when written == 4 => IsPublicV4(bytes[..4]),
            AddressFamily.InterNetworkV6 when written == 16 => IsPublicV6(bytes),
            _ => false,
        };
    }

    private static bool IsPublicV4(ReadOnlySpan<byte> a) => !(
        a[0] is 0 or 10 or 127 or >= 224 // this network, private, loopback, multicast and reserved (240/4, broadcast)
        || (a[0] == 100 && a[1] is >= 64 and < 128) // shared address space (CGNAT)
        || (a[0] == 169 && a[1] == 254) // link-local
        || (a[0] == 172 && a[1] is >= 16 and < 32) // private
        || (a[0] == 192 && a[1] == 0 && a[2] is 0 or 2) // IETF protocol assignments, TEST-NET-1
        || (a[0] == 192 && a[1] == 88 && a[2] == 99) // 6to4 relay anycast (deprecated)
        || (a[0] == 192 && a[1] == 168) // private
        || (a[0] == 198 && a[1] is 18 or 19) // benchmarking
        || (a[0] == 198 && a[1] == 51 && a[2] == 100) // TEST-NET-2
        || (a[0] == 203 && a[1] == 0 && a[2] == 113)); // TEST-NET-3

    private static bool IsPublicV6(ReadOnlySpan<byte> a)
    {
        var first = BinaryPrimitives.ReadUInt16BigEndian(a);
        var second = BinaryPrimitives.ReadUInt16BigEndian(a[2..]);
        return !(
            a[0] == 0 // ::/8: unspecified, loopback, IPv4-compatible and other reserved addresses
            || (first == 0x0064 && second == 0xff9b) // NAT64
            || (first == 0x0100 && second == 0 && BinaryPrimitives.ReadUInt32BigEndian(a[4..]) == 0) // discard-only
            || (first == 0x2001 && second < 0x0200) // IETF protocol assignments (2001::/23)
            || (first == 0x2001 && second == 0x0db8) // documentation
            || (first == 0x3fff && second < 0x1000) // documentation (3fff::/20)
            || (a[0] & 0xfe) == 0xfc // unique local
            || (a[0] == 0xfe && (a[1] & 0x80) == 0x80) // link-local and site-local (fe80::/10, fec0::/10)
            || a[0] == 0xff); // multicast
    }
}
