using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ClickHouse.Driver;
using DotNet.Testcontainers.Builders;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.ClickHouse;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Storage.ClickHouse;
using static TellTail.Server.StorageAdminEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// One ClickHouse container for the class; each server gets its own database. Skipped (per test) without Docker.
/// The text-search data set is shared, seeded once.
/// </summary>
public sealed class ClickHouseFixture : IAsyncLifetime
{
    private const string Username = "telltail";
    private const string Password = "telltail-test";

    private readonly SemaphoreSlim _seedGate = new(1, 1);
    private readonly List<TellTailFactory> _servers = [];
    private ClickHouseContainer? _container;
    private HttpClient? _textSearch;

    public async ValueTask InitializeAsync()
    {
        try
        {
            _container = new ClickHouseBuilder("clickhouse/clickhouse-server:25.8")
                .WithUsername(Username)
                .WithPassword(Password)
                .Build();
            await _container.StartAsync(TestContext.Current.CancellationToken);
        }
        catch (DockerUnavailableException)
        {
            _container = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers)
        {
            await server.DisposeAsync();
        }

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    public string ConnectionString(string database)
    {
        if (_container is null)
        {
            Assert.Skip("Docker is not available.");
        }

        return $"Host={_container.Hostname};Port={_container.GetMappedPublicPort(8123)};Protocol=http;Database={database};Username={Username};Password={Password}";
    }

    /// <summary>A server on a new database (no table TTL, so fixed test dates never expire); disposed with the fixture.</summary>
    public TellTailFactory Server(out string database, Dictionary<string, string>? settings = null)
    {
        database = "t" + Guid.NewGuid().ToString("N");
        var all = new Dictionary<string, string>
        {
            ["Storage:Provider"] = "ClickHouse",
            ["Storage:ClickHouse:ConnectionString"] = ConnectionString(database),
            ["Storage:ClickHouse:TtlDays"] = "0",
        };
        foreach (var (key, value) in settings ?? [])
        {
            all[key] = value;
        }

        var server = TellTailFactory.With(all);
        _servers.Add(server);
        return server;
    }

    /// <summary>A signed-in client on the <see cref="TextSearchFixture"/> data set.</summary>
    public async Task<HttpClient> TextSearchAsync()
    {
        await _seedGate.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            if (_textSearch is null)
            {
                var client = Server(out _).CreateAuthenticatedClient();
                await ClickHouseStorageTests.PostAsync(client,
                    """
                    [
                      { "timestamp": "2026-12-03T10:00:01Z", "level": "Verbose", "message": "Cache warmed",
                        "Path": "/api/orders/1", "service": "orders-api", "environment": "prod" },
                      { "timestamp": "2026-12-03T10:00:02Z", "level": "Debug", "messageTemplate": "Discount {Code} applied",
                        "message": "Discount 50%_OFF applied", "Code": "50%_OFF", "service": "billing", "environment": "staging" },
                      { "timestamp": "2026-12-03T10:00:03Z", "level": "Error", "message": "Connection REFUSED by db",
                        "exception": "System.Net.Sockets.SocketException: refused", "Path": "/api/users",
                        "service": "orders-api", "traceId": "t-1", "spanId": "s-1" },
                      { "timestamp": "2026-12-03T10:00:04Z", "level": "Warning", "message": "Timeout after 30s",
                        "Path": "C:\\logs\\a_b.txt", "environment": "prod" },
                      { "timestamp": "2026-12-03T10:00:05Z", "level": "Fatal", "message": "it's \"quoted\" text",
                        "Path": "/api/orders/2", "service": "orders-api" },
                      { "timestamp": "2026-12-03T10:00:06Z", "level": "Notice", "message": "custom level connection" },
                      { "timestamp": "2026-12-03T10:00:07Z", "level": "Information", "message": "Discount 50 off",
                        "Path": "C:\\logs\\aXb.txt" }
                    ]
                    """);
                _textSearch = client;
            }

            return _textSearch;
        }
        finally
        {
            _seedGate.Release();
        }
    }

    public ClickHouseClient Client(string database) => new(ConnectionString(database));
}

