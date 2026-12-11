using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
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
            var secondRows = await server.Services.GetRequiredService<IEventQuery>().SearchAsync(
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

            embedded = await server.Services.GetRequiredService<IEventQuery>().SearchAsync(new EventSearch { Limit = 100 }, Ct);
            trace = await server.Services.GetRequiredService<ITraceQuery>().GetTraceAsync(TraceId, cancellationToken: Ct);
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
            var migrated = await server.Services.GetRequiredService<IEventQuery>().SearchAsync(new EventSearch { Limit = 100 }, Ct);
            Assert.Equal(embedded.Select(Describe), migrated.Select(Describe));
            var big = TellTail.Query.TqlParser.Parse("big > 1");
            Assert.Equal(3, (await server.Services.GetRequiredService<IEventQuery>().SearchAsync(new EventSearch { Filter = big }, Ct)).Count);
            var migratedTrace = await server.Services.GetRequiredService<ITraceQuery>().GetTraceAsync(TraceId, cancellationToken: Ct);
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
        await ch.ExecuteNonQueryAsync("ALTER TABLE events DELETE WHERE message = 'a' SETTINGS mutations_sync = 1", null, null, Ct);

        using var store = DuckDbEventStore.Open(_dataPath);
        var failed = await Assert.ThrowsAsync<VerificationFailedException>(() => migration.CutOverAsync(store, cancellationToken: Ct));
        var day = Assert.Single(failed.Days);
        Assert.Equal(("events", 2L, 1L), (day.Signal, day.Embedded, day.ClickHouse));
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

    [Fact]
    public async Task A_copy_cut_off_mid_segment_is_stopped_in_ClickHouse_before_the_segment_is_redone()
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

        // Resumed at once (the restart): the redo stops that insert first, else both would store the rows.
        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
            await WaitUntilAsync(ch, "SELECT count() FROM system.processes WHERE Settings['log_comment'] = 'first attempt'", 0);
            Assert.Equal((2L, 2L), await Counts(ch, "SELECT count(), uniqExact(id) FROM events") is [var rows, var ids] ? (rows, ids) : default);

            using var store = DuckDbEventStore.Open(_dataPath);
            var day = Assert.Single(await migration.CutOverAsync(store, cancellationToken: Ct));
            Assert.Equal((2L, 2L, 0L), (day.Embedded, day.ClickHouse, day.Duplicates));
        }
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
        // The refusal names the row, with its copies on each side.
        Assert.Contains("s1", Assert.Single(day.Samples!));
        Assert.Contains("1 in the segments, 2 in ClickHouse", failed.Message);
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
    }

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
}
