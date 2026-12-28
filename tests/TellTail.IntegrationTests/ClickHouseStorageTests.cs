using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TellTail.Core;
using TellTail.Core.Events;
using TellTail.Core.Rollups;
using TellTail.Core.Storage;
using TellTail.Core.Traces;
using TellTail.Data.Retention;
using TellTail.Query.Rollups;
using TellTail.Server;
using TellTail.Storage.ClickHouse;
using static TellTail.Server.StorageAdminEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>Storage:Provider=ClickHouse</c> specifics against a real server: schema, bulk ingest, retention. What
/// queries return is <see cref="ClickHouseConformanceTests"/>.
/// </summary>
public sealed class ClickHouseStorageTests(ClickHouseBackend fixture) : IClassFixture<ClickHouseBackend>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Creates_the_schema_on_startup_once()
    {
        var server = fixture.Server(out var database);
        var client = server.CreateAuthenticatedClient();
        await PostAsync(client, """[{ "message": "before restart" }]""");

        using var ch = fixture.Client(database);
        var table = await Row(ch, $"SELECT engine, partition_key, sorting_key, create_table_query FROM system.tables WHERE database = '{database}' AND name = 'events'");
        Assert.Equal("MergeTree", table[0]);
        Assert.Equal("toDate(timestamp)", table[1]);
        Assert.Equal("service, level, timestamp", table[2]);
        Assert.DoesNotContain(" TTL ", (string)table[3]!, StringComparison.Ordinal);
        var spans = await Row(ch, $"SELECT engine, partition_key, sorting_key FROM system.tables WHERE database = '{database}' AND name = 'spans'");
        Assert.Equal(["MergeTree", "toDate(start)", "service, start"], spans);

        // A restart on the same database applies nothing new and keeps the data.
        Assert.Empty(await ClickHouseSchema.MigrateAsync(new ClickHouseOptions { ConnectionString = fixture.ConnectionString(database) }, Ct));
        await using var restarted = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Storage:Provider"] = "ClickHouse",
            ["Storage:ClickHouse:ConnectionString"] = fixture.ConnectionString(database),
        });
        var page = await restarted.CreateAuthenticatedClient().GetFromJsonAsync<EventPageDto>("/api/events", Ct);
        Assert.Equal("before restart", Assert.Single(page!.Events).Message);
        Assert.Equal(ClickHouseSchema.Versions.Count.ToString(CultureInfo.InvariantCulture), (await Row(ch, $"SELECT count() FROM `{database}`.schema_migrations"))[0]!.ToString());
    }

    [Fact]
    public void The_spill_options_reach_the_store()
    {
        var store = fixture.Server(out _, new Dictionary<string, string>
        {
            ["Storage:ClickHouse:TraceSpillBytes"] = "1048576",
            ["Storage:ClickHouse:ServicePerformanceSpillBytes"] = "0",
            ["Storage:ClickHouse:ServiceMapSpillBytes"] = "2147483648",
            ["Storage:ClickHouse:SpilledSortBlockBytes"] = "65536",
            ["Storage:ClickHouse:SpillThreads"] = "6",
        }).Services.GetRequiredService<ClickHouseEventStore>();

        Assert.Equal((1L << 20, 0L, 2L << 30, 64L << 10, 6),
            (store.TraceSpillBytes, store.ServicePerformanceSpillBytes, store.ServiceMapSpillBytes, store.SpilledSortBlockBytes, store.SpillThreads));
        // And what the server's settings let it do (25.8: LIMIT BY that doesn't stream, aggregations that don't measure
        // their own size, #321).
        Assert.Equal((false, true), (store.LimitByInOrder, store.SpillAggregationsByKeys));
        // And how many threads its queries run on (#350; max_threads follows the cores by default).
        Assert.True(store.ServerThreads > 0, store.ServerSpilling);
    }

    [Fact]
    public async Task Spill_options_out_of_range_fail_startup_each_with_its_reason()
    {
        // Checked before the store connects: no server needed.
        var (exitCode, output) = await StartupTests.RunServerAsync(new()
        {
            ["Storage:Provider"] = "ClickHouse",
            ["Storage:ClickHouse:ConnectionString"] = "Host=127.0.0.1;Port=1",
            ["Storage:ClickHouse:TraceSpillBytes"] = "1048575",
            ["Storage:ClickHouse:ServicePerformanceSpillBytes"] = "-1",
            ["Storage:ClickHouse:ServiceMapSpillBytes"] = "4096",
            ["Storage:ClickHouse:SpilledSortBlockBytes"] = "65535",
            ["Storage:ClickHouse:SpillThreads"] = "-1",
        });

        Assert.True(exitCode == 1, $"exit code {exitCode}:\n{output}");
        foreach (var (option, value) in new[]
        {
            ("TraceSpillBytes", "1048575"), ("ServicePerformanceSpillBytes", "-1"), ("ServiceMapSpillBytes", "4096"), ("SpilledSortBlockBytes", "65535"),
        })
        {
            Assert.Matches($"Storage:ClickHouse:{option} must be 0 \\([^)]*\\) or at least [0-9]+ \\([0-9]+ [KM]iB\\); it is {value}\\.", output);
        }

        Assert.Matches("Storage:ClickHouse:SpillThreads must be 0 \\([^)]*\\) or a number of threads; it is -1\\.", output);
    }

    [Fact]
    public async Task Reads_how_the_server_lower_cases_text()
    {
        var store = fixture.Server(out _).Services.GetRequiredService<ClickHouseEventStore>();

        var mapping = await store.CaseMappingAsync(Ct);

        // Two-, three- and four-byte UTF-8, İ and Σ as ci_contains has them, and Garay (Unicode 16, which 25.8 knows).
        Assert.Equal("ä σ i ꟍ \U00010D70 a ß", mapping.ToLower("Ä Σ İ Ꟍ \U00010D50 A ß"));
        Assert.Same(mapping, await store.CaseMappingAsync(Ct));

        // Its key names the kind of store and what it maps (#432): another node (a store of its own on the same server, as
        // after a restart) reads the same one, and the embedded store has another.
        Assert.Matches("^clickhouse:[0-9a-f]{32}$", mapping.Key);
        var again = await fixture.Server(out _).Services.GetRequiredService<ClickHouseEventStore>().CaseMappingAsync(Ct);
        Assert.NotSame(mapping, again);
        Assert.Equal(mapping.Key, again.Key);
        Assert.NotEqual(CaseMapping.Embedded.Key, mapping.Key);

        // Its search words are hashed on the server as CaseMapping.WordsKey hashes them.
        var (codes, words) = await store.ReadAsync(
            $"SELECT word_codes, {ClickHouseEventStore.CaseMappingWords} FROM {ClickHouseEventStore.CaseMappingCodes}",
            null,
            async reader =>
            {
                Assert.True(await reader.ReadAsync(Ct));
                return (((System.Collections.IList)reader.GetValue(0)).Cast<object>().Select(c => Convert.ToInt32(c, CultureInfo.InvariantCulture)).ToList(), reader.GetString(1));
            },
            Ct);
        Assert.Contains(0xE9, codes);
        Assert.DoesNotContain(0xA0, codes);
        Assert.Equal(CaseMapping.WordsKey(codes), words);

        // Read again in the background once in a while (an upgraded server may change case otherwise): meanwhile, and once
        // it reads the same mapping, the one in use stays the one returned.
        store.CaseMappingRefreshAfter = TimeSpan.Zero;
        Assert.Same(mapping, await store.CaseMappingAsync(Ct));
        await (store.CaseMappingRefresh ?? Task.CompletedTask);
        store.CaseMappingRefreshAfter = TimeSpan.FromHours(1);
        Assert.Same(mapping, await store.CaseMappingAsync(Ct));
        Assert.Null(store.CaseMappingRefresh);
    }

    [Fact]
    public async Task Retention_settings_map_to_table_ttls()
    {
        var server = fixture.Server(out var database);
        var client = server.CreateAuthenticatedClient();
        using var ch = fixture.Client(database);

        async Task<(string Events, string Spans)> SaveAndRun(int? eventsDays, int? spansDays)
        {
            (await client.PutAsJsonAsync("/api/retention", new { eventsDays, spansDays, auditDays = 365 }, Ct)).EnsureSuccessStatusCode();
            (await client.PostAsync("/api/retention/run", null, Ct)).EnsureSuccessStatusCode();
            var events = (string)(await Row(ch, $"SELECT create_table_query FROM system.tables WHERE database = '{database}' AND name = 'events'"))[0]!;
            var spans = (string)(await Row(ch, $"SELECT create_table_query FROM system.tables WHERE database = '{database}' AND name = 'spans'"))[0]!;
            return (events, spans);
        }

        var (events, spans) = await SaveAndRun(30, 7);
        Assert.Contains("TTL toDateTime(least(timestamp + toIntervalDay(30), toDateTime64('2106-02-07 06:28:15', 9, 'UTC'))) ", events, StringComparison.Ordinal);
        Assert.Contains("TTL toDateTime(least(start + toIntervalDay(7), toDateTime64('2106-02-07 06:28:15', 9, 'UTC'))) ", spans, StringComparison.Ordinal);

        (events, spans) = await SaveAndRun(10, null);
        Assert.Contains("TTL toDateTime(least(timestamp + toIntervalDay(10), toDateTime64('2106-02-07 06:28:15', 9, 'UTC'))) ", events, StringComparison.Ordinal);
        Assert.DoesNotContain(" TTL ", spans, StringComparison.Ordinal);

        // Keeping everything removes the TTL; a pass with nothing to change changes nothing.
        (events, _) = await SaveAndRun(null, null);
        Assert.DoesNotContain(" TTL ", events, StringComparison.Ordinal);
        (events, _) = await SaveAndRun(null, null);
        Assert.DoesNotContain(" TTL ", events, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Event_rules_are_embedded_only()
    {
        var client = fixture.Server(out _).CreateAuthenticatedClient();

        Assert.False((await client.GetFromJsonAsync<TellTail.Server.RetentionEndpoints.RetentionDto>("/api/retention", Ct))!.EventRulesSupported);
        var response = await client.PutAsJsonAsync("/api/retention", new { eventsDays = 30, eventRules = new[] { new { filter = "@Level = 'Debug'", days = 3 } } }, Ct);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("eventRules", await response.Content.ReadAsStringAsync(Ct));
        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 30, eventRules = Array.Empty<object>() }, Ct)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_longer_retention_keeps_rows_the_old_ttl_had_expired()
    {
        var server = fixture.Server(out var database);
        var store = server.Services.GetRequiredService<ClickHouseEventStore>();
        using var ch = fixture.Client(database);
        await ch.ExecuteNonQueryAsync("ALTER TABLE events MODIFY SETTING merge_with_ttl_timeout = 0", null, null, Ct);
        var now = DateTimeOffset.UtcNow;
        await store.ApplyRetentionAsync(new RetentionPolicy(TimeSpan.FromDays(1), null), now, Ct);
        // Stored under the one-day TTL, already past it, but not yet removed by a TTL merge or a partition drop.
        await ch.ExecuteNonQueryAsync("SYSTEM STOP TTL MERGES events", null, null, Ct);
        await store.AppendAsync([Event(now.AddHours(-30)), Event(now.AddDays(-20))], Ct);

        await store.ApplyRetentionAsync(new RetentionPolicy(TimeSpan.FromDays(14), null), now, Ct);
        await ch.ExecuteNonQueryAsync("OPTIMIZE TABLE events FINAL", null, null, Ct);

        // The 20-day-old event is past the new limit too: its day was dropped, or the TTL merge removed it.
        Assert.Equal([now.AddHours(-30).UtcTicks / 10], (await store.SearchAsync(new EventSearch(), Ct)).Select(e => e.Timestamp.UtcTicks / 10));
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
    public async Task Retention_keeps_every_row_under_the_longest_limit_and_rows_after_2106_under_a_short_one()
    {
        var server = fixture.Server(out var database);
        var store = server.Services.GetRequiredService<ClickHouseEventStore>();
        using var ch = fixture.Client(database);
        await ch.ExecuteNonQueryAsync("ALTER TABLE events MODIFY SETTING merge_with_ttl_timeout = 0", null, null, Ct);
        await ch.ExecuteNonQueryAsync("ALTER TABLE spans MODIFY SETTING merge_with_ttl_timeout = 0", null, null, Ct);
        var now = DateTimeOffset.UtcNow;
        // The first and last times ingest accepts, one past the end of DateTime (2106), a day ago and now.
        DateTimeOffset[] times =
        [
            DateTimeOffset.UnixEpoch, now.AddDays(-1), now,
            DateTimeOffset.Parse("2120-01-01T00:00:00Z", CultureInfo.InvariantCulture),
            DateTimeOffset.Parse("2149-06-06T23:59:59Z", CultureInfo.InvariantCulture),
        ];
        await store.AppendAsync(times.Select(Event).ToList(), Ct);
        await store.AppendAsync(times.Select((t, i) => Span(t, $"{i + 1:x16}")).ToList(), Ct);

        // Each table: the times of its rows left after merges (TTL included).
        async Task AssertRemaining(IEnumerable<DateTimeOffset> expected)
        {
            await ch.ExecuteNonQueryAsync("OPTIMIZE TABLE events FINAL", null, null, Ct);
            await ch.ExecuteNonQueryAsync("OPTIMIZE TABLE spans FINAL", null, null, Ct);
            var ticks = expected.Select(t => t.UtcTicks / 10).Order().ToArray();
            Assert.Equal(ticks, (await store.SearchAsync(new EventSearch { Limit = 100 }, Ct)).Select(e => e.Timestamp.UtcTicks / 10).Order().ToArray());
            Assert.Equal(ticks, (await store.GetTraceAsync(TraceId, cancellationToken: Ct)).Select(s => s.Start.UtcTicks / 10).Order().ToArray());
        }

        // Longer than the time since 1970: the cutoff is before every partition (and the expiry past 2106).
        var longest = TimeSpan.FromDays(TellTail.Data.Retention.RetentionSettings.MaxDays);
        var result = await store.ApplyRetentionAsync(new RetentionPolicy(longest, longest), now, Ct);
        Assert.Equal((0, 0L), (result.SegmentsDeleted, result.RowsDeleted));
        await AssertRemaining(times);

        // A short limit removes the old rows (by partition or TTL), never the ones stored after 2106.
        await store.ApplyRetentionAsync(new RetentionPolicy(TimeSpan.FromHours(12), TimeSpan.FromHours(12)), now, Ct);
        await AssertRemaining(times.Skip(2));
    }

    [Fact]
    public async Task Retention_drops_whole_days_before_the_cutoff()
    {
        var server = fixture.Server(out _);
        var store = server.Services.GetRequiredService<ClickHouseEventStore>();
        // A month ahead, at noon: the TTL this retention sets runs on the server's clock, so a row that is "7 days and an
        // hour old" here must not be past it in real time, or a TTL merge removes it before the counts below.
        var now = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(30).AddHours(12), TimeSpan.Zero);
        await store.AppendAsync([Event(now.AddDays(-9)), Event(now.AddDays(-8)), Event(now.AddDays(-8)), Event(now.AddDays(-7).AddHours(-1)), Event(now)], Ct);
        await store.AppendAsync([Span(now.AddDays(-3), "0000000000000001"), Span(now.AddDays(-2), "0000000000000002"), Span(now, "0000000000000003")], Ct);

        var result = await store.ApplyRetentionAsync(new RetentionPolicy(TimeSpan.FromDays(7), null), now, Ct);

        // The days 9 and 8 days back go; 7 days back holds 11:00 (expired) but the day reaches past the 12:00 cutoff, so it stays.
        Assert.Equal((now.AddDays(-7), 2, 3L, (DateTimeOffset?)null), (result.EventsCutoff, result.SegmentsDeleted, result.RowsDeleted, result.SpansCutoff));
        Assert.Equal(2, (await store.SearchAsync(new EventSearch(), Ct)).Count);
        Assert.Equal(3, (await store.GetTraceAsync(TraceId, cancellationToken: Ct)).Count);

        // Spans go by their own cutoff: the day 3 days back only.
        result = await store.ApplyRetentionAsync(new RetentionPolicy(null, TimeSpan.FromDays(2)), now, Ct);
        Assert.Equal(((DateTimeOffset?)null, 1, 1L, now.AddDays(-2)), (result.EventsCutoff, result.SegmentsDeleted, result.RowsDeleted, result.SpansCutoff));
        Assert.Equal((0L, 1L), (result.EventsDeleted, result.SpansDeleted));
        Assert.Equal(["0000000000000002", "0000000000000003"], (await store.GetTraceAsync(TraceId, cancellationToken: Ct)).Select(s => s.SpanId));
        Assert.Equal(RetentionResult.Nothing, await store.ApplyRetentionAsync(RetentionPolicy.KeepForever, now, Ct));

        var storage = await server.CreateAuthenticatedClient().GetFromJsonAsync<StorageDto>("/api/admin/storage", Ct);
        Assert.Equal((2L, 0L, 0), (storage!.TotalRows, storage.HotRows, storage.SegmentCount));
        Assert.Equal((2L, 0L, 0), (storage.Spans.TotalRows, storage.Spans.HotRows, storage.Spans.SegmentCount));
        Assert.True(storage.Spans.TotalBytes > 0);
    }

    private static async Task PostAsync(HttpClient client, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        (await client.PostAsync("/api/ingest/json", content, Ct)).EnsureSuccessStatusCode();
    }

    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    private static Span Span(DateTimeOffset start, string spanId) => new()
    {
        TraceId = TraceId,
        SpanId = spanId,
        Name = "work",
        Kind = SpanKinds.Internal,
        Start = start,
        DurationNs = 1000,
        Status = SpanStatuses.Unset,
        IngestedAt = start,
    };

    [Fact]
    public async Task A_cancelled_query_is_killed_on_the_server()
    {
        using var client = fixture.Client("default");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var queryId = Guid.NewGuid().ToString();
        cancel.CancelAfter(TimeSpan.FromMilliseconds(500));

        // Minutes of work; dropping the HTTP request alone leaves it running.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClickHouseEventStore.ReadAsync(
            client, client, "SELECT count() FROM numbers(100000000000) WHERE sipHash64(number) = 0", null, r => r.ReadAsync(cancel.Token), cancel.Token, queryId));

        await AssertStoppedAsync(queryId);
    }

    [Fact]
    public async Task A_query_cancelled_while_its_rows_stream_is_killed_on_the_server()
    {
        using var client = fixture.Client("default");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var queryId = Guid.NewGuid().ToString();

        // One row per block, half a second each: the response starts long before the query ends.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClickHouseEventStore.ReadAsync(
            client,
            client,
            "SELECT sleepEachRow(0.5) FROM numbers(120) SETTINGS max_block_size = 1, output_format_parallel_formatting = 0",
            null,
            async reader =>
            {
                Assert.True(await reader.ReadAsync(cancel.Token));
                await cancel.CancelAsync();
                return await reader.ReadAsync(cancel.Token);
            },
            cancel.Token,
            queryId));

        await AssertStoppedAsync(queryId);
    }

    [Fact]
    public async Task A_query_the_connection_timeout_cuts_off_is_killed_on_the_server()
    {
        // The connection string's own timeout, shorter than Query:Timeout: the request token never cancels. The store's
        // kill client keeps a timeout of its own.
        var connectionString = fixture.ConnectionString("default") + ";Timeout=1";
        Assert.Equal(TimeSpan.FromSeconds(1), new ClickHouseClientSettings(connectionString).Timeout);
        using var store = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connectionString }, Ct);
        var queryId = Guid.NewGuid().ToString();

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => store.ReadAsync(
            "SELECT count() FROM numbers(100000000000) WHERE sipHash64(number) = 0", null, r => r.ReadAsync(Ct), Ct, queryId));

        // A query timeout (a 503 at the query endpoints), not the HTTP client's cancellation.
        Assert.Equal(TimeSpan.FromSeconds(1), Assert.IsType<QueryTimeoutException>(failure).Timeout);
        await AssertStoppedAsync(queryId);
        using var ch = fixture.Client("default");
        await ch.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, Ct);
        Assert.Equal("1", (await Row(ch, $"SELECT count() FROM system.query_log WHERE query_id = '{queryId}' AND type = 'QueryStart'"))[0]!.ToString());
    }

    [Fact]
    public async Task Query_settings_go_with_reads_not_writes_and_the_stores_own_win()
    {
        var options = new ClickHouseOptions
        {
            ConnectionString = fixture.ConnectionString("q" + Guid.NewGuid().ToString("N")),
            QuerySettings =
            {
                ["MAX_THREADS"] = "3", ["max_execution_time"] = "120", ["max_query_size"] = "1000", ["max_memory_usage"] = "3000000000",
                ["SQL_TenantId"] = "acme", // a user-defined setting (this server's prefix), case kept
                ["additional_table_filters"] = "{}", // empty: filters nothing, so the startup check lets it be
            },
        };
        using var store = await ClickHouseEventStore.OpenAsync(options, Ct);

        // The memory cap spilling is sized against is read under them, and so are the threads: the spill thread cap
        // (at least 4) is sent only where the user's max_threads is higher, so an operator's 3 stays in charge.
        Assert.Equal(3_000_000_000, store.QueryMemoryLimit);
        Assert.Equal(3, store.ServerThreads);
        Assert.True(store.SpillThreadCap(512L * 1024 * 1024) > store.ServerThreads);
        var sent = await store.ReadAsync(
            "SELECT toString(getSetting('max_threads')), toString(getSetting('max_execution_time')), toString(getSetting('max_query_size')), toString(getSetting('SQL_TenantId'))", null,
            async r =>
            {
                Assert.True(await r.ReadAsync(Ct));
                return (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3));
            },
            Ct);
        Assert.Equal(("3", "120", ClickHouseEventStore.MaxReadQuerySize.ToString(CultureInfo.InvariantCulture), "acme"), sent);

        // As the requests carry them: on a search, not on an insert.
        var requests = new List<(string Path, string Query)>();
        using var hooked = ClickHouseEventStore.Connect(options.ConnectionString + ";Compression=false", request =>
        {
            lock (requests)
            {
                requests.Add((request.RequestUri!.AbsolutePath, request.RequestUri.Query));
            }
        });
        hooked.QuerySettings = options.QuerySettings;
        await hooked.AppendAsync([Event(DateTimeOffset.UtcNow)], Ct);
        var inserts = requests.Count;
        Assert.Single(await hooked.SearchAsync(new EventSearch(), Ct));
        Assert.All(requests.Take(inserts), r => Assert.DoesNotContain("max_threads", r.Query, StringComparison.Ordinal));
        Assert.Contains(requests.Skip(inserts), r => r.Query.Contains("max_threads=3", StringComparison.Ordinal));
    }

    [Fact]
    public void The_query_settings_reach_the_store()
    {
        var store = fixture.Server(out _, new Dictionary<string, string>
        {
            ["Storage:ClickHouse:QuerySettings:max_threads"] = "2",
            ["Storage:ClickHouse:QuerySettings:priority"] = "5",
        }).Services.GetRequiredService<ClickHouseEventStore>();

        Assert.Equal([("max_threads", "2"), ("priority", "5")], store.QuerySettings.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => (s.Key, s.Value)));
    }

    [Fact]
    public async Task A_read_stopped_at_the_operators_execution_time_is_a_query_timeout_and_one_past_its_memory_cap_too_large()
    {
        var options = new ClickHouseOptions
        {
            ConnectionString = fixture.ConnectionString("q" + Guid.NewGuid().ToString("N")),
            QuerySettings = { ["max_execution_time"] = "1", ["max_memory_usage"] = "20000000" },
        };
        using var store = await ClickHouseEventStore.OpenAsync(options, Ct);
        static async Task<int> Drain(System.Data.Common.DbDataReader reader)
        {
            while (await reader.ReadAsync(Ct))
            {
            }

            return 0;
        }

        // max_execution_time: as Query:Timeout (503 query_timeout), saying how long it was, whether ClickHouse stops it
        // before any rows (the driver has its code) or after some were sent (the code is only in the message).
        foreach (var sql in new[]
        {
            "SELECT sum(sleepEachRow(0.5)) FROM numbers(20) SETTINGS max_block_size = 1",
            "SELECT sleepEachRow(0.5) FROM numbers(20) SETTINGS max_block_size = 1",
        })
        {
            var timedOut = await Assert.ThrowsAsync<QueryTimeoutException>(() => store.ReadAsync(sql, null, Drain, Ct));
            Assert.Equal(TimeSpan.FromSeconds(1), timedOut.Timeout);
            Assert.Equal(TimeSpan.FromSeconds(1), store.QueryExecutionTimeLimit);
            Assert.Equal(159, ClickHouseEventStore.ServerErrorCode(Assert.IsType<ClickHouseServerException>(timedOut.InnerException)));
        }

        // max_memory_usage: the store passes it on (its spill retries look for it), the query endpoints answer it as too large.
        var memory = await Assert.ThrowsAsync<ClickHouseServerException>(
            () => store.ReadAsync("SELECT groupArray(number) FROM numbers(10000000)", null, Drain, Ct));
        Assert.Equal(241, ClickHouseEventStore.ServerErrorCode(memory));
        await using var server = TellTailFactory.With(new Dictionary<string, string>(), services => services.ReadEventsWith(_ => new Refusing(memory)));
        var refused = await server.CreateAuthenticatedClient().GetAsync("/api/events", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal((QueryLimits.RangeCode, "Query too large"), (problem.GetProperty("code").GetString(), problem.GetProperty("title").GetString()));
        Assert.DoesNotContain("groupArray", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // The user's memory (other queries' too) used up: busy, try again, not too large.
        var userOptions = new ClickHouseOptions
        {
            ConnectionString = fixture.ConnectionString("q" + Guid.NewGuid().ToString("N")),
            QuerySettings = { ["max_memory_usage_for_user"] = "20000000" },
        };
        using var userStore = await ClickHouseEventStore.OpenAsync(userOptions, Ct);
        var userMemory = await Assert.ThrowsAsync<ClickHouseServerException>(
            () => userStore.ReadAsync("SELECT groupArray(number) FROM numbers(10000000)", null, Drain, Ct));
        Assert.Equal(241, ClickHouseEventStore.ServerErrorCode(userMemory));
        await using var busyServer = TellTailFactory.With(new Dictionary<string, string>(), services => services.ReadEventsWith(_ => new Refusing(userMemory)));
        var busy = await busyServer.CreateAuthenticatedClient().GetAsync("/api/events", Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
        Assert.Equal(QueryLimits.BusyCode, (await busy.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        Assert.Equal(TimeSpan.FromSeconds(5), busy.Headers.RetryAfter?.Delta);
    }

    private sealed class Refusing(Exception failure) : IEventQuery
    {
        public Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default) =>
            Task.FromException<IReadOnlyList<LogEvent>>(failure);

        public Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default) =>
            Task.FromException<AggregateResult>(failure);

        public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
            Task.FromException<PropertyCatalog>(failure);
    }

    [Fact]
    public async Task A_profile_in_the_query_settings_doesnt_undo_the_explicit_ones()
    {
        var database = "q" + Guid.NewGuid().ToString("N");
        var profile = "p370_" + Guid.NewGuid().ToString("N")[..8];
        using (var admin = new ClickHouseClient(fixture.ConnectionString("default")))
        {
            await admin.ExecuteNonQueryAsync($"CREATE SETTINGS PROFILE {profile} SETTINGS max_threads = 7, max_execution_time = 99", null, null, Ct);
        }

        // In configuration's order: the explicit setting sorts before the profile.
        var options = new ClickHouseOptions { ConnectionString = fixture.ConnectionString(database), QuerySettings = { ["max_threads"] = "2", ["profile"] = profile } };
        using var store = await ClickHouseEventStore.OpenAsync(options, Ct);
        var sent = await store.ReadAsync(
            "SELECT toString(getSetting('max_threads')), toString(getSetting('max_execution_time'))", null,
            async r =>
            {
                Assert.True(await r.ReadAsync(Ct));
                return (r.GetString(0), r.GetString(1));
            },
            Ct);

        Assert.Equal(("2", "99"), sent);
        Assert.Equal(TimeSpan.FromSeconds(99), store.QueryExecutionTimeLimit);

        // A profile that makes reads stop short without an error fails the store, as naming the setting outright does.
        var cutting = "p370_" + Guid.NewGuid().ToString("N")[..8];
        using (var admin = new ClickHouseClient(fixture.ConnectionString("default")))
        {
            await admin.ExecuteNonQueryAsync($"CREATE SETTINGS PROFILE {cutting} SETTINGS group_by_overflow_mode = 'any', additional_result_filter = '1 = 1'", null, null, Ct);
        }

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => ClickHouseEventStore.OpenAsync(
            new ClickHouseOptions { ConnectionString = fixture.ConnectionString(database), QuerySettings = { ["profile"] = cutting } }, Ct));
        Assert.Contains("group_by_overflow_mode=any", refused.Message, StringComparison.Ordinal);
        Assert.Contains("additional_result_filter=", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_memory_cap_too_low_for_any_read_names_itself_as_the_store_opens()
    {
        var options = new ClickHouseOptions
        {
            ConnectionString = fixture.ConnectionString("q" + Guid.NewGuid().ToString("N")),
            // Every allocation tracked, so the tiny read the check makes reaches the cap.
            QuerySettings = { ["max_memory_usage"] = "1", ["max_untracked_memory"] = "0", ["max_threads"] = "2" },
        };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ClickHouseEventStore.OpenAsync(options, Ct));

        Assert.Contains("may be too low (max_memory_usage)", failure.Message, StringComparison.Ordinal);
        Assert.Equal(241, ClickHouseEventStore.ServerErrorCode(Assert.IsType<ClickHouseServerException>(failure.InnerException)));
    }

    [Fact]
    public void Query_settings_that_cut_results_short_or_are_not_names_are_refused()
    {
        var options = new ClickHouseOptions
        {
            ConnectionString = "Host=localhost",
            QuerySettings =
            {
                ["max_threads"] = "4", ["timeout_overflow_mode"] = "Break", ["group_by_overflow_mode"] = "any", ["read_overflow_mode"] = "throw",
                ["LIMIT"] = "100", ["max threads"] = "4", ["timeout_overflow_mode_leaf"] = "break", ["additional_result_filter"] = "level != 'Debug'",
                ["additional_table_filters"] = "{}", ["DATABASE"] = "other", ["param_from"] = "1", ["quota_key"] = "acme", ["stacktrace"] = "1",
            },
        };

        var problems = options.Validate().ToList();

        Assert.Contains(problems, p => p.Contains("timeout_overflow_mode=Break", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("group_by_overflow_mode=any", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains(": limit would cut", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("timeout_overflow_mode_leaf=break", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("additional_result_filter would leave rows out", StringComparison.Ordinal));
        Assert.DoesNotContain(problems, p => p.Contains("additional_table_filters", StringComparison.Ordinal));
        Assert.DoesNotContain(problems, p => p.Contains("read_overflow_mode", StringComparison.Ordinal) || p.Contains("max_threads", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("'max threads'", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains(": database is a parameter of ClickHouse's HTTP interface", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains(": param_from is a parameter", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains(": stacktrace is a parameter", StringComparison.Ordinal));
        Assert.DoesNotContain(problems, p => p.Contains("quota_key", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("no_such_setting_370", "1", "no_such_setting_370")]
    [InlineData("profile", "no_such_profile_370", "no_such_profile_370")]
    public async Task A_query_setting_clickhouse_refuses_fails_the_store_as_it_opens(string name, string value, string named)
    {
        var options = new ClickHouseOptions { ConnectionString = fixture.ConnectionString("q" + Guid.NewGuid().ToString("N")), QuerySettings = { [name] = value } };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ClickHouseEventStore.OpenAsync(options, Ct));

        Assert.StartsWith("ClickHouse refused Storage:ClickHouse:QuerySettings", failure.Message, StringComparison.Ordinal);
        Assert.Contains(named, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_retention_pass_restarts_ttl_merges_a_crash_left_stopped()
    {
        // Stores without a server, whose startup retention pass would change the TTL.
        var options = new ClickHouseOptions { ConnectionString = fixture.ConnectionString("r" + Guid.NewGuid().ToString("N")) };
        using var store = await ClickHouseEventStore.OpenAsync(options, Ct);
        using var ch = new ClickHouseClient(options.ConnectionString);
        await ch.ExecuteNonQueryAsync("ALTER TABLE events MODIFY SETTING merge_with_ttl_timeout = 0", null, null, Ct);

        // One hour's TTL; the rows are past it, on the same day as the cutoff passed in, so no partition is dropped.
        var policy = new RetentionPolicy(TimeSpan.FromHours(1), null);
        var day = DateTimeOffset.UtcNow.AddHours(-3).UtcDateTime.Date;
        var at = new DateTimeOffset(day, TimeSpan.Zero);
        await store.ApplyRetentionAsync(policy, at.AddHours(2), Ct);

        // A process (this one before a restart, or another node) crashed while changing the TTL: merges stay stopped
        // until ClickHouse restarts.
        await ch.ExecuteNonQueryAsync("SYSTEM STOP TTL MERGES events", null, null, Ct);
        await store.AppendAsync([Event(at), Event(at.AddMinutes(1))], Ct);
        await ch.ExecuteNonQueryAsync("OPTIMIZE TABLE events FINAL", null, null, Ct);
        Assert.Equal(2, (await store.SearchAsync(new EventSearch(), Ct)).Count);

        // The next pass, by a restarted process or this one, changes no TTL but starts the merges.
        using var restarted = await ClickHouseEventStore.OpenAsync(options, Ct);
        var result = await restarted.ApplyRetentionAsync(policy, at.AddHours(2), Ct);
        Assert.Equal(0, result.SegmentsDeleted);
        await ch.ExecuteNonQueryAsync("OPTIMIZE TABLE events FINAL", null, null, Ct);
        Assert.Empty(await restarted.SearchAsync(new EventSearch(), Ct));

        // Again, with the store that already ran a pass (e.g. a node leading again after another crashed).
        await ch.ExecuteNonQueryAsync("SYSTEM STOP TTL MERGES events", null, null, Ct);
        await store.AppendAsync([Event(at.AddMinutes(2))], Ct);
        await store.ApplyRetentionAsync(policy, at.AddHours(2), Ct);
        await ch.ExecuteNonQueryAsync("OPTIMIZE TABLE events FINAL", null, null, Ct);
        Assert.Empty(await store.SearchAsync(new EventSearch(), Ct));
    }

    [Fact]
    public async Task A_retention_pass_leaves_ttl_merges_stopped_while_a_ttl_change_is_running()
    {
        var options = new ClickHouseOptions { ConnectionString = fixture.ConnectionString("r" + Guid.NewGuid().ToString("N")) };
        using var store = await ClickHouseEventStore.OpenAsync(options, Ct);
        using var ch = new ClickHouseClient(options.ConnectionString);
        await ch.ExecuteNonQueryAsync("ALTER TABLE events MODIFY SETTING merge_with_ttl_timeout = 0", null, null, Ct);
        var policy = new RetentionPolicy(TimeSpan.FromHours(1), null);
        var at = new DateTimeOffset(DateTimeOffset.UtcNow.AddHours(-3).UtcDateTime.Date, TimeSpan.Zero);
        await store.ApplyRetentionAsync(policy, at.AddHours(2), Ct);

        // Stands in for a TTL change (this node's or another's) that stopped the merges and is still running: its
        // materialize waits behind a mutation that keeps failing.
        await ch.ExecuteNonQueryAsync("SYSTEM STOP TTL MERGES events", null, null, Ct);
        await store.AppendAsync([Event(at)], Ct);
        await ch.ExecuteNonQueryAsync("ALTER TABLE events UPDATE message = toString(throwIf(1)) WHERE 1", null, null, Ct);
        await ch.ExecuteNonQueryAsync("ALTER TABLE events MATERIALIZE TTL", null, null, Ct);
        await store.ApplyRetentionAsync(policy, at.AddHours(2), Ct);
        await ch.ExecuteNonQueryAsync("OPTIMIZE TABLE events FINAL", null, null, Ct);
        Assert.Single(await store.SearchAsync(new EventSearch(), Ct));

        // Once it's done, the next pass starts them; the other mutation, still failing, doesn't hold them off.
        await ch.ExecuteNonQueryAsync(
            "KILL MUTATION WHERE database = currentDatabase() AND table = 'events' AND command LIKE '%MATERIALIZE TTL%' SYNC", null, null, Ct);
        await store.ApplyRetentionAsync(policy, at.AddHours(2), Ct);
        await ch.ExecuteNonQueryAsync("OPTIMIZE TABLE events FINAL", null, null, Ct);
        Assert.Empty(await store.SearchAsync(new EventSearch(), Ct));
    }

    // A range written again holds the groups its events have now, not ones since gone, and its rows and state replace
    // those a node whose clock ran ahead wrote (versions far past this clock).
    [Fact]
    public async Task A_rollup_range_written_again_holds_only_its_events_whatever_the_clock()
    {
        var server = fixture.Server(out var database);
        await PostAsync(
            server.CreateAuthenticatedClient(),
            """
            [
              { "timestamp": "2026-11-02T00:05:00Z", "service": "api", "message": "a" },
              { "timestamp": "2026-11-02T00:10:00Z", "service": "gone", "message": "b" },
              { "timestamp": "2026-11-02T00:15:00Z", "service": "api", "message": "c" }
            ]
            """);
        var store = server.Services.GetRequiredService<IRollupStore>();
        var shape = RollupShape.Parse("select count(*) group by @Service", TimeSpan.FromHours(1));
        var key = Guid.NewGuid();
        var from = DateTimeOffset.Parse("2026-11-02T00:00:00Z", CultureInfo.InvariantCulture);
        await store.StartRollupAsync(key, shape.Signature, from, cancellationToken: Ct);
        await store.WriteRollupAsync(new RollupWrite(key, shape, from, from.AddHours(1), Advance: true), Ct);

        using var ch = fixture.Client(database);
        await ch.ExecuteNonQueryAsync("INSERT INTO rollup_rows SELECT key, build, bucket, texts, numbers, vals, 9000000000000000000 FROM rollup_rows FINAL", null, null, Ct);
        await ch.ExecuteNonQueryAsync("INSERT INTO rollup_state (key, build, signature, watermark, version) SELECT key, build, signature, watermark, 9000000000000000000 FROM rollup_state FINAL", null, null, Ct);
        await ch.ExecuteNonQueryAsync("DELETE FROM events WHERE service = 'gone'", null, null, Ct);

        await store.WriteRollupAsync(new RollupWrite(key, shape, from, from.AddHours(1), Advance: false), Ct);
        await store.AdvanceRollupAsync(key, from.AddHours(1), from.AddHours(2), Ct);

        Assert.Equal(from.AddHours(2), (await store.ListRollupsAsync(Ct))[key].Watermark);
        var rows = await Row(ch, $"SELECT groupArray(assumeNotNull(texts[1])), groupArray(assumeNotNull(vals[1])) FROM rollup_rows FINAL WHERE key = '{key}'");
        Assert.Equal(["api"], (string[])rows[0]!);
        Assert.Equal([2.0], (double[])rows[1]!);

        // Expired buckets: the floor moves first, and stays: a later, older expiry, a state written after (by a writer
        // that read it before), or a lower floor written late never move it back.
        await store.ExpireRollupAsync(key, from.AddHours(1), Ct);
        await store.ExpireRollupAsync(key, from, Ct);
        await store.AdvanceRollupAsync(key, from.AddHours(2), from.AddHours(3), Ct);
        await ch.ExecuteNonQueryAsync($"INSERT INTO rollup_floors SELECT key, build, '2026-11-02 00:00:00' FROM rollup_state FINAL WHERE key = '{key}'", null, null, Ct);
        async Task<(DateTimeOffset, DateTimeOffset?)> ProgressAsync() => (await store.ListRollupsAsync(Ct))[key] is var p ? (p.Watermark, p.Floor) : default;
        Assert.Equal((from.AddHours(3), from.AddHours(1)), await ProgressAsync());
        Assert.Equal(0UL, Convert.ToUInt64((await Row(ch, $"SELECT count() FROM rollup_rows FINAL WHERE key = '{key}'"))[0], CultureInfo.InvariantCulture));

        // Started again: with its floor from the start, or none.
        await store.StartRollupAsync(key, shape.Signature, from.AddHours(2), from.AddHours(2), Ct);
        Assert.Equal((from.AddHours(2), from.AddHours(2)), await ProgressAsync());
        await store.StartRollupAsync(key, shape.Signature, from, cancellationToken: Ct);
        Assert.Equal((from, (DateTimeOffset?)null), await ProgressAsync());
    }

    // A rollup started again in another layout, cut short before its old rows went: nothing reads those rows as the new
    // layout's, and it builds on from there.
    [Fact]
    public async Task A_rollup_start_cut_short_reads_none_of_the_old_rows()
    {
        var server = fixture.Server(out var database);
        await PostAsync(server.CreateAuthenticatedClient(), """[{ "timestamp": "2026-11-02T10:05:00Z", "service": "api", "message": "a" }]""");
        var key = Guid.NewGuid();
        var hour = TimeSpan.FromHours(1);
        var from = DateTimeOffset.Parse("2026-11-02T10:00:00Z", CultureInfo.InvariantCulture);
        var old = RollupShape.Parse("select count(*) group by @Service", hour);
        var store = server.Services.GetRequiredService<IRollupStore>();
        await store.StartRollupAsync(key, old.Signature, from, cancellationToken: Ct);
        await store.WriteRollupAsync(new RollupWrite(key, old, from, from.AddHours(2), Advance: true), Ct);

        using var cutShort = Hooked(database, body =>
        {
            if (body.Contains("DELETE FROM rollup_rows", StringComparison.Ordinal))
            {
                throw new IOException("Connection lost.");
            }
        });
        var shape = RollupShape.Parse("select count(*) group by @Level", hour);
        await Assert.ThrowsAsync<IOException>(() => cutShort.StartRollupAsync(key, shape.Signature, from, cancellationToken: Ct));

        var progress = (await store.ListRollupsAsync(Ct))[key];
        Assert.Equal((shape.Signature, from), (progress.Signature, progress.Watermark));
        Assert.False(progress.Covers(shape.Signature, from, from.AddHours(1)));
        Assert.False(progress.Covers(old.Signature, from, from.AddHours(1)));
        await store.WriteRollupAsync(new RollupWrite(key, shape, from, from.AddHours(2), Advance: true), Ct);
        Assert.Equal([1.0], await CountsAsync(store, key, shape, from, from.AddHours(2)));
    }

    // A leader that lost the lead finishes writing a range into a rollup its successor has started again, in another
    // layout, and built meanwhile: none of its rows are read, and one it wrote for late events says it failed (so they
    // are noted again).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stale_write_is_not_read_once_the_rollup_is_started_again(bool advance)
    {
        var server = fixture.Server(out var database);
        await PostAsync(server.CreateAuthenticatedClient(), """[{ "timestamp": "2026-11-02T00:05:00Z", "service": "api", "message": "a", "Bytes": 7, "Wrong": 70 }]""");
        var key = Guid.NewGuid();
        var from = DateTimeOffset.Parse("2026-11-02T00:00:00Z", CultureInfo.InvariantCulture);
        var old = RollupShape.Parse("select max(Wrong)", TimeSpan.FromHours(1));
        var shape = RollupShape.Parse("select max(Bytes)", TimeSpan.FromHours(1));
        var store = server.Services.GetRequiredService<IRollupStore>();
        await store.StartRollupAsync(key, old.Signature, from, cancellationToken: Ct);
        if (!advance)
        {
            await store.WriteRollupAsync(new RollupWrite(key, old, from, from.AddHours(1), Advance: true), Ct);
        }

        var successor = true;
        using var stale = Hooked(database, body =>
        {
            if (successor && body.Contains("INSERT INTO rollup_rows", StringComparison.Ordinal))
            {
                successor = false;
                store.StartRollupAsync(key, shape.Signature, from, cancellationToken: Ct).GetAwaiter().GetResult();
                store.WriteRollupAsync(new RollupWrite(key, shape, from, from.AddHours(1), Advance: true), Ct).GetAwaiter().GetResult();
            }
        });
        var write = stale.WriteRollupAsync(new RollupWrite(key, old, from, from.AddHours(1), advance), Ct);
        if (advance)
        {
            await write;
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => write);
        }

        Assert.False(successor);
        Assert.Equal(shape.Signature, (await store.ListRollupsAsync(Ct))[key].Signature);
        Assert.Equal([7.0], await CountsAsync(store, key, shape, from, from.AddHours(1)));

        // Nor does it write in its own layout once it reads the new one's state.
        await Assert.ThrowsAsync<InvalidOperationException>(() => stale.WriteRollupAsync(new RollupWrite(key, old, from, from.AddHours(1), Advance: false), Ct));
    }

    // A leader that stalled while starting a rollup goes on once its successor has started and built it: it says so, and
    // the successor's rows and watermark stay.
    [Fact]
    public async Task A_stale_start_changes_nothing_once_the_rollup_is_started_by_another()
    {
        var server = fixture.Server(out var database);
        await PostAsync(server.CreateAuthenticatedClient(), """[{ "timestamp": "2026-11-02T00:05:00Z", "service": "api", "message": "a", "Bytes": 7 }]""");
        var key = Guid.NewGuid();
        var from = DateTimeOffset.Parse("2026-11-02T00:00:00Z", CultureInfo.InvariantCulture);
        var shape = RollupShape.Parse("select max(Bytes)", TimeSpan.FromHours(1));
        var store = server.Services.GetRequiredService<IRollupStore>();
        var successor = true;
        using var stale = Hooked(database, body =>
        {
            // Its first write, after it read that the store has none.
            if (successor && (body.Contains("INSERT INTO", StringComparison.Ordinal) || body.Contains("DELETE FROM", StringComparison.Ordinal)))
            {
                successor = false;
                store.StartRollupAsync(key, shape.Signature, from, cancellationToken: Ct).GetAwaiter().GetResult();
                store.WriteRollupAsync(new RollupWrite(key, shape, from, from.AddHours(1), Advance: true), Ct).GetAwaiter().GetResult();
            }
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => stale.StartRollupAsync(key, shape.Signature, from, cancellationToken: Ct));

        Assert.False(successor);
        Assert.Equal(from.AddHours(1), (await store.ListRollupsAsync(Ct))[key].Watermark);
        Assert.Equal([7.0], await CountsAsync(store, key, shape, from, from.AddHours(1)));
    }

    // A store on the test's database that shows each request's body to a hook before sending it.
    private ClickHouseEventStore Hooked(string database, Action<string> sending) =>
        ClickHouseEventStore.Connect(fixture.ConnectionString(database) + ";Compression=false", request =>
        {
            if (request.Content is { } content)
            {
                content.LoadIntoBufferAsync().GetAwaiter().GetResult();
                sending(content.ReadAsStringAsync().GetAwaiter().GetResult());
            }
        });

    // The last column of the shape's own query over its rows.
    private static async Task<List<double>> CountsAsync(IRollupStore store, Guid key, RollupShape shape, DateTimeOffset from, DateTimeOffset to)
    {
        var result = await store.AggregateRollupAsync(
            new RollupAggregation
            {
                Key = key,
                Match = RollupMatcher.Match(shape.Query, shape)!,
                Events = new EventAggregation { Query = shape.Query, From = from, To = to },
                RowsFrom = from,
                RowsTo = to,
            },
            Ct);
        return [.. result.Rows.Select(r => Convert.ToDouble(r[^1], CultureInfo.InvariantCulture))];
    }

    // A leader that lost the lead finishes moving the watermark it read before its successor moved it further: the
    // successor's stays, though the stale write reaches the server last.
    [Fact]
    public async Task A_rollup_watermark_never_moves_back()
    {
        var server = fixture.Server(out var database);
        await PostAsync(server.CreateAuthenticatedClient(), """[{ "timestamp": "2026-11-02T00:05:00Z", "service": "api", "message": "a" }]""");
        var key = Guid.NewGuid();
        var from = DateTimeOffset.Parse("2026-11-02T00:00:00Z", CultureInfo.InvariantCulture);
        var shape = RollupShape.Parse("select count(*)", TimeSpan.FromHours(1));
        var store = server.Services.GetRequiredService<IRollupStore>();
        await store.StartRollupAsync(key, shape.Signature, from, cancellationToken: Ct);

        var successor = true;
        using var stale = ClickHouseEventStore.Connect(fixture.ConnectionString(database) + ";Compression=false", request =>
        {
            if (successor && request.Content is { } content)
            {
                content.LoadIntoBufferAsync().GetAwaiter().GetResult();
                if (content.ReadAsStringAsync().GetAwaiter().GetResult().Contains("INSERT INTO rollup_state", StringComparison.Ordinal))
                {
                    // The successor, having read the same state, builds the hour and the next one first.
                    successor = false;
                    store.AdvanceRollupAsync(key, from, from.AddHours(2), Ct).GetAwaiter().GetResult();
                }
            }
        });
        await stale.AdvanceRollupAsync(key, from, from.AddHours(1), Ct);

        Assert.False(successor);
        Assert.Equal(from.AddHours(2), (await store.ListRollupsAsync(Ct))[key].Watermark);
    }

    // A leader that lost the lead finishes moving the watermark after its successor deleted the rollup, or started it
    // again from the same place (its rows deleted): the stale write brings back no state and claims none of the hour.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stale_advance_changes_nothing_once_the_rollup_is_deleted_or_started_again(bool restart)
    {
        var server = fixture.Server(out var database);
        await PostAsync(server.CreateAuthenticatedClient(), """[{ "timestamp": "2026-11-02T00:05:00Z", "service": "api", "message": "a" }]""");
        var key = Guid.NewGuid();
        var from = DateTimeOffset.Parse("2026-11-02T00:00:00Z", CultureInfo.InvariantCulture);
        var shape = RollupShape.Parse("select count(*)", TimeSpan.FromHours(1));
        var store = server.Services.GetRequiredService<IRollupStore>();
        await store.StartRollupAsync(key, shape.Signature, from, cancellationToken: Ct);

        var successor = true;
        using var stale = ClickHouseEventStore.Connect(fixture.ConnectionString(database) + ";Compression=false", request =>
        {
            if (successor && request.Content is { } content)
            {
                content.LoadIntoBufferAsync().GetAwaiter().GetResult();
                if (content.ReadAsStringAsync().GetAwaiter().GetResult().Contains("INSERT INTO rollup_state", StringComparison.Ordinal))
                {
                    successor = false;
                    (restart ? store.StartRollupAsync(key, shape.Signature, from, cancellationToken: Ct) : store.DeleteRollupAsync(key, Ct))
                        .GetAwaiter().GetResult();
                }
            }
        });
        await stale.AdvanceRollupAsync(key, from, from.AddHours(1), Ct);

        Assert.False(successor);
        var states = await store.ListRollupsAsync(Ct);
        if (restart)
        {
            Assert.Equal(from, states[key].Watermark);
        }
        else
        {
            Assert.False(states.ContainsKey(key));
        }
    }

    // Once the events' policy is in force, a pass settles the boundaries of the policies it replaced though another
    // table's step failed: one that keeps failing doesn't keep them moving with time (holding back rollups) for good.
    [Fact]
    public async Task Retention_settles_once_the_events_policy_is_in_force_though_another_table_failed()
    {
        var server = fixture.Server(out var database);
        var client = server.CreateAuthenticatedClient();
        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 2 }, Ct)).EnsureSuccessStatusCode();
        Assert.Null((await server.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct)).Error);
        (await client.PutAsJsonAsync("/api/retention", new { }, Ct)).EnsureSuccessStatusCode();
        using var scope = server.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<RetentionSettingsService>();
        Assert.Null(Assert.Single((await settings.GetAsync(Ct)).DeletedBefore).Settled);

        var failed = false;
        using var store = ClickHouseEventStore.Connect(fixture.ConnectionString(database) + ";Compression=false", request =>
        {
            var body = "";
            if (request.Content is { } content)
            {
                content.LoadIntoBufferAsync().GetAwaiter().GetResult();
                body = content.ReadAsStringAsync().GetAwaiter().GetResult();
            }

            if ((request.RequestUri + body).Contains("spans", StringComparison.Ordinal))
            {
                failed = true;
                throw new IOException("The spans table is unreachable.");
            }
        });
        var run = await new RetentionRunner(store, server.Services.GetRequiredService<IServiceScopeFactory>(), new FailureText(), TimeProvider.System, NullLogger<RetentionRunner>.Instance)
            .RunAsync(Ct);

        Assert.True(failed);
        Assert.NotNull(run.Error);
        Assert.NotNull(Assert.Single((await settings.GetAsync(Ct)).DeletedBefore).Settled);
    }

    private async Task AssertStoppedAsync(string queryId)
    {
        using var ch = fixture.Client("default");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Convert.ToInt64((await Row(ch, $"SELECT count() FROM system.processes WHERE query_id = '{queryId}'"))[0], CultureInfo.InvariantCulture) > 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "The query is still running on the server.");
            await Task.Delay(50, Ct);
        }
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
