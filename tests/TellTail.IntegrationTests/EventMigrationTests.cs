using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Storage;
using TellTail.Core.Traces;
using TellTail.Migration.Events;
using TellTail.Query;
using TellTail.Server;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>migrate events --to clickhouse</c>: interruption and resume, idempotency, dual-write, verification and cutover, on
/// the oldest ClickHouse release the conformance suite runs on.
/// That queries return the same after a migration is <see cref="MigratedConformanceTests"/>.
/// </summary>
public sealed class EventMigrationTests(ClickHouseBackend clickHouse) : EventMigrationTests<ClickHouseBackend>(clickHouse);

/// <summary>The migration's tests on a current ClickHouse release (see <see cref="CurrentClickHouseBackend"/>; #320).</summary>
public sealed class CurrentClickHouseEventMigrationTests(CurrentClickHouseBackend clickHouse) : EventMigrationTests<CurrentClickHouseBackend>(clickHouse);

/// <summary>The migration's tests, on the ClickHouse of <typeparamref name="TBackend"/>.</summary>
public abstract class EventMigrationTests<TBackend>(TBackend clickHouse) : IClassFixture<TBackend>, IDisposable
    where TBackend : ClickHouseBackend
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-30T10:00:00Z", CultureInfo.InvariantCulture);

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-migrate-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Resumes_after_interruptions_without_duplicates_then_cuts_over()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        var password = new ClickHouseClientSettings(connection).Password;
        using var ch = clickHouse.Client(database);

        IReadOnlyList<LogEvent> embedded;
        IReadOnlyList<Span> trace;
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var store = server.Services.GetRequiredService<DuckDbEventStore>();
            var spans = server.Services.GetRequiredService<ISpanStore>();

            // Three event segments over two days (one with attributes ClickHouse's JSON functions can't parse as
            // sent), two span segments (one span stored twice by a client retry, one sent twice in one request, and, at
            // one instant (#320): one stored twice with another kind and one with another name, a copy in each segment,
            // and one twice in one segment with attributes ClickHouse can't parse, each its own), then rows left hot.
            for (var i = 0; i < 3; i++)
            {
                var at = T0.AddDays(i / 2).AddMinutes(i);
                await PostAsync(server, $$"""[{ "timestamp": "{{at:O}}", "message": "batch {{i}}" }, { "timestamp": "{{at:O}}", "message": "big {{i}}", "big": 123456789012345678901234567890 }]""");
                await store.SealAsync(Ct);
            }

            static Span Big(Span span, string value) => span with
            {
                Attributes = new Dictionary<string, JsonElement> { ["big"] = JsonDocument.Parse(value).RootElement.Clone() },
            };
            await spans.AppendAsync(
                [Span("s1", T0), Span("s2", T0.AddSeconds(1)), Span("s5", T0.AddSeconds(2)), Span("s7", T0.AddSeconds(4)),
                    Big(Span("s6", T0.AddSeconds(3)), "123456789012345678901234567890"), Big(Span("s6", T0.AddSeconds(3)), "987654321098765432109876543210")], Ct);
            await store.SealSpansAsync(Ct);
            await spans.AppendAsync(
                [Span("s2", T0.AddSeconds(1), retry: true), Span("s3", T0.AddDays(1)), Span("s4", T0), Span("s4", T0),
                    Span("s5", T0.AddSeconds(2)) with { Kind = SpanKinds.Client }, Span("s7", T0.AddSeconds(4)) with { Name = "op s7 again" }], Ct);
            await store.SealSpansAsync(Ct);
            await PostAsync(server, """[{ "message": "hot before the migration" }]""");

            // Interrupted after the first segment.
            using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
            {
                using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
                Assert.Equal(5, migration.State.Snapshot.Count);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => migration.BackfillAsync(new CancelOnReport(cancel), cancel.Token));
            }

            var status = EventMigrationStatus.Read(_dataPath)!;
            Assert.Equal((EventMigrationPhase.Backfilling, 5, 1), (status.Phase, status.SnapshotSegments, status.SegmentsCopied));

            // A crash mid-segment: some of the next segment's rows already in ClickHouse.
            var second = (await store.ListSegmentsAsync(Ct)).OrderBy(s => s.MinTimestamp).ElementAt(1);
            var secondRows = await server.Services.GetRequiredService<StoreReads>().Events.SearchAsync(
                new EventSearch { From = second.MinTimestamp, To = second.MaxTimestamp.AddTicks(10), Limit = 10 }, Ct);
            using (var target = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }, Ct))
            {
                await target.AppendAsync([secondRows[0]], Ct);
            }

            await ch.ExecuteNonQueryAsync("CREATE TABLE migration_events_leftover AS events", null, null, Ct); // not ours

            // While the migration is in progress the server writes to both stores.
            await PostAsync(server, """[{ "message": "dual-written" }]""");
            Assert.Equal(1L, await Count(ch, "SELECT count() FROM events WHERE message = 'dual-written'"));

            // Resumed while the server runs: the connection string comes from the migration's state, never printed.
            var (code, output) = await RunAsync("migrate", "events", "--to", "clickhouse");
            Assert.True(code == 0, output);
            Assert.Contains("[4/4]", output);
            Assert.Contains("--cutover", output);
            Assert.DoesNotContain(password, output);

            embedded = await server.Services.GetRequiredService<StoreReads>().Events.SearchAsync(new EventSearch { Limit = 100 }, Ct);
            trace = await server.Services.GetRequiredService<StoreReads>().Traces.GetTraceAsync(TraceId, cancellationToken: Ct);
        }

        // Server stopped: the cutover seals and copies the rest, verifies, switches.
        var (cutCode, cutOutput) = await RunAsync("migrate", "events", "--to", "clickhouse", "--connection", connection, "--cutover");
        Assert.True(cutCode == 0, cutOutput);
        Assert.Contains("Verified and switched", cutOutput);
        Assert.DoesNotContain(password, cutOutput);
        Assert.DoesNotContain("MISSING", cutOutput);
        Assert.Equal(EventMigrationPhase.CutOver, EventMigrationState.Read(_dataPath)!.Phase);

        Assert.Equal(new long[] { embedded.Count, embedded.Count }, await Counts(ch, "SELECT count(), uniqExact(id) FROM events"));
        // s5's and s7's copies, stored at the same instant, are both copied (s4's, alike in every column, too), and s6's
        // each with its own attributes, rewritten as ClickHouse stores them.
        Assert.Equal(new long[] { 12, 8 }, await Counts(ch, "SELECT count(), uniqExact(trace_id, span_id, ingested_at) FROM spans"));
        Assert.Equal(2L, await Count(ch, "SELECT uniqExact(kind) FROM spans WHERE span_id = 's5'"));
        Assert.Equal(2L, await Count(ch, "SELECT uniqExact(name) FROM spans WHERE span_id = 's7'"));
        Assert.Equal(new long[] { 2, 2, 2 }, await Counts(ch, "SELECT count(), uniqExact(attributes), countIf(isValidJSON(attributes)) FROM spans WHERE span_id = 's6'"));
        // Staging tables are gone; a table that only looks like one isn't touched.
        Assert.Equal(0L, await Count(ch, "SELECT count() FROM system.tables WHERE database = currentDatabase() AND name LIKE 'migration%' AND name != 'migration_events_leftover'"));
        Assert.Equal(1L, await Count(ch, "SELECT count() FROM system.tables WHERE database = currentDatabase() AND name = 'migration_events_leftover'"));

        // Done: a rerun refuses; the embedded files are still there.
        var (again, againOutput) = await RunAsync("migrate", "events", "--to", "clickhouse");
        Assert.Equal(1, again);
        Assert.Contains("already migrated", againOutput);
        Assert.True(File.Exists(Path.Combine(_dataPath, DuckDbEventStore.FileName)));
        Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(_dataPath, DuckDbEventStore.SegmentsFolder), "*.parquet", SearchOption.AllDirectories));

        // With no provider configured the server starts on the migrated database (not another configured one) and
        // returns what the embedded store did.
        var elsewhere = new Dictionary<string, string> { ["Storage:ClickHouse:ConnectionString"] = clickHouse.ConnectionString("elsewhere") };
        await using (var server = TellTailFactory.WithDataPath(_dataPath, elsewhere))
        {
            Assert.IsType<ClickHouseEventStore>(server.Services.GetRequiredService<IEventStore>());
            var migrated = await server.Services.GetRequiredService<StoreReads>().Events.SearchAsync(new EventSearch { Limit = 100 }, Ct);
            Assert.Equal(embedded.Select(Describe), migrated.Select(Describe));
            var big = TellTail.Query.TqlParser.Parse("big > 1");
            Assert.Equal(3, (await server.Services.GetRequiredService<StoreReads>().Events.SearchAsync(new EventSearch { Filter = big }, Ct)).Count);
            var migratedTrace = await server.Services.GetRequiredService<StoreReads>().Traces.GetTraceAsync(TraceId, cancellationToken: Ct);
            Assert.Equal(trace.Select(s => (s.SpanId, s.Kind)), migratedTrace.Select(s => (s.SpanId, s.Kind)));
            Assert.Equal(SpanKinds.Client, Assert.Single(migratedTrace, s => s.SpanId == "s5").Kind);
        }
    }

    [Fact]
    public async Task Cutover_refuses_when_counts_differ()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await PostAsync(server, $$"""[{ "timestamp": "{{T0:O}}", "message": "a" }, { "timestamp": "{{T0:O}}", "message": "b" }]""");
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        await migration.BackfillAsync(cancellationToken: Ct);

        // A row deleted from ClickHouse is copied back by the check, and stays (#334).
        await ch.ExecuteNonQueryAsync("ALTER TABLE events DELETE WHERE message = 'a' SETTINGS mutations_sync = 1", null, null, Ct);
        using var store = DuckDbEventStore.Open(_dataPath);
        var days = await migration.CutOverAsync(store, cancellationToken: Ct);
        var day = Assert.Single(days);
        Assert.Equal(("events", 2L, 2L, 1L), (day.Signal, day.Embedded, day.ClickHouse, day.Inserted));
        Assert.Equal(["a", "b"], await Strings(ch, "SELECT message FROM events ORDER BY message"));
    }

    // Counts alike, one row stored twice and another missing: the check copies the missing one first (it stays, and the
    // refusal says so) and refuses for the other.
    [Fact]
    public async Task Cutover_refuses_when_the_rows_differ_however_alike_the_counts()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await PostAsync(server, $$"""[{ "timestamp": "{{T0:O}}", "message": "a" }, { "timestamp": "{{T0:O}}", "message": "b" }]""");
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        await migration.BackfillAsync(cancellationToken: Ct);
        await ch.ExecuteNonQueryAsync("INSERT INTO events SELECT * FROM events WHERE message = 'a'", null, null, Ct);
        await ch.ExecuteNonQueryAsync("ALTER TABLE events DELETE WHERE message = 'b' SETTINGS mutations_sync = 1", null, null, Ct);

        using var store = DuckDbEventStore.Open(_dataPath);
        var failed = await Assert.ThrowsAsync<VerificationFailedException>(() => migration.CutOverAsync(store, cancellationToken: Ct));
        var day = Assert.Single(failed.Days);
        Assert.Equal(("events", 2L, 3L, 1L, 0L, 1L), (day.Signal, day.Embedded, day.ClickHouse, day.Duplicates, day.Missing, day.Inserted));
        Assert.Contains("The check had copied 1 row(s) ClickHouse lacked first (on 1 day(s)); they stay.", failed.Message);
        Assert.Equal(["a", "a", "b"], await Strings(ch, "SELECT message FROM events ORDER BY message"));
        Assert.Equal(EventMigrationPhase.Backfilling, EventMigrationState.Read(_dataPath)!.Phase);
    }

    [Fact]
    public async Task Compaction_and_rule_rewrites_pause_while_segments_are_copied_so_the_cutover_verifies()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var store = server.Services.GetRequiredService<DuckDbEventStore>();
            var client = server.CreateAuthenticatedClient();
            for (var i = 0; i < 3; i++)
            {
                var at = T0.AddMinutes(i);
                await PostAsync(server, $$"""[{ "timestamp": "{{at:O}}", "message": "info {{i}}" }, { "timestamp": "{{at:O}}", "level": "Debug", "message": "debug {{i}}" }]""");
                await store.SealAsync(Ct);
            }

            var segments = (await store.ListSegmentsAsync(Ct)).Select(s => s.Id).Order().ToList();
            (await client.PutAsJsonAsync("/api/retention", new { eventRules = new[] { new { filter = "@Level = 'Debug'", days = 1 } } }, Ct)).EnsureSuccessStatusCode();

            using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);

            // Copying: neither compaction nor the Debug rule may replace a snapshotted segment.
            Assert.True((await server.Services.GetRequiredService<SegmentCompactor>().RunAsync(Ct)).Paused);
            var run = (await (await client.PostAsync("/api/retention/run", null, Ct)).Content.ReadFromJsonAsync<RetentionRun>(Ct))!;
            Assert.Equal((0, 0), (run.SegmentsDeleted, run.SegmentsRewritten));
            Assert.Equal(segments, (await store.ListSegmentsAsync(Ct)).Select(s => s.Id).Order());

            await migration.BackfillAsync(cancellationToken: Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            var days = await migration.CutOverAsync(store, cancellationToken: Ct);
            Assert.All(days, d => Assert.Equal(d.Embedded, d.ClickHouse));
        }

        // Cut over: the embedded data is no longer migrated, so rewrites may run again.
        using var after = EventStorage.OpenEmbedded(_dataPath);
        Assert.True(after.RewritesAllowed());
    }

    [Fact]
    public async Task A_rewrite_committing_just_after_the_command_lists_the_segments_still_cuts_over_and_the_server_blocks_cutover()
    {
        // No lock spans the server and the command: a compaction that checked before the command wrote its state can
        // commit after the command listed (snapshotted) the segments. The copy skips what it replaced; the cutover
        // copies the merged segment.
        var connection = clickHouse.ConnectionString("m" + Guid.NewGuid().ToString("N"));
        using var ch = clickHouse.Client(new ClickHouseClientSettings(connection).Database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var store = server.Services.GetRequiredService<DuckDbEventStore>();
            for (var i = 0; i < 3; i++)
            {
                var at = T0.AddMinutes(i);
                await PostAsync(server, $$"""[{ "timestamp": "{{at:O}}", "message": "a {{i}}" }, { "timestamp": "{{at:O}}", "message": "b {{i}}" }]""");
                await store.SealAsync(Ct);
            }

            var rewritesAllowed = store.RewritesAllowed;
            store.RewritesAllowed = () => true; // as checked before the state file existed
            using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
            {
                Assert.Equal(3, migration.State.Snapshot.Count);
                var compaction = await server.Services.GetRequiredService<SegmentCompactor>().RunAsync(Ct);
                Assert.Equal((3, 1), (compaction.SegmentsMerged, compaction.SegmentsWritten));
                store.RewritesAllowed = rewritesAllowed;

                Assert.Equal(0, await migration.BackfillAsync(cancellationToken: Ct));
                Assert.DoesNotContain(Assert.Single(await store.ListSegmentsAsync(Ct)).Path, migration.State.Snapshot);
            }

            // A server holds the data folder: the command's cutover is refused, not run alongside it.
            var (code, output) = await RunAsync("migrate", "events", "--to", "clickhouse", "--cutover");
            Assert.Equal(1, code);
            Assert.Contains("stop the server before --cutover", output);
        }

        var (cutCode, cutOutput) = await RunAsync("migrate", "events", "--to", "clickhouse", "--cutover");
        Assert.True(cutCode == 0, cutOutput);
        Assert.DoesNotContain("MISSING", cutOutput);
        Assert.Equal(new long[] { 6, 6 }, await Counts(ch, "SELECT count(), uniqExact(id) FROM events"));
    }

    // A copy cut off mid-segment goes on in ClickHouse. The redo ends it first: it waits for its insert into the real
    // table, never stopping it, as ClickHouse 26.x may still store a stopped insert's rows after it has left the process
    // list (#334); then finds those rows there.
    [Fact]
    public async Task A_copy_cut_off_mid_segment_ends_in_ClickHouse_before_the_segment_is_redone()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await PostAsync(server, $$"""[{ "timestamp": "{{T0:O}}", "message": "a" }, { "timestamp": "{{T0:O}}", "message": "b" }]""");
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        }

        // The first attempt's inserts (tagged by their log comment) take 3 s per block before writing it.
        await ClickHouseSchema.MigrateAsync(new ClickHouseOptions { ConnectionString = connection }, Ct);
        await ch.ExecuteNonQueryAsync(
            "ALTER TABLE events ADD COLUMN slow UInt8 DEFAULT if(getSetting('log_comment') = 'first attempt', sleepEachRow(1.5), 0)", null, null, Ct);

        // Shutdown (or a client timeout) cuts the copy off while it moves the staged rows; ClickHouse goes on with it.
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        using (var first = await ClickHouseMigration.OpenAsync(_dataPath, connection + ";set_log_comment=first attempt", Ct))
        {
            var copy = first.BackfillAsync(cancellationToken: cancel.Token);
            await WaitUntilAsync(ch, "SELECT count() FROM system.processes WHERE startsWith(query, 'INSERT INTO events') AND Settings['log_comment'] = 'first attempt'", 1);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy);
        }

        // Resumed at once (the restart): the redo waits for that insert first, else both would store the rows.
        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
            Assert.Equal(0L, Assert.Single(migration.State.Copied.Values).Inserted);
            await WaitUntilAsync(ch, "SELECT count() FROM system.processes WHERE Settings['log_comment'] = 'first attempt'", 0);
            Assert.Equal((2L, 2L), await Counts(ch, "SELECT count(), uniqExact(id) FROM events") is [var rows, var ids] ? (rows, ids) : default);

            using var store = DuckDbEventStore.Open(_dataPath);
            var day = Assert.Single(await migration.CutOverAsync(store, cancellationToken: Ct));
            Assert.Equal((2L, 2L, 0L), (day.Embedded, day.ClickHouse, day.Duplicates));
        }
    }

    // Council r1 (Sol): a copy cut off while its insert runs on in ClickHouse, of a segment retention deletes before the
    // segment is redone: nothing redoes it, so the cutover itself waits for every earlier statement of the migration's
    // before it counts, then finds the insert's rows (ClickHouse's alone: a warning), and drops the copy's tables.
    [Fact]
    public async Task A_cut_off_copy_of_a_segment_retention_deleted_since_is_waited_for_by_the_cutover()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await PostAsync(server, $$"""[{ "timestamp": "{{T0:O}}", "message": "a" }, { "timestamp": "{{T0:O}}", "message": "b" }]""");
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        }

        await ClickHouseSchema.MigrateAsync(new ClickHouseOptions { ConnectionString = connection }, Ct);
        await ch.ExecuteNonQueryAsync(
            "ALTER TABLE events ADD COLUMN slow UInt8 DEFAULT if(getSetting('log_comment') = 'first attempt', sleepEachRow(1.5), 0)", null, null, Ct);
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        using (var first = await ClickHouseMigration.OpenAsync(_dataPath, connection + ";set_log_comment=first attempt", Ct))
        {
            var copy = first.BackfillAsync(cancellationToken: cancel.Token);
            await WaitUntilAsync(ch, "SELECT count() FROM system.processes WHERE startsWith(query, 'INSERT INTO events') AND Settings['log_comment'] = 'first attempt'", 1);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        using var store = DuckDbEventStore.Open(_dataPath);
        Assert.Equal(1, (await store.ApplyRetentionAsync(new RetentionPolicy(TimeSpan.FromHours(1), null), T0.AddHours(2), Ct)).SegmentsDeleted);
        Assert.Empty(migration.State.Copied);

        var day = Assert.Single(await migration.CutOverAsync(store, cancellationToken: Ct));
        Assert.Equal((0L, 2L, 2L, false), (day.Embedded, day.ClickHouse, day.Deleted, day.Failed));
        Assert.Equal(0L, await Count(ch, "SELECT count() FROM system.processes WHERE Settings['log_comment'] = 'first attempt'"));
        Assert.Equal(0L, await Count(ch, "SELECT count() FROM system.tables WHERE database = currentDatabase() AND startsWith(name, 'migration_')"));
    }

    // Council r2 (Sol): two segment files with the same rows (a rewrite's output, beside the file it retired but hadn't
    // deleted yet when the migration listed them). The first one's copy is cut off while its insert runs on in ClickHouse,
    // and the file is deleted before the backfill resumes: nothing redoes it, so the backfill waits for every earlier
    // statement of the migration's before it copies the second file, which then finds the rows there.
    [Fact]
    public async Task A_resumed_backfill_waits_for_a_cut_off_copy_of_a_segment_deleted_since()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await PostAsync(server, $$"""[{ "timestamp": "{{T0:O}}", "message": "a" }, { "timestamp": "{{T0:O}}", "message": "b" }]""");
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        }

        var retired = Assert.Single(Directory.EnumerateFiles(Path.Combine(_dataPath, DuckDbEventStore.SegmentsFolder), "seg-*.parquet", SearchOption.AllDirectories));
        File.Copy(retired, Path.Combine(Path.GetDirectoryName(retired)!, $"seg-{Guid.CreateVersion7()}.parquet"));
        await ClickHouseSchema.MigrateAsync(new ClickHouseOptions { ConnectionString = connection }, Ct);
        await ch.ExecuteNonQueryAsync(
            "ALTER TABLE events ADD COLUMN slow UInt8 DEFAULT if(getSetting('log_comment') = 'first attempt', sleepEachRow(1.5), 0)", null, null, Ct);
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        using (var first = await ClickHouseMigration.OpenAsync(_dataPath, connection + ";set_log_comment=first attempt", Ct))
        {
            Assert.Equal(2, first.State.Snapshot.Count);
            var copy = first.BackfillAsync(cancellationToken: cancel.Token);
            await WaitUntilAsync(ch, "SELECT count() FROM system.processes WHERE startsWith(query, 'INSERT INTO events') AND Settings['log_comment'] = 'first attempt'", 1);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy);
        }

        File.Delete(retired);
        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
        Assert.Equal(0L, Assert.Single(migration.State.Copied.Values).Inserted);
        Assert.Equal(new long[] { 2, 2 }, await Counts(ch, "SELECT count(), uniqExact(id) FROM events"));
    }

    [Fact]
    public async Task Checkpoints_from_before_per_day_counts_get_them_before_the_cutover_holds_ingest()
    {
        var connection = clickHouse.ConnectionString("m" + Guid.NewGuid().ToString("N"));
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await PostAsync(server, $$"""[{ "timestamp": "{{T0:O}}", "message": "a" }, { "timestamp": "{{T0.AddDays(1):O}}", "message": "b" }]""");
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            await migration.BackfillAsync(cancellationToken: Ct);
        }

        var old = EventMigrationState.Read(_dataPath)!;
        (old with { Copied = old.Copied.ToDictionary(c => c.Key, c => c.Value with { Days = null }) }).Write(_dataPath);

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            var baseline = await migration.PrepareCutOverAsync([.. old.Copied.Keys], cancellationToken: Ct, store: store);
            var days = Assert.Single(EventMigrationState.Read(_dataPath)!.Copied.Values).Days!;
            Assert.Equal([(DateOnly.FromDateTime(T0.UtcDateTime), 1L), (DateOnly.FromDateTime(T0.UtcDateTime).AddDays(1), 1L)], days.Select(d => (d.Day, d.Rows)));
            Assert.All(await migration.CutOverAsync(store, cancellationToken: Ct, baseline: baseline), d => Assert.Equal((1L, 1L), (d.Embedded, d.ClickHouse)));
        }
    }

    // #320 (council r5): the command run while the server runs fingerprints the checkpoints an earlier version wrote, so
    // the cutover (server stopped) needn't.
    [Fact]
    public async Task The_command_fingerprints_older_checkpoints_before_the_cutover()
    {
        var connection = clickHouse.ConnectionString("m" + Guid.NewGuid().ToString("N"));
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await PostAsync(server, $$"""[{ "timestamp": "{{T0:O}}", "message": "a" }]""");
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            await migration.BackfillAsync(cancellationToken: Ct);
        }

        var old = EventMigrationState.Read(_dataPath)!;
        (old with { Copied = old.Copied.ToDictionary(c => c.Key, c => c.Value with { Days = null }) }).Write(_dataPath);
        var (code, output) = await RunAsync("migrate", "events", "--to", "clickhouse");
        Assert.True(code == 0, output);
        Assert.Contains("Fingerprinted 1 segment(s)", output);
        Assert.True(Assert.Single(EventMigrationState.Read(_dataPath)!.Copied.Values).Fingerprinted);
    }

    // #320: two spans stored at one instant, differing in kind, are two rows; a third, a copy of one of them stored twice
    // in ClickHouse, fails the cutover though nothing is missing.
    [Fact]
    public async Task A_row_stored_twice_in_ClickHouse_fails_the_cutover()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await server.Services.GetRequiredService<ISpanStore>().AppendAsync([Span("s1", T0), Span("s1", T0) with { Kind = SpanKinds.Client }], Ct);
            await server.Services.GetRequiredService<DuckDbEventStore>().SealSpansAsync(Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            await migration.BackfillAsync(cancellationToken: Ct);
        }

        Assert.Equal(2L, await Count(ch, "SELECT count() FROM spans"));
        await ch.ExecuteNonQueryAsync("INSERT INTO spans SELECT * FROM spans WHERE kind = 'Server'", null, null, Ct);

        using var reopened = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        using var store = DuckDbEventStore.Open(_dataPath);
        var failed = await Assert.ThrowsAsync<VerificationFailedException>(() => reopened.CutOverAsync(store, cancellationToken: Ct));
        var day = Assert.Single(failed.Days, d => d.Signal == "spans");
        Assert.Equal((2L, 3L, 1L, 0L), (day.Embedded, day.ClickHouse, day.Duplicates, day.Missing));
        // The refusal names the row, with the copies of every row of its light key on each side (#334).
        Assert.Contains("s1", Assert.Single(day.Samples!));
        Assert.Contains("2 in the segments, 3 in ClickHouse", failed.Message);
        Assert.Contains("delete migration/clickhouse.json", failed.Recovery);
    }

    // #320 (council r3, r4): rows alike in every column within a segment (a span and a profile sample twice) are copied as
    // often as it holds them, counting the copies the table has: one left by an earlier version's move cut off before its
    // checkpoint (no checkpoint, no table of earlier copies), and those of this version's move, cut off once its rows are
    // moved. Two spans alike but for integers past 64 bits, which ClickHouse stores as one double, are two rows. Their
    // checkpoints made older (no per-day counts), the cutover counts the files again and passes.
    [Fact]
    public async Task Rows_alike_in_every_column_in_a_segment_are_copied_as_often_as_it_holds_them_through_redos_and_older_checkpoints()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        static Span Wide(Span span, string value) => span with
        {
            Attributes = new Dictionary<string, JsonElement> { ["big"] = JsonDocument.Parse(value).RootElement.Clone() },
        };
        // Attributes as ClickHouse writes them too, for the earlier version's copy.
        static Span S1() => Span("s1", T0) with { Attributes = new Dictionary<string, JsonElement> { ["k"] = JsonSerializer.SerializeToElement("v") } };
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var store = server.Services.GetRequiredService<DuckDbEventStore>();
            await server.Services.GetRequiredService<ISpanStore>().AppendAsync(
                [S1(), S1(), Wide(Span("s2", T0.AddSeconds(1)), "18446744073709551616"), Wide(Span("s2", T0.AddSeconds(1)), "18446744073709551617")], Ct);
            await store.SealSpansAsync(Ct);
            await server.Services.GetRequiredService<IProfileStore>().AppendAsync([Profile(5, ["main", "work"]), Profile(5, ["main", "work"])], Ct);
            await store.SealProfilesAsync(Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            // An earlier version's move of the span segment, cut off after one of s1's copies.
            using (var target = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }, Ct))
            {
                await target.AppendAsync([S1()], Ct);
            }

            var cut = new HashSet<string>(migration.State.Snapshot, StringComparer.Ordinal);
            Assert.Equal(2, cut.Count);
            migration.Moved = path =>
            {
                if (cut.Remove(path))
                {
                    throw new IOException("cut off");
                }
            };
            await Assert.ThrowsAsync<IOException>(() => migration.BackfillAsync(cancellationToken: Ct));
            await Assert.ThrowsAsync<IOException>(() => migration.BackfillAsync(cancellationToken: Ct));
            await migration.BackfillAsync(cancellationToken: Ct);
            Assert.Empty(cut);
        }

        Assert.Equal(2L, await Count(ch, "SELECT count() FROM spans WHERE span_id = 's1'"));
        Assert.Equal(new long[] { 2, 1 }, await Counts(ch, "SELECT count(), uniqExact(attributes) FROM spans WHERE span_id = 's2'"));
        Assert.Equal(2L, await Count(ch, "SELECT count() FROM profile_samples"));

        var old = EventMigrationState.Read(_dataPath)!;
        (old with { Copied = old.Copied.ToDictionary(c => c.Key, c => c.Value with { Days = null }) }).Write(_dataPath);
        using var reopened = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        using var embedded = DuckDbEventStore.Open(_dataPath);
        var days = await reopened.CutOverAsync(embedded, cancellationToken: Ct);
        Assert.Equal((4L, 4L, 0L, 0L), Assert.Single(days, d => d.Signal == "spans") is var s ? (s.Embedded, s.ClickHouse, s.Duplicates, s.Missing) : default);
        Assert.Equal((2L, 2L, 0L, 0L), Assert.Single(days, d => d.Signal == "profile_samples") is var p ? (p.Embedded, p.ClickHouse, p.Duplicates, p.Missing) : default);
        Assert.Equal(0L, await Count(ch, "SELECT count() FROM system.tables WHERE database = currentDatabase() AND name LIKE 'migration%'"));
    }

    // #320 (council r4, r5): a row the table has is copied already, so a row alike in every column in two segments ends as
    // one. Another row ClickHouse has on that day (one retention deleted from the embedded store after its copy, say) makes
    // the day's counts match, not its fingerprints: the cutover's check copies the second copy and only warns of the other.
    [Fact]
    public async Task The_same_row_in_two_segments_is_copied_twice_by_the_cutovers_check_whatever_the_days_counts()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var running = server.Services.GetRequiredService<DuckDbEventStore>();
            var spans = server.Services.GetRequiredService<ISpanStore>();
            await spans.AppendAsync([Span("s1", T0), Span("s2", T0)], Ct);
            await running.SealSpansAsync(Ct);
            await spans.AppendAsync([Span("s1", T0)], Ct);
            await running.SealSpansAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        Assert.Equal(2, await migration.BackfillAsync(cancellationToken: Ct));
        Assert.Equal(1L, await Count(ch, "SELECT count() FROM spans WHERE span_id = 's1'"));
        using (var target = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }, Ct))
        {
            await target.AppendAsync([Span("gone", T0)], Ct);
        }

        using var store = DuckDbEventStore.Open(_dataPath);
        var day = Assert.Single(await migration.CutOverAsync(store, cancellationToken: Ct), d => d.Signal == "spans");
        Assert.Equal((3L, 4L, 0L, 0L, 1L), (day.Embedded, day.ClickHouse, day.Duplicates, day.Missing, day.Inserted));
        Assert.Contains("2 in the segments, 1 in ClickHouse", Assert.Single(day.Samples!));
        Assert.Equal(new long[] { 2, 1 }, await Counts(ch, "SELECT countIf(span_id = 's1'), countIf(span_id = 'gone') FROM spans"));
        Assert.Equal(EventMigrationPhase.CutOver, EventMigrationState.Read(_dataPath)!.Phase);
    }

    // #320 (council r5): a live row an earlier version's copy left out, while ClickHouse has a row retention deleted from
    // the embedded store since its copy (here inserted directly) on that day. The day's counts match, its fingerprints
    // don't: the cutover, fingerprinting the older checkpoints first, copies the live row and only warns of the other, as
    // of a day only ClickHouse has rows of.
    [Fact]
    public async Task A_live_row_missing_beside_a_deleted_one_is_copied_by_the_cutover()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await server.Services.GetRequiredService<ISpanStore>().AppendAsync([Span("s1", T0), Span("s2", T0)], Ct);
            await server.Services.GetRequiredService<DuckDbEventStore>().SealSpansAsync(Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
        }

        await ch.ExecuteNonQueryAsync("ALTER TABLE spans DELETE WHERE span_id = 's1' SETTINGS mutations_sync = 1", null, null, Ct);
        using (var target = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }, Ct))
        {
            await target.AppendAsync([Span("deleted", T0), Span("old", T0.AddDays(-3))], Ct);
        }

        var old = EventMigrationState.Read(_dataPath)!;
        (old with { Copied = old.Copied.ToDictionary(c => c.Key, c => c.Value with { Days = null }) }).Write(_dataPath);

        using var reopened = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        using var store = DuckDbEventStore.Open(_dataPath);
        var days = await reopened.CutOverAsync(store, cancellationToken: Ct);
        var day = Assert.Single(days, d => d.Signal == "spans" && d.Day == DateOnly.FromDateTime(T0.UtcDateTime));
        Assert.Equal((2L, 3L, 0L, 0L, 1L), (day.Embedded, day.ClickHouse, day.Duplicates, day.Missing, day.Inserted));
        Assert.Contains("1 in the segments, 0 in ClickHouse", Assert.Single(day.Samples!));
        var deleted = Assert.Single(days, d => d.Signal == "spans" && d.Day == DateOnly.FromDateTime(T0.UtcDateTime).AddDays(-3));
        Assert.Equal((0L, 1L, false), (deleted.Embedded, deleted.ClickHouse, deleted.Failed));
        Assert.Equal(new long[] { 1, 1 }, await Counts(ch, "SELECT countIf(span_id = 's1'), countIf(span_id = 'deleted') FROM spans"));
        Assert.True(Assert.Single(EventMigrationState.Read(_dataPath)!.Copied.Values).Fingerprinted);
    }

    // #320 (council r5): ClickHouse lacks a live row but holds another with its ids and ingest time (the same row as an
    // earlier version stored it, say with other attribute text): copying it would store it twice in two forms, so the
    // cutover refuses, copying nothing, and says how to start over.
    [Fact]
    public async Task A_row_ClickHouse_holds_differently_fails_the_cutover()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await server.Services.GetRequiredService<ISpanStore>().AppendAsync([Span("s1", T0), Span("s2", T0)], Ct);
            await server.Services.GetRequiredService<DuckDbEventStore>().SealSpansAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        await migration.BackfillAsync(cancellationToken: Ct);
        await ch.ExecuteNonQueryAsync("ALTER TABLE spans DELETE WHERE span_id = 's1' SETTINGS mutations_sync = 1", null, null, Ct);
        using (var target = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }, Ct))
        {
            await target.AppendAsync([Span("s1", T0) with { Kind = SpanKinds.Client }], Ct);
        }

        using var store = DuckDbEventStore.Open(_dataPath);
        var failed = await Assert.ThrowsAsync<VerificationFailedException>(() => migration.CutOverAsync(store, cancellationToken: Ct));
        var day = Assert.Single(failed.Days, d => d.Signal == "spans");
        Assert.Equal((2L, 2L, 0L, 1L, 0L, 1L), (day.Embedded, day.ClickHouse, day.Duplicates, day.Missing, day.Inserted, day.Changed));
        Assert.Contains("1 in the segments, 1 in ClickHouse, which differ in other columns", Assert.Single(day.Samples!));
        Assert.Contains("migration/clickhouse.json", failed.Recovery);
        Assert.Equal(1L, await Count(ch, "SELECT count() FROM spans WHERE span_id = 's1'"));
        Assert.Equal(EventMigrationPhase.Backfilling, EventMigrationState.Read(_dataPath)!.Phase);
    }

    // #334 (Sol, #331 r4): two versions of a span sent in one batch (one key) whose starts fall on two days are stored in
    // two daily partitions. A move cut off once one partition committed (here the first day's version stored before it)
    // and redone, in one part or in four, stores the other version and the rest, and the first one no second time
    // (council r1, Sol: the redo has rows to insert).
    [Theory]
    [InlineData(8)]
    [InlineData(2)]
    public async Task A_redone_move_stores_each_version_of_a_key_across_days_once_whatever_its_parts(int keysPerPart)
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var first = Plain("x", T0.AddHours(-11)) with { IngestedAt = T0 };
        var second = Plain("x", T0) with { Kind = SpanKinds.Client };
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([first, second, .. Enumerable.Range(0, 6).Select(i => Plain($"f{i}", T0))], Ct);
            await store.SealSpansAsync(Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            using (var target = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }, Ct))
            {
                await target.AppendAsync([first], Ct);
            }

            migration.KeysPerPart = keysPerPart;
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
            Assert.Equal(7L, Assert.Single(migration.State.Copied.Values).Inserted);
        }

        Assert.Equal(
            new long[] { 2, 2, 6 },
            await Counts(ch, "SELECT countIf(span_id = 'x'), uniqExactIf(kind, span_id = 'x'), countIf(span_id != 'x') FROM spans"));
        using var reopened = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        using var embedded = DuckDbEventStore.Open(_dataPath);
        var day = DateOnly.FromDateTime(T0.UtcDateTime);
        Assert.Equal(
            [(day.AddDays(-1), 1L, 1L), (day, 7L, 7L)],
            (await reopened.CutOverAsync(embedded, cancellationToken: Ct)).Where(d => d.Signal == "spans").Select(d => (d.Day, d.Embedded, d.ClickHouse)));
    }

    // #334 (Sol, #331 r9): two segments of one row each, the same span (one key) with other values: each segment's copy
    // stores its own row, though ClickHouse holds a row with that key already.
    [Fact]
    public async Task Two_segments_of_one_row_each_with_one_key_and_other_values_are_both_copied()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0)], Ct);
            await store.SealSpansAsync(Ct);
            await store.AppendAsync([Plain("s1", T0) with { Kind = SpanKinds.Client, DurationNs = 2_000 }], Ct);
            await store.SealSpansAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        Assert.Equal(2, await migration.BackfillAsync(cancellationToken: Ct));
        Assert.All(migration.State.Copied.Values, c => Assert.Equal(1L, c.Inserted));
        Assert.Equal(["Client", "Server"], await Strings(ch, "SELECT kind FROM spans ORDER BY kind"));

        using var embedded = DuckDbEventStore.Open(_dataPath);
        var day = Assert.Single(await migration.CutOverAsync(embedded, cancellationToken: Ct), d => d.Signal == "spans");
        Assert.Equal((2L, 2L, 0L, 0L, 0L), (day.Embedded, day.ClickHouse, day.Duplicates, day.Missing, day.Changed));
    }

    // #334 (Opus): ClickHouse holds a live row as the segments do and, beside it, another form of it (its ids and ingest
    // time) that no copied segment held: more rows of the light key in ClickHouse than in the segments, which hold one, so
    // the cutover refuses, counting the light key's rows on each side.
    [Fact]
    public async Task A_row_ClickHouse_holds_beside_another_form_of_it_fails_the_cutover()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0), Plain("s2", T0)], Ct);
            await store.SealSpansAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        await migration.BackfillAsync(cancellationToken: Ct);
        using (var target = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }, Ct))
        {
            await target.AppendAsync([Plain("s1", T0) with { Kind = SpanKinds.Client }], Ct);
        }

        using var embedded = DuckDbEventStore.Open(_dataPath);
        var failed = await Assert.ThrowsAsync<VerificationFailedException>(() => migration.CutOverAsync(embedded, cancellationToken: Ct));
        var day = Assert.Single(failed.Days, d => d.Signal == "spans");
        Assert.Equal((2L, 3L, 0L, 0L, 1L, 0L), (day.Embedded, day.ClickHouse, day.Duplicates, day.Missing, day.Changed, day.Deleted));
        Assert.Contains("1 in the segments, 2 in ClickHouse, which differ in other columns", Assert.Single(day.Samples!));
        Assert.Contains("delete migration/clickhouse.json", failed.Recovery);
    }

    // Council r1 (Sol): many versions of one span (one key, a batch's), some missing in ClickHouse, beside a key of which
    // ClickHouse lacks a version and holds another form. The check counts a key's versions per day (not holding them all
    // at once) and the repair goes in parts of the keys: the first key's missing versions are copied, the second's isn't.
    [Fact]
    public async Task Many_versions_of_one_key_are_checked_and_repaired_in_parts_of_the_keys()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync(
                [
                    .. Enumerable.Range(0, 30).Select(i => Plain("v", T0) with { Name = $"v{i}" }),
                    Plain("w", T0) with { Name = "w0" },
                    Plain("w", T0) with { Name = "w1" },
                    .. Enumerable.Range(0, 10).Select(i => Plain($"f{i}", T0)),
                ],
                Ct);
            await store.SealSpansAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        migration.KeysPerPart = 4;
        Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));

        // Council r2 (Sol): the move inserts the one key's 30 versions a part of them at a time, as the repair does.
        await ch.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, Ct);
        var moves = await Counts(ch, """
            SELECT sum(written_rows), max(written_rows), count() FROM system.query_log
            WHERE type = 'QueryFinish' AND current_database = currentDatabase() AND match(query_id, ':move[0-9_]*$')
            """);
        Assert.Equal(42L, moves[0]);
        Assert.True(moves[1] <= 12, $"A move inserted {moves[1]} rows (of {moves[2]} moves).");
        await ch.ExecuteNonQueryAsync("ALTER TABLE spans DELETE WHERE name IN ('v0', 'v1', 'v2', 'v3', 'v4', 'w1') SETTINGS mutations_sync = 1", null, null, Ct);
        using (var target = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }, Ct))
        {
            await target.AppendAsync([Plain("w", T0) with { Name = "w2" }], Ct);
        }

        using var embedded = DuckDbEventStore.Open(_dataPath);
        var failed = await Assert.ThrowsAsync<VerificationFailedException>(() => migration.CutOverAsync(embedded, cancellationToken: Ct));
        var day = Assert.Single(failed.Days, d => d.Signal == "spans");
        Assert.Equal((42L, 42L, 0L, 1L, 5L, 1L), (day.Embedded, day.ClickHouse, day.Duplicates, day.Missing, day.Inserted, day.Changed));
        Assert.Contains("2 in the segments, 2 in ClickHouse, which differ in other columns", Assert.Single(day.Samples!));
        Assert.Equal(30L, await Count(ch, "SELECT count() FROM spans WHERE span_id = 'v'"));
    }

    // Council r2 (a flaky shutdown test on Windows): the server reads the state file (its status) while the migration
    // replaces it; neither fails for the other's sake.
    [Fact]
    public async Task The_state_file_is_read_while_it_is_replaced()
    {
        var state = new EventMigrationState { Phase = EventMigrationPhase.Backfilling, ConnectionString = "Host=localhost", StartedAt = T0, Snapshot = [] };
        state.Write(_dataPath);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var reader = Task.Run(() =>
        {
            var reads = 0;
            for (; !stop.IsCancellationRequested; reads++)
            {
                Assert.NotNull(EventMigrationState.Read(_dataPath));
            }

            return reads;
        });
        var writes = 0;
        for (; !stop.IsCancellationRequested; writes++)
        {
            (state with { Snapshot = [$"segments/events/seg-{writes}.parquet"] }).Write(_dataPath);
        }

        Assert.True(await reader > 0 && writes > 0);
    }

    // Council r2 (Neon): a profile sample's trace id NULL and empty are two rows (fingerprint rules 3): ClickHouse holds
    // the one with none (dual-written), so the copy inserts the other, not a second copy of it. A checkpoint made by
    // rules 2 is fingerprinted again.
    [Fact]
    public async Task A_profile_sample_s_empty_trace_id_is_not_taken_for_none()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var none = Profile(1, ["main"]) with { TraceId = null };
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([none, Profile(1, ["main"]) with { TraceId = "" }], Ct);
            await store.SealProfilesAsync(Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            using (var target = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }, Ct))
            {
                await target.AppendAsync([none], Ct);
            }

            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
            Assert.Equal(1L, Assert.Single(migration.State.Copied.Values).Inserted);
        }

        Assert.Equal(new long[] { 1, 1 }, await Counts(ch, "SELECT countIf(trace_id IS NULL), countIf(trace_id = '') FROM profile_samples"));
        var old = EventMigrationState.Read(_dataPath)!;
        (old with { Copied = old.Copied.ToDictionary(c => c.Key, c => c.Value with { PrintVersion = 2 }) }).Write(_dataPath);
        using var reopened = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        Assert.Equal(1, await reopened.FingerprintAsync(Ct));
        Assert.True(Assert.Single(EventMigrationState.Read(_dataPath)!.Copied.Values).Fingerprinted);
        using var embedded = DuckDbEventStore.Open(_dataPath);
        var day = Assert.Single(await reopened.CutOverAsync(embedded, cancellationToken: Ct), d => d.Signal == "profile_samples");
        Assert.Equal((2L, 2L, false), (day.Embedded, day.ClickHouse, day.Failed));
    }

    // Council r1 (Neon): two versions of a span sent in one batch (one key) on two days, both checked in one batch (the
    // first day lost another row). ClickHouse holds another form of the second day's version: the second day refuses,
    // naming the key with its rows of that day (council r2); the first day, whose rows of the key match, doesn't name it.
    [Fact]
    public async Task A_key_whose_rows_differ_on_one_of_its_days_is_named_on_that_day()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var day = DateOnly.FromDateTime(T0.UtcDateTime);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync(
                [Plain("x", T0.AddHours(-11)) with { IngestedAt = T0 }, Plain("x", T0) with { Kind = SpanKinds.Client }, Plain("f", T0.AddHours(-11))], Ct);
            await store.SealSpansAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
        await ch.ExecuteNonQueryAsync("ALTER TABLE spans DELETE WHERE span_id = 'f' SETTINGS mutations_sync = 1", null, null, Ct);
        using (var target = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }, Ct))
        {
            await target.AppendAsync([Plain("x", T0) with { Kind = SpanKinds.Producer }], Ct);
        }

        using var embedded = DuckDbEventStore.Open(_dataPath);
        var failed = await Assert.ThrowsAsync<VerificationFailedException>(() => migration.CutOverAsync(embedded, cancellationToken: Ct));
        var (first, second) = (Assert.Single(failed.Days, d => d.Day == day.AddDays(-1)), Assert.Single(failed.Days, d => d.Day == day));
        Assert.Equal((false, 1L), (first.Failed, first.Inserted));
        Assert.DoesNotContain(first.Samples ?? [], s => s.Contains("'x'", StringComparison.Ordinal));
        Assert.Equal((true, 1L), (second.Failed, second.Changed));
        Assert.Contains("1 in the segments, 2 in ClickHouse, which differ in other columns", Assert.Single(second.Samples!));
    }

    // Council r1 (Neon): the check of metric points and profile samples (their light keys and identities, a profile
    // sample named by its ids and a hash of its labels): rows lost in ClickHouse are copied again; another form of a
    // metric point beside it refuses.
    [Fact]
    public async Task Metric_points_and_profile_samples_are_checked_row_by_row_too()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var day = DateOnly.FromDateTime(T0.UtcDateTime);
        MetricPoint Point(string name, double value) => new()
        {
            Name = name,
            Type = MetricType.Sum,
            Temporality = MetricTemporalities.Cumulative,
            Monotonic = true,
            Timestamp = T0,
            StartTime = T0.AddHours(-1),
            Value = value,
            Attributes = new Dictionary<string, JsonElement> { ["k"] = JsonSerializer.SerializeToElement("v") },
            IngestedAt = T0,
        };
        var labels = new Dictionary<string, string> { ["secret"] = "do not show" };
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Point("m1", 1), Point("m2", 2), Point("m3", 3)], Ct);
            await store.AppendAsync([Profile(1, ["main"]), Profile(2, ["main", "f"]) with { Labels = labels }, Profile(3, ["g"])], Ct);
            await store.SealMetricsAsync(Ct);
            await store.SealProfilesAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        Assert.Equal(2, await migration.BackfillAsync(cancellationToken: Ct));
        await ch.ExecuteNonQueryAsync("ALTER TABLE metric_points DELETE WHERE name = 'm2' SETTINGS mutations_sync = 1", null, null, Ct);
        await ch.ExecuteNonQueryAsync("ALTER TABLE profile_samples DELETE WHERE profile_id = 'p2' SETTINGS mutations_sync = 1", null, null, Ct);
        using (var target = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }, Ct))
        {
            await target.AppendAsync([Point("m1", 7)], Ct);
        }

        using var embedded = DuckDbEventStore.Open(_dataPath);
        var failed = await Assert.ThrowsAsync<VerificationFailedException>(() => migration.CutOverAsync(embedded, cancellationToken: Ct));
        var points = Assert.Single(failed.Days, d => d.Signal == "metric_points");
        Assert.Equal((day, 3L, 4L, 1L, 1L, 0L), (points.Day, points.Embedded, points.ClickHouse, points.Inserted, points.Changed, points.Missing));
        Assert.Contains("1 in the segments, 2 in ClickHouse, which differ in other columns", Assert.Single(points.Samples!));
        var samples = Assert.Single(failed.Days, d => d.Signal == "profile_samples");
        Assert.Equal((day, 3L, 3L, 1L, false), (samples.Day, samples.Embedded, samples.ClickHouse, samples.Inserted, samples.Failed));
        var named = Assert.Single(samples.Samples!);
        Assert.StartsWith("('p2',", named);
        Assert.Contains(" labels ", named);
        Assert.DoesNotContain("do not show", named);
        Assert.EndsWith(": 1 in the segments, 0 in ClickHouse", named);
    }

    // Council r1 (Neon): a copy whose attribute rewrite fails (here its insert into the rewritten table) drops the part's
    // rewrites table, which ClickHouse holds in memory, rather than leave it until a redo; the redo copies the segment.
    [Fact]
    public async Task An_attribute_rewrite_that_fails_leaves_no_rewrites_table()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync(
                [
                    new LogEvent
                    {
                        Id = Guid.CreateVersion7(),
                        Timestamp = T0,
                        IngestedAt = T0,
                        Level = LogLevels.Information,
                        Message = "a",
                        MessageTemplate = "a",
                        TemplateHash = 1,
                        Attributes = new Dictionary<string, JsonElement> { ["big"] = JsonDocument.Parse("123456789012345678901234567890").RootElement.Clone() },
                        Resource = new Dictionary<string, string>(),
                    },
                ],
                Ct);
            await store.SealAsync(Ct);
        }

        // The first attempt's inserts of rewritten attributes (the big integer no longer there) fail; staging the file, whose
        // attributes hold it, doesn't.
        await ClickHouseSchema.MigrateAsync(new ClickHouseOptions { ConnectionString = connection }, Ct);
        await ch.ExecuteNonQueryAsync(
            "ALTER TABLE events ADD COLUMN fail UInt8 DEFAULT throwIf(getSetting('log_comment') = 'first attempt' AND NOT match(attributes, '[0-9]{20}'), 'cut off')",
            null, null, Ct);
        using (var first = await ClickHouseMigration.OpenAsync(_dataPath, connection + ";set_log_comment=first attempt", Ct))
        {
            await Assert.ThrowsAsync<ClickHouseServerException>(() => first.BackfillAsync(cancellationToken: Ct));
        }

        Assert.Equal(0L, await Count(ch, "SELECT count() FROM system.tables WHERE database = currentDatabase() AND match(name, '_fixes[0-9]+$')"));
        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
        Assert.Equal(1L, await Count(ch, "SELECT count() FROM events"));
    }

    // #334 (must-fix 1): a state an earlier version wrote may have stopped part way through any segment it hadn't
    // checkpointed, storing rows by its own rules. Taken over, each such segment is checked before it is copied: one whose
    // rows ClickHouse holds as the segment does is copied as usual; one of whose rows ClickHouse holds another form (its
    // ids and ingest time) refuses before inserting anything, saying how to start over.
    [Fact]
    public async Task Segments_an_earlier_version_may_have_copied_part_of_are_checked_before_they_are_copied()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0), Plain("s2", T0)], Ct);
            await store.SealSpansAsync(Ct);
            await store.AppendAsync([Plain("s3", T0.AddMinutes(1))], Ct);
            await store.SealSpansAsync(Ct);
        }

        using (await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
        }

        // The earlier version's state, and what its copies, cut off, stored: s1 as its segment holds it, s3 in another form.
        var state = EventMigrationState.Read(_dataPath)!;
        (state with { Format = 0 }).Write(_dataPath);
        using (var target = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }, Ct))
        {
            await target.AppendAsync([Plain("s1", T0), Plain("s3", T0.AddMinutes(1)) with { Kind = SpanKinds.Client }], Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        Assert.Equal(state.Snapshot, migration.State.Suspect);
        var refused = await Assert.ThrowsAsync<EventMigrationException>(() => migration.BackfillAsync(cancellationToken: Ct));
        Assert.Contains("in ClickHouse in another form", refused.Message);
        Assert.Contains("delete migration/clickhouse.json", refused.Message);

        var after = EventMigrationState.Read(_dataPath)!;
        Assert.Equal((EventMigrationState.CurrentFormat, 1L), (after.Format, after.Copied[state.Snapshot[0]].Inserted));
        Assert.Equal([state.Snapshot[1]], after.Suspect);
        Assert.Equal(new long[] { 1, 1, 1 }, await Counts(ch, "SELECT countIf(span_id = 's1'), countIf(span_id = 's2'), countIf(span_id = 's3') FROM spans"));
    }

    // #334: a dual-write the server gave up on (a timeout, its shutdown) runs on in ClickHouse; copying its batch's segment
    // before it lands would store its rows twice. The copy waits for it first, then finds its rows there.
    [Fact]
    public async Task A_dual_write_ClickHouse_runs_on_after_the_server_gave_up_is_waited_for_before_its_segment_is_copied()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        await ch.ExecuteNonQueryAsync(
            $"ALTER TABLE events ADD COLUMN slow UInt8 DEFAULT if(getSetting('log_comment') = '{ClickHouseMigration.DualWriteComment}', sleepEachRow(2), 0)",
            null, null, Ct);

        var batch = new LogEvent
        {
            Id = Guid.CreateVersion7(),
            Timestamp = T0,
            IngestedAt = T0,
            Level = LogLevels.Information,
            Message = "a",
            MessageTemplate = "a",
            TemplateHash = 1,
            Attributes = new Dictionary<string, JsonElement>(),
            Resource = new Dictionary<string, string>(),
        };
        using var store = DuckDbEventStore.Open(_dataPath);
        await store.AppendAsync([batch], Ct);
        await store.SealAsync(Ct);
        var path = Assert.Single(await store.ListSegmentsAsync(Ct)).Path;

        using (var target = await ClickHouseEventStore.OpenAsync(
            new ClickHouseOptions { ConnectionString = ClickHouseMigration.DualWriteConnectionString(connection) }, Ct))
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var write = target.AppendAsync([batch], cancel.Token);
            await WaitUntilAsync(
                ch, $"SELECT count() FROM system.processes WHERE query_kind = 'Insert' AND Settings['log_comment'] = '{ClickHouseMigration.DualWriteComment}'", 1);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
        }

        Assert.Equal(0L, await Count(ch, "SELECT count() FROM events"));
        Assert.Equal(1, await migration.CatchUpAsync([path], cancellationToken: Ct));
        Assert.Equal(0L, migration.State.Copied[path].Inserted);
        Assert.Equal(1L, await Count(ch, "SELECT count() FROM events"));
    }

    // #334 (Opus): the command run while the server runs saves ClickHouse's counts per day, so the cutover (server stopped)
    // counts again only the days of segments sealed since; the cutover forgets them.
    [Fact]
    public async Task The_command_saves_ClickHouses_counts_so_the_cutover_counts_only_the_days_sealed_since()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var day = DateOnly.FromDateTime(T0.UtcDateTime);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await PostAsync(server, $$"""[{ "timestamp": "{{T0:O}}", "message": "a" }, { "timestamp": "{{T0.AddDays(1):O}}", "message": "b" }]""");
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        }

        using (await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
        }

        var (code, output) = await RunAsync("migrate", "events", "--to", "clickhouse");
        Assert.True(code == 0, output);
        Assert.Contains("Counted ClickHouse's rows on 2 day(s), for the cutover.", output);
        var saved = EventMigrationState.Read(_dataPath)!.Baseline!;
        Assert.Equal([(day, 1L), (day.AddDays(1), 1L)], saved.Days["events"].Select(d => (d.Day, d.Rows)));

        // Ingest goes on, dual-written, into a segment sealed since.
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await PostAsync(server, $$"""[{ "timestamp": "{{T0.AddDays(2):O}}", "message": "c" }]""");
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        }

        var since = Convert.ToString(await ch.ExecuteScalarAsync("SELECT toString(now64(6))", null, null, Ct), CultureInfo.InvariantCulture);
        var (cutCode, cutOutput) = await RunAsync("migrate", "events", "--to", "clickhouse", "--cutover");
        Assert.True(cutCode == 0, cutOutput);
        Assert.Null(EventMigrationState.Read(_dataPath)!.Baseline);

        // ClickHouse's events counted once, on the day sealed since; never every day.
        await ch.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, Ct);
        Assert.Equal(
            new long[] { 0, 1 },
            await Counts(ch, $"""
                SELECT countIf(query LIKE '%FROM events WHERE 1 GROUP BY d%'),
                       countIf(query LIKE '%FROM events WHERE toDate(timestamp) IN (''{day.AddDays(2):yyyy-MM-dd}'') GROUP BY d%')
                FROM system.query_log
                WHERE type = 'QueryFinish' AND current_database = currentDatabase() AND event_time_microseconds >= toDateTime64('{since}', 6)
                """));
    }

    // Council r1 (Sol): a baseline the command saved may be days old. ClickHouse lost rows since (here every row): the
    // cutover counts each day's rows again, so it checks those days rather than trust the baseline, and copies the rows back.
    [Fact]
    public async Task Days_ClickHouse_lost_rows_of_since_the_saved_baseline_are_checked_again()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var day = DateOnly.FromDateTime(T0.UtcDateTime);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await PostAsync(server, $$"""[{ "timestamp": "{{T0:O}}", "message": "a" }, { "timestamp": "{{T0.AddDays(1):O}}", "message": "b" }]""");
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
            Assert.Equal(2, await migration.SaveBaselineAsync(Ct));
        }

        await ch.ExecuteNonQueryAsync("TRUNCATE TABLE events", null, null, Ct);
        using var reopened = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        using var store = DuckDbEventStore.Open(_dataPath);
        Assert.Equal(
            [(day, 1L, 1L, 1L), (day.AddDays(1), 1L, 1L, 1L)],
            (await reopened.CutOverAsync(store, cancellationToken: Ct, baseline: reopened.SavedBaseline))
                .Where(d => d.Signal == "events").Select(d => (d.Day, d.Embedded, d.ClickHouse, d.Inserted)));
        Assert.Equal(2L, await Count(ch, "SELECT count() FROM events"));
    }

    // Council r2 (Sol): after the command saved its baseline, a row in ClickHouse is changed in place (a mutation), its
    // day's row count unchanged. The cutover counts that table again in full and refuses the row stored differently,
    // rather than pass on the baseline's fingerprint; a later cutover from the baseline it saved back still refuses.
    [Fact]
    public async Task A_row_ClickHouse_changed_in_place_since_the_saved_baseline_fails_the_cutover()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0), Plain("s2", T0)], Ct);
            await store.SealSpansAsync(Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
            await migration.SaveBaselineAsync(Ct);
        }

        await ch.ExecuteNonQueryAsync("ALTER TABLE spans UPDATE name = 'changed' WHERE span_id = 's1' SETTINGS mutations_sync = 1", null, null, Ct);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var reopened = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
            using var embedded = DuckDbEventStore.Open(_dataPath);
            var failed = await Assert.ThrowsAsync<VerificationFailedException>(
                () => reopened.CutOverAsync(embedded, cancellationToken: Ct, baseline: reopened.SavedBaseline));
            var day = Assert.Single(failed.Days, d => d.Signal == "spans");
            Assert.Equal((2L, 2L, 1L, 1L), (day.Embedded, day.ClickHouse, day.Missing, day.Changed));
        }
    }

    // Council r3 (Opus): after the command saved its baseline, a mutation changes one day's part and fails on the other's,
    // and is then ended (KILL MUTATION drops it from system.mutations; the part it rewrote stays). The cutover counts the
    // day it changed again (its version rose) and refuses the row stored differently.
    [Fact]
    public async Task A_mutation_ended_part_way_since_the_saved_baseline_fails_the_cutover()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var day = DateOnly.FromDateTime(T0.UtcDateTime);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0.AddDays(-1)), Plain("s2", T0)], Ct);
            await store.SealSpansAsync(Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
            await migration.SaveBaselineAsync(Ct);
        }

        await ch.ExecuteNonQueryAsync("ALTER TABLE spans UPDATE name = if(span_id = 's2', toString(throwIf(1, 'held')), 'changed') WHERE 1", null, null, Ct);
        await WaitUntilAsync(ch, "SELECT count() FROM spans WHERE name = 'changed'", 1);
        await ch.ExecuteNonQueryAsync("KILL MUTATION WHERE database = currentDatabase() AND table = 'spans' SYNC", null, null, Ct);
        Assert.Equal(0L, await Count(ch, "SELECT count() FROM system.mutations WHERE database = currentDatabase()"));

        using var reopened = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        using var embedded = DuckDbEventStore.Open(_dataPath);
        var failed = await Assert.ThrowsAsync<VerificationFailedException>(
            () => reopened.CutOverAsync(embedded, cancellationToken: Ct, baseline: reopened.SavedBaseline));
        var changed = Assert.Single(failed.Days, d => d.Failed);
        Assert.Equal(("spans", day.AddDays(-1), 1L, 1L), (changed.Signal, changed.Day, changed.Missing, changed.Changed));
    }

    // Council r3 (Sol): a mutation ClickHouse still runs (here one failing on every part, retried) may change rows after
    // the check, or have changed some since a saved baseline: the cutover refuses, naming it, until it ends.
    [Fact]
    public async Task A_mutation_ClickHouse_still_runs_refuses_the_cutover()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0)], Ct);
            await store.SealSpansAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
        await ch.ExecuteNonQueryAsync("ALTER TABLE spans UPDATE name = concat(name, toString(throwIf(span_id != '', 'held'))) WHERE 1", null, null, Ct);
        using var embedded = DuckDbEventStore.Open(_dataPath);
        var refused = await Assert.ThrowsAsync<RetryableMigrationException>(() => migration.CutOverAsync(embedded, cancellationToken: Ct));
        Assert.Contains("still running a mutation of the spans table", refused.Message);
        Assert.Equal(EventMigrationPhase.Backfilling, EventMigrationState.Read(_dataPath)!.Phase);

        // The UI's cutover refuses before its checks (council r4, Neon): it would count the table again holding ingest.
        var paths = migration.State.Snapshot.ToList();
        refused = await Assert.ThrowsAsync<RetryableMigrationException>(() => migration.PrepareCutOverAsync(paths, cancellationToken: Ct, store: embedded));
        Assert.Contains("still running a mutation of the spans table", refused.Message);

        // The command it names ends that mutation only (council r4, Opus: mutation ids repeat across tables and databases).
        var kill = Regex.Match(refused.Message, @"KILL MUTATION WHERE [^)]*").Value;
        Assert.StartsWith($"KILL MUTATION WHERE database = '{database}' AND table = 'spans' AND mutation_id = 'mutation_", kill);
        await ch.ExecuteNonQueryAsync(kill + " SYNC", null, null, Ct);
        Assert.Single(await migration.CutOverAsync(embedded, cancellationToken: Ct), d => d.Signal == "spans");
    }

    // Council r4 (Opus): a mutation runs while the command saves its baseline. It has rewritten one of the day's parts
    // (raising the day's version to its own) and changes the other after the count, which leaves the day's version as it
    // was saved. The baseline keeps no versions of that table, so the cutover counts it in full and refuses the row changed.
    [Fact]
    public async Task A_mutation_running_while_the_baseline_is_saved_has_its_table_counted_in_full()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var day = DateOnly.FromDateTime(T0.UtcDateTime);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0)], Ct);
            await store.SealSpansAsync(Ct);
            await store.AppendAsync([Plain("s2", T0.AddMinutes(1))], Ct);
            await store.SealSpansAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        // The day's two parts (a copy each) kept apart, and the mutation's failing part retried without delay.
        await ch.ExecuteNonQueryAsync(
            "ALTER TABLE spans MODIFY SETTING max_bytes_to_merge_at_max_space_in_pool = 1, max_postpone_time_for_failed_mutations_ms = 0", null, null, Ct);
        Assert.Equal(2, await migration.BackfillAsync(cancellationToken: Ct));
        Assert.Equal(2L, await Count(ch, "SELECT count() FROM system.parts WHERE database = currentDatabase() AND table = 'spans' AND active"));

        var until = await Count(ch, "SELECT toUnixTimestamp(now()) + 15");
        await ch.ExecuteNonQueryAsync(
            $"ALTER TABLE spans UPDATE name = if(span_id = 's2', concat('changed', toString(throwIf(now() < toDateTime({until})))), name) WHERE 1",
            null, null, Ct);
        await WaitUntilAsync(ch, "SELECT sum(parts_to_do) FROM system.mutations WHERE database = currentDatabase() AND NOT is_done", 1);
        await migration.SaveBaselineAsync(Ct);
        Assert.Equal(0L, await Count(ch, "SELECT count() FROM spans WHERE name = 'changed0'"));
        var saved = EventMigrationState.Read(_dataPath)!.Baseline!.Versions!;
        Assert.True(saved.ContainsKey("events") && !saved.ContainsKey("spans"));

        await WaitUntilAsync(ch, "SELECT count() FROM spans WHERE name = 'changed0'", 1);
        using var embedded = DuckDbEventStore.Open(_dataPath);
        var failed = await Assert.ThrowsAsync<VerificationFailedException>(
            () => migration.CutOverAsync(embedded, cancellationToken: Ct, baseline: migration.SavedBaseline));
        var changed = Assert.Single(failed.Days, d => d.Failed);
        Assert.Equal(("spans", day, 1L, 1L), (changed.Signal, changed.Day, changed.Missing, changed.Changed));
    }

    // Council r5 (Neon): a mutation made just before the command reads a day's versions for its baseline, having rewritten
    // one of the day's three parts by then, rewrites another after the count and is ended (killed: system.mutations lists
    // it no more, as before it was made), so the day's version and rows are as saved. It still ran once the versions were
    // read, so the baseline keeps no versions of that table and the cutover counts it in full, refusing the row changed.
    [Fact]
    public async Task A_mutation_ended_while_the_baseline_is_saved_has_its_table_counted_in_full()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var day = DateOnly.FromDateTime(T0.UtcDateTime);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            foreach (var (span, i) in new[] { "s1", "s2", "s3" }.Select((s, i) => (s, i)))
            {
                await store.AppendAsync([Plain(span, T0.AddMinutes(i))], Ct);
                await store.SealSpansAsync(Ct);
            }
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        await ch.ExecuteNonQueryAsync(
            "ALTER TABLE spans MODIFY SETTING max_bytes_to_merge_at_max_space_in_pool = 1, max_postpone_time_for_failed_mutations_ms = 0", null, null, Ct);
        Assert.Equal(3, await migration.BackfillAsync(cancellationToken: Ct));

        migration.Counting = async (signal, counted, ct) =>
        {
            if (signal != "spans")
            {
                return;
            }

            if (!counted)
            {
                // s1's part rewritten (unchanged), s2's once the count has read it, s3's never.
                var until = await Count(ch, "SELECT toUnixTimestamp(now()) + 10");
                await ch.ExecuteNonQueryAsync(
                    $"""
                    ALTER TABLE spans UPDATE name = multiIf(span_id = 's3', toString(throwIf(1, 'held')),
                        span_id = 's2', concat('changed', toString(throwIf(now() < toDateTime({until})))), name) WHERE 1
                    """,
                    null, null, ct);
                await WaitUntilAsync(ch, "SELECT sum(parts_to_do) FROM system.mutations WHERE database = currentDatabase() AND NOT is_done", 2);
                return;
            }

            Assert.Equal(0L, await Count(ch, "SELECT count() FROM spans WHERE name = 'changed0'"));
            await WaitUntilAsync(ch, "SELECT count() FROM spans WHERE name = 'changed0'", 1);
            await ch.ExecuteNonQueryAsync("KILL MUTATION WHERE database = currentDatabase() AND table = 'spans' AND NOT is_done SYNC", null, null, ct);
        };

        await migration.SaveBaselineAsync(Ct);
        migration.Counting = null;
        Assert.Equal(0L, await Count(ch, "SELECT count() FROM system.mutations WHERE database = currentDatabase() AND table = 'spans' AND NOT is_done"));
        var saved = EventMigrationState.Read(_dataPath)!.Baseline!.Versions!;
        Assert.True(saved.ContainsKey("events") && !saved.ContainsKey("spans"));

        using var embedded = DuckDbEventStore.Open(_dataPath);
        var failed = await Assert.ThrowsAsync<VerificationFailedException>(
            () => migration.CutOverAsync(embedded, cancellationToken: Ct, baseline: migration.SavedBaseline));
        var changed = Assert.Single(failed.Days, d => d.Failed);
        Assert.Equal(("spans", day, 1L, 1L), (changed.Signal, changed.Day, changed.Missing, changed.Changed));
    }

    // Council r4 (Sol): a mutation begun after a day's first copy, its part not rewritten yet, then a later copy of that
    // day (a higher block number) before the command saves its baseline: the mutation, done after, leaves the day's
    // version (the later part's) and row count as saved. The table it was running on is counted in full by the cutover.
    [Fact]
    public async Task A_mutation_a_later_copy_of_its_day_masks_has_its_table_counted_in_full()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var day = DateOnly.FromDateTime(T0.UtcDateTime);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0)], Ct);
            await store.SealSpansAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        await ch.ExecuteNonQueryAsync(
            "ALTER TABLE spans MODIFY SETTING max_bytes_to_merge_at_max_space_in_pool = 1, max_postpone_time_for_failed_mutations_ms = 0", null, null, Ct);
        Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));

        var until = await Count(ch, "SELECT toUnixTimestamp(now()) + 15");
        await ch.ExecuteNonQueryAsync(
            $"ALTER TABLE spans UPDATE name = concat('changed', toString(throwIf(now() < toDateTime({until})))) WHERE span_id = 's1'", null, null, Ct);
        SegmentInfo later;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s2", T0.AddMinutes(1))], Ct);
            later = (await store.SealSpansAsync(Ct))!;
        }

        Assert.Equal(1, await migration.CatchUpAsync([later.Path], cancellationToken: Ct));
        await migration.SaveBaselineAsync(Ct);
        Assert.Equal(0L, await Count(ch, "SELECT count() FROM spans WHERE name = 'changed0'"));
        Assert.False(EventMigrationState.Read(_dataPath)!.Baseline!.Versions!.ContainsKey("spans"));

        await WaitUntilAsync(ch, "SELECT count() FROM spans WHERE name = 'changed0'", 1);
        using var embedded = DuckDbEventStore.Open(_dataPath);
        var failed = await Assert.ThrowsAsync<VerificationFailedException>(
            () => migration.CutOverAsync(embedded, cancellationToken: Ct, baseline: migration.SavedBaseline));
        var changed = Assert.Single(failed.Days, d => d.Failed);
        Assert.Equal(("spans", day, 1L, 1L), (changed.Signal, changed.Day, changed.Missing, changed.Changed));
    }

    // Council r4 (Opus): the UI's cutover is prepared (counted and checked while ingest flows, for hours on a large store)
    // and a mutation changes a row in place meanwhile, done before the cutover holds ingest. The cutover counts the day
    // whose version rose again and refuses the row changed, rather than pass on the prepared fingerprint.
    [Fact]
    public async Task A_row_changed_in_place_after_the_cutover_was_prepared_fails_it()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0), Plain("s2", T0)], Ct);
            await store.SealSpansAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
        using var embedded = DuckDbEventStore.Open(_dataPath);
        var baseline = await migration.PrepareCutOverAsync([.. migration.State.Snapshot], cancellationToken: Ct, store: embedded);

        await ch.ExecuteNonQueryAsync("ALTER TABLE spans UPDATE name = 'changed' WHERE span_id = 's1' SETTINGS mutations_sync = 1", null, null, Ct);
        var failed = await Assert.ThrowsAsync<VerificationFailedException>(() => migration.CutOverAsync(embedded, cancellationToken: Ct, baseline: baseline));
        var day = Assert.Single(failed.Days, d => d.Failed);
        Assert.Equal(("spans", 2L, 2L, 1L, 1L), (day.Signal, day.Embedded, day.ClickHouse, day.Missing, day.Changed));
    }

    // Council r5 (Sol): the UI's cutover is prepared, then a part of a day that isn't its newest is dropped in ClickHouse
    // (the day's version stays). The cutover counts the day again (its rows changed) and copies the span back, rather than
    // pass on the prepared fingerprint with the span gone.
    [Fact]
    public async Task A_part_dropped_after_the_cutover_was_prepared_is_found_by_the_cutover()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0)], Ct);
            await store.SealSpansAsync(Ct);
            await store.AppendAsync([Plain("s2", T0.AddMinutes(1))], Ct);
            await store.SealSpansAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        await ch.ExecuteNonQueryAsync("ALTER TABLE spans MODIFY SETTING max_bytes_to_merge_at_max_space_in_pool = 1", null, null, Ct);
        Assert.Equal(2, await migration.BackfillAsync(cancellationToken: Ct));
        using var embedded = DuckDbEventStore.Open(_dataPath);
        var baseline = await migration.PrepareCutOverAsync([.. migration.State.Snapshot], cancellationToken: Ct, store: embedded);

        var part = (string)(await ch.ExecuteScalarAsync("SELECT _part FROM spans WHERE span_id = 's1'", null, null, Ct))!;
        await ch.ExecuteNonQueryAsync($"ALTER TABLE spans DROP PART '{part}'", null, null, Ct);
        var day = Assert.Single(await migration.CutOverAsync(embedded, cancellationToken: Ct, baseline: baseline), d => d.Signal == "spans");
        Assert.Equal((2L, 2L, 1L), (day.Embedded, day.ClickHouse, day.Inserted));
        Assert.Equal(2L, await Count(ch, "SELECT count() FROM spans"));
    }

    // Council r5 (Sol): ClickHouse's spans change after they were checked, during the cutover's check of a later signal
    // (here as it looks up the lost frame names of a profile segment it stages again): a mutation that rewrites the day's
    // parts but one and is then ended (system.mutations lists it no more; its rewritten parts stay), on a day the check
    // copied a row back to, so the day's rows are as expected; or a part dropped; or (council r6, Sol, Neon) the day's
    // partition replaced with as many rows, one of them other (a new version, the rows as many as counted plus the copy).
    // The cutover refuses and records nothing.
    [Theory]
    [InlineData("mutation")]
    [InlineData("drop")]
    [InlineData("replace")]
    public async Task A_change_to_checked_rows_during_the_cutover_refuses_it(string change)
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var day = DateOnly.FromDateTime(T0.UtcDateTime);
        SegmentInfo lost;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0), Plain("s3", T0.AddMinutes(2))], Ct);
            await store.SealSpansAsync(Ct);
            await store.AppendAsync([Plain("s2", T0.AddMinutes(1))], Ct);
            await store.SealSpansAsync(Ct);
            await store.AppendAsync([Profile(1, ["main", "lost"])], Ct);
            lost = (await store.SealProfilesAsync(Ct))!;
        }

        File.Delete(Path.Combine(_dataPath, lost.Frames!));
        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        await ch.ExecuteNonQueryAsync("ALTER TABLE spans MODIFY SETTING max_bytes_to_merge_at_max_space_in_pool = 1", null, null, Ct);
        migration.UnknownFrames = UnknownFrameNames.Placeholder;
        Assert.Equal(3, await migration.BackfillAsync(cancellationToken: Ct));
        migration.UnknownFrames = UnknownFrameNames.Fail;

        // ClickHouse lost a span (the check copies it back) and the profile sample (so its segment is staged again).
        await ch.ExecuteNonQueryAsync("ALTER TABLE spans DELETE WHERE span_id = 's3' SETTINGS mutations_sync = 1", null, null, Ct);
        await ch.ExecuteNonQueryAsync("ALTER TABLE profile_samples DELETE WHERE value = 1 SETTINGS mutations_sync = 1", null, null, Ct);
        var changed = 0;
        migration.HotFrameNames = async (ids, ct) =>
        {
            if (Interlocked.Exchange(ref changed, 1) == 0 && change == "mutation")
            {
                await ch.ExecuteNonQueryAsync("ALTER TABLE spans UPDATE name = if(span_id = 's2', toString(throwIf(1, 'held')), 'changed') WHERE 1", null, null, ct);
                await WaitUntilAsync(ch, "SELECT count() FROM spans WHERE name = 'changed'", 2);
                await ch.ExecuteNonQueryAsync("KILL MUTATION WHERE database = currentDatabase() AND table = 'spans' AND NOT is_done SYNC", null, null, ct);
            }
            else if (changed == 1 && change == "drop" && await Count(ch, "SELECT count() FROM spans WHERE span_id = 's2'") == 1)
            {
                var part = (string)(await ch.ExecuteScalarAsync("SELECT _part FROM spans WHERE span_id = 's2'", null, null, ct))!;
                await ch.ExecuteNonQueryAsync($"ALTER TABLE spans DROP PART '{part}'", null, null, ct);
            }
            else if (changed == 1 && change == "replace" && await Count(ch, "SELECT count() FROM spans WHERE name = 'other'") == 0)
            {
                await ch.ExecuteNonQueryAsync("CREATE TABLE spans_other AS spans", null, null, ct);
                await ch.ExecuteNonQueryAsync("INSERT INTO spans_other SELECT * REPLACE (if(span_id = 's1', 'other', name) AS name) FROM spans", null, null, ct);
                await ch.ExecuteNonQueryAsync($"ALTER TABLE spans REPLACE PARTITION ID '{day:yyyyMMdd}' FROM spans_other", null, null, ct);
            }

            return new Dictionary<ulong, string>();
        };

        using var embedded = DuckDbEventStore.Open(_dataPath);
        var refused = await Assert.ThrowsAsync<RetryableMigrationException>(() => migration.CutOverAsync(embedded, cancellationToken: Ct));
        Assert.Equal(1, changed);
        Assert.Contains(
            change == "mutation" ? "ran a mutation of the spans table during the check" : $"ClickHouse's spans table changed on {day:yyyy-MM-dd} during the check",
            refused.Message);
        Assert.Equal(EventMigrationPhase.Backfilling, EventMigrationState.Read(_dataPath)!.Phase);
    }

    // #346: a row of a day the check counted (and didn't copy to) was deleted with a lightweight DELETE before the cutover,
    // and during the check (here as it looks up the lost frame names of a profile segment it stages again) a merge purges
    // it: the day's parts hold a row fewer (system.parts counts masked rows) at the same version. Its rows are fingerprinted
    // again, as counted, so the cutover passes; also when the day's only rows were deleted so and a merge purges them all
    // (its parts go, and the day with them). A part of the day dropped instead (also a row fewer, the version kept) still
    // refuses it.
    [Theory]
    [InlineData("purge")]
    [InlineData("purge day")]
    [InlineData("drop")]
    public async Task Fewer_rows_in_a_days_parts_during_the_cutover_refuse_it_only_if_rows_are_gone(string change)
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var day = DateOnly.FromDateTime(T0.UtcDateTime);
        SegmentInfo lost;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0)], Ct);
            await store.SealSpansAsync(Ct);
            await store.AppendAsync([Plain("s2", T0.AddMinutes(1))], Ct);
            await store.SealSpansAsync(Ct);
            await store.AppendAsync([Profile(1, ["main", "lost"])], Ct);
            lost = (await store.SealProfilesAsync(Ct))!;
        }

        File.Delete(Path.Combine(_dataPath, lost.Frames!));
        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        await ch.ExecuteNonQueryAsync("ALTER TABLE spans MODIFY SETTING max_bytes_to_merge_at_max_space_in_pool = 1", null, null, Ct);
        migration.UnknownFrames = UnknownFrameNames.Placeholder;
        Assert.Equal(3, await migration.BackfillAsync(cancellationToken: Ct));
        migration.UnknownFrames = UnknownFrameNames.Fail;

        // Two spans written to ClickHouse alone (only warned of: deleted from the embedded store since, for the check), in a
        // part of their own, then one of them deleted (masked, still in the part); and the profile sample lost in
        // ClickHouse (so its segment is staged again). (The subquery: 26.x reads span_id in the WHERE as the REPLACE's.)
        await ch.ExecuteNonQueryAsync(
            "INSERT INTO spans SELECT * REPLACE (arrayJoin(['x', 'y']) AS span_id) FROM (SELECT * FROM spans WHERE span_id = 's1')", null, null, Ct);
        await ch.ExecuteNonQueryAsync("DELETE FROM spans WHERE span_id = 'x'", null, null, Ct);
        await ch.ExecuteNonQueryAsync("ALTER TABLE profile_samples DELETE WHERE value = 1 SETTINGS mutations_sync = 1", null, null, Ct);
        const string PartRows = "SELECT sum(rows) FROM system.parts WHERE database = currentDatabase() AND table = 'spans' AND active";
        if (change == "purge day")
        {
            // The next day's only span, deleted.
            await ch.ExecuteNonQueryAsync(
                "INSERT INTO spans SELECT * REPLACE ('z' AS span_id, start + INTERVAL 1 DAY AS start) FROM (SELECT * FROM spans WHERE span_id = 's1')", null, null, Ct);
            await ch.ExecuteNonQueryAsync("DELETE FROM spans WHERE span_id = 'z'", null, null, Ct);
        }

        var extra = change == "purge day" ? 1L : 0L;
        Assert.Equal((4L + extra, 3L), (await Count(ch, PartRows), await Count(ch, "SELECT count() FROM spans")));

        var changed = 0;
        migration.HotFrameNames = async (ids, ct) =>
        {
            if (Interlocked.Exchange(ref changed, 1) == 0)
            {
                if (change.StartsWith("purge", StringComparison.Ordinal))
                {
                    var purged = change == "purge" ? day : day.AddDays(1);
                    await ch.ExecuteNonQueryAsync($"OPTIMIZE TABLE spans PARTITION ID '{purged:yyyyMMdd}' FINAL", null, null, ct);
                }
                else
                {
                    var part = (string)(await ch.ExecuteScalarAsync("SELECT _part FROM spans WHERE span_id = 's1'", null, null, ct))!;
                    await ch.ExecuteNonQueryAsync($"ALTER TABLE spans DROP PART '{part}'", null, null, ct);
                }

                Assert.Equal(change == "purge day" ? 4L : 3L, await Count(ch, PartRows));
            }

            return new Dictionary<ulong, string>();
        };

        using var embedded = DuckDbEventStore.Open(_dataPath);
        if (change.StartsWith("purge", StringComparison.Ordinal))
        {
            var days = await migration.CutOverAsync(embedded, cancellationToken: Ct);
            Assert.Equal(1, changed);
            var spans = Assert.Single(days, d => d.Signal == "spans");
            Assert.Equal((day, 2L, 3L, 1L, false), (spans.Day, spans.Embedded, spans.ClickHouse, spans.Deleted, spans.Failed));
            Assert.Equal(EventMigrationPhase.CutOver, EventMigrationState.Read(_dataPath)!.Phase);
        }
        else
        {
            var refused = await Assert.ThrowsAsync<RetryableMigrationException>(() => migration.CutOverAsync(embedded, cancellationToken: Ct));
            Assert.Equal(1, changed);
            Assert.Contains($"ClickHouse's spans table changed on {day:yyyy-MM-dd} during the check", refused.Message);
            Assert.Equal(EventMigrationPhase.Backfilling, EventMigrationState.Read(_dataPath)!.Phase);
        }
    }

    // Council r4: a mutation begun during the cutover (here as it copies a segment sealed since the backfill) may change
    // rows after their check: the cutover refuses and records nothing; run again, it passes.
    [Fact]
    public async Task A_mutation_begun_during_the_cutover_refuses_it()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0)], Ct);
            await store.SealSpansAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
        using var embedded = DuckDbEventStore.Open(_dataPath);
        await embedded.AppendAsync([Plain("s2", T0)], Ct);

        var mutate = new MutateOnReport(ch, "ALTER TABLE spans DELETE WHERE span_id = 'none' SETTINGS mutations_sync = 1");
        var refused = await Assert.ThrowsAsync<RetryableMigrationException>(() => migration.CutOverAsync(embedded, mutate, Ct));
        Assert.Contains("ran a mutation of the spans table during the check", refused.Message);
        Assert.Equal(EventMigrationPhase.Backfilling, EventMigrationState.Read(_dataPath)!.Phase);
        Assert.Equal(2L, Assert.Single(await migration.CutOverAsync(embedded, cancellationToken: Ct), d => d.Signal == "spans").ClickHouse);
    }

    // Council r4 (Opus): a copied segment whose file is gone though the catalog lists it, on a day the cutover checks row
    // by row: the cutover refuses with how to restore it.
    [Fact]
    public async Task A_copied_segment_whose_file_is_missing_refuses_the_check_of_its_day()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0)], Ct);
            await store.SealSpansAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
        await ch.ExecuteNonQueryAsync("ALTER TABLE spans DELETE WHERE span_id = 's1' SETTINGS mutations_sync = 1", null, null, Ct);
        var path = Assert.Single(migration.State.Copied.Keys);
        File.Delete(Path.Combine(_dataPath, path));

        using var embedded = DuckDbEventStore.Open(_dataPath);
        var refused = await Assert.ThrowsAsync<EventMigrationException>(() => migration.CutOverAsync(embedded, cancellationToken: Ct));
        Assert.Equal($"Segment {path} is in the catalog but its file is missing, so its rows can't be checked. Restore it from a backup of the data folder.", refused.Message);
    }

    // Council r2 (Sol): a key's rows on two days (two versions of a span sent in one batch, whose starts fall on two
    // days): the segments hold the first day's, which ClickHouse lost, and ClickHouse holds another form of the key on the
    // second day, which no segment holds. Each day's verdict is its own rows', whether the two days are checked in one
    // batch or in two: the first day's row is copied back, the second day's row only warns (deleted since its copy).
    [Theory]
    [InlineData(1_000)]
    [InlineData(1)]
    public async Task A_day_s_verdict_is_the_same_whatever_days_share_its_batch(long checkRowsPerBatch)
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var day = DateOnly.FromDateTime(T0.UtcDateTime);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("x", T0.AddHours(-11)) with { IngestedAt = T0 }, Plain("f", T0)], Ct);
            await store.SealSpansAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
        await ch.ExecuteNonQueryAsync("ALTER TABLE spans DELETE WHERE span_id = 'x' SETTINGS mutations_sync = 1", null, null, Ct);
        using (var target = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }, Ct))
        {
            await target.AppendAsync([Plain("x", T0) with { Kind = SpanKinds.Client }], Ct);
        }

        migration.CheckRowsPerBatch = checkRowsPerBatch;
        using var embedded = DuckDbEventStore.Open(_dataPath);
        Assert.Equal(
            [(day.AddDays(-1), 1L, 1L, 1L, 0L, false), (day, 1L, 2L, 0L, 1L, false)],
            (await migration.CutOverAsync(embedded, cancellationToken: Ct))
                .Where(d => d.Signal == "spans").Select(d => (d.Day, d.Embedded, d.ClickHouse, d.Inserted, d.Deleted, d.Failed)));
        Assert.Equal(["Client", "Server"], await Strings(ch, "SELECT kind FROM spans WHERE span_id = 'x' ORDER BY kind"));
    }

    // Council r1 (Neon): after the command saved its baseline, a segment of late data (an old day) is sealed, copied, and
    // deleted by retention before the cutover. Its rows reached ClickHouse after the baseline: the cutover counts its day
    // again and reports them (more in ClickHouse), rather than trust the baseline for that day.
    [Fact]
    public async Task A_segment_copied_after_the_saved_baseline_and_deleted_since_has_its_day_counted_again()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var day = DateOnly.FromDateTime(T0.UtcDateTime);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0)], Ct);
            await store.SealSpansAsync(Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
            await migration.SaveBaselineAsync(Ct);
            using var store = DuckDbEventStore.Open(_dataPath);
            await store.AppendAsync([Plain("late", T0.AddDays(-10))], Ct);
            await store.SealSpansAsync(Ct);
            Assert.Equal(1, await migration.CatchUpAsync([.. (await store.ListSpanSegmentsAsync(Ct)).Select(s => s.Path)], cancellationToken: Ct));
            Assert.Equal(1, (await store.ApplyRetentionAsync(new RetentionPolicy(null, TimeSpan.FromDays(5)), T0, Ct)).SegmentsDeleted);
        }

        using var reopened = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        using var embedded = DuckDbEventStore.Open(_dataPath);
        Assert.Equal(
            [(day.AddDays(-10), 0L, 1L, 1L), (day, 1L, 1L, 0L)],
            (await reopened.CutOverAsync(embedded, cancellationToken: Ct, baseline: reopened.SavedBaseline))
                .Where(d => d.Signal == "spans").Select(d => (d.Day, d.Embedded, d.ClickHouse, d.Deleted)));
    }

    // #334: two versions of a span sent in one batch (one key) in two segments of one day; retention deletes the first
    // segment after its copy. ClickHouse holds its version beside the live one, as the deleted segment's checkpoint says
    // (its fingerprint of the day): a warning, not a row stored differently.
    [Fact]
    public async Task A_version_of_a_row_retention_deleted_since_its_copy_only_warns()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0.AddHours(-9)) with { IngestedAt = T0 }], Ct);
            await store.SealSpansAsync(Ct);
            await store.AppendAsync([Plain("s1", T0.AddHours(13)) with { IngestedAt = T0, Kind = SpanKinds.Client }, Plain("s2", T0.AddHours(13))], Ct);
            await store.SealSpansAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        Assert.Equal(2, await migration.BackfillAsync(cancellationToken: Ct));
        using var embedded = DuckDbEventStore.Open(_dataPath);
        Assert.Equal(1, (await embedded.ApplyRetentionAsync(new RetentionPolicy(null, TimeSpan.FromHours(1)), T0, Ct)).SegmentsDeleted);

        var day = Assert.Single(await migration.CutOverAsync(embedded, cancellationToken: Ct), d => d.Signal == "spans");
        Assert.Equal((2L, 3L, 1L, 0L, false, true), (day.Embedded, day.ClickHouse, day.Deleted, day.Changed, day.Failed, day.MoreInClickHouse));
    }

    // #334: with small parts and batches, a segment moves in several parts of its keys, and the cutover checks its days in
    // batches of days, copying what ClickHouse lacks in several parts; no table of the migration's is left.
    [Fact]
    public async Task Copies_and_checks_go_in_parts_of_keys_and_batches_of_days()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync(
            [
                .. Enumerable.Range(0, 3).SelectMany(d => Enumerable.Range(0, 30).Select(i => new LogEvent
                {
                    Id = Guid.CreateVersion7(),
                    Timestamp = T0.AddDays(d).AddSeconds(i),
                    IngestedAt = T0,
                    Level = LogLevels.Information,
                    Message = $"d{d} {i}",
                    MessageTemplate = "m",
                    TemplateHash = 1,
                    Attributes = new Dictionary<string, JsonElement>(),
                    Resource = new Dictionary<string, string>(),
                })),
            ], Ct);
            await store.SealAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        migration.KeysPerPart = 10;
        migration.CheckRowsPerBatch = 60;
        await migration.BackfillAsync(cancellationToken: Ct);

        // Twelve rows of each day lost from ClickHouse: each day (30 rows in the segments, 18 in ClickHouse) is a batch.
        await ch.ExecuteNonQueryAsync("ALTER TABLE events DELETE WHERE toSecond(timestamp) < 12 SETTINGS mutations_sync = 1", null, null, Ct);
        using var embedded = DuckDbEventStore.Open(_dataPath);
        var days = await migration.CutOverAsync(embedded, cancellationToken: Ct);
        Assert.Equal(3, days.Count);
        Assert.All(days, d => Assert.Equal((30L, 30L, 12L, false), (d.Embedded, d.ClickHouse, d.Inserted, d.Failed)));
        Assert.Equal(new long[] { 90, 90 }, await Counts(ch, "SELECT count(), uniqExact(id) FROM events"));

        await ch.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, Ct);
        var counts = await Counts(ch, """
            SELECT uniqExactIf(extract(query_id, ':move([0-9]+)'), match(query_id, ':move[0-9]+(_[0-9]+)?$')), countIf(match(query_id, ':verdict$')),
                   countIf(match(query_id, ':repair[0-9]+$'))
            FROM system.query_log
            WHERE type = 'QueryFinish' AND current_database = currentDatabase()
            """);
        // A move per part of the segment's ids (90 rows in parts of 10: nine, but for a part the ids' hashes left empty).
        Assert.Equal(await Count(ch, "SELECT uniqExact(cityHash64(id) % 9) FROM events"), counts[0]);
        Assert.InRange(counts[0], 7, 9);
        Assert.Equal((3L, 6L), (counts[1], counts[2]));
        Assert.Equal(0L, await Count(ch, "SELECT count() FROM system.tables WHERE database = currentDatabase() AND name LIKE 'migration%'"));
    }

    // #320 (council r5): a prepared cutover reuses the days it checked while ingest still flowed, but counts and checks
    // again a day a segment sealed since touches: a row dual-written there and then stored twice fails the cutover.
    [Fact]
    public async Task A_row_stored_twice_after_the_cutover_was_prepared_fails_it()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        await PostAsync(server, $$"""[{ "timestamp": "{{T0:O}}", "message": "a" }, { "timestamp": "{{T0.AddDays(1):O}}", "message": "b" }]""");
        await store.SealAsync(Ct);

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        await migration.BackfillAsync(cancellationToken: Ct);
        var baseline = await migration.PrepareCutOverAsync([.. migration.State.Snapshot], cancellationToken: Ct, store: store);

        await PostAsync(server, $$"""[{ "timestamp": "{{T0.AddDays(1):O}}", "message": "c" }]""");
        Assert.Equal(1L, await Count(ch, "SELECT count() FROM events WHERE message = 'c'"));
        await ch.ExecuteNonQueryAsync("INSERT INTO events SELECT * FROM events WHERE message = 'c'", null, null, Ct);

        var failed = await Assert.ThrowsAsync<VerificationFailedException>(() => migration.CutOverAsync(store, cancellationToken: Ct, baseline: baseline));
        var day = Assert.Single(failed.Days, d => d.Failed);
        Assert.Equal((DateOnly.FromDateTime(T0.UtcDateTime).AddDays(1), 2L, 3L, 1L), (day.Day, day.Embedded, day.ClickHouse, day.Duplicates));
        Assert.Equal(EventMigrationPhase.Backfilling, EventMigrationState.Read(_dataPath)!.Phase);
    }

    // #320 (council r4): the snapshot lists the segment files on disk, so a file a rewrite retired (still on disk until no
    // query reads it) is copied beside its replacement, here a copy of the replacement holding a row twice. Its rows are
    // the replacement's, already in the table: none is stored twice, and the cutover, which compares the catalog's
    // segments, passes.
    [Fact]
    public async Task A_retired_segment_file_beside_its_replacement_stores_no_row_twice()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await server.Services.GetRequiredService<ISpanStore>().AppendAsync([Span("s1", T0), Span("s1", T0), Span("s2", T0)], Ct);
            await server.Services.GetRequiredService<DuckDbEventStore>().SealSpansAsync(Ct);
        }

        var segment = Assert.Single(Directory.EnumerateFiles(Path.Combine(_dataPath, DuckDbEventStore.SpanSegmentsFolder), "seg-*.parquet", SearchOption.AllDirectories));
        File.Copy(segment, Path.Combine(Path.GetDirectoryName(segment)!, $"seg-{Guid.CreateVersion7()}.parquet"));

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        Assert.Equal(2, migration.State.Snapshot.Count);
        Assert.Equal(2, await migration.BackfillAsync(cancellationToken: Ct));
        Assert.Equal(new long[] { 3, 2 }, await Counts(ch, "SELECT count(), countIf(span_id = 's1') FROM spans"));

        using var store = DuckDbEventStore.Open(_dataPath);
        var day = Assert.Single(await migration.CutOverAsync(store, cancellationToken: Ct), d => d.Signal == "spans");
        Assert.Equal((3L, 3L, 0L, 0L, 0L), (day.Embedded, day.ClickHouse, day.Duplicates, day.Missing, day.Inserted));
    }

    // #320 (council r3): a span, metric point and profile sample dual-written while the migration runs is the row its
    // segment holds, so the cutover's copy of that segment finds it there and stores none twice. The attributes carry
    // escapes (quotes, backslashes, control characters, non-ASCII), as valid JSON and, with an integer past 64 bits, as
    // JSON ClickHouse can't parse, which the copy rewrites keyed by the text it read (and before the migration too).
    [Fact]
    public async Task Dual_written_spans_metric_points_and_profile_samples_are_the_rows_their_segments_hold()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        var escaped = new Dictionary<string, JsonElement>
        {
            ["q\"uote\\back\u0001ctl é😀"] = JsonSerializer.SerializeToElement("line\nbreak \"q\" \\ \u0007 é😀 ' {x:1}"),
            ["n"] = JsonSerializer.SerializeToElement(2.5),
        };
        var big = new Dictionary<string, JsonElement>(escaped) { ["big"] = JsonDocument.Parse("123456789012345678901234567890").RootElement.Clone() };
        MetricPoint Point(string name, IReadOnlyDictionary<string, JsonElement> attributes) => new()
        {
            Name = name,
            Type = MetricType.Sum,
            Temporality = MetricTemporalities.Cumulative,
            Monotonic = true,
            Timestamp = T0,
            StartTime = T0.AddHours(-1),
            Value = 3,
            Attributes = attributes,
            IngestedAt = T0,
        };
        IReadOnlyList<Span> Spans(string prefix) => [Span(prefix + "1", T0) with { Attributes = escaped }, Span(prefix + "2", T0) with { Attributes = big }];
        IReadOnlyList<MetricPoint> Points(string prefix) => [Point(prefix + "_escaped", escaped), Point(prefix + "_big", big)];
        ProfileSample Sample(long value) => Profile(value, ["main", "q\"uote\\é😀"]) with { Labels = new Dictionary<string, string> { ["l\"\\\u0001é😀"] = "v\n'\"" } };

        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var store = server.Services.GetRequiredService<DuckDbEventStore>();
            var spans = server.Services.GetRequiredService<ISpanStore>();
            var metrics = server.Services.GetRequiredService<IMetricStore>();
            var profiles = server.Services.GetRequiredService<IProfileStore>();
            await spans.AppendAsync(Spans("a"), Ct);
            await metrics.AppendAsync(Points("a"), Ct);
            await profiles.AppendAsync([Sample(1)], Ct);
            await store.SealSpansAsync(Ct);
            await store.SealMetricsAsync(Ct);
            await store.SealProfilesAsync(Ct);
            using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
            {
                Assert.Equal(3, await migration.BackfillAsync(cancellationToken: Ct));
            }

            // Dual-written, and left hot for the cutover to seal and copy.
            await spans.AppendAsync(Spans("d"), Ct);
            await metrics.AppendAsync(Points("d"), Ct);
            await profiles.AppendAsync([Sample(2)], Ct);
            Assert.Equal(new long[] { 4, 4, 2 }, await Counts(ch, "SELECT (SELECT count() FROM spans), (SELECT count() FROM metric_points), (SELECT count() FROM profile_samples)"));
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            var days = await migration.CutOverAsync(store, cancellationToken: Ct);
            Assert.All(days.Where(d => d.Signal != "events"), d => Assert.Equal((d.Embedded, 0L, 0L, 0L), (d.ClickHouse, d.Duplicates, d.Missing, d.Inserted)));
            // The cutover's copies found every dual-written row: none inserted.
            Assert.All(EventMigrationState.Read(_dataPath)!.Copied.Values.Where(c => !EventMigrationState.Read(_dataPath)!.Snapshot.Contains(c.Path)), c => Assert.Equal(0L, c.Inserted));
        }

        Assert.Equal(new long[] { 4, 4, 2 }, await Counts(ch, "SELECT (SELECT count() FROM spans), (SELECT count() FROM metric_points), (SELECT count() FROM profile_samples)"));
        // As ClickHouse stores them on ingest: the valid text as written, the other rewritten (the big integer a double).
        Assert.Equal(
            new[] { ClickHouseEventStore.AttributesJson(escaped), ClickHouseEventStore.AttributesJson(big) },
            await Strings(ch, "SELECT DISTINCT attributes FROM spans ORDER BY length(attributes)"));
        Assert.Equal(
            new[] { ClickHouseEventStore.AttributesJson(escaped), ClickHouseEventStore.AttributesJson(big) },
            await Strings(ch, "SELECT DISTINCT attributes FROM metric_points ORDER BY length(attributes)"));
    }

    // #320 (council r3): the cutover counts an older checkpoint's file again one file at a time, saving each count in its
    // checkpoint as it goes (a cutover run again after a failed one doesn't count them again).
    [Fact]
    public async Task A_cutover_counts_older_checkpoints_again_one_file_at_a_time_and_saves_each()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var store = server.Services.GetRequiredService<DuckDbEventStore>();
            await PostAsync(server, $$"""[{ "timestamp": "{{T0:O}}", "message": "a" }]""");
            await store.SealAsync(Ct);
            await PostAsync(server, $$"""[{ "timestamp": "{{T0.AddDays(1):O}}", "message": "b" }, { "timestamp": "{{T0.AddDays(1):O}}", "message": "c" }]""");
            await store.SealAsync(Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            await migration.BackfillAsync(cancellationToken: Ct);
        }

        var old = EventMigrationState.Read(_dataPath)!;
        (old with { Copied = old.Copied.ToDictionary(c => c.Key, c => c.Value with { Days = null }) }).Write(_dataPath);
        // A row stored twice, so the cutover fails after counting.
        await ch.ExecuteNonQueryAsync("INSERT INTO events SELECT * FROM events WHERE message = 'b'", null, null, Ct);

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await Assert.ThrowsAsync<VerificationFailedException>(() => migration.CutOverAsync(store, cancellationToken: Ct));
        }

        // Each checkpoint has its own file's days, saved though the cutover failed.
        var day = DateOnly.FromDateTime(T0.UtcDateTime);
        var copied = EventMigrationState.Read(_dataPath)!.Copied.Values.OrderBy(c => c.Days![0].Day).ToList();
        Assert.Equal(
            $"{day} 1 | {day.AddDays(1)} 2",
            string.Join(" | ", copied.Select(c => string.Join(", ", c.Days!.Select(d => $"{d.Day} {d.Rows}")))));
    }

    // #280: profile segments of both formats (stacks of names, and frame ids with a frames file beside them) reach ClickHouse
    // as names, a stack that repeats a frame and an empty one included. A frames file is deleted only after its segment file
    // (SegmentFileReaper), so one gone beside its segment file is lost (r3): its names are looked up in the other frames
    // files (ids are hashes of names), and a segment they all name copies whole. One with a name found nowhere fails a
    // backfill and a cutover, naming the file and the way out, rather than skip the segment and never finish; the command
    // line's --unknown-frames placeholder copies it with that frame as <unknown frame …>. A segment whose segment file is
    // gone too counts as deleted by retention.
    [Fact]
    public async Task Profile_segments_of_both_formats_migrate_as_names()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        SegmentInfo resolved, retired, deleted;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
            await store.AppendAsync([Profile(1, ["main", "f", "f", "leaf"]), Profile(2, [])], Ct);
            await store.SealProfilesAsync(Ct);
            store.WriteFormat = SegmentInfo.CurrentFormat;
            await store.AppendAsync([Profile(4, ["main", "é\U0001F600", "é\U0001F600"]), Profile(8, [])], Ct);
            await store.SealProfilesAsync(Ct);
            await store.AppendAsync([Profile(32, ["main", "é\U0001F600"])], Ct);
            resolved = (await store.SealProfilesAsync(Ct))!;
            await store.AppendAsync([Profile(16, ["main", "retired"])], Ct);
            retired = (await store.SealProfilesAsync(Ct))!;
            await store.AppendAsync([Profile(64, ["main", "gone"])], Ct);
            deleted = (await store.SealProfilesAsync(Ct))!;
        }

        File.Delete(Path.Combine(_dataPath, resolved.Frames!));
        var frames = Path.Combine(_dataPath, retired.Frames!);
        File.Delete(frames);
        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            Assert.Equal(5, migration.State.Snapshot.Count);
            // Retention deleted this one since the migration started: skipped as deleted.
            File.Delete(Path.Combine(_dataPath, deleted.Path));
            File.Delete(Path.Combine(_dataPath, deleted.Frames!));

            var error = await Assert.ThrowsAsync<LostFrameNamesException>(() => migration.BackfillAsync(cancellationToken: Ct));
            Assert.Equal(frames, error.FramesFile);
            Assert.Contains($"has 1 frame id with no name (one: {ProfileSample.FrameId("retired"):x16}): its frames file {frames} is missing", error.Message);
            Assert.Contains("This run didn't search the hot table", error.Message);
            Assert.Contains($"Restore {frames} from a backup of the data folder", error.Message);
            Assert.Contains("--unknown-frames placeholder", error.Message);
            Assert.False(migration.State.Copied.ContainsKey(retired.Path));

            using (var store = DuckDbEventStore.Open(_dataPath))
            {
                error = await Assert.ThrowsAsync<LostFrameNamesException>(() => migration.CutOverAsync(store, cancellationToken: Ct));
                Assert.Equal(frames, error.FramesFile);
            }
        }

        // The command line: the same error without the option; with it, the segment is copied with a placeholder.
        var (code, output) = await RunAsync("migrate", "events", "--to", "clickhouse");
        Assert.Equal(1, code);
        Assert.Contains("--unknown-frames placeholder", output);
        (code, output) = await RunAsync("migrate", "events", "--to", "clickhouse", "--unknown-frames", "placeholder");
        Assert.True(code == 0, output);
        Assert.Contains($"{retired.Path}: 1 rows (0 already there), 1 lost frame names copied as <unknown frame …>", output);
        var copied = EventMigrationState.Read(_dataPath)!.Copied;
        Assert.Equal(4, copied.Count);
        Assert.False(copied.ContainsKey(deleted.Path));

        using var reader = await ch.ExecuteReaderAsync("SELECT arrayStringConcat(stack, ';'), value FROM profile_samples ORDER BY value", null, null, Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add($"{reader.GetString(0)} {Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)}");
        }

        Assert.Equal(
            ["main;f;f;leaf 1", " 2", "main;é\U0001F600;é\U0001F600 4", " 8", $"main;<unknown frame {ProfileSample.FrameId("retired"):x16}> 16", "main;é\U0001F600 32"],
            rows);

        Assert.Equal([ProfileSample.FrameId("retired")], copied[retired.Path].ReadPlaceholderFrames(_dataPath));

        // The segment whose files went without retention uncataloging it can't be copied: the cutover says so, naming it.
        (code, output) = await RunAsync("migrate", "events", "--to", "clickhouse", "--cutover");
        Assert.Equal(1, code);
        Assert.Contains($"Segment {deleted.Path} is in the catalog but its file is missing", output);
    }

    // Council r3 (Neon): a profile segment copied with its lost frame names as placeholders is staged again with them
    // (its checkpoint says so), though the cutover's run isn't told so: ClickHouse lost the segment's row, so its day is
    // checked row by row, and the row is copied back as it was.
    [Fact]
    public async Task A_segment_copied_with_placeholders_is_checked_with_them()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        SegmentInfo lost;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Profile(1, ["main", "lost"]), Profile(2, ["main"])], Ct);
            lost = (await store.SealProfilesAsync(Ct))!;
        }

        File.Delete(Path.Combine(_dataPath, lost.Frames!));
        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            migration.UnknownFrames = UnknownFrameNames.Placeholder;
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
            // main and lost: named nowhere else
            Assert.Equal(new[] { ProfileSample.FrameId("main"), ProfileSample.FrameId("lost") }.Order(), Assert.Single(migration.State.Copied.Values).ReadPlaceholderFrames(_dataPath));
        }

        // #348: the state briefly gone (moved aside) and the target not empty: opening refuses, and the lists stay.
        var lists = Path.Combine(_dataPath, PlaceholderFrameList.Folder);
        File.Move(EventMigrationState.PathIn(_dataPath), EventMigrationState.PathIn(_dataPath) + ".aside");
        await Assert.ThrowsAsync<EventMigrationException>(() => ClickHouseMigration.OpenAsync(_dataPath, connection, Ct));
        File.Move(EventMigrationState.PathIn(_dataPath) + ".aside", EventMigrationState.PathIn(_dataPath));
        Assert.Single(Directory.GetFiles(lists));

        var placeholder = $"<unknown frame {ProfileSample.FrameId("lost"):x16}>";
        await ch.ExecuteNonQueryAsync("ALTER TABLE profile_samples DELETE WHERE value = 1 SETTINGS mutations_sync = 1", null, null, Ct);
        using var reopened = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        using var embedded = DuckDbEventStore.Open(_dataPath);
        var day = Assert.Single(await reopened.CutOverAsync(embedded, cancellationToken: Ct), d => d.Signal == "profile_samples");
        Assert.Equal((2L, 2L, 1L, false), (day.Embedded, day.ClickHouse, day.Inserted, day.Failed));
        Assert.Equal(1L, await Count(ch, $"SELECT count() FROM profile_samples WHERE value = 1 AND has(stack, '{placeholder}')"));

        // Cut over: nothing stages a segment again, so the lists are deleted.
        Assert.False(Directory.Exists(lists));
    }

    // #348: the build before kept a checkpoint's placeholder frame ids in the state itself. A migration resumed by this one
    // moves them into a list of their own and stages the segment again with them, as before, though the cutover's run
    // isn't told placeholders.
    [Fact]
    public async Task A_checkpoint_with_its_placeholders_in_the_state_is_checked_with_them()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        SegmentInfo lost;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Profile(1, ["main", "lost"]), Profile(2, ["main"])], Ct);
            lost = (await store.SealProfilesAsync(Ct))!;
        }

        File.Delete(Path.Combine(_dataPath, lost.Frames!));
        IReadOnlyList<ulong> ids;
        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            migration.UnknownFrames = UnknownFrameNames.Placeholder;
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
            ids = Assert.Single(migration.State.Copied.Values).ReadPlaceholderFrames(_dataPath)!;
        }

        // As the build before wrote it.
        var state = EventMigrationState.Read(_dataPath)!;
        (state with { Copied = state.Copied.ToDictionary(c => c.Key, c => c.Value with { PlaceholderFrames = ids, Placeholders = null }) }).Write(_dataPath);
        Directory.Delete(Path.Combine(_dataPath, PlaceholderFrameList.Folder), recursive: true);
        Assert.Contains("\"placeholderFrames\": [", await File.ReadAllTextAsync(EventMigrationState.PathIn(_dataPath), Ct), StringComparison.Ordinal);

        await ch.ExecuteNonQueryAsync("ALTER TABLE profile_samples DELETE WHERE value = 1 SETTINGS mutations_sync = 1", null, null, Ct);
        using var reopened = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        var checkpoint = reopened.State.Copied[lost.Path];
        Assert.Null(checkpoint.PlaceholderFrames);
        Assert.True(File.Exists(checkpoint.Placeholders!.PathIn(_dataPath)));
        Assert.Equal(ids, EventMigrationState.Read(_dataPath)!.Copied[lost.Path].ReadPlaceholderFrames(_dataPath));

        using var embedded = DuckDbEventStore.Open(_dataPath);
        var day = Assert.Single(await reopened.CutOverAsync(embedded, cancellationToken: Ct), d => d.Signal == "profile_samples");
        Assert.Equal((2L, 2L, 1L, false), (day.Embedded, day.ClickHouse, day.Inserted, day.Failed));
        Assert.Equal(1L, await Count(ch, $"SELECT count() FROM profile_samples WHERE value = 1 AND has(stack, '<unknown frame {ProfileSample.FrameId("lost"):x16}>')"));
    }

    // #348: a checkpoint's list of placeholder frame ids lost (deleted by hand): which ids its copy stored so is unknown,
    // so staging the segment again takes none for one: the cutover not told placeholders stops with the frames error,
    // saying so; told placeholders, it copies the row back with them.
    [Fact]
    public async Task A_lost_list_of_placeholders_takes_no_frame_for_one_unasked()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        SegmentInfo lost;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Profile(1, ["main", "lost"]), Profile(2, ["main"])], Ct);
            lost = (await store.SealProfilesAsync(Ct))!;
        }

        File.Delete(Path.Combine(_dataPath, lost.Frames!));
        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            migration.UnknownFrames = UnknownFrameNames.Placeholder;
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
        }

        var list = EventMigrationState.Read(_dataPath)!.Copied[lost.Path].Placeholders!;
        File.Delete(list.PathIn(_dataPath));
        await ch.ExecuteNonQueryAsync("ALTER TABLE profile_samples DELETE WHERE value = 1 SETTINGS mutations_sync = 1", null, null, Ct);
        using var reopened = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        using var embedded = DuckDbEventStore.Open(_dataPath);
        var error = await Assert.ThrowsAsync<LostFrameNamesException>(() => reopened.CutOverAsync(embedded, cancellationToken: Ct));
        Assert.Contains($"The list of frame ids copied as placeholders, {list.PathIn(_dataPath)}, can't be read", error.Message);
        Assert.Contains("So none of the segment's frame ids could be taken for its copy's placeholders.", error.Message);
        Assert.Contains("--unknown-frames placeholder", error.Message);

        reopened.UnknownFrames = UnknownFrameNames.Placeholder;
        var day = Assert.Single(await reopened.CutOverAsync(embedded, cancellationToken: Ct), d => d.Signal == "profile_samples");
        Assert.Equal((2L, 2L, 1L, false), (day.Embedded, day.ClickHouse, day.Inserted, day.Failed));
    }

    // Council r4 (Sol): a profile segment is copied with one lost frame named nowhere (a placeholder) and another named in
    // an older segment's frames file, deleted since. ClickHouse lost the row, so the cutover stages the segment again: the
    // name the copy found isn't made a placeholder unasked (the checkpoint allows the copy's own placeholders only), so the
    // cutover stops with the frames error; told to use placeholders, it copies the row back with them.
    [Fact]
    public async Task A_name_the_copy_found_is_not_made_a_placeholder_unasked()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        SegmentInfo older, lost;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Profile(1, ["found"]) with { Timestamp = T0.AddDays(-2), EndTime = T0.AddDays(-2) }], Ct);
            older = (await store.SealProfilesAsync(Ct))!;
            await store.AppendAsync([Profile(2, ["found", "lost"])], Ct);
            lost = (await store.SealProfilesAsync(Ct))!;
        }

        File.Delete(Path.Combine(_dataPath, lost.Frames!));
        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            migration.UnknownFrames = UnknownFrameNames.Placeholder;
            Assert.Equal(2, await migration.BackfillAsync(cancellationToken: Ct));
            Assert.Equal([ProfileSample.FrameId("lost")], migration.State.Copied[lost.Path].ReadPlaceholderFrames(_dataPath));
            Assert.Null(migration.State.Copied[older.Path].ReadPlaceholderFrames(_dataPath));
        }

        // The older segment's day isn't checked again (its fingerprints match), so only its frames file matters here.
        File.Delete(Path.Combine(_dataPath, older.Frames!));
        await ch.ExecuteNonQueryAsync("ALTER TABLE profile_samples DELETE WHERE value = 2 SETTINGS mutations_sync = 1", null, null, Ct);
        using var reopened = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        using var embedded = DuckDbEventStore.Open(_dataPath);
        var error = await Assert.ThrowsAsync<LostFrameNamesException>(() => reopened.CutOverAsync(embedded, cancellationToken: Ct));
        Assert.Contains($"has 1 frame id with no name (one: {ProfileSample.FrameId("found"):x16})", error.Message);
        Assert.Equal(0L, await Count(ch, "SELECT count() FROM profile_samples WHERE value = 2"));

        reopened.UnknownFrames = UnknownFrameNames.Placeholder;
        var day = Assert.Single(await reopened.CutOverAsync(embedded, cancellationToken: Ct), d => d.Signal == "profile_samples" && d.Day == DateOnly.FromDateTime(T0.UtcDateTime));
        Assert.Equal((1L, 1L, 1L, false), (day.Embedded, day.ClickHouse, day.Inserted, day.Failed));
        Assert.Equal(1L, await Count(ch, $"""
            SELECT count() FROM profile_samples
            WHERE value = 2 AND stack = ['<unknown frame {ProfileSample.FrameId("found"):x16}>', '<unknown frame {ProfileSample.FrameId("lost"):x16}>']
            """));
    }

    // Council r5 (Neon, Opus): an earlier version's checkpoint of a profile segment whose frames file is lost is given its
    // fingerprints by a run told to use placeholders; the checkpoint records them as the copy's would, so a cutover not
    // told so stages the segment again with them (ClickHouse lost its row) rather than stop with the frames error.
    [Fact]
    public async Task An_older_checkpoint_fingerprinted_with_placeholders_is_checked_with_them()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        SegmentInfo lost;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Profile(1, ["main", "lost"]), Profile(2, ["main"])], Ct);
            lost = (await store.SealProfilesAsync(Ct))!;
        }

        File.Delete(Path.Combine(_dataPath, lost.Frames!));
        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            migration.UnknownFrames = UnknownFrameNames.Placeholder;
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
        }

        var old = EventMigrationState.Read(_dataPath)!;
        (old with { Copied = old.Copied.ToDictionary(c => c.Key, c => c.Value with { Days = null, PrintVersion = 0, Placeholders = null }) }).Write(_dataPath);
        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            migration.UnknownFrames = UnknownFrameNames.Placeholder;
            Assert.Equal(1, await migration.FingerprintAsync(Ct));
            Assert.Equal(new[] { ProfileSample.FrameId("main"), ProfileSample.FrameId("lost") }.Order(), Assert.Single(migration.State.Copied.Values).ReadPlaceholderFrames(_dataPath));
        }

        await ch.ExecuteNonQueryAsync("ALTER TABLE profile_samples DELETE WHERE value = 1 SETTINGS mutations_sync = 1", null, null, Ct);
        using var reopened = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        using var embedded = DuckDbEventStore.Open(_dataPath);
        var day = Assert.Single(await reopened.CutOverAsync(embedded, cancellationToken: Ct), d => d.Signal == "profile_samples");
        Assert.Equal((2L, 2L, 1L, false), (day.Embedded, day.ClickHouse, day.Inserted, day.Failed));
    }

    // Council r5 (Neon): an earlier version's checkpoint whose segment file is gone though the catalog lists it: the
    // cutover, counting its rows again, refuses with how to restore it.
    [Fact]
    public async Task An_older_checkpoint_whose_file_is_missing_refuses_the_cutover()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync([Plain("s1", T0)], Ct);
            await store.SealSpansAsync(Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
        }

        var old = EventMigrationState.Read(_dataPath)!;
        (old with { Copied = old.Copied.ToDictionary(c => c.Key, c => c.Value with { Days = null }) }).Write(_dataPath);
        var path = Assert.Single(old.Copied.Keys);
        File.Delete(Path.Combine(_dataPath, path));

        using var reopened = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        using var embedded = DuckDbEventStore.Open(_dataPath);
        var refused = await Assert.ThrowsAsync<EventMigrationException>(() => reopened.CutOverAsync(embedded, cancellationToken: Ct));
        Assert.Equal($"Segment {path} is in the catalog but its file is missing, so its rows can't be counted. Restore it from a backup of the data folder.", refused.Message);
    }

    /// <summary>
    /// Attributes the copy rewrites as ingest writes them (<see cref="ClickHouseMigration.AttributesToFix"/>, #327): two
    /// versions of a span sent in one batch (one key) keep their own values; a segment of integers beyond 64 bits whose
    /// rewrites come to megabytes, more than a request field takes, is copied whole; and one of 64-bit ids of 19 and 20
    /// digits (negative Int64, UInt64) and the largest double as ingest writes it is copied as it is, none of it
    /// rewritten. With parts and inserts made small, the segments to rewrite are rewritten in several parts of their
    /// attributes' texts (a span's two versions may be in different ones), each part's fixes sent in several inserts; and
    /// the events move in several parts of their keys.
    /// </summary>
    [Fact]
    public async Task Attributes_to_rewrite_keep_their_own_values_however_many_there_are()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        const int events = 3000;
        const int spans = 300;
        const ulong id = 12_345_678_901_234_567_890;
        const long negative = -1_000_000_000_000_000_000;
        var twoTo64 = System.Numerics.BigInteger.Pow(2, 64);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            // Two versions of each span in one batch (one key), 2^64 + i and 2^65 + i, with text of their own.
            await store.AppendAsync(
            [
                .. Enumerable.Range(0, spans).SelectMany(i => new[] { twoTo64 + i, (2 * twoTo64) + i }.Select(big => Span($"s{i}", T0) with
                {
                    Attributes = new Dictionary<string, JsonElement>
                    {
                        ["big"] = JsonDocument.Parse(big.ToString(CultureInfo.InvariantCulture)).RootElement,
                        ["text"] = JsonSerializer.SerializeToElement(new string('y', 1000)),
                    },
                })),
            ], Ct);
            await store.SealSpansAsync(Ct);

            // Integers beyond 64 bits, each event with text of its own.
            await store.AppendAsync(Events(0, i => new()
            {
                ["big"] = JsonDocument.Parse((System.Numerics.BigInteger.Pow(2, 64) + i).ToString(CultureInfo.InvariantCulture)).RootElement,
                ["text"] = JsonSerializer.SerializeToElement(new string('x', 400) + i.ToString(CultureInfo.InvariantCulture)),
            }), Ct);
            await store.SealAsync(Ct);

            // 64-bit ids of 19 and 20 digits, and the largest double as ingest writes it: as they are.
            await store.AppendAsync(Events(1, i => new()
            {
                ["neg"] = JsonDocument.Parse((negative - i).ToString(CultureInfo.InvariantCulture)).RootElement,
                ["id"] = JsonDocument.Parse((id + (ulong)i).ToString(CultureInfo.InvariantCulture)).RootElement,
                ["max"] = JsonDocument.Parse(i % 2 == 0 ? "1.7976931348623157E+308" : "-1.7976931348623157E+308").RootElement,
            }), Ct);
            await store.SealAsync(Ct);
        }

        // About 600 KB of span attributes to fix, and 1.3 MB of events: parts of 256 KB, inserts of 64K characters. In a
        // session (a connection string may ask for one), which runs one query at a time: the fixes are read and inserted
        // outside it.
        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection + ";UseSession=true", Ct))
        {
            migration.FixBytesPerPart = 256 * 1024;
            migration.FixCharsPerInsert = 64 * 1024;
            migration.KeysPerPart = 1000;
            await migration.BackfillAsync(cancellationToken: Ct);
        }

        using (var reader = await ch.ExecuteReaderAsync("SELECT JSONExtractFloat(attributes, 'big') FROM spans WHERE span_id = 's0' ORDER BY 1", null, null, Ct))
        {
            var bigs = new List<double>();
            while (await reader.ReadAsync(Ct))
            {
                bigs.Add(reader.GetDouble(0));
            }

            Assert.Equal([18446744073709551616.0, 36893488147419103232.0], bigs);
        }

        // Each span's two versions: one of 2^64 + i, one of 2^65 + i (as doubles, which tell them apart).
        Assert.Equal(
            new long[] { 2 * spans, spans, 2 * spans, spans },
            await Counts(ch, """
                SELECT count(), uniqExact(span_id), countIf(JSONType(attributes, 'big') = 'Double'),
                       countIf(JSONExtractFloat(attributes, 'big') < 3e19)
                FROM spans
                """));
        Assert.Equal(0L, await Count(ch, "SELECT count() FROM (SELECT span_id FROM spans GROUP BY span_id HAVING min(JSONExtractFloat(attributes, 'big')) > 3e19 OR max(JSONExtractFloat(attributes, 'big')) < 3e19)"));

        Assert.Equal(
            new long[] { events, events },
            await Counts(ch, "SELECT countIf(JSONType(attributes, 'big') = 'Double'), uniqExact(JSONExtractString(attributes, 'text')) FROM events WHERE has(JSONExtractKeys(attributes), 'big')"));
        Assert.True(await Count(ch, "SELECT sum(length(attributes)) FROM events WHERE has(JSONExtractKeys(attributes), 'big')") > 1024 * 1024);
        Assert.Equal(
            new long[] { events, events, negative - events + 1, negative, (long)(id % 1_000_000), (long)(id % 1_000_000) + events - 1, events },
            await Counts(ch, """
                SELECT countIf(JSONType(attributes, 'neg') = 'Int64'), countIf(JSONType(attributes, 'id') = 'UInt64'),
                       min(JSONExtractInt(attributes, 'neg')), max(JSONExtractInt(attributes, 'neg')),
                       min(JSONExtractUInt(attributes, 'id') % 1000000), max(JSONExtractUInt(attributes, 'id') % 1000000),
                       countIf(isFinite(JSONExtractFloat(attributes, 'max')) AND abs(JSONExtractFloat(attributes, 'max')) > 1.79e308)
                FROM events WHERE has(JSONExtractKeys(attributes), 'neg')
                """));

        // Rewritten: the spans and the integers beyond 64 bits, not the ids, in several parts of each segment to rewrite
        // and several inserts to each part's fixes. (The log may lag the inserts a little.)
        const string FixInserts = """
            SELECT sum(written_rows), count() FROM system.query_log
            WHERE type = 'QueryFinish' AND current_database = currentDatabase() AND query_kind = 'Insert'
              AND arrayExists(t -> match(t, '_fixes[0-9]+$'), tables) AND NOT query ILIKE '%SELECT%'
            """;
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); ; await Task.Delay(200, Ct))
        {
            await ch.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, Ct);
            if ((await Counts(ch, FixInserts))[0] >= (2 * spans) + events || waited.Elapsed > TimeSpan.FromSeconds(10))
            {
                break;
            }
        }

        const string Parts = """
            SELECT uniqExactIf(query_id, match(query_id, ':migration_spans_[0-9a-f]+:fix[0-9]+$')),
                   uniqExactIf(query_id, match(query_id, ':migration_events_[0-9a-f]+:fix[0-9]+$')),
                   uniqExactIf(query_id, match(query_id, ':fix[0-9]*$')),
                   uniqExactIf(replaceRegexpOne(query_id, '_[0-9]+$', ''), match(query_id, ':migration_events_[0-9a-f]+:move[0-9]+(_[0-9]+)?$')),
                   uniqExactIf(query_id, match(query_id, ':move$'))
            FROM system.query_log
            WHERE type = 'QueryFinish' AND current_database = currentDatabase() AND query_kind = 'Insert'
            """;
        var inserts = await Counts(ch, FixInserts);
        Assert.Equal((2L * spans) + events, inserts[0]);
        var moves = await Counts(ch, Parts);
        Assert.True(moves[0] >= 2 && moves[1] >= 2, $"Parts rewritten: {moves[0]} of spans, {moves[1]} of events.");
        Assert.Equal(moves[0] + moves[1], moves[2]); // the ids' segment: nothing to rewrite
        Assert.Equal(6L, moves[3]); // the events' segments: 3000 keys each, in parts of 1000
        Assert.Equal(1L, moves[4]); // the spans: 600 rows, one part

        // Every part of the segments to rewrite (each row has a number to fix) wrote its fixes, to a table of its own (the
        // staging table's name, _fixes and the part), in more than one insert.
        const string FixTables = """
            SELECT arrayJoin(arrayFilter(t -> match(t, '\\.migration_(spans|events)_[0-9a-f]+_fixes[0-9]+$'), tables)) AS part, count() AS inserts,
                   groupArray(query_id) AS ids
            FROM system.query_log
            WHERE type = 'QueryFinish' AND current_database = currentDatabase() AND query_kind = 'Insert' AND NOT query ILIKE '%SELECT%'
            GROUP BY part
            """;
        var perPart = await Counts(ch, $"SELECT count(), min(inserts), max(inserts), sum(inserts) FROM ({FixTables})");
        if (perPart[0] != moves[0] + moves[1] || perPart[1] < 2 || perPart[3] != inserts[1])
        {
            var ids = await ch.ExecuteScalarAsync(
                "SELECT toString(groupArray(20)((query_id, tables))) FROM system.query_log WHERE type = 'QueryFinish' AND current_database = currentDatabase() AND query_kind = 'Insert'",
                null, null, Ct);
            Assert.Fail($"{moves[0] + moves[1]} parts moved, {perPart[0]} fixes tables, {perPart[1]} to {perPart[2]} inserts each, {perPart[3]} of {inserts[1]} inserts of fixes. Inserts: {ids}");
        }

        Assert.Equal(0L, await Count(ch, "SELECT count() FROM system.tables WHERE database = currentDatabase() AND name LIKE 'migration%'"));
    }

    // count events of attributes(i), a millisecond apart from the start of day (and minute) n.
    private static LogEvent[] Events(int n, Func<int, Dictionary<string, JsonElement>> attributes) =>
    [
        .. Enumerable.Range(0, 3000).Select(i => new LogEvent
        {
            Id = Guid.NewGuid(),
            Timestamp = T0.AddDays(n).AddMilliseconds(i),
            IngestedAt = T0,
            Level = LogLevels.Information,
            Message = "n" + n.ToString(CultureInfo.InvariantCulture),
            MessageTemplate = "n",
            TemplateHash = 1,
            Attributes = attributes(i),
            Resource = new Dictionary<string, string>(),
        }),
    ];

    [Fact]
    public async Task Refuses_a_target_with_data_and_bad_arguments()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        await ClickHouseSchema.MigrateAsync(new ClickHouseOptions { ConnectionString = connection }, Ct);
        using (var ch = clickHouse.Client(database))
        {
            await ch.ExecuteNonQueryAsync("INSERT INTO spans (trace_id, span_id, name, kind, start, duration_ns, status, attributes, events, links, ingested_at) VALUES ('t', 's', 'n', 'Server', now(), 1, 'Ok', '{}', '[]', '[]', now())", null, null, Ct);
        }

        var (code, output) = await RunAsync("migrate", "events", "--to", "clickhouse", "--connection", connection);
        Assert.Equal(1, code);
        Assert.Contains("empty", output);
        Assert.Null(EventMigrationState.Read(_dataPath));

        Assert.Equal(2, (await RunAsync("migrate", "events", "--to", "postgres")).Code);
        Assert.Equal(2, (await RunAsync("migrate", "events", "--to", "clickhouse")).Code);
        Assert.Equal(2, (await RunAsync("migrate", "events", "--to", "clickhouse", "--overwrite")).Code);
        Assert.Equal(2, (await RunAsync("migrate", "events", "--to", "clickhouse", "--unknown-frames", "maybe")).Code);
        Assert.Equal(2, (await RunAsync("migrate", "events", "--to", "clickhouse", "--unknown-frames")).Code);
        Assert.Equal(2, (await RunAsync("migrate", "metadata", "--to", "postgres", "--unknown-frames", "placeholder")).Code);
    }

    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    private static Span Span(string spanId, DateTimeOffset start, bool retry = false) => new()
    {
        TraceId = TraceId,
        SpanId = spanId,
        Name = $"op {spanId}",
        Kind = SpanKinds.Server,
        Start = start,
        DurationNs = 1_000,
        Status = SpanStatuses.Ok,
        IngestedAt = start.AddSeconds(retry ? 2 : 0),
        Service = "checkout",
        Attributes = new Dictionary<string, JsonElement> { ["big"] = JsonSerializer.SerializeToElement(1e300) },
    };

    // A span whose attributes ClickHouse's ingest writes as the segment holds them, for rows inserted into ClickHouse directly.
    private static Span Plain(string spanId, DateTimeOffset start) =>
        Span(spanId, start) with { Attributes = new Dictionary<string, JsonElement> { ["k"] = JsonSerializer.SerializeToElement("v") } };

    private static ProfileSample Profile(long value, string[] stack) => new()
    {
        Timestamp = T0,
        EndTime = T0,
        Service = "checkout",
        Type = "cpu",
        Unit = "nanoseconds",
        Stack = stack,
        Value = value,
        // One profile each: two empty stacks of one profile would share ClickHouse's dedup key (the value isn't in it).
        ProfileId = "p" + value.ToString(CultureInfo.InvariantCulture),
        IngestedAt = T0,
    };

    private static string Describe(LogEvent e) =>
        $"{e.Id} {e.Timestamp:O} {e.Message} {e.Level} {JsonSerializer.Serialize(e.Attributes.Keys.Order())}";

    private static async Task PostAsync(TellTailFactory server, string json)
    {
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        (await server.CreateClient().PostAsync("/api/ingest/json", content, Ct)).EnsureSuccessStatusCode();
    }

    private async Task<(int Code, string Output)> RunAsync(params string[] args)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:DataPath"] = _dataPath })
            .Build();
        using var output = new StringWriter();
        var code = await MigrateCommand.RunAsync(args, configuration, _dataPath, output, output, Ct);
        return (code, output.ToString());
    }

    private static async Task<long> Count(ClickHouseClient client, string sql) =>
        Convert.ToInt64(await client.ExecuteScalarAsync(sql, null, null, Ct), CultureInfo.InvariantCulture);

    private static async Task<List<string>> Strings(ClickHouseClient client, string sql)
    {
        using var reader = await client.ExecuteReaderAsync(sql, null, null, Ct);
        var values = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    private static async Task<long[]> Counts(ClickHouseClient client, string sql)
    {
        using var reader = await client.ExecuteReaderAsync(sql, null, null, Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return [.. Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToInt64(reader.GetValue(i), CultureInfo.InvariantCulture))];
    }

    private static async Task WaitUntilAsync(ClickHouseClient client, string count, long expected)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(30); await Count(client, count) != expected; await Task.Delay(50, Ct))
        {
            Assert.True(DateTime.UtcNow < deadline, $"Still not {expected}: {count}");
        }
    }

    private sealed class CancelOnReport(CancellationTokenSource cancel) : IProgress<EventMigrationProgress>
    {
        public void Report(EventMigrationProgress value) => cancel.Cancel();
    }

    /// <summary>Runs <paramref name="mutation"/> in ClickHouse at the first report, before the copy goes on.</summary>
    private sealed class MutateOnReport(ClickHouseClient client, string mutation) : IProgress<EventMigrationProgress>
    {
        private int _reported;

        public void Report(EventMigrationProgress value)
        {
            if (Interlocked.Exchange(ref _reported, 1) == 0)
            {
                client.ExecuteNonQueryAsync(mutation, null, null, Ct).GetAwaiter().GetResult();
            }
        }
    }
}
