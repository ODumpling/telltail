using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Query;

namespace TellTail.IntegrationTests;

/// <summary>Filter cases and their data sets.</summary>
public static class FilterCases
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-01-01T10:00:00Z");

    public static readonly LogEvent[] LiveEvents =
    [
        Event("10000000-0000-0000-0000-000000000001", T0, LogLevels.Information, "Request finished in 12 ms", 1,
            """{"Elapsed":12,"RequestPath":"/api/orders/1","StatusCode":200,"http.method":"GET","Http":{"Request":{"Path":"/x"}},"ok":true,"arr":[10,20],"a/b~c":"slash","obj":{"0":"zero"}}""",
            template: "Request finished in {Elapsed} ms", service: "orders-api", environment: "prod", traceId: "abc123", spanId: "s1",
            resource: new() { ["service.version"] = "1.2.0", ["host.name"] = "web-1" }),
        Event("f0000000-0000-0000-0000-000000000002", T0.AddSeconds(1), LogLevels.Error, "Connection refused: STRASSE", 2,
            """{"Elapsed":"500","StatusCode":500,"nullish":null,"a-b":1,"weird`name":"x","nested":{"k":{"deep":3.5}},"dup":{"d":1,"d":2},"arr":["x"]}""",
            exception: "System.Net.Sockets.SocketException: refused", service: "orders-api", environment: "staging",
            resource: new() { ["service.version"] = "1.10.0" }),
        // Half a microsecond past the second: the store keeps microseconds.
        Event("80000000-0000-0000-0000-000000000003", T0.AddSeconds(2).AddTicks(5), LogLevels.Warning, "Straße gesperrt İstanbul ΟΔΟΣ", 3,
            """{"Elapsed":500.0,"big":123456789012345678901234567890,"inf":1e400,"ok":false}""", service: "billing"),
        Event("7fffffff-0000-0000-0000-000000000004", T0.AddSeconds(3), "Custom", "ǅemo KELVIN K", 3735928559,
            """{"Elapsed":-3,"StatusCode":"200","z":-0.0}"""),
        Event("00000000-ffff-0000-0000-000000000005", T0.AddSeconds(4), LogLevels.Fatal, "emoji 😀 and ～", 5,
            """{"s":"😀","Elapsed":true}""", exception: "boom"),
        Event("00000000-0000-ffff-0000-000000000006", T0.AddSeconds(5), LogLevels.Debug, "", 0, "{}", template: "", exception: "",
            service: "", environment: "", traceId: "", spanId: ""),
        Event("00000000-0000-0000-ff00-000000000007", T0.AddSeconds(6), LogLevels.Verbose, @"percent 100% _under_ back\slash", 7,
            """{"path":"/api/orders/%","s":"～","z":0}"""),
    ];

    private static readonly string[] All = ["e1", "e2", "e3", "e4", "e5", "e6", "e7"];

    /// <summary>Over <see cref="LiveEvents"/>: the labels (e1 = the first event, ...) of the matches.</summary>
    public static TheoryData<string, string[]> Live => new()
    {
        // Levels: equality is exact text, ordering is severity (a level outside the scale never orders).
        { "@Level = 'Error'", ["e2"] },
        { "@Level = 'error'", [] },
        { "@Level >= 'Warning'", ["e2", "e3", "e5"] },
        { "@Level < 'information'", ["e6", "e7"] },
        { "@Level != 'Error'", ["e1", "e3", "e4", "e5", "e6", "e7"] },
        { "not @Level > 'Verbose'", ["e4", "e7"] },

        // ci_contains: code point lower-casing, ß stays ß, İ → i, Kelvin sign → k, titlecase ǅ → ǆ, final Σ → σ.
        { "\"connection\"", ["e2"] },
        { "@Message ci_contains 'strasse'", ["e2"] },
        { "@Message ci_contains 'STRAßE'", ["e3"] },
        { "@Message ci_contains 'istanbul'", ["e3"] },
        { "@Message ci_contains 'οδοσ'", ["e3"] },
        { "@Message ci_contains 'οδος'", [] },
        { "@Message ci_contains 'kelvin k'", ["e4"] },
        { "@Message ci_contains 'ǆ'", ["e4"] },
        { "@Message ci_contains ''", All },
        { "@Message = ''", ["e6"] },
        { "Elapsed ci_contains '50'", ["e2"] },

        // like: case-sensitive, whole value, % the only wildcard (_ and \ are literal).
        { "@Message like 'Request%'", ["e1"] },
        { "@Message like 'request%'", [] },
        { "@Message like '%100%'", ["e7"] },
        { "@Message like '%_under_%'", ["e7"] },
        { @"@Message like '%back\slash'", ["e7"] },
        { "@Message like '%'", All },
        { "@Message like 'Re%t%ms'", ["e1"] },
        { "@Message like '%ms%ms'", [] },
        { "@Message like 'Request finished in 12 ms%Request finished in 12 ms'", [] },
        { "@MessageTemplate like '%{Elapsed}%'", ["e1"] },
        { "RequestPath like '/api/orders/%'", ["e1"] },
        { "path like '/api/orders/%'", ["e7"] },

        // JSON types: numbers vs strings vs booleans; huge numbers compare as doubles (too large = infinity).
        { "Elapsed > 100", ["e3"] },
        { "Elapsed = 500", ["e3"] },
        { "Elapsed = '500'", ["e2"] },
        { "Elapsed != 500", ["e1", "e2", "e4", "e5", "e6", "e7"] },
        { "Elapsed < 0", ["e4"] },
        { "Elapsed = true", ["e5"] },
        { "ok = false", ["e3"] },
        { "ok != true", ["e2", "e3", "e4", "e5", "e6", "e7"] },
        { "StatusCode = 200", ["e1"] },
        { "StatusCode = '200'", ["e4"] },
        { "StatusCode >= 200 and StatusCode < 300", ["e1"] },
        { "big > 100000000000000000000000000000", ["e3"] },
        { "inf > 1000000", ["e3"] },

        // Paths: nested objects, quoted names, first of duplicate keys, array indexes.
        { "`http.method` = 'GET'", ["e1"] },
        { "http.method = 'GET'", [] },
        { "Http.Request.Path = '/x'", ["e1"] },
        { "nested.k.deep >= 3.5", ["e2"] },
        { "`a-b` = 1", ["e2"] },
        { "`weird``name` = 'x'", ["e2"] },
        { "dup.d = 1", ["e2"] },
        { "dup.d = 2", [] },
        { "arr.`1` = 20", ["e1"] },
        { "arr.`0` = 'x'", ["e2"] },
        { "arr.`01` = 20", [] },
        { "has(arr.`1`)", ["e1"] },
        { "has(arr)", ["e1", "e2"] },
        { "RequestPath.x = null", All },
        { "`a/b~c` = 'slash'", ["e1"] },
        { "obj.`0` = 'zero'", ["e1"] },
        { "obj.`00` = null", All },

        // Nulls: = null is missing or null; != null and has() are its negation.
        { "nullish = null", All },
        { "has(nullish)", [] },
        { "nullish != null", [] },
        { "Elapsed = null", ["e6", "e7"] },
        { "has(Elapsed)", ["e1", "e2", "e3", "e4", "e5"] },
        { "has(@Exception)", ["e2", "e5", "e6"] },
        { "@Exception = null", ["e1", "e3", "e4", "e7"] },
        { "@Exception = ''", ["e6"] },
        { "@Level = null", [] },
        { "@Timestamp != null", All },

        // Text built-ins and resource attributes; text orders by code point (😀 sorts after ～).
        { "@Service = 'orders-api' and @Environment != 'prod'", ["e2"] },
        { "@Service != 'orders-api'", ["e3", "e4", "e5", "e6", "e7"] },
        { "@Service = ''", ["e6"] },
        { "has(@Service)", ["e1", "e2", "e3", "e6"] },
        { "@Environment = null or @TraceId = '' or @SpanId like ''", ["e3", "e4", "e5", "e6", "e7"] },
        { "@Service > 'b'", ["e1", "e2", "e3"] },
        { "@TraceId = 'abc123' or @SpanId = 's1'", ["e1"] },
        { "not (@Level = 'Error' or has(@Exception))", ["e1", "e3", "e4", "e7"] },
        { "s > '～'", ["e5"] },
        { "s < '😀'", ["e7"] },
        { "s = '😀'", ["e5"] },
        { "@Resource.service.version = '1.2.0'", ["e1"] },
        { "@Resource.service.version > '1.2'", ["e1"] },
        { "@Resource.host.name ci_contains 'WEB'", ["e1"] },
        { "@Resource.host.name like 'web-%'", ["e1"] },
        { "@Resource.service.version = 1", [] },
        { "@Resource.service.version != 1", All },
        { "has(@Resource.host.name)", ["e1"] },
        { "@Resource.nope = null", All },

        // Timestamps (microseconds, offsets), event types, ids (ordered as their text).
        { "@Timestamp >= '2026-01-01T10:00:02Z'", ["e3", "e4", "e5", "e6", "e7"] },
        { "@Timestamp > '2026-01-01T10:00:02Z'", ["e4", "e5", "e6", "e7"] },
        { "@Timestamp = '2026-01-01T10:00:02.0000005Z'", ["e3"] },
        { "@Timestamp < '2026-01-01T11:00:01+01:00'", ["e1"] },
        { "@EventType = 3735928559", ["e4"] },
        { "@EventType > 4", ["e4", "e5", "e7"] },
        { "@EventType = 3.5", [] },
        { "@EventType = 4.5", [] },
        { "@EventType = 4.9999", [] },
        { "@EventType = -1", [] },
        { "@EventType != -1", All },
        { "@EventType > -1", All },
        { "@EventType < -0.5", [] },
        { "@EventType >= 4.5", ["e4", "e5", "e7"] },
        { "@EventType < 4.5", ["e1", "e2", "e3", "e6"] },
        { "@EventType = 4294967301", [] },
        { "@EventType < 4294967301", All },
        { "@EventType = 3735928559.5", [] },
        { "@EventType <= 3735928558.5", ["e1", "e2", "e3", "e5", "e6", "e7"] },
        { "@Id = '80000000-0000-0000-0000-000000000003'", ["e3"] },
        { "@Id >= '80000000-0000-0000-0000-000000000000'", ["e2", "e3"] },
        { "@Id < '00000000-0001-0000-0000-000000000000'", ["e6", "e7"] },
        { "@Id < '00000000-0000-0001-0000-000000000000'", ["e7"] },

        // in: exactly an or of = (types, nulls and built-in values as with =); not in negates it, so it matches missing.
        { "@Level in ['Error', 'Fatal']", ["e2", "e5"] },
        { "@Level in ['error', 'Fatal']", ["e5"] },
        { "@Level not in ['Error', 'Fatal']", ["e1", "e3", "e4", "e6", "e7"] },
        { "Elapsed in [12, '500']", ["e1", "e2"] },
        { "Elapsed in [500, true]", ["e3", "e5"] },
        { "Elapsed not in [12, 500]", ["e2", "e4", "e5", "e6", "e7"] },
        { "Elapsed in [null, -3]", ["e4", "e6", "e7"] },
        { "Elapsed not in [null]", ["e1", "e2", "e3", "e4", "e5"] },
        { "StatusCode in [200, '200']", ["e1", "e4"] },
        { "ok in [true, false]", ["e1", "e3"] },
        { "arr.`0` in ['x', 10, 20]", ["e1", "e2"] },
        { "s in ['😀', '～']", ["e5", "e7"] },
        { "@Service in ['orders-api', '']", ["e1", "e2", "e6"] },
        { "@Service not in ['orders-api']", ["e3", "e4", "e5", "e6", "e7"] },
        { "@Service not in ['billing', null]", ["e1", "e2", "e6"] },
        { "@Resource.service.version in ['1.2.0', '1.10.0', 1]", ["e1", "e2"] },
        { "@Resource.service.version not in [1, 2]", All },
        { "@EventType in [3735928559, 5, 4]", ["e4", "e5"] },
        { "@Id in ['80000000-0000-0000-0000-000000000003', '00000000-0000-0000-ff00-000000000007']", ["e3", "e7"] },
        { "@Timestamp in ['2026-01-01T10:00:02.0000005Z', '2026-01-01T11:00:00+01:00']", ["e1", "e3"] },
        { "not @Level in ['Error'] and @Service in ['orders-api']", ["e1"] },
        { "@EventType in [-0, 2]", ["e2", "e6"] },
        { "@EventType in [-1, 4.5, 5]", ["e5"] },
        { "@EventType in [-1, 4.5]", [] },
        { "@EventType in [4294967301, 4.5, 0]", ["e6"] },
        { "@EventType not in [-1, 4.5]", All },
        { "@EventType not in [-1, 4.5, 5]", ["e1", "e2", "e3", "e4", "e6", "e7"] },
        { "z = 0", ["e4", "e7"] },
        { "z = -0", ["e4", "e7"] },
        { "z in [0, 7]", ["e4", "e7"] },
        { "z in [-0, 7]", ["e4", "e7"] },
        { "z not in [-0, 7]", ["e1", "e2", "e3", "e5", "e6"] },
        { "z in [-0, 7, 8]", ["e4", "e7"] },
        { "z in [0, 7, 8]", ["e4", "e7"] },
        { "z = -0 or z = 7 or z = 8", ["e4", "e7"] },
        { "z not in [-0, 7, 8]", ["e1", "e2", "e3", "e5", "e6"] },

        // Arithmetic: doubles; null on missing or non-numeric operands, a zero divisor and NaN (inf - inf); an overflow is infinity.
        { "Elapsed * 2 > 100", ["e3"] },
        { "Elapsed / 4 = 3", ["e1"] },
        { "Elapsed + 1 = -2", ["e4"] },
        { "Elapsed + 2 * 3 = 18", ["e1"] },
        { "(Elapsed + 2) * 3 = 42", ["e1"] },
        { "Elapsed - Elapsed = 0", ["e1", "e3", "e4"] },
        { "Elapsed % 5 = 2", ["e1"] },
        { "Elapsed % 5 = -3", ["e4"] },
        { "Elapsed % 2.5 = 2", ["e1"] },
        { "Elapsed + 0.5 > 12.25 and Elapsed < 100", ["e1"] },
        { "Elapsed + 1 = null", ["e2", "e5", "e6", "e7"] },
        { "Elapsed + 1 != null", ["e1", "e3", "e4"] },
        { "Elapsed / 0 = null", All },
        { "Elapsed % 0 = null", All },

        // a % b is a - b * trunc(a / b) everywhere (fmod would give 1 % 0.1 = 0.0999...); an infinite divisor is null.
        { "Elapsed = 12 and (Elapsed - 11) % 0.1 = 0", ["e1"] },
        { "(Elapsed - 4.5) % 2 = -1.5", ["e4"] },
        { "Elapsed = 500 and Elapsed % (big * 1e300) = null", ["e3"] },
        { "Elapsed % -5 = 2", ["e1"] },
        { "(1e300 % 1e-300) - (1e300 % 1e-300) = null", All },
        { "(1e308 % 1e-300) * 0 = null", All },
        { "@EventType % 1e-320 * 0 > 1 or (1e308 % 0.5) * 0 > 1", [] },
        { "Elapsed / z = null", All },
        { "1 / z > 0 or 1 / z < 0", [] },
        { "-Elapsed > 0", ["e4"] },
        { "-z = 0", ["e4", "e7"] },
        { "z * -1 = 0", ["e4", "e7"] },
        { "inf + 1 > 1e308", ["e3"] },
        { "-inf < 0", ["e3"] },
        // big * 1e300 overflows to infinity (stored 1e400 is the largest double on some stores, as ingest writes it).
        { "big * 1e300 > 1e308 and -(big * 1e300) < -1e308", ["e3"] },
        { "big * 1e300 - big * 1e300 = null", All },
        { "big * 1e300 - big * 1e300 > 0 or big * 1e300 - big * 1e300 < 0 or big * 1e300 - big * 1e300 = 0", [] },
        { "big * 1e300 * 0 = null and big * 1e300 % 2 = null and big * 1e300 / (big * 1e300) = null", All },
        { "not big * 1e300 - big * 1e300 < 1", All },
        { "1 / (1 / (big * 1e300)) = null", All },
        { "big / 1e29 > 1.2", ["e3"] },
        { "nested.k.deep * 2 = 7", ["e2"] },
        { "arr.`0` + arr.`1` = 30", ["e1"] },
        { "@EventType * 2 = 6", ["e3"] },
        { "@EventType % 2 = 1", ["e1", "e3", "e4", "e5", "e7"] },

        // Two values: same type only (numbers, text by code point, booleans with = and !=).
        { "Elapsed < StatusCode", ["e1"] },
        { "StatusCode > Elapsed", ["e1"] },
        { "Elapsed = StatusCode", [] },
        { "Elapsed != StatusCode", All },
        { "s = s", ["e5", "e7"] },
        { "ok = ok", ["e1", "e3"] },
        { "ok != ok", ["e2", "e4", "e5", "e6", "e7"] },
        { "Elapsed > @EventType", ["e1", "e3"] },
        { "@Service = @Environment", ["e6"] },
        { "@Resource.host.name > @Resource.service.version", ["e1"] },
        { "s > @Message", ["e5", "e7"] },
        { "http.method = `http.method`", [] },
        { "Http.Request.Path < `a/b~c`", ["e1"] },

        // if: typed by its fixed branches (attributes are read as that type), else by where it's used.
        { "if @Level = 'Error' then 1 else 0 = 1", ["e2"] },
        { "(if Elapsed > 100 then 'slow' else 'fast') = 'fast'", ["e1", "e2", "e4", "e5", "e6", "e7"] },
        { "if has(Elapsed) then Elapsed else 0 = 0", ["e6", "e7"] },
        { "if ok = true then StatusCode else Elapsed > 100", ["e1", "e3"] },
        { "if @Service ci_contains 'api' then @Service else @Level = 'Fatal'", ["e5"] },
        { "if Elapsed > 0 then true else false = ok", ["e1"] },
        { "if Elapsed > 0 then Elapsed / 0 else 1 = null", ["e1", "e3"] },
        { "if big > 0 then big * 1e300 - big * 1e300 else 1 = 1", ["e1", "e2", "e4", "e5", "e6", "e7"] },
        { "(if z = 0 then 'zero' else s) = 'zero'", ["e4", "e7"] },

        // Lists at the length limit stay small enough for every store.
        { $"Elapsed in [{string.Join(", ", Enumerable.Range(-3, TqlParser.MaxListLength))}]", ["e1", "e4"] },
        { $"s not in [{string.Join(", ", Enumerable.Range(1, TqlParser.MaxListLength - 1).Select(i => $"'v{i}'"))}, '😀']", ["e1", "e2", "e3", "e4", "e6", "e7"] },
    };

    // Text search data set: messages.
    public const string Cache = "Cache warmed";
    public const string Discount = "Discount 50%_OFF applied";
    public const string Refused = "Connection REFUSED by db";
    public const string Timeout = "Timeout after 30s";
    public const string Quoted = "it's \"quoted\" text";
    public const string Notice = "custom level connection";
    public const string Off = "Discount 50 off";


    /// <summary>Text search, like, ci_contains, has() and built-ins: the matching messages, newest first.</summary>
    public static TheoryData<string, string[]> Text => new()
    {
        // Bare text: case-insensitive substring of the message only, no wildcards.
        { "'connection'", [Notice, Refused] },
        { "\"REFUSED\"", [Refused] },
        { "'socketexception'", [] },
        { "'50%'", [Discount] },
        { "'50%_off'", [Discount] },
        { "'%'", [Discount] },
        { "'_'", [Discount] },
        { "\"it's \"\"quoted\"\"\"", [Quoted] },
        { "'it''s \"quoted\"'", [Quoted] },
        { "'discount' and @Level = 'Debug'", [Discount] },
        { "'discount' and not '%'", [Off] },

        // ci_contains on built-ins and attributes.
        { "@Exception ci_contains 'SOCKETEXCEPTION'", [Refused] },
        { "@Service ci_contains 'ORDERS'", [Quoted, Refused, Cache] },
        { "Path ci_contains '\\LOGS\\A_B'", [Timeout] },
        { "Path ci_contains '_'", [Timeout] },
        { "Code ci_contains '%_o'", [Discount] },

        // like: case-sensitive, whole value, % is the only wildcard; _ and \ are literal.
        { "@Message like 'Discount 50%'", [Off, Discount] },
        { "@Message like 'discount%'", [] },
        { "@Message like 'Cache'", [] },
        { "@Message like 'Cache warmed'", [Cache] },
        { "Path like '/api/orders/%'", [Quoted, Cache] },
        { "Path like '/api/%'", [Quoted, Refused, Cache] },
        { @"Path like 'C:\logs\a_b.txt'", [Timeout] },
        { @"Path like 'C:\logs\a%'", [Off, Timeout] },
        { "Path like '%_%'", [Timeout] },
        { "Code like '50\\%%'", [] },
        { "Code like '50%\\_OFF'", [] },
        { "@MessageTemplate like 'Discount {%}%'", [Discount] },

        // has()
        { "has(@Level)", [Off, Notice, Quoted, Timeout, Refused, Discount, Cache] },
        { "has(@Exception)", [Refused] },
        { "has(Path)", [Off, Quoted, Timeout, Refused, Cache] },
        { "not has(@Service)", [Off, Notice, Timeout] },
        { "has(@SpanId) or has(Code)", [Refused, Discount] },

        // @Level orders by severity; a level outside the scale (Notice) never satisfies an ordering.
        { "@Level >= 'Warning'", [Quoted, Timeout, Refused] },
        { "@Level < 'information'", [Discount, Cache] },
        { "@Level > 'Verbose' and @Level <= 'Error'", [Off, Timeout, Refused, Discount] },
        { "not @Level >= 'Debug'", [Notice, Cache] },
        { "@Level = 'Notice'", [Notice] },

        // Remaining built-ins.
        { "@Service = 'orders-api'", [Quoted, Refused, Cache] },
        { "@Service != 'orders-api'", [Off, Notice, Timeout, Discount] },
        { "@Environment = 'prod'", [Timeout, Cache] },
        { "@Environment = null", [Off, Notice, Quoted, Refused] },
        { "@SpanId = 's-1' and @TraceId = 't-1'", [Refused] },
        { "@MessageTemplate = 'Discount {Code} applied'", [Discount] },
        { "@MessageTemplate = 'Timeout after 30s'", [Timeout] },

        // User text never escapes its parameter.
        { "'%'' OR 1=1 --'", [] },
        { "Path like '%''; DROP TABLE events; --'", [] },
    };

    /// <summary>Attribute types, nulls and built-ins: the matching messages, newest first, joined by |.</summary>
    public static TheoryData<string, string> Attributes => new()
    {
        { "Elapsed > 500", "hot slow|slow order" }, // numeric only: "900" (a string) is not > 500
        { "Elapsed >= 20 and Elapsed <= 501.5", "hot slow|fast order" },
        { "Elapsed = '900'", "string elapsed" },
        { "Elapsed = 900", "slow order" },
        { "Elapsed != 900", "quote's|null prop|no props|hot slow|string elapsed|fast order" },
        { "not (Elapsed > 500)", "quote's|null prop|no props|string elapsed|fast order" },
        { "Elapsed = null", "quote's|null prop|no props" },
        { "Elapsed != null", "hot slow|string elapsed|fast order|slow order" },
        { "Customer.Tier = 'gold'", "slow order" },
        { "Customer.Tier > 'a' and Customer.Tier < 'h'", "slow order" },
        { "Customer = 'gold'", "" },
        { "Retry = true", "slow order" },
        { "Retry != true", "quote's|null prop|no props|hot slow|string elapsed|fast order" },
        { "@Level = 'Error' or @Level = 'Warning'", "hot slow|slow order" },
        { "@level != 'Information'", "hot slow|slow order" },
        { "@Message = 'no props'", "no props" },
        { "@Exception != null", "hot slow" },
        { "@Exception = 'System.TimeoutException'", "hot slow" },
        { "@TraceId = 't-1'", "hot slow" },
        { "@TraceId != 't-1' and @Timestamp > '2026-12-03T10:00:05Z'", "quote's|null prop" },
        { "@Timestamp >= '2026-12-03T10:00:03Z' and @Timestamp < '2026-12-03T12:00:05+02:00'", "hot slow|string elapsed" },
        { "Name = 'O''Brien'", "quote's" },
        { "Name = 'x'' OR ''1''=''1'", "" },
        { "(Elapsed > 500 or Retry = false) and not @Level = 'Warning'", "fast order|slow order" },
        { "`http.method` = 'GET' and @Resource.host.name = 'h1'", "hot slow" },
        { "@Resource.host.name = null", "quote's|null prop|no props|string elapsed|fast order|slow order" },
    };

    // Three events, then four (embedded: a segment, then hot), with text that needs escaping in LIKE patterns.
    public static readonly Batch[] TextData =
    [
        """
        [
          { "timestamp": "2026-12-03T10:00:01Z", "level": "Verbose", "message": "Cache warmed",
            "Path": "/api/orders/1", "service": "orders-api", "environment": "prod" },
          { "timestamp": "2026-12-03T10:00:02Z", "level": "Debug", "messageTemplate": "Discount {Code} applied",
            "message": "Discount 50%_OFF applied", "Code": "50%_OFF", "service": "billing", "environment": "staging" },
          { "timestamp": "2026-12-03T10:00:03Z", "level": "Error", "message": "Connection REFUSED by db",
            "exception": "System.Net.Sockets.SocketException: refused", "Path": "/api/users",
            "service": "orders-api", "traceId": "t-1", "spanId": "s-1" }
        ]
        """,
        """
        [
          { "timestamp": "2026-12-03T10:00:04Z", "level": "Warning", "message": "Timeout after 30s",
            "Path": "C:\\logs\\a_b.txt", "environment": "prod" },
          { "timestamp": "2026-12-03T10:00:05Z", "level": "Fatal", "message": "it's \"quoted\" text",
            "Path": "/api/orders/2", "service": "orders-api" },
          { "timestamp": "2026-12-03T10:00:06Z", "level": "Notice", "message": "custom level connection" },
          { "timestamp": "2026-12-03T10:00:07Z", "level": "Information", "message": "Discount 50 off",
            "Path": "C:\\logs\\aXb.txt" }
        ]
        """,
    ];

    public static readonly Batch[] AttributeData =
    [
        """
        [
          { "timestamp": "2026-12-03T10:00:01Z", "level": "Error", "message": "slow order",
            "Elapsed": 900, "Customer": { "Tier": "gold" }, "Retry": true },
          { "timestamp": "2026-12-03T10:00:02Z", "level": "info", "message": "fast order",
            "Elapsed": 20, "Customer": { "Tier": "silver" }, "Retry": false },
          { "timestamp": "2026-12-03T10:00:03Z", "message": "string elapsed", "Elapsed": "900" }
        ]
        """,
        """
        [
          { "timestamp": "2026-12-03T10:00:04Z", "level": "warn", "message": "hot slow", "Elapsed": 501.5,
            "exception": "System.TimeoutException", "traceId": "t-1", "http.method": "GET", "resource": { "host.name": "h1" } },
          { "timestamp": "2026-12-03T10:00:05Z", "message": "no props" },
          { "timestamp": "2026-12-03T10:00:06Z", "message": "null prop", "Elapsed": null },
          { "timestamp": "2026-12-03T10:00:07Z", "message": "quote's", "Name": "O'Brien" }
        ]
        """,
    ];

    /// <summary><c>web/src/lib/property-filter.cases.json</c>, shared with the web tests.</summary>
    public static JsonElement PropertyFilters { get; } =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "property-filters.json"))).RootElement;

    /// <summary>The include clauses of the filterable <see cref="PropertyFilters"/> cases.</summary>
    public static TheoryData<string> PropertyFilterIncludes() => new(PropertyFilters.GetProperty("cases").EnumerateArray()
        .Where(c => c.GetProperty("include").ValueKind == JsonValueKind.String)
        .Select(c => c.GetProperty("include").GetString()!));

    /// <summary>Integers beyond 2^53, which doubles round, at the ends of the 64-bit range and around them.</summary>
    public static readonly LogEvent[] IntegerEvents =
    [
        .. new[]
        {
            """{"n":9007199254740993}""", """{"n":9007199254740992}""", """{"n":9223372036854775807}""", """{"n":9223372036854775808}""",
            """{"n":18446744073709551615}""", """{"n":-9223372036854775808}""", """{"n":-9007199254740993}""", """{"n":1.5}""",
            """{"n":"9007199254740993"}""", "{}", """{"n":1e300}""", """{"o":{"n":9007199254740993}}""",
            // Just outside the 64-bit range: compared as doubles everywhere.
            """{"n":-9223372036854775809}""", """{"n":18446744073709551616}""",
            // A double with the digits of an integer (stored as written, not through ingest, which writes it as one).
            """{"n":9007199254740992.0}""",
            // The same nested, and an object member whose name is an index.
            """{"o":{"n":9007199254740992.0}}""", """{"a":[9007199254740993,9007199254740992.0]}""", """{"o":{"0":9007199254740993}}""",
            // Deeper paths, and an index past what the JSON functions take (2^32), in an array and as a member name.
            """{"a":[[[[9007199254740992.0]]]]}""", """{"a":[{"0":[1,9007199254740992.0]}]}""", """{"b":[9007199254740993]}""",
            """{"b":{"4294967296":9007199254740993}}""",
            // A repeated member name (the first one counts) and an escaped one.
            """{"d":{"k":1,"k":9007199254740993,"x":9007199254740992.0}}""", """{"e":{"\u006b":9007199254740993}}""",
        }.Select((json, i) => Event($"40000000-0000-0000-0000-{i + 1:D12}", T0.AddSeconds(i), LogLevels.Information, "", (uint)i, json)),
    ];

    /// <summary>Over <see cref="IntegerEvents"/>: the labels (i1 = the first event, ...) of the matches.</summary>
    public static TheoryData<string, string[]> Integers => new()
    {
        // An integer literal (digits) of 2^53 or more in size compares exactly with a stored integer in the 64-bit range;
        // a stored number outside it, or not an integer (9007199254740992.0 too), compares as a double.
        { "n = 9007199254740993", ["i1", "i15"] },
        { "n = 9007199254740992", ["i2", "i15"] },
        { "9007199254740993 = n", ["i1", "i15"] },
        { "n = 9.007199254740993e15", ["i1", "i2", "i15"] },
        { "n = 9007199254740993.0", ["i1", "i2", "i15"] },
        { "o.n = 9007199254740993", ["i12", "i16"] },
        { "o.n = 9007199254740992", ["i16"] },
        { "a.`0` = 9007199254740993", ["i17"] },
        { "a.`0` = 9007199254740992", [] },
        { "a.`1` = 9007199254740993", ["i17"] },
        { "o.`0` = 9007199254740993", ["i18"] },
        { "o.`0` = 9007199254740992", [] },
        { "a.`0`.`0`.`0`.`0` = 9007199254740993", ["i19"] },
        { "a.`0`.`0`.`1` = 9007199254740993", ["i20"] },
        { "a.`0`.`0`.`1` = 9007199254740992", ["i20"] },
        { "a.`0`.`0`.`0` = 9007199254740993", [] },
        { "b.`0` = 9007199254740993", ["i21"] },
        { "b.`4294967296` = 9007199254740993", ["i22"] },
        { "d.k = 9007199254740993", [] },
        { "d.k = 1", ["i23"] },
        { "d.x = 9007199254740992", ["i23"] },
        { "d.x = 9007199254740993", ["i23"] },
        { "e.k = 9007199254740993", ["i24"] },
        { "n != 9007199254740993", ["i2", "i3", "i4", "i5", "i6", "i7", "i8", "i9", "i10", "i11", "i12", "i13", "i14", "i16", "i17", "i18", "i19", "i20", "i21", "i22", "i23", "i24"] },
        { "n > 9007199254740992", ["i1", "i3", "i4", "i5", "i11", "i14"] },
        { "n >= 9007199254740993", ["i1", "i3", "i4", "i5", "i11", "i14", "i15"] },
        { "n < 9007199254740993", ["i2", "i6", "i7", "i8", "i13"] },
        { "9007199254740993 > n", ["i2", "i6", "i7", "i8", "i13"] },
        { "n <= -9007199254740993", ["i6", "i7", "i13"] },
        { "n < -9007199254740992", ["i6", "i7", "i13"] },
        { "n = -9007199254740993", ["i7"] },
        { "n = -(9007199254740993)", ["i7"] },
        { "n = -(-9223372036854775809)", [] },
        { "n = 9223372036854775807", ["i3"] },
        { "n = 9223372036854775808", ["i4"] },
        { "n > 9223372036854775807", ["i4", "i5", "i11", "i14"] },
        { "n = 18446744073709551615", ["i5", "i14"] },
        { "n = -9223372036854775808", ["i6", "i13"] },
        { "n in [9007199254740993, 1.5]", ["i1", "i8", "i15"] },
        { "n in [9007199254740992, 9223372036854775808, 2]", ["i2", "i4", "i15"] },
        { "n not in [9007199254740993, 18446744073709551615]", ["i2", "i3", "i4", "i6", "i7", "i8", "i9", "i10", "i11", "i12", "i13", "i16", "i17", "i18", "i19", "i20", "i21", "i22", "i23", "i24"] },
        { "n = 9007199254740993 or n = 1.5", ["i1", "i8", "i15"] },
        { "n = '9007199254740993'", ["i9"] },

        // 2^64: exact against the largest unsigned 64-bit integer (a stored integer), equal as a double to 2^64 stored.
        { "n = 18446744073709551616", ["i14"] },

        // Other numbers compare as doubles: a smaller integer is exact anyway; a decimal point or exponent asks for a double.
        { "n > 1", ["i1", "i2", "i3", "i4", "i5", "i8", "i11", "i14", "i15"] },
        { "n > 9007199254740993.5", ["i3", "i4", "i5", "i11", "i14"] },
        { "n = 9.223372036854775808e18", ["i3", "i4"] },
    };

    /// <summary>
    /// Numbers that ClickHouse 25.8 read a double away, or as 0, when they were bound as Float64 parameters (#345): .NET
    /// writes a number below 1e-5 or from 1e15 with an exponent (9.8E-05), which 25.8's fast parser misread about a third
    /// of the time, and it read subnormal ones as 0. The second holds the double 25.8 read 0.000098 as.
    /// </summary>
    public static readonly LogEvent[] NumberEvents =
    [
        .. new[]
        {
            """{"n":0.000098,"t":"0.000098"}""", """{"n":0.00009800000000000001}""", """{"n":5.62954378e33}""", """{"n":5.74e-215}""",
            """{"n":2.8e91}""", """{"n":5e-324}""", """{"n":2.2250738585072014e-308}""", """{"n":1.7976931348623157e308}""",
            """{"n":1e15}""", """{"n":0}""", """{"n":1e-5}""", """{"n":0.0615}""",
        }.Select((json, i) => Event($"53450000-0000-0000-0000-{i + 1:D12}", T0.AddSeconds(i), LogLevels.Information, "", (uint)i, json)),
    ];

    /// <summary>Over <see cref="NumberEvents"/>: the labels (n1 = the first event, ...) of the matches.</summary>
    public static TheoryData<string, string[]> Numbers => new()
    {
        // 9.8E-05 as sent: 25.8 read it as the next double up (n2).
        { "n = 0.000098", ["n1"] },
        { "n = 9.8e-5", ["n1"] },
        { "n = -0.000098", [] },
        { "n = 0.00009800000000000001", ["n2"] },
        { "n - 0.000098 = 0", ["n1"] },
        { "to_number(t) = 0.000098", ["n1"] },

        // Ranges with the number at a boundary.
        { "n > 0.000098 and n < 0.0001", ["n2"] },
        { "n >= 0.000098 and n < 0.0001", ["n1", "n2"] },
        { "n >= 0.000098 and n <= 0.000098", ["n1"] },
        { "n < 0.000098 and n > 0.00009", [] },

        // Lists (each value bound on its own, or several of them packed into one array).
        { "n in [0.000098, 5.62954378e33, 5.74e-215]", ["n1", "n3", "n4"] },
        { "n not in [0.000098, 0]", ["n2", "n3", "n4", "n5", "n6", "n7", "n8", "n9", "n11", "n12"] },

        // Exponents both ways, large and small.
        { "n = 5.62954378e33", ["n3"] },
        { "n = 5.74e-215", ["n4"] },
        { "n = 2.8e91", ["n5"] },
        { "n = 1.7976931348623157e308", ["n8"] },
        { "n >= 1e308", ["n8"] },
        { "n = 1e15", ["n9"] },
        { "n = 1000000000000000", ["n9"] },
        { "n = 1e-5", ["n11"] },
        { "n = 0.00001", ["n11"] },
        { "n = 0.0615", ["n12"] },

        // Subnormal numbers (25.8 read them as 0) and the smallest normal one.
        { "n = 5e-324", ["n6"] },
        { "n = 4.9e-324", ["n6"] },
        { "n > 0 and n < 1e-320", ["n6"] },
        { "n = 2.2250738585072014e-308", ["n7"] },
        { "n > 2.225073858507201e-308 and n < 1e-300", ["n7"] },
    };

    /// <summary>
    /// Values of every JSON type side by side: comparisons that read a value as more than one type (two properties, mixed
    /// in lists, <c>length()</c>, exact integers), which ClickHouse reads once for all of them (#223).
    /// </summary>
    public static readonly LogEvent[] ComparisonEvents =
    [
        .. new[]
        {
            """{"a":1,"b":1,"s":"héllo","n":9007199254740993,"items":[1,"x"]}""",
            """{"a":1,"b":1.0,"s":"😀x","n":9007199254740992,"items":[9007199254740993,"1",true]}""",
            """{"a":"1","b":1,"s":[1,2,3],"n":"9007199254740993","items":[]}""",
            // A double with the digits of an integer (stored as written, not through ingest, which writes it as one).
            """{"a":"x","b":"x","s":[],"n":9007199254740993.0}""",
            """{"a":true,"b":true,"s":"","n":null,"items":[null]}""",
            """{"a":true,"b":"true","s":12345,"items":"x"}""",
            """{"a":null,"b":null,"s":null,"n":18446744073709551615,"items":[18446744073709551615,null]}""",
            """{"a":1,"s":{"k":"v"},"n":-9007199254740993}""",
            "{}",
            """{"a":[1,2],"b":[1,2],"s":["a"],"n":[9007199254740993]}""",
            """{"a":{"k":1},"b":{"k":1},"s":"ab"}""",
            """{"a":2,"b":1,"s":[[1],[2]]}""",
            """{"a":"b","b":"a"}""",
            """{"a":false,"b":true}""",
            """{"a":9007199254740993,"b":9007199254740992}""",
            """{"a":-0.0,"b":0}""",
            """{"a":"x","b":"X"}""",
            // A whole double ClickHouse re-serializes as digits it can't read back, beside the value (#218).
            """{"a":{"x":1e20,"y":"q"},"b":"q","s":[1e20,"z"]}""",
        }.Select((json, i) => Event($"51000000-0000-0000-0000-{i + 1:D12}", T0.AddSeconds(i), LogLevels.Information, "", (uint)i, json)),
    ];

    /// <summary>Over <see cref="ComparisonEvents"/>: the labels (p1 = the first event, ...) of the matches.</summary>
    public static TheoryData<string, string[]> Comparisons => new()
    {
        // Two properties: equal as text, as numbers (doubles: 1 = 1.0, -0 = 0, integers beyond 2^53 rounded) or as
        // booleans; null, arrays and objects never compare.
        { "a = b", ["p1", "p2", "p4", "p5", "p15", "p16"] },
        { "b = a", ["p1", "p2", "p4", "p5", "p15", "p16"] },
        { "a != b", ["p3", "p6", "p7", "p8", "p9", "p10", "p11", "p12", "p13", "p14", "p17", "p18"] },
        { "a > b", ["p12", "p13", "p17"] },
        { "b < a", ["p12", "p13", "p17"] },
        { "a >= b", ["p1", "p2", "p4", "p12", "p13", "p15", "p16", "p17"] },
        { "a.y = b", ["p18"] },
        { "items[?] = a", ["p1"] },
        { "items[?] = n", ["p2", "p7"] },
        { "items[*] = a", ["p3"] },

        // length(): text's code points, an array's elements; null for anything else.
        { "length(s) = 5", ["p1"] },
        { "length(s) = 2", ["p2", "p11", "p12", "p18"] },
        { "length(s) = 3", ["p3"] },
        { "length(s) = 1", ["p10"] },
        { "length(s) = 0", ["p4", "p5"] },
        { "length(s) > 1", ["p1", "p2", "p3", "p11", "p12", "p18"] },
        { "length(s) = null", ["p6", "p7", "p8", "p9", "p13", "p14", "p15", "p16", "p17"] },
        { "length(items[?]) = 1", ["p1", "p2"] },

        // In lists of every type.
        { "a in [1, 'x', true, null]", ["p1", "p2", "p4", "p5", "p6", "p7", "p8", "p9", "p17"] },
        { "a not in [1, 'x', true, null]", ["p3", "p10", "p11", "p12", "p13", "p14", "p15", "p16", "p18"] },
        { "a in ['1', false, 0]", ["p3", "p14", "p16"] },
        { "b in [1, 'x']", ["p1", "p2", "p3", "p4", "p12"] },
        { "items[?] in [1, 'x', null]", ["p1", "p5", "p7"] },
        { "items[?] in ['1', true]", ["p2"] },

        // Integers beyond 2^53: exact against a stored integer, as a double against anything else.
        { "n = 9007199254740993", ["p1", "p4"] },
        { "n != 9007199254740993", ["p2", "p3", "p5", "p6", "p7", "p8", "p9", "p10", "p11", "p12", "p13", "p14", "p15", "p16", "p17", "p18"] },
        { "n > 9007199254740992", ["p1", "p7"] },
        { "n = -9007199254740993", ["p8"] },
        { "n in [9007199254740993, '9007199254740993', null]", ["p1", "p3", "p4", "p5", "p6", "p9", "p11", "p12", "p13", "p14", "p15", "p16", "p17", "p18"] },
        { "n in [9007199254740992, 18446744073709551615]", ["p2", "p4", "p7"] },
        { "items[?] = 9007199254740993", ["p2"] },
        { "items[?] in [18446744073709551615, 'x']", ["p1", "p7"] },
        { "n[?] = 9007199254740993", ["p10"] },

        // The same comparisons as an if's condition (a CASE WHEN on the store), and length() in its branches.
        { "if a = b then 1 else 0 = 1", ["p1", "p2", "p4", "p5", "p15", "p16"] },
        { "if a = b then 0 else 1 = 1", ["p3", "p6", "p7", "p8", "p9", "p10", "p11", "p12", "p13", "p14", "p17", "p18"] },
        { "if length(s) > 1 then 1 else 0 = 1", ["p1", "p2", "p3", "p11", "p12", "p18"] },
        { "if a in [1, 'x', true, null] then 1 else 0 = 1", ["p1", "p2", "p4", "p5", "p6", "p7", "p8", "p9", "p17"] },
        { "if n = 9007199254740993 then 1 else 0 = 1", ["p1", "p4"] },
        { "if a = b then length(s) else -1 = 2", ["p2"] },
        { "if length(s) > 1 then a else b = 1", ["p1", "p2"] },
        { "if a = b then 1 else 0 = if length(s) > 1 then 1 else 0", ["p1", "p2", "p6", "p7", "p8", "p9", "p10", "p13", "p14", "p17"] },
    };

    /// <summary>Letters with upper and lower case only since Unicode 16, which stores may or may not lower-case (#186).</summary>
    public static readonly LogEvent[] CasedEvents =
    [
        Event("30000000-0000-0000-0000-000000000001", T0, LogLevels.Information, "Garay \U00010D50", 1, "{}"),
        Event("30000000-0000-0000-0000-000000000002", T0.AddSeconds(1), LogLevels.Information, "Garay \U00010D70", 2, "{}"),
        Event("30000000-0000-0000-0000-000000000003", T0.AddSeconds(2), LogLevels.Information, "Beria Erfe \U00016EA0", 3, "{}"),
        Event("30000000-0000-0000-0000-000000000004", T0.AddSeconds(3), LogLevels.Information, "Latin Ꟍ", 4, "{}"),
        Event("30000000-0000-0000-0000-000000000005", T0.AddSeconds(4), LogLevels.Information, "PLAIN İ Σ", 5, "{}"),
    ];

    /// <summary><c>ci_contains</c> filters over <see cref="CasedEvents"/>: the store and live tail must agree.</summary>
    public static TheoryData<string> CasedFilters => new()
    {
        "@Message ci_contains '\U00010D70'",
        "@Message ci_contains '\U00010D50'",
        "@Message ci_contains '\U00016EBB'",
        "@Message ci_contains '\U00016EA0'",
        "@Message ci_contains 'ꟍ'",
        "@Message ci_contains 'Ꟍ'",
        "@Message ci_contains 'plain i σ'",
        "@Message ci_contains 'garay'",
    };

    /// <summary>Messages and attributes for word search (<c>search</c>): words split at punctuation, symbols and spaces.</summary>
    public static readonly LogEvent[] SearchEvents =
    [
        Event("40000000-0000-0000-0000-000000000001", T0, LogLevels.Information, "Card declined for order 42", 1,
            """{"Path":"/api/orders/42","note":"Payment-Service timeout","n":42,"tags":["card declined","x"]}""",
            resource: new() { ["host.name"] = "web-1" }),
        Event("40000000-0000-0000-0000-000000000002", T0.AddSeconds(1), LogLevels.Error, "card-declined!", 2, """{"note":7}""",
            exception: "System.Net.Sockets.SocketException: refused"),
        Event("40000000-0000-0000-0000-000000000003", T0.AddSeconds(2), LogLevels.Warning, "The payment service timed out", 3, "{}"),
        Event("40000000-0000-0000-0000-000000000004", T0.AddSeconds(3), LogLevels.Information, "Retrying payment (attempt 2)", 4, "{}"),
        Event("40000000-0000-0000-0000-000000000005", T0.AddSeconds(4), LogLevels.Information, "Timeout waiting for user_id=7", 5, "{}"),
        Event("40000000-0000-0000-0000-000000000006", T0.AddSeconds(5), LogLevels.Information, "carddeclined", 6, "{}"),
        Event("40000000-0000-0000-0000-000000000007", T0.AddSeconds(6), LogLevels.Information, "Café résumé ÉTÉ İstanbul", 7, "{}"),
        Event("40000000-0000-0000-0000-000000000008", T0.AddSeconds(7), LogLevels.Information, "declined card card", 8, "{}"),
        Event("40000000-0000-0000-0000-000000000009", T0.AddSeconds(8), LogLevels.Debug, "", 9, "{}"),
        Event("40000000-0000-0000-0000-00000000000a", T0.AddSeconds(9), LogLevels.Information, "ΟΔΟΣ Straße KELVIN K", 10, "{}"),
        Event("40000000-0000-0000-0000-00000000000b", T0.AddSeconds(10), LogLevels.Information, "Ünïcödé\tword—dash 😀emoji 日本語", 11, "{}"),
        Event("40000000-0000-0000-0000-00000000000c", T0.AddSeconds(11), LogLevels.Information, "résumé done", 12, "{}"),
    ];

    private static readonly string[] AllWords = ["w1", "w2", "w3", "w4", "w5", "w6", "w7", "w8", "w9", "w10", "w11", "w12"];

    /// <summary>
    /// Word search over <see cref="SearchEvents"/>: the labels (w1 = the first event, ...) of the matches. Every store and
    /// live tail split words and lower-case them alike.
    /// </summary>
    public static TheoryData<string, string[]> Search => new()
    {
        // Words: whole words, any case; punctuation splits words, so a term with it is a phrase.
        { "@Message search 'card'", ["w1", "w2", "w8"] },
        { "@Message search 'card declined'", ["w1", "w2", "w8"] },
        { "@Message search 'DECLINED card'", ["w1", "w2", "w8"] },
        { "@Message search '42 card'", ["w1"] },
        { "@Message search 'decline'", [] },
        { "@Message search 'user_id'", ["w5"] },
        { "@Message search 'user'", [] },
        { "@Message search '7'", ["w5"] },
        { "@Message search 'attempt 2'", ["w4"] },

        // Phrases: words one after another.
        { "@Message search '\"card declined\"'", ["w1", "w2"] },
        { "@Message search 'card-declined'", ["w1", "w2"] },
        { "@Message search 'card.declined'", ["w1", "w2"] },
        { "@Message search '\"declined card card\"'", ["w8"] },
        { "@Message search '\"card card\" declined'", ["w8"] },
        { "@Message search '\"payment timed\"'", [] },

        // Prefixes.
        { "@Message search 'retr*'", ["w4"] },
        { "@Message search '\"card decl*\"'", ["w1", "w2"] },
        { "@Message search 'card*'", ["w1", "w2", "w6", "w8"] },

        // Fuzzy words: edits in characters (é is one).
        { "@Message search 'timout~'", ["w5"] },
        { "@Message search 'paymant~1'", ["w3", "w4"] },
        { "@Message search 'paymnt~1 servce~1'", ["w3"] },
        { "@Message search 'cafe~1'", ["w7"] },
        { "@Message search 'ete~1'", [] },
        { "@Message search 'carddeclined~2 card'", [] },
        { "@Message search 'carddeclines~1'", ["w6"] },
        { "@Message search 'ab~0'", [] },

        // Lower-casing as ci_contains: İ → i, Kelvin sign → k, final Σ stays σ, ß stays ß.
        { "@Message search 'istanbul'", ["w7"] },
        { "@Message search 'été café'", ["w7"] },
        { "@Message search 'ete'", [] },
        { "@Message search 'οδοσ'", ["w10"] },
        { "@Message search 'οδος'", [] },
        { "@Message search 'kelvin k'", ["w10"] },
        { "@Message search 'STRASSE'", [] },
        { "@Message search 'straße'", ["w10"] },

        // Unicode: letters, marks and digits are words; dashes, emoji and tabs separate them.
        { "@Message search 'ünïcödé word'", ["w11"] },
        { "@Message search 'dash'", ["w11"] },
        { "@Message search 'emoji'", ["w11"] },
        { "@Message search '日本語'", ["w11"] },
        { "@Message search 'résumé'", ["w12"] },
        { "@Message search 'resume'", [] },

        // not, and, or; missing and non-text values never match.
        { "not @Message search 'card'", ["w3", "w4", "w5", "w6", "w7", "w9", "w10", "w11", "w12"] },
        { "@Message search 'card' and not @Message search '\"card declined\"'", ["w8"] },
        { "@Message search 'card' or @Message search 'retr*'", ["w1", "w2", "w4", "w8"] },
        { "@Message search 'x' or not @Message search 'x'", AllWords },

        // Other properties.
        { "@Exception search 'socketexception refused'", ["w2"] },
        { "note search 'payment service'", ["w1"] },
        { "note search '\"service timeout\" pay*'", ["w1"] },
        { "note search '7'", [] },
        { "n search '42'", [] },
        { "Path search 'orders 42'", ["w1"] },
        { "missing search 'x'", [] },
        { "not missing search 'x'", AllWords },
        { "tags[?] search 'declined'", ["w1"] },
        { "tags[*] search 'declined'", [] },
        { "@Resource.host.name search 'web 1'", ["w1"] },
        { "@Service search 'x'", [] },
    };

    public static readonly LogEvent[] RegexEvents =
    [
        Event("20000000-0000-0000-0000-000000000001", T0, LogLevels.Information, "GET /api/v2/orders/42 200", 1,
            """{"Path":"/api/v2/orders/42","Code":"ERR-1042","n":42}""", resource: new() { ["host"] = "web-12" }),
        Event("20000000-0000-0000-0000-000000000002", T0.AddSeconds(1), LogLevels.Error, "line one\nline two", 2, "{}",
            exception: "System.TimeoutException: boom\n   at Foo.Bar()", service: "api"),
        Event("20000000-0000-0000-0000-000000000003", T0.AddSeconds(2), LogLevels.Warning, "Straße KELVIN K ſ ΟΔΟΣ", 3, "{}"),
        Event("20000000-0000-0000-0000-000000000004", T0.AddSeconds(3), LogLevels.Information, "emoji 😀 x", 4, """{"s":"😀"}"""),
        Event("20000000-0000-0000-0000-000000000005", T0.AddSeconds(4), LogLevels.Information, "ends with newline\n", 5, "{}"),
        Event("20000000-0000-0000-0000-000000000006", T0.AddSeconds(5), LogLevels.Debug, @"a.b*c (paren) [x] {y} back\slash $5 ^caret|pipe", 6, "{}"),
        Event("20000000-0000-0000-0000-000000000007", T0.AddSeconds(6), LogLevels.Information, "٣ arabic digit é word", 7, """{"Code":1042}"""),
        Event("20000000-0000-0000-0000-000000000008", T0.AddSeconds(7), LogLevels.Information, "", 8, "{}"),
    ];

    /// <summary>
    /// <c>matches</c> over <see cref="RegexEvents"/>: the labels (r1 = the first event, ...) of the matches. RE2 semantics
    /// on every backend and in live tail: <c>.</c>, <c>^</c> and <c>$</c> around <c>\n</c>, flags, case folding, code points.
    /// </summary>
    public static TheoryData<string, string[]> Regex => new()
    {
        // Unanchored search; missing or non-string values never match.
        { @"@Message matches '^GET /api/v\d+/'", ["r1"] },
        { @"Path matches 'orders/\d+$'", ["r1"] },
        { @"Code matches '^ERR-\d{4}$'", ["r1"] },
        { "not Code matches 'ERR'", ["r2", "r3", "r4", "r5", "r6", "r7", "r8"] },
        { "n matches '42'", [] },
        { "@Service matches 'x'", [] },
        { @"@Resource.host matches '^web-\d+$'", ["r1"] },
        { "@Message matches ''", ["r1", "r2", "r3", "r4", "r5", "r6", "r7", "r8"] },
        { "@Message matches '^$'", ["r8"] },
        { "@Message matches '(?i)GET|EMOJI'", ["r1", "r4"] },
        { "@Message matches '^(?:[a-z]+ ){2}'", ["r5"] },

        // Line breaks: . skips \n unless (?s); ^/$ are the value's ends unless (?m); $ isn't before a final \n.
        { "@Message matches 'one.line'", [] },
        { "@Message matches '(?s)one.line'", ["r2"] },
        { @"@Message matches 'one\nline'", ["r2"] },
        { "@Message matches 'one[^x]line'", ["r2"] },
        { @"@Message matches 'one\sline'", ["r2"] },
        { "@Message matches '^line two$'", [] },
        { "@Message matches '(?m)^line two$'", ["r2"] },
        { "@Message matches 'newline$'", [] },
        { @"@Message matches 'newline\n$'", ["r5"] },
        { "@Message matches '(?m)newline$'", ["r5"] },
        { @"@Message matches '\p{L}\n$'", ["r5"] },
        { @"@Message matches '[^\p{L}]$'", ["r1", "r5"] },
        { "@Exception matches 'Timeout.*Foo'", [] },
        { "@Exception matches '(?s)Timeout.*Foo'", ["r2"] },

        // Case folding (simple Unicode folding): Kelvin sign, long s, sigmas, ẞ; never ß to ss.
        { "@Message matches 'kelvin'", [] },
        { "@Message matches '(?i)kelvin k s'", ["r3"] },
        { @"@Message matches '\x{212A}'", ["r3"] },
        { "@Message matches '(?i)οδοσ'", ["r3"] },
        { "@Message matches '(?i)STRAẞE'", ["r3"] },
        { "@Message matches '(?i)strasse'", [] },

        // Code points, not UTF-16 units; ASCII \d \w \s, Unicode \p{...}.
        { "s matches '^.$'", ["r4"] },
        { "s matches '^..$'", [] },
        { "@Message matches '[😀]'", ["r4"] },
        { @"@Message matches '[\x{1F600}-\x{1F64F}] x$'", ["r4"] },
        { "@Message matches '^(?:GET|emoji) 😀? ?[/x]'", ["r1", "r4"] },
        { "@Message matches '^GET ü{0,2}/api'", ["r1"] },
        { @"@Message matches '\d'", ["r1", "r6"] },
        { @"@Message matches '\p{Nd}'", ["r1", "r6", "r7"] },
        { @"@Message matches '\bword\b'", ["r7"] },
        { @"@Message matches '^\p{L}+ \p{Lu}+'", ["r3"] },

        // Escaped metacharacters.
        { @"@Message matches 'a\.b\*c \(paren\) \[x\] \{y\} back\\slash \$5 \^caret\|pipe'", ["r6"] },
        { @"@Message matches 'a.b\*c'", ["r6"] },
        { @"@Message matches '[]a]\.b'", ["r6"] },
        { "@Message matches '[^]a]a'", ["r1", "r3", "r6", "r7"] },
        { "@Message matches '[^])]paren'", ["r6"] },
        { @"@Message matches '\x47ET'", ["r1"] },
        { @"@Message matches '\pL\.b'", ["r6"] },
        { @"@Message matches '\PN😀'", ["r4"] },

        // Empty groups and anchors in odd places (store regex optimizers misread these unless guarded).
        { "@Message matches '(?:)GET'", ["r1"] },
        { "@Message matches 'GET(?:)'", ["r1"] },
        { "@Message matches 'a^'", [] },
        { "@Message matches 'x$a'", [] },
        { @"@Message matches 'a\zb'", [] },
        { @"@Message matches '\A(?:\A)'", ["r1", "r2", "r3", "r4", "r5", "r6", "r7", "r8"] },
        { @"@Message matches '$\z'", ["r1", "r2", "r3", "r4", "r5", "r6", "r7", "r8"] },
        { "@Message matches '(?m)$^'", ["r5", "r8"] },
    };

    /// <summary>
    /// Text with code points outside the BMP, JSON values of every type, and times on several days (2026-01-01 is a Thursday;
    /// 2025-12-31, a Wednesday, half a second before midnight).
    /// </summary>
    public static readonly LogEvent[] FunctionEvents =
    [
        Event("50000000-0000-0000-0000-000000000001", T0, LogLevels.Information, "GET /api/users", 1,
            """{"path":"/api/users","n":5,"s":"straße"}"""),
        Event("50000000-0000-0000-0000-000000000002", T0.AddHours(5), LogLevels.Information, "Héllo 😀 wörld", 2,
            """{"path":"/API/Users","arr":[1,2],"o":{"k":"v"}}"""),
        Event("50000000-0000-0000-0000-000000000003", T0.AddDays(2).AddHours(-8), LogLevels.Information, "😀😀abc", 3,
            """{"path":"/health","nul":null,"b":true,"big":18446744073709551616}"""),
        Event("50000000-0000-0000-0000-000000000004", T0.AddDays(3), LogLevels.Information, "", 4,
            """{"path":"","num":"12"}"""),
        Event("50000000-0000-0000-0000-000000000005", T0.AddDays(-1), LogLevels.Information, "abc abc", 5,
            """{"path":5}"""),
        Event("50000000-0000-0000-0000-000000000006", new DateTimeOffset(2025, 12, 31, 23, 59, 59, 500, TimeSpan.Zero), LogLevels.Information, "old", 6,
            "{}"),
    ];

    /// <summary>Over <see cref="FunctionEvents"/>: the labels (f1 = the first event, ...) of the matches.</summary>
    public static TheoryData<string, string[]> Functions => new()
    {
        // starts_with / ends_with: code points exactly; false for a value that isn't text.
        { "starts_with(path, '/api')", ["f1"] },
        { "starts_with(lower(path), '/api')", ["f1", "f2"] },
        { "ends_with(@Message, 'abc')", ["f3", "f5"] },
        { "starts_with(path, '')", ["f1", "f2", "f3", "f4"] },
        { "ends_with(@Message, '')", ["f1", "f2", "f3", "f4", "f5", "f6"] },
        { "starts_with(@Message, '😀')", ["f3"] },
        { "not starts_with(path, '/')", ["f4", "f5", "f6"] },
        { "starts_with('/api/users/1', path)", ["f1", "f4"] },

        // lower / upper (letters every store cases alike).
        { "lower(path) = '/api/users'", ["f1", "f2"] },
        { "upper(path) = '/API/USERS'", ["f1", "f2"] },
        { "upper(@Message) = 'HÉLLO 😀 WÖRLD'", ["f2"] },
        { "lower(n) = '5'", [] },

        // length, substring, index_of: in code points (😀 is one).
        { "length(@Message) = 13", ["f2"] },
        { "length(@Message) = 5", ["f3"] },
        { "length(path) = 0", ["f4"] },
        { "length(@Message) > 100", [] },
        { "length(lower(@Message)) = length(@Message)", ["f1", "f2", "f3", "f4", "f5", "f6"] },
        { "substring(@Message, 0, 3) = 'GET'", ["f1"] },
        { "substring(@Message, 6, 1) = '😀'", ["f2"] },
        { "substring(@Message, 2) = 'abc'", ["f3"] },
        { "substring(@Message, 100) = ''", ["f1", "f2", "f3", "f4", "f5", "f6"] },
        { "substring(path, 1, 0) = ''", ["f1", "f2", "f3", "f4"] },
        { "index_of(@Message, 'abc') = 2", ["f3"] },
        { "index_of(@Message, 'abc') = 0", ["f5"] },
        { "index_of(@Message, 'w') = 8", ["f2"] },
        { "index_of(@Message, 'zzz') = -1", ["f1", "f2", "f3", "f4", "f5", "f6"] },
        { "index_of(@Message, '') = 0", ["f1", "f2", "f3", "f4", "f5", "f6"] },
        { "index_of(path, 'api') = 1", ["f1"] },
        { "index_of(path, 'api') = null", ["f5", "f6"] },
        { "index_of(@Message, 'abc') * 2 = 4", ["f3"] },
        { "-index_of(@Message, 'abc') = -2", ["f3"] },
        { "10 - index_of(@Message, 'abc') = 8", ["f3"] },
        { "index_of(@Message, 'abc') / 2 = 1", ["f3"] },
        { "length(@Message) * 2 - 1 = 9", ["f3"] },

        // Parts of @Timestamp, in UTC.
        { "hour_of_day(@Timestamp) = 10", ["f1", "f4", "f5"] },
        { "hour_of_day(@Timestamp) = 2", ["f3"] },
        { "hour_of_day(@Timestamp) >= 12", ["f2", "f6"] },
        { "hour_of_day(@Timestamp) = 23", ["f6"] },
        { "day_of_week(@Timestamp) = 4", ["f1", "f2"] },
        { "day_of_week(@Timestamp) = 6", ["f3"] },
        { "day_of_week(@Timestamp) = 0", ["f4"] },
        { "day_of_week(@Timestamp) = 3", ["f5", "f6"] },

        // typeof: the JSON type; null when missing.
        { "typeof(path) = 'string'", ["f1", "f2", "f3", "f4"] },
        { "typeof(path) = 'number'", ["f5"] },
        { "typeof(n) = 'number'", ["f1"] },
        { "typeof(big) = 'number'", ["f3"] },
        { "typeof(num) = 'string'", ["f4"] },
        { "typeof(arr) = 'array'", ["f2"] },
        { "typeof(o) = 'object'", ["f2"] },
        { "typeof(nul) = 'null'", ["f3"] },
        { "typeof(b) = 'boolean'", ["f3"] },
        { "typeof(o.k) = 'string'", ["f2"] },
        { "typeof(arr.`0`) = 'number'", ["f2"] },
        { "typeof(missing) = null", ["f1", "f2", "f3", "f4", "f5", "f6"] },
        { "typeof(nul) != null", ["f3"] },

        // now(): the events are in the past (the search's own time is tested in Now_is_the_time_the_search_gives).
        { "@Timestamp > now() - 36525d", ["f1", "f2", "f3", "f4", "f5", "f6"] },
        { "@Timestamp < now() + 1d", ["f1", "f2", "f3", "f4", "f5", "f6"] },
        { "@Timestamp > now()", [] },
        { "now() - 1h < @Timestamp", [] },

        // Bounds outside the times an event can have (1970 to 2149-06-06), which ClickHouse partitions can't hold.
        { "@Timestamp > '1950-01-01T00:00:00Z'", ["f1", "f2", "f3", "f4", "f5", "f6"] },
        { "@Timestamp < '2200-01-01T00:00:00Z' and @Timestamp >= '1969-12-31T00:00:00Z'", ["f1", "f2", "f3", "f4", "f5", "f6"] },
        { "@Timestamp < '1960-01-01T00:00:00Z'", [] },
        { "@Timestamp > '2149-06-07T00:00:00Z'", [] },

        // In if and with other operators.
        { "if starts_with(path, '/api') then 'api' else 'other' = 'api'", ["f1"] },
        { "length(path) + index_of(path, '/') = 10", ["f1", "f2"] },
    };

    /// <summary>Arrays of every kind of value, nested, empty, and values that aren't arrays where others have one.</summary>
    public static readonly LogEvent[] ArrayEvents =
    [
        Event("a0000000-0000-0000-0000-000000000001", T0, LogLevels.Information, "a1", 1,
            """{"Tags":["alpha","beta"],"Items":[{"Sku":"A1","Qty":2},{"Sku":"B2","Qty":0.5}],"Orders":[{"Items":[{"Sku":"X","Qty":1}]},{"Items":[]}]}"""),
        Event("a0000000-0000-0000-0000-000000000002", T0.AddSeconds(1), LogLevels.Information, "a2", 2,
            """{"Tags":["beta"],"Items":[{"Sku":"C3","Qty":0},{"Sku":"D4","Qty":"3"}],"Matrix":[[1,2],[3]]}"""),
        Event("a0000000-0000-0000-0000-000000000003", T0.AddSeconds(2), LogLevels.Information, "a3", 3,
            """{"Tags":[],"Items":[],"Orders":[{"Items":[{"Sku":"Y","Qty":5},{"Sku":"Z","Qty":6}]}]}"""),
        Event("a0000000-0000-0000-0000-000000000004", T0.AddSeconds(3), LogLevels.Information, "a4", 4,
            """{"Tags":"beta","Items":{"0":{"Sku":"obj"}},"Mixed":[1,"1",true,null,{"a":1},[1],1.5,9007199254740993,1.0]}"""),
        Event("a0000000-0000-0000-0000-000000000005", T0.AddSeconds(4), LogLevels.Information, "a5", 5,
            """{"Tags":["Beta","gamma",null],"Items":[{"Sku":"E5","Qty":1,"Tags":["x"]}],"n":[1e400,"😀x"]}"""),
        Event("a0000000-0000-0000-0000-000000000006", T0.AddSeconds(5), LogLevels.Information, "a6", 6, "{}"),
        Event("a0000000-0000-0000-0000-000000000007", T0.AddSeconds(6), LogLevels.Information, "a7", 7,
            """{"Tags":[["beta"]],"Items":[null,{"Qty":1}],"Matrix":[]}"""),
        Event("a0000000-0000-0000-0000-000000000008", T0.AddSeconds(7), LogLevels.Information, "a8", 8,
            """{"Big":[1e20,"x",{"a":1e20,"b":"y"},[-1e19,"z"]],"Obj":{"a":1e20,"b":"x","c":[1e20,"w"],"7":"seven","i":18446744073709551615,"ts":1733425000000000000},"Ns":[1733425000000000000,-1733425000000000000,"n"],"Mix":[1e20,18446744073709551615],"Str":[1e20,"a,12345678901234567890123,b"],"Neg":[-9223372036854775808,-1e19],"Esc":[1e20,"q\"12345678901234567890123,"],"Tri":[1e20,2e20,3e20,"t"],"Ids":{"1234567890123456789":{"id":"9876543210987654321","q":"a\"b\\c:12345678901234567890","n":1e20},"Plain":{"1234567890123456789":"x\\\"y","id":"1234567890123456789012","n":1733425000000000000,"q":"\\:12345678901234567890\"","e":["\"1234567890123456789\"",1234567890123456789]}}}"""),
    ];

    /// <summary>Over <see cref="ArrayEvents"/>: the labels (a1 = the first event, ...) of the matches.</summary>
    public static TheoryData<string, string[]> Arrays => new()
    {
        // [?]: any element; false when the value isn't an array, so not ... also matches those.
        { "Tags[?] = 'beta'", ["a1", "a2"] },
        { "not Tags[?] = 'beta'", ["a3", "a4", "a5", "a6", "a7", "a8"] },
        { "Tags[?] != 'beta'", ["a1", "a5", "a7"] },
        { "Tags[?] ci_contains 'BET'", ["a1", "a2", "a5"] },
        { "Tags[?] like 'g%'", ["a5"] },
        { "Tags[?] matches '^a'", ["a1"] },
        { "Tags[?] in ['alpha', 'gamma']", ["a1", "a5"] },
        { "Tags[?] not in ['beta']", ["a1", "a5", "a7"] },
        { "Tags[?] = null", ["a5"] },
        { "has(Tags[?])", ["a1", "a2", "a5", "a7"] },
        { "starts_with(Tags[?], 'gam')", ["a5"] },
        { "ends_with('xbeta', Tags[?])", ["a1", "a2"] },
        { "length(Tags[?]) = 5", ["a1", "a5"] },
        { "typeof(Tags[?]) = 'array'", ["a7"] },
        { "Tags[?][0] = 'beta'", ["a7"] },
        { "Items[?].Qty > 1", ["a1"] },
        { "Items[?].Qty * 2 = 1", ["a1"] },
        { "Items[?].Qty = Items[0].Qty", ["a1", "a2", "a5"] },
        { "Items[?].Sku = 'obj'", [] },

        // [*]: every element; true for an empty array.
        { "Tags[*] = 'beta'", ["a2", "a3"] },
        { "Tags[*] != 'beta'", ["a3", "a5", "a7"] },
        { "Items[*].Qty > 0", ["a1", "a3", "a5"] },
        { "Items[*].Qty >= 0", ["a1", "a3", "a5"] },
        { "not Items[*].Qty > 0", ["a2", "a4", "a6", "a7", "a8"] },
        { "has(Items[*])", ["a1", "a2", "a3", "a5"] },
        { "Tags[*] = 'beta' and length(Tags) > 0", ["a2"] },

        // Elements of elements.
        { "Items[?].Tags[?] = 'x'", ["a5"] },
        { "Orders[?].Items[?].Sku = 'Y'", ["a3"] },
        { "Orders[?].Items[*].Qty > 0", ["a1", "a3"] },
        { "Orders[*].Items[?].Qty > 0", ["a3"] },
        { "Matrix[?][?] = 3", ["a2"] },
        { "Matrix[*][*] > 0", ["a2", "a7"] },
        { "Matrix[*][?] = 1", ["a7"] },
        { "Matrix[*][?] > 1", ["a2", "a7"] },

        // Elements of every type: each compares as its own type.
        { "Mixed[?] = 1", ["a4"] },
        { "Mixed[?] = '1'", ["a4"] },
        { "Mixed[?] = true", ["a4"] },
        { "Mixed[?] = 1.5", ["a4"] },
        { "Mixed[?] = 9007199254740993", ["a4"] },
        { "Mixed[?] = 9007199254740994", [] },
        { "Mixed[?] in [9007199254740993, 'x']", ["a4"] },
        { "Mixed[?].a = 1", ["a4"] },
        { "Mixed[?][0] = 1", ["a4"] },
        { "typeof(Mixed[?]) = 'null'", ["a4"] },
        { "typeof(Mixed[?]) = 'object'", ["a4"] },
        { "Mixed[*] != 'x'", ["a4"] },
        { "n[?] > 1e300", ["a5"] },
        { "n[?] = '😀x'", ["a5"] },

        // An index: an element by its position from 0 (or, of an object, the key with that name, like `0`).
        { "Tags[0] = 'alpha'", ["a1"] },
        { "Tags[1] = 'beta'", ["a1"] },
        { "Items[0].Sku = 'A1'", ["a1"] },
        { "Items[1].Qty = 0.5", ["a1"] },
        { "Items[0].Sku = 'obj'", ["a4"] },
        { "Orders[0].Items[1].Sku = 'Z'", ["a3"] },
        { "Matrix[0][1] = 2", ["a2"] },
        { "Tags[5] = null and Tags[0] = 'alpha'", ["a1"] },

        // length(): an array's elements; text's code points.
        { "length(Tags) = 2", ["a1"] },
        { "length(Tags) = 0", ["a3"] },
        { "length(Tags) = 4", ["a4"] },
        { "length(Items) = 1", ["a5"] },
        { "length(Items) = null", ["a4", "a6", "a8"] },
        { "length(Orders[0].Items) = 2", ["a3"] },
        { "length(Orders[?].Items) = 0", ["a1"] },
        { "length(n[1]) = 2", ["a5"] },

        // In if and with and/or.
        { "if Tags[?] = 'beta' then 1 else 0 = 1", ["a1", "a2"] },
        { "Items[?].Qty = 0.5 or Tags[?] = 'gamma'", ["a1", "a5"] },

        // Whole doubles of 2^64 to 1e21 in size (and of -2^63 to -1e21) beside what a path goes to (#218).
        { "Big[1] = 'x'", ["a8"] },
        { "Big[?] = 'x'", ["a8"] },
        { "Big[2].b = 'y'", ["a8"] },
        { "Big[?].b = 'y'", ["a8"] },
        { "Big[3][?] = 'z'", ["a8"] },
        { "Big[?][?] = 'z'", ["a8"] },
        { "Big[?] = 1e20", ["a8"] },
        { "Big[*] != null", ["a8"] },
        { "length(Big) = 4", ["a8"] },
        { "length(Big[3]) = 2", ["a8"] },
        { "typeof(Big[2]) = 'object'", ["a8"] },
        { "Obj.a = 1e20", ["a8"] },
        { "Obj.b = 'x'", ["a8"] },
        { "Obj.c[?] = 'w'", ["a8"] },
        { "Mix[1] = 18446744073709551615", ["a8"] },
        { "Mix[1] = 18446744073709551614", [] },
        { "Str[1] = 'a,12345678901234567890123,b'", ["a8"] },
        { "Neg[0] = -9223372036854775808", ["a8"] },
        { "Neg[1] = -1e19", ["a8"] },
        { "Esc[1] = 'q\"12345678901234567890123,'", ["a8"] },
        { "Tri[3] = 't'", ["a8"] },
        { "Obj.`7` = 'seven'", ["a8"] },
        { "Obj.i = 18446744073709551615", ["a8"] },
        { "Obj.i = 18446744073709551614", [] },
        { "Obj.ts = 1733425000000000000", ["a8"] },
        { "has(Obj)", ["a8"] },
        { "Obj = null", ["a1", "a2", "a3", "a4", "a5", "a6", "a7"] },
        { "typeof(Obj) = 'object'", ["a8"] },

        // In-range 19-digit numbers (nanosecond timestamps) beside the value.
        { "Ns[2] = 'n'", ["a8"] },
        { "Ns[?] = 1733425000000000000", ["a8"] },
        { "Ns[1] = -1733425000000000000", ["a8"] },

        // Whole numbers of 2^64 to 1e21 in size, nested and read in each way: never as text (ClickHouse 26.x reads the digits
        // it writes them as as a string, #327).
        { "Big[0] = 1e20", ["a8"] },
        { "Big[2].a = 1e20", ["a8"] },
        { "Big[3][0] = -1e19", ["a8"] },
        { "Obj.c[0] = 1e20", ["a8"] },
        { "Tri[?] = 2e20", ["a8"] },
        { "Tri[*] != 0", ["a8"] },
        { "typeof(Obj.a) = 'number'", ["a8"] },
        { "typeof(Big[0]) = 'number'", ["a8"] },
        { "typeof(Neg[1]) = 'number'", ["a8"] },
        { "Obj.a = '100000000000000000000'", [] },
        { "Big[?] = '100000000000000000000'", [] },
        { "Obj.a like '1%' or Big[0] ci_contains '0'", [] },
        { "Obj.a > 9e19 and Obj.a < 2e20", ["a8"] },
        { "length(Obj.a) = null", ["a1", "a2", "a3", "a4", "a5", "a6", "a7", "a8"] },

        // Ids of 19 digits (keys, strings, numbers) and escaped quotes and backslashes, in an object with such a number and
        // in one without (whose text a string's digits alone may still have repaired, unchanged).
        { "Ids.`1234567890123456789`.n = 1e20", ["a8"] },
        { "Ids.`1234567890123456789`.id = '9876543210987654321'", ["a8"] },
        { "Ids.`1234567890123456789`.q = 'a\"b\\c:12345678901234567890'", ["a8"] },
        { "Ids.Plain.`1234567890123456789` = 'x\\\"y'", ["a8"] },
        { "Ids.Plain.id = '1234567890123456789012'", ["a8"] },
        { "Ids.Plain.id = 1234567890123456789012", [] },
        { "typeof(Ids.Plain.id) = 'string'", ["a8"] },
        { "Ids.Plain.n = 1733425000000000000", ["a8"] },
        { "Ids.Plain.q = '\\:12345678901234567890\"'", ["a8"] },
        { "Ids.Plain.e[0] = '\"1234567890123456789\"'", ["a8"] },
        { "Ids.Plain.e[1] > 1e18", ["a8"] },
        { "length(Ids.Plain.e) = 2", ["a8"] },
    };

    /// <summary>
    /// <c>lower()</c> and <c>upper()</c> where stores differ (Unicode versions, ß, one code point to several): live tail
    /// changes case as the store does, so they match the same events of <see cref="FunctionEvents"/> and <see cref="CasedEvents"/>.
    /// </summary>
    public static TheoryData<string> CaseFunctions => new()
    {
        "upper(s) = 'STRASSE'",
        "upper(s) = 'STRAẞE'",
        "length(upper(s)) = 6",
        "lower(@Message) = 'garay \U00010D70'",
        "upper(@Message) = 'GARAY \U00010D50'",
        "lower(@Message) = 'plain i̇ σ'",
        "lower(@Message) = 'plain i σ'",
        "upper(lower(@Message)) = @Message",
        "index_of(upper(@Message), 'Σ') >= 0",
    };

    /// <summary>
    /// Nested attribute paths beside top-level keys that contain a dot (<c>"Client.Ip"</c>), in five batches (embedded:
    /// segments that shred some of these paths, others none; ShreddedEmbedded varies how many each one shreds), with
    /// values of other types and paths deeper than the embedded store shreds (#213).
    /// </summary>
    public static readonly LogEvent[][] NestedPathBatches = NestedPaths(
    [
        [
            """{"Client":{"Ip":"10.0.0.1","Port":443,"Geo":{"City":"Oslo","Zone":{"Id":7,"Deep":{"Level":"x"}}}},"Client.Ip":"dotted-a","Elapsed":10}""",
            """{"Client":{"Ip":"10.0.0.2","Port":80,"Geo":{"City":"Bergen"}},"Elapsed":20}""",
            """{"Client":{"Ip":"10.0.0.1","Port":"443"},"Elapsed":30}""",
        ],
        [
            // The top-level key "Client.Ip" holding the value the nested path has elsewhere.
            """{"Client.Ip":"10.0.0.1","Elapsed":40}""",
            """{"Client.Ip":"dotted-b","Client":{"Ip":"10.0.0.3"},"Elapsed":50}""",
            """{"Client.Ip":"10.0.0.2","Client":"not-an-object"}""",
        ],
        [
            """{"Client":{"Ip":42,"Port":8080,"Geo":{"City":"Oslo","Zone":{"Id":"7"}}},"Elapsed":"slow"}""",
            """{"Client":{"Ip":null,"Port":443.0}}""",
            """{"Client":{"Ip":["10.0.0.1"]},"Elapsed":70}""",
        ],
        [
            """{"Client":{"Ip":"10.0.0.1","Port":443,"Geo":{"City":"Oslo","Zone":{"Id":7,"Deep":{"Level":"y"}}}},"Elapsed":80}""",
            """{"Client":{"Ip":"10.0.0.4","Geo":{"Zone":{"Id":8}}}}""",
            """{"a/b":{"c~d":"esc"},"Client":{"Ip":"10.0.0.2"}}""",
        ],
        [
            """{"Client":{"Ip":"10.0.0.5","Port":443},"Client.Ip":"dotted-c"}""",
            """{"Client.Ip":"dotted-c","Client":{"Ip":"10.0.0.1","Geo":{"Zone":{"Id":7}}}}""",
            // Client an array of objects, in a segment where the other rows have it an object: Client.Ip is missing here.
            """{"Client":[{"Ip":"10.0.0.1","Port":443}],"Elapsed":90}""",
        ],
    ]);

    /// <summary>Every event of <see cref="NestedPathBatches"/>, in order (n1 = the first).</summary>
    public static LogEvent[] NestedPathEvents => [.. NestedPathBatches.SelectMany(b => b)];

    /// <summary>Over <see cref="NestedPathEvents"/>: the labels (n1 = the first event, ...) of the matches.</summary>
    public static TheoryData<string, string[]> NestedPathFilters => new()
    {
        // Client.Ip is key Ip of object Client; `Client.Ip` is the top-level key with a dot. Never the other.
        { "Client.Ip = '10.0.0.1'", ["n1", "n3", "n10", "n14"] },
        { "`Client.Ip` = '10.0.0.1'", ["n4"] },
        { "`Client.Ip` like 'dotted-%'", ["n1", "n5", "n13", "n14"] },
        { "Client.Ip like '10.0.0.%'", ["n1", "n2", "n3", "n5", "n10", "n11", "n12", "n13", "n14"] },
        { "Client.Ip != '10.0.0.1'", ["n2", "n4", "n5", "n6", "n7", "n8", "n9", "n11", "n12", "n13", "n15"] },
        { "Client.Ip = `Client.Ip`", [] },
        { "Client.Ip in ['10.0.0.2', 42]", ["n2", "n7", "n12"] },
        // Other types than the one a segment shreds, missing (Client not an object, or an array), null, an array.
        { "Client.Ip = 42", ["n7"] },
        { "Client.Ip = null", ["n4", "n6", "n8", "n15"] },
        { "Client[0].Ip = '10.0.0.1'", ["n15"] },
        { "Client.`0`.Ip = '10.0.0.1' and Client[0].Port = 443", ["n15"] },
        { "Client[?].Ip = '10.0.0.1' or Client.Ip = '10.0.0.1'", ["n1", "n3", "n10", "n14", "n15"] },
        { "has(Client.Ip)", ["n1", "n2", "n3", "n5", "n7", "n9", "n10", "n11", "n12", "n13", "n14"] },
        { "Client.Port = 443", ["n1", "n8", "n10", "n13"] },
        { "Client.Port = '443'", ["n3"] },
        { "Client.Port >= 443 and Client.Ip like '10.%'", ["n1", "n10", "n13"] },
        { "Client = 'not-an-object'", ["n6"] },
        // Deeper: four keys (the most the embedded store shreds), then five (always read from the JSON).
        { "Client.Geo.City = 'Oslo'", ["n1", "n7", "n10"] },
        { "Client.Geo.Zone.Id = 7", ["n1", "n10", "n14"] },
        { "Client.Geo.Zone.Id > 7.5", ["n11"] },
        { "Client.Geo.Zone.Deep.Level in ['x', 'y']", ["n1", "n10"] },
        // Keys that JSON Pointers escape.
        { "`a/b`.`c~d` = 'esc'", ["n12"] },
    };

    private static LogEvent[][] NestedPaths(string[][] batches)
    {
        var n = 0;
        return
        [
            .. batches.Select(batch => batch.Select(json =>
            {
                n++;
                return Event($"5e000000-0000-0000-0000-{n:D12}", T0.AddSeconds(n), LogLevels.Information, "", (uint)n, json);
            }).ToArray()),
        ];
    }

    private static LogEvent Event(
        string id, DateTimeOffset timestamp, string level, string message, uint templateHash, string attributes,
        string? template = null, string? exception = null, string? service = null, string? environment = null,
        string? traceId = null, string? spanId = null, Dictionary<string, string>? resource = null)
    {
        using var json = JsonDocument.Parse(attributes);
        return new LogEvent
        {
            Id = Guid.Parse(id),
            Timestamp = timestamp,
            IngestedAt = T0,
            Level = level,
            Message = message,
            MessageTemplate = template ?? message,
            TemplateHash = templateHash,
            Exception = exception,
            Service = service,
            Environment = environment,
            TraceId = traceId,
            SpanId = spanId,
            Attributes = json.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal),
            Resource = resource ?? new Dictionary<string, string>(),
        };
    }
}
