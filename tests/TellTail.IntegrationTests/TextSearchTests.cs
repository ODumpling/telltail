using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
using TellTail.Query;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>Three events in a sealed segment, four hot, with text that needs escaping in LIKE patterns.</summary>
public sealed class TextSearchFixture : IAsyncLifetime
{
    public TellTailFactory Server { get; } = new();

    public HttpClient Client { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Client = Server.CreateAuthenticatedClient();
        await Post(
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
            """);
        var store = Server.Services.GetRequiredService<DuckDbEventStore>();
        await store.SealAsync(TestContext.Current.CancellationToken);
        await Post(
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
            """);

        Assert.Single(await store.ListSegmentsAsync(TestContext.Current.CancellationToken));
        Assert.Equal(4, store.HotRowCount);
    }

    public async ValueTask DisposeAsync() => await Server.DisposeAsync();

    private async Task Post(string json)
    {
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        (await Client.PostAsync("/api/ingest/json", content, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
    }
}

/// <summary><c>GET /api/events?filter=</c>: text search, like, ci_contains, has() and built-ins over sealed segments and hot.</summary>
public sealed class TextSearchTests(TextSearchFixture fixture) : IClassFixture<TextSearchFixture>
{
    private const string Cache = "Cache warmed";
    private const string Discount = "Discount 50%_OFF applied";
    private const string Refused = "Connection REFUSED by db";
    private const string Timeout = "Timeout after 30s";
    private const string Quoted = "it's \"quoted\" text";
    private const string Notice = "custom level connection";
    private const string Off = "Discount 50 off";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string[]> Cases => new()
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

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Searches_across_segments_and_hot(string filter, string[] expected) =>
        Assert.Equal(expected, (await Events(filter)).Select(e => e.Message));

    [Fact]
    public async Task EventType_and_Id_match_the_returned_values()
    {
        var sealedDiscount = Assert.Single(await Events($"'{Discount}'"));
        var hotTimeout = Assert.Single(await Events($"'{Timeout}'"));

        foreach (var e in new[] { sealedDiscount, hotTimeout })
        {
            Assert.Equal([e.Id], (await Events($"@EventType = {e.TemplateHash}")).Select(x => x.Id));
            Assert.Equal([e.Id], (await Events($"@Id = '{e.Id}'")).Select(x => x.Id));
            Assert.Equal([e.Id], (await Events($"@Id = '{e.Id.ToString().ToUpperInvariant()}'")).Select(x => x.Id));
        }

        Assert.Equal(6, (await Events($"@Id != '{hotTimeout.Id}'")).Count);
    }

    [Fact]
    public async Task Injection_attempts_leave_the_store_intact()
    {
        Assert.Empty(await Events("'x''); DELETE FROM events; --'"));
        Assert.Equal(7, (await Events("has(@Level)")).Count);
    }

    [Fact]
    public void Level_severity_matches_the_canonical_levels() =>
        Assert.Equal(LogLevels.All, BuiltInExtensions.LevelsBySeverity);

    private async Task<List<EventDto>> Events(string filter) =>
        (await fixture.Client.GetFromJsonAsync<EventPageDto>($"/api/events?filter={Uri.EscapeDataString(filter)}", Ct))!.Events;
}
