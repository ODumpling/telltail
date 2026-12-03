using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ClickHouse.Driver;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Storage.ClickHouse;
using static TellTail.Server.StorageAdminEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>Storage:Provider=ClickHouse</c> specifics against a real server: schema, bulk ingest, retention, traces. What
/// queries return is <see cref="ClickHouseConformanceTests"/>.
/// </summary>
public sealed class ClickHouseStorageTests(ClickHouseBackend fixture) : IClassFixture<ClickHouseBackend>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Creates_the_schema_on_startup_once()
    {
        var server = fixture.Server(out var database, new Dictionary<string, string> { ["Storage:ClickHouse:TtlDays"] = "30" });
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
    public async Task Has_no_table_ttl_by_default_so_the_retention_policy_governs()
    {
        await PostAsync(fixture.Server(out var database).CreateAuthenticatedClient(), """[{ "message": "kept" }]""");

        using var ch = fixture.Client(database);
        var table = await Row(ch, $"SELECT create_table_query FROM system.tables WHERE database = '{database}' AND name = 'events'");
        Assert.DoesNotContain("TTL", (string)table[0]!, StringComparison.Ordinal);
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
    public async Task Pages_through_rows_stored_with_sub_microsecond_timestamps()
    {
        var server = fixture.Server(out var database);
        var store = server.Services.GetRequiredService<ClickHouseEventStore>();
        using var ch = fixture.Client(database);
        // Rows written before timestamps were truncated to the microsecond.
        await ch.ExecuteNonQueryAsync(
            """
            INSERT INTO events (timestamp, id, level, message_template, message, template_hash, attributes, resource) VALUES
              ('2026-12-03 10:00:01.1234567', generateUUIDv4(), 'Information', 'a', 'a', 1, '{}', map()),
              ('2026-12-03 10:00:01.1234566', generateUUIDv4(), 'Information', 'b', 'b', 1, '{}', map())
            """,
            null, null, Ct);

        var first = Assert.Single(await store.SearchAsync(new EventSearch { Limit = 1 }, Ct));
        var second = Assert.Single(await store.SearchAsync(new EventSearch { Limit = 1, After = EventCursor.From(first) }, Ct));

        Assert.Equal(("a", "b"), (first.Message, second.Message));
    }

    [Fact]
    public async Task One_batch_may_span_more_days_than_the_default_partition_cap()
    {
        var store = fixture.Server(out _).Services.GetRequiredService<ClickHouseEventStore>();
        var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture);

        await store.AppendAsync(Enumerable.Range(0, 150).Select(i => Event(start.AddDays(i))).ToList(), Ct);

        Assert.Equal(150, (await store.SearchAsync(new EventSearch { Limit = 1000 }, Ct)).Count);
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

    private static async Task PostAsync(HttpClient client, string json)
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