/// <summary><c>Storage:Provider=ClickHouse</c>: schema, bulk ingest, the events list and its TQL, against a real server.</summary>
public sealed class ClickHouseStorageTests(ClickHouseFixture fixture) : IClassFixture<ClickHouseFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Creates_the_schema_on_startup_once()
    {
        var server = fixture.Server(out var database, new() { ["Storage:ClickHouse:TtlDays"] = "30" });
        var client = server.CreateAuthenticatedClient();
        await PostAsync(client, """[{ "message": "before restart" }]""");

        using var ch = fixture.Client(database);
        var table = await Row(ch, $"SELECT engine, partition_key, sorting_key, create_table_query FROM system.tables WHERE database = '{database}' AND name = 'events'");
        Assert.Equal("MergeTree", table[0]);
        Assert.Equal("toDate(timestamp)", table[1]);
        Assert.Equal("service, level, timestamp", table[2]);
        Assert.Contains("TTL toDateTime(timestamp) + toIntervalDay(30)", (string)table[3]!, StringComparison.Ordinal);

        // A restart on the same database applies nothing new and keeps the data.
        Assert.Empty(await ClickHouseSchema.MigrateAsync(new ClickHouseOptions { ConnectionString = fixture.ConnectionString(database) }, Ct));
        await using var restarted = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Storage:Provider"] = "ClickHouse",
            ["Storage:ClickHouse:ConnectionString"] = fixture.ConnectionString(database),
        });
        var page = await restarted.CreateAuthenticatedClient().GetFromJsonAsync<EventPageDto>("/api/events", Ct);
        Assert.Equal("before restart", Assert.Single(page!.Events).Message);
        Assert.Equal("1", (await Row(ch, $"SELECT count() FROM `{database}`.schema_migrations"))[0]!.ToString());
    }

    [Fact]
    public async Task Lists_ingested_events_newest_first_with_every_field()
    {
        var client = fixture.Server(out _).CreateAuthenticatedClient();
        await PostAsync(client,
            """
            [
              { "timestamp": "2026-12-03T10:00:01.1234567Z", "level": "Error", "messageTemplate": "Order {Id} failed",
                "message": "Order 7 failed", "Id": 7, "Customer": { "Tier": "gold", "Tags": ["a", 1, true, null] },
                "exception": "System.Exception: boom", "service": "orders", "environment": "prod",
                "traceId": "4bf92f3577b34da6a3ce929d0e0e4736", "spanId": "00f067aa0ba902b7" },
              { "timestamp": "2026-12-03T10:00:02Z", "message": "second" }
            ]
            """);

        var page = (await client.GetFromJsonAsync<EventPageDto>("/api/events", Ct))!;

        Assert.Equal(["second", "Order 7 failed"], page.Events.Select(e => e.Message));
        Assert.Null(page.Next);
        var e = page.Events[1];
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T10:00:01.1234567Z", CultureInfo.InvariantCulture), e.Timestamp);
        Assert.Equal(("Error", "Order {Id} failed", "System.Exception: boom"), (e.Level, e.MessageTemplate, e.Exception));
        Assert.Equal(("orders", "prod"), (e.Service, e.Environment));
        Assert.Equal(("4bf92f3577b34da6a3ce929d0e0e4736", "00f067aa0ba902b7"), (e.TraceId, e.SpanId));
        Assert.Equal(7, e.Attributes["Id"].GetInt32());
        Assert.Equal("""{"Tier":"gold","Tags":["a",1,true,null]}""", e.Attributes["Customer"].GetRawText());
        Assert.Null(page.Events[0].Exception);
        Assert.Null(page.Events[0].Service);

        var one = await client.GetFromJsonAsync<EventDto>($"/api/events/{e.Id}", Ct);
        Assert.Equal((e.Id, e.Message, e.TemplateHash), (one!.Id, one.Message, one.TemplateHash));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/events/{Guid.NewGuid()}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Writes_each_batch_as_one_bulk_insert()
    {
        var client = fixture.Server(out var database).CreateAuthenticatedClient();
        var events = string.Join(",", Enumerable.Range(0, 2000).Select(i => $$"""{ "message": "e{{i}}", "N": {{i}} }"""));

        await PostAsync(client, $"[{events}]");

        using var ch = fixture.Client(database);
        await ch.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, Ct);
        var inserts = await Row(ch,
            $"SELECT count(), sum(written_rows) FROM system.query_log WHERE type = 'QueryFinish' AND query_kind = 'Insert' AND has(tables, '{database}.events')");
        Assert.Equal(("1", "2000"), (inserts[0]!.ToString(), inserts[1]!.ToString()));
    }

    [Fact]
    public async Task One_batch_may_span_more_days_than_the_default_partition_cap()
    {
        var store = fixture.Server(out _).Services.GetRequiredService<ClickHouseEventStore>();
        var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture);

        await store.AppendAsync(Enumerable.Range(0, 150).Select(i => Event(start.AddDays(i))).ToList(), Ct);

        Assert.Equal(150, (await store.SearchAsync(new EventSearch { Limit = 1000 }, Ct)).Count);
    }

    [Theory]
    [MemberData(nameof(TextSearchTests.Cases), MemberType = typeof(TextSearchTests))]
    public async Task Filters_like_the_embedded_store(string filter, string[] expected)
    {
        var client = await fixture.TextSearchAsync();

        var page = await client.GetFromJsonAsync<EventPageDto>($"/api/events?filter={Uri.EscapeDataString(filter)}", Ct);

        Assert.Equal(expected, page!.Events.Select(e => e.Message));
    }

    [Theory]
    [InlineData("Elapsed > 500", "hot slow|slow order")]
    [InlineData("Elapsed = '900'", "string elapsed")]
    [InlineData("Elapsed != 900", "quote's|null prop|no props|hot slow|string elapsed|fast order")]
    [InlineData("Elapsed = null", "quote's|null prop|no props")]
    [InlineData("Customer.Tier = 'gold'", "slow order")]
    [InlineData("Customer = 'gold'", "")]
    [InlineData("Retry = true", "slow order")]
    [InlineData("Retry != true", "quote's|null prop|no props|hot slow|string elapsed|fast order")]
    [InlineData("`http.method` = 'GET' and @Resource.host.name = 'h1'", "hot slow")]
    [InlineData("@Resource.host.name = null", "quote's|null prop|no props|string elapsed|fast order|slow order")]
    [InlineData("@Timestamp >= '2026-12-03T10:00:03Z' and @Timestamp < '2026-12-03T12:00:05+02:00'", "hot slow|string elapsed")]
    [InlineData("Name = 'O''Brien'", "quote's")]
    [InlineData("Name = 'x'' OR ''1''=''1'", "")]
    public async Task Filters_attributes_by_type(string filter, string expected)
    {
        var client = fixture.Server(out _).CreateAuthenticatedClient();
        await PostAsync(client,
            """
            [
              { "timestamp": "2026-12-03T10:00:01Z", "level": "Error", "message": "slow order",
                "Elapsed": 900, "Customer": { "Tier": "gold" }, "Retry": true },
              { "timestamp": "2026-12-03T10:00:02Z", "level": "info", "message": "fast order",
                "Elapsed": 20, "Customer": { "Tier": "silver" }, "Retry": false },
              { "timestamp": "2026-12-03T10:00:03Z", "message": "string elapsed", "Elapsed": "900" },
              { "timestamp": "2026-12-03T10:00:04Z", "level": "warn", "message": "hot slow", "Elapsed": 501.5,
                "http.method": "GET", "resource": { "host.name": "h1" } },
              { "timestamp": "2026-12-03T10:00:05Z", "message": "no props" },
              { "timestamp": "2026-12-03T10:00:06Z", "message": "null prop", "Elapsed": null },
              { "timestamp": "2026-12-03T10:00:07Z", "message": "quote's", "Name": "O'Brien" }
            ]
            """);

        var page = await client.GetFromJsonAsync<EventPageDto>($"/api/events?filter={Uri.EscapeDataString(filter)}", Ct);

        Assert.Equal(expected, string.Join('|', page!.Events.Select(e => e.Message)));
    }

    [Fact]
    public async Task Pages_with_the_cursor_through_ties_on_timestamp()
    {
        var client = fixture.Server(out _).CreateAuthenticatedClient();
        var events = string.Join(",", Enumerable.Range(0, 7).Select(i =>
            $$"""{ "timestamp": "2026-12-03T10:00:0{{(i < 5 ? 1 : i)}}.5Z", "message": "e{{i}}" }"""));
        await PostAsync(client, $"[{events}]");
        var all = (await client.GetFromJsonAsync<EventPageDto>("/api/events", Ct))!.Events;

        var paged = new List<EventDto>();
        string? next = null;
        do
        {
            var page = (await client.GetFromJsonAsync<EventPageDto>("/api/events?limit=2" + (next is null ? "" : "&after=" + next), Ct))!;
            paged.AddRange(page.Events);
            next = page.Next;
        }
        while (next is not null);

        Assert.Equal(7, all.Count);
        Assert.Equal(all.Select(e => e.Id), paged.Select(e => e.Id));
        Assert.Equal(all.OrderByDescending(e => e.Timestamp).ThenByDescending(e => e.Id).Select(e => e.Id), all.Select(e => e.Id));
    }

    [Fact]
    public async Task Aggregates_and_properties_work()
    {
        var client = await fixture.TextSearchAsync();

        var result = await (await client.PostAsJsonAsync("/api/query", new { query = "select count(*) group by time(1h), @Service" }, Ct))
            .Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(
            """[["2026-12-03T10:00:00+00:00","orders-api",3],["2026-12-03T10:00:00+00:00",null,3],["2026-12-03T10:00:00+00:00","billing",1]]""",
            result.GetProperty("rows").GetRawText());

        var json = await (await client.PostAsJsonAsync("/api/query", new { query = "select count(*), count(distinct Path) group by Code" }, Ct))
            .Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("""[[null,6,5],["50%_OFF",1,0]]""", json.GetProperty("rows").GetRawText());

        var empty = await (await client.PostAsJsonAsync("/api/query", new { query = "select count(*), sum(N), percentile(N, 50)", from = "2030-01-01T00:00:00Z" }, Ct))
            .Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("[[0,null,null]]", empty.GetProperty("rows").GetRawText());

        var properties = await client.GetFromJsonAsync<JsonElement>("/api/properties", Ct);
        Assert.Contains("Path", properties.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Retention_drops_whole_days_before_the_cutoff()
    {
        var server = fixture.Server(out _);
        var store = server.Services.GetRequiredService<ClickHouseEventStore>();
        var now = DateTimeOffset.Parse("2026-12-10T12:00:00Z", CultureInfo.InvariantCulture);
        await store.AppendAsync([Event(now.AddDays(-9)), Event(now.AddDays(-8)), Event(now.AddDays(-8)), Event(now.AddDays(-7).AddHours(-1)), Event(now)], Ct);

        var result = await store.ApplyRetentionAsync(new RetentionPolicy(TimeSpan.FromDays(7), null), now, Ct);

        // 12-01 and 12-02 go; 12-03 holds 11:00 (expired) but the day reaches past the 12:00 cutoff, so it stays.
        Assert.Equal((now.AddDays(-7), 2, 3L), (result.EventsCutoff, result.SegmentsDeleted, result.RowsDeleted));
        Assert.Equal(2, (await store.SearchAsync(new EventSearch(), Ct)).Count);
        Assert.Equal(RetentionResult.Nothing, await store.ApplyRetentionAsync(RetentionPolicy.KeepForever, now, Ct));

        var storage = await server.CreateAuthenticatedClient().GetFromJsonAsync<StorageDto>("/api/admin/storage", Ct);
        Assert.Equal((2L, 0L, 0), (storage!.TotalRows, storage.HotRows, storage.SegmentCount));
    }

    [Fact]
    public async Task Traces_are_refused_clearly()
    {
        var server = fixture.Server(out _);
        var json = """
            {"resourceSpans":[{"scopeSpans":[{"spans":[{"traceId":"4bf92f3577b34da6a3ce929d0e0e4736","spanId":"00f067aa0ba902b7","name":"work",
              "startTimeUnixNano":"1796299200000000000","endTimeUnixNano":"1796299200001000000"}]}]}]}
            """;

        var ingest = await server.CreateClient().PostAsync("/v1/traces", new StringContent(json, Encoding.UTF8, "application/json"), Ct);
        var read = await server.CreateAuthenticatedClient().GetAsync("/api/traces/4bf92f3577b34da6a3ce929d0e0e4736", Ct);

        Assert.Equal(HttpStatusCode.NotImplemented, ingest.StatusCode);
        Assert.Contains("not supported on the ClickHouse", await ingest.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotImplemented, read.StatusCode);
        var list = await server.CreateAuthenticatedClient().GetAsync("/api/traces", Ct);
        Assert.Equal(HttpStatusCode.NotImplemented, list.StatusCode);
        Assert.Contains("not supported on the ClickHouse", await list.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    internal static async Task PostAsync(HttpClient client, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        (await client.PostAsync("/api/ingest/json", content, Ct)).EnsureSuccessStatusCode();
    }

    private static LogEvent Event(DateTimeOffset timestamp) => new()
    {
        Id = Guid.CreateVersion7(timestamp),
        Timestamp = timestamp,
        IngestedAt = timestamp,
        Level = "Information",
        MessageTemplate = "m",
        Message = "m",
        TemplateHash = 1,
    };

    private static async Task<object?[]> Row(ClickHouseClient client, string sql)
    {
        using var reader = await client.ExecuteReaderAsync(sql, null, null, Ct);
        Assert.True(await reader.ReadAsync(Ct));
        var row = new object?[reader.FieldCount];
        for (var i = 0; i < row.Length; i++)
        {
            row[i] = reader.GetValue(i);
        }

        return row;
    }
}
