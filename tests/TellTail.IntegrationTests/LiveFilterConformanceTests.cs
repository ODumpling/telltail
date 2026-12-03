using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Query;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Live tail filters run in memory (<see cref="EventPredicate"/>), stored queries in SQL; both must match exactly the
/// same events. Every case runs on the same events through the store (hot table, then sealed into a segment) and
/// through the compiled predicate, and both must give the expected events.
/// </summary>
public sealed class LiveFilterConformanceTests(LiveFilterConformanceTests.Stores stores) : IClassFixture<LiveFilterConformanceTests.Stores>
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-01-01T10:00:00Z");

    private static readonly LogEvent[] Events =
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
        Event("80000000-0000-0000-0000-000000000003", T0.AddSeconds(2).AddTicks(5), LogLevels.Warning, "Straße gesperrt İstanbul", 3,
            """{"Elapsed":500.0,"big":123456789012345678901234567890,"inf":1e400,"ok":false}""", service: "billing"),
        Event("7fffffff-0000-0000-0000-000000000004", T0.AddSeconds(3), "Custom", "ǅemo KELVIN K", 3735928559,
            """{"Elapsed":-3,"StatusCode":"200"}"""),
        Event("00000000-ffff-0000-0000-000000000005", T0.AddSeconds(4), LogLevels.Fatal, "emoji 😀 and ～", 5,
            """{"s":"😀","Elapsed":true}""", exception: "boom"),
        Event("00000000-0000-ffff-0000-000000000006", T0.AddSeconds(5), LogLevels.Debug, "", 0, "{}", template: "", exception: "",
            service: "", environment: "", traceId: "", spanId: ""),
        Event("00000000-0000-0000-ff00-000000000007", T0.AddSeconds(6), LogLevels.Verbose, @"percent 100% _under_ back\slash", 7,
            """{"path":"/api/orders/%","s":"～"}"""),
    ];

    private static readonly string[] All = ["e1", "e2", "e3", "e4", "e5", "e6", "e7"];

    public static TheoryData<string, string[]> Cases => new()
    {
        // Levels: equality is exact text, ordering is severity (a level outside the scale never orders).
        { "@Level = 'Error'", ["e2"] },
        { "@Level = 'error'", [] },
        { "@Level >= 'Warning'", ["e2", "e3", "e5"] },
        { "@Level < 'information'", ["e6", "e7"] },
        { "@Level != 'Error'", ["e1", "e3", "e4", "e5", "e6", "e7"] },
        { "not @Level > 'Verbose'", ["e4", "e7"] },

        // ci_contains: code point lower-casing, ß stays ß, İ → i, Kelvin sign → k, titlecase ǅ → ǆ.
        { "\"connection\"", ["e2"] },
        { "@Message ci_contains 'strasse'", ["e2"] },
        { "@Message ci_contains 'STRAßE'", ["e3"] },
        { "@Message ci_contains 'istanbul'", ["e3"] },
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
        { "@Id = '80000000-0000-0000-0000-000000000003'", ["e3"] },
        { "@Id >= '80000000-0000-0000-0000-000000000000'", ["e2", "e3"] },
        { "@Id < '00000000-0001-0000-0000-000000000000'", ["e6", "e7"] },
        { "@Id < '00000000-0000-0001-0000-000000000000'", ["e7"] },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Predicate_matches_the_stored_query(string filter, string[] expected)
    {
        var parsed = TqlParser.Parse(filter);
        var predicate = EventPredicate.Compile(parsed);

        var inMemory = Labels(Events.Where(predicate));
        var hot = Labels(await stores.Hot.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct));
        var sealedResult = Labels(await stores.Sealed.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct));

        Assert.Equal(expected, hot);
        Assert.Equal(expected, sealedResult);
        Assert.Equal(expected, inMemory);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string[] Labels(IEnumerable<LogEvent> events) =>
        [.. events.Select(e => Array.FindIndex(Events, x => x.Id == e.Id)).Order().Select(i => $"e{i + 1}")];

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

    /// <summary>The events in two stores: one keeps them in the hot table, the other sealed into a segment.</summary>
    public sealed class Stores : IAsyncLifetime
    {
        private readonly string _hotPath = Directory.CreateTempSubdirectory("telltail-conformance-hot-").FullName;
        private readonly string _sealedPath = Directory.CreateTempSubdirectory("telltail-conformance-sealed-").FullName;

        public DuckDbEventStore Hot { get; private set; } = null!;

        public DuckDbEventStore Sealed { get; private set; } = null!;

        public async ValueTask InitializeAsync()
        {
            Hot = DuckDbEventStore.Open(_hotPath);
            await Hot.AppendAsync(Events);
            Sealed = DuckDbEventStore.Open(_sealedPath);
            await Sealed.AppendAsync(Events);
            Assert.NotNull(await Sealed.SealAsync());
            Assert.Equal(0, Sealed.HotRowCount);
        }

        public ValueTask DisposeAsync()
        {
            Hot.Dispose();
            Sealed.Dispose();
            Directory.Delete(_hotPath, recursive: true);
            Directory.Delete(_sealedPath, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
