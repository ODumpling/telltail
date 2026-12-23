using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Data.Audit;
using TellTail.Migration.Events;
using TellTail.Server;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;
using static TellTail.Server.StorageMigrationEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// The Settings › Storage migration wizard's API: connection test, copy inside the running server, pause that survives
/// a restart, verification and an in-server cutover, then the restart onto ClickHouse.
/// </summary>
public sealed class StorageMigrationTests(ClickHouseBackend clickHouse) : IClassFixture<ClickHouseBackend>, IDisposable
{
    private const string Api = "/api/admin/storage/migration";
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-30T10:00:00Z", CultureInfo.InvariantCulture);

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-wizard-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Copies_pauses_across_a_restart_verifies_and_cuts_over_while_the_server_runs()
    {
        var (connection, database) = Connection();
        using var ch = clickHouse.Client(database);
        IReadOnlyList<LogEvent> embedded;

        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var admin = server.CreateAuthenticatedClient();
            var store = server.Services.GetRequiredService<DuckDbEventStore>();
            await SealedSegmentsAsync(server, store);

            Assert.Equal(HttpStatusCode.Forbidden, (await server.CreateAuthenticatedClient("Viewer").GetAsync(Api, Ct)).StatusCode);
            Assert.Equal(MigrationPhases.None, (await StatusAsync(admin)).Status.Phase);

            // A wrong password: refused, and never echoed.
            var wrong = await (await admin.PostAsJsonAsync($"{Api}/test", connection with { Password = "not-the-password-123" }, Ct))
                .Content.ReadFromJsonAsync<ConnectionTestResult>(Ct);
            Assert.False(wrong!.Ok);
            Assert.DoesNotContain("not-the-password-123", wrong.Message);
            Assert.Contains("refused the user name or password", wrong.Message); // worded here, not quoted from the target
            var invalid = await admin.PostAsJsonAsync($"{Api}/test", connection with { Host = "http://x/y", Port = 0 }, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Contains("\"host\"", await invalid.Content.ReadAsStringAsync(Ct));

            var good = await (await admin.PostAsJsonAsync($"{Api}/test", connection, Ct)).Content.ReadFromJsonAsync<ConnectionTestResult>(Ct);
            Assert.True(good!.Ok, good.Message);
            Assert.Contains("will be created", good.Message);

            // Start: copies the three segments in the background.
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(Api, connection, Ct)).StatusCode);
            var status = await WaitForAsync(admin, MigrationPhases.Ready);
            Assert.Equal((3, 3, 5L, 5L), (status.Progress!.SegmentsDone, status.Progress.SegmentsTotal, status.Progress.RowsDone, status.Progress.RowsTotal));
            Assert.Equal(new MigrationTarget(connection.Host!, connection.Port!.Value, false, database, connection.Username!), status.Target);
            Assert.Equal(3, status.RecentSegments.Count);
            Assert.DoesNotContain(connection.Password!, await admin.GetStringAsync(Api, Ct));
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(Api, connection, Ct)).StatusCode);

            // New events go to both stores.
            await IngestAsync(server, "dual-written", T0.AddDays(1));
            Assert.Equal(1L, await CountAsync(ch, "SELECT count() FROM events WHERE message = 'dual-written'"));

            // A metric point too (council r1, Neon: the catch-up copies every signal's segments sealed since).
            await server.Services.GetRequiredService<IMetricStore>().AppendAsync(
                [
                    new MetricPoint
                    {
                        Name = "dual-written",
                        Type = TellTail.Query.MetricType.Gauge,
                        Temporality = MetricTemporalities.Unspecified,
                        Timestamp = T0.AddDays(1),
                        StartTime = T0.AddDays(1),
                        Value = 1,
                        Attributes = new Dictionary<string, System.Text.Json.JsonElement>(),
                        IngestedAt = T0.AddDays(1),
                    },
                ],
                Ct);

            // Paused, then segments are sealed: they stay uncopied across the restart.
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/pause", null, Ct)).StatusCode);
            Assert.Equal(MigrationPhases.Paused, (await StatusAsync(admin)).Status.Phase);
            await store.SealAsync(Ct);
            await store.SealMetricsAsync(Ct);
        }

        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var admin = server.CreateAuthenticatedClient();
            await Task.Delay(TimeSpan.FromSeconds(1), Ct);
            var paused = (await StatusAsync(admin)).Status;
            Assert.Equal((MigrationPhases.Paused, 3, 4), (paused.Phase, paused.Progress!.SegmentsDone, paused.Progress.SegmentsTotal));

            Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/resume", null, Ct)).StatusCode);
            var ready = await WaitForAsync(admin, MigrationPhases.Ready);
            Assert.Equal((4, 4), (ready.Progress!.SegmentsDone, ready.Progress.SegmentsTotal));
            // The new segments' rows were dual-written: copied without a second copy.
            Assert.Equal(1L, await CountAsync(ch, "SELECT count() FROM events WHERE message = 'dual-written'"));
            Assert.Equal(0L, Assert.Single(EventMigrationState.Read(_dataPath)!.Copied.Values, c => c.Signal == "metric_points").Inserted);
            Assert.Equal(1L, await CountAsync(ch, "SELECT count() FROM metric_points WHERE name = 'dual-written'"));

            // Left hot at the cutover and not in ClickHouse (written before the migration's state was read): the
            // cutover seals and copies it.
            await server.Services.GetRequiredService<DuckDbEventStore>().AppendAsync([Event("hot, not dual-written", T0.AddDays(1))], Ct);
            Assert.Equal(0L, await CountAsync(ch, "SELECT count() FROM events WHERE message = 'hot, not dual-written'"));

            Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/cutover", null, Ct)).StatusCode);
            var cut = await StatusAsync(admin);
            Assert.Equal(MigrationPhases.CutOver, cut.Status.Phase);
            Assert.True(cut.Status.RestartRequired);
            Assert.True(cut.Status.Verification!.Passed);
            Assert.Equal(["2026-11-30", "2026-12-01"], cut.Status.Verification.Days.Where(d => d.Signal == "events").Select(d => d.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            Assert.All(cut.Status.Verification.Days, d => Assert.False(d.Failed));
            Assert.Equal(1L, await CountAsync(ch, "SELECT count() FROM events WHERE message = 'hot, not dual-written'"));

            // Until the restart, new events are written to ClickHouse first (and still to the embedded store).
            await IngestAsync(server, "after the cutover", T0.AddDays(1));
            Assert.Equal(1L, await CountAsync(ch, "SELECT count() FROM events WHERE message = 'after the cutover'"));
            embedded = await server.Services.GetRequiredService<StoreReads>().Events.SearchAsync(new EventSearch { Limit = 100 }, Ct);
            Assert.Contains(embedded, e => e.Message == "after the cutover");

            var audit = await admin.GetStringAsync("/api/audit?action=storage", Ct);
            foreach (var action in new[] { AuditActions.StorageMigrationTest, AuditActions.StorageMigrationStart, AuditActions.StorageMigrationPause, AuditActions.StorageMigrationResume, AuditActions.StorageCutOver })
            {
                Assert.Contains(action, audit);
            }

            Assert.Contains($"{connection.Host}:{connection.Port}/{database}", audit);
            Assert.DoesNotContain(connection.Password!, audit);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(EventMigrationState.PathIn(_dataPath)));
            }
        }

        // Restarted: on ClickHouse, the same results; the wizard has nothing left to do.
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            Assert.IsType<ClickHouseEventStore>(server.Services.GetRequiredService<IEventStore>());
            var migrated = await server.Services.GetRequiredService<StoreReads>().Events.SearchAsync(new EventSearch { Limit = 100 }, Ct);
            Assert.Equal(embedded.Select(e => (e.Id, e.Timestamp, e.Message)), migrated.Select(e => (e.Id, e.Timestamp, e.Message)));

            var admin = server.CreateAuthenticatedClient();
            var status = await StatusAsync(admin);
            Assert.Equal((false, "clickHouse"), (status.Available, status.Unavailable));
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"{Api}/pause", null, Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"{Api}/test", connection, Ct)).StatusCode);
        }
    }

    [Fact]
    public async Task A_failed_verification_switches_nothing_lists_the_days_and_ingest_goes_on()
    {
        var (connection, database) = Connection();
        using var ch = clickHouse.Client(database);
        await using var server = TellTailFactory.WithDataPath(_dataPath, new Dictionary<string, string> { ["Storage:Provider"] = "Embedded" });
        var admin = server.CreateAuthenticatedClient();
        await SealedSegmentsAsync(server, server.Services.GetRequiredService<DuckDbEventStore>());
        Assert.Equal("Embedded", (await StatusAsync(admin)).ProviderOverride);

        // Not before every segment is copied.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"{Api}/cutover", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(Api, connection, Ct)).StatusCode);
        await WaitForAsync(admin, MigrationPhases.Ready);
        // One row stored twice, another lost: the check copies the lost one (it stays) and refuses for the other (#334).
        await ch.ExecuteNonQueryAsync("INSERT INTO events SELECT * FROM events WHERE message = 'segment 0 a'", null, null, Ct);
        await ch.ExecuteNonQueryAsync("ALTER TABLE events DELETE WHERE message = 'segment 0 b' SETTINGS mutations_sync = 1", null, null, Ct);

        var refused = await admin.PostAsync($"{Api}/cutover", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var body = await refused.Content.ReadAsStringAsync(Ct);
        Assert.Contains("nothing was switched", body);
        Assert.Contains("The check had copied 1 row(s) ClickHouse lacked first", body);
        Assert.Contains("delete migration/clickhouse.json", body);
        var status = (await StatusAsync(admin)).Status;
        Assert.Equal(MigrationPhases.Ready, status.Phase);
        Assert.False(status.Verification!.Passed);
        var failed = Assert.Single(status.Verification.Days, d => d.Failed);
        Assert.Equal(("events", 2L, 3L, 1L, 1L), (failed.Signal, failed.Embedded, failed.ClickHouse, failed.Duplicates, failed.Inserted));
        Assert.Contains("delete migration/clickhouse.json", status.Verification.Recovery);
        Assert.DoesNotContain("e.g.", status.Verification.Message);
        Assert.Equal(EventMigrationPhase.Backfilling, EventMigrationState.Read(_dataPath)!.Phase);

        // Ingest was only held during the attempt.
        await IngestAsync(server, "after the refusal", T0);
        Assert.Equal(1L, await CountAsync(ch, "SELECT count() FROM events WHERE message = 'after the refusal'"));
    }

    [Fact]
    public async Task Pause_answers_at_once_and_takes_effect_after_the_segment_being_copied()
    {
        var (connection, database) = Connection();
        using var ch = clickHouse.Client(database);
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        await SealedSegmentsAsync(server, server.Services.GetRequiredService<DuckDbEventStore>());
        await SlowCopiesAsync(database, seconds: 2);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(Api, connection, Ct)).StatusCode);
        await WaitUntilAsync(ch, "SELECT count() FROM system.processes WHERE startsWith(query_id, 'telltail-migration:')", running => running > 0);

        // Mid-segment: the answer doesn't wait for it.
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/pause", null, Ct)).StatusCode);
        Assert.Equal(MigrationPhases.Pausing, (await StatusAsync(admin)).Status.Phase);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"{Api}/resume", null, Ct)).StatusCode);

        var paused = await WaitForAsync(admin, MigrationPhases.Paused);
        Assert.Equal(1, paused.Progress!.SegmentsDone);
        Assert.Equal(0L, await CountAsync(ch, "SELECT count() FROM system.processes WHERE startsWith(query_id, 'telltail-migration:')"));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/resume", null, Ct)).StatusCode);
        Assert.Equal(3, (await WaitForAsync(admin, MigrationPhases.Ready)).Progress!.SegmentsDone);
        Assert.Equal(4L, await CountAsync(ch, "SELECT uniqExact(id) FROM events"));
        Assert.Equal(4L, await CountAsync(ch, "SELECT count() FROM events"));
    }

    [Fact]
    public async Task Ingest_during_the_cutover_waits_for_it_and_is_stored_once_in_both_stores()
    {
        var (connection, database) = Connection();
        using var ch = clickHouse.Client(database);
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        await SealedSegmentsAsync(server, store);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(Api, connection, Ct)).StatusCode);
        await WaitForAsync(admin, MigrationPhases.Ready);

        // Sealed since the copy (the cutover copies it before holding ingest), then rows left hot (copied while holding it).
        await SlowCopiesAsync(database, seconds: 1.5);
        await IngestAsync(server, "sealed since the copy", T0);
        await store.SealAsync(Ct);
        await IngestAsync(server, "hot", T0);

        // The segments are past the events limit: retention during the cutover would delete what it copies and counts.
        (await admin.PutAsJsonAsync("/api/retention", new { eventsDays = 1, spansDays = (int?)null, auditDays = 365 }, Ct)).EnsureSuccessStatusCode();
        var segments = (await store.ListSegmentsAsync(Ct)).Select(s => s.Id).Order().ToList();
        var cutover = admin.PostAsync($"{Api}/cutover", null, Ct);
        var retention = Task.Run(async () =>
        {
            await WaitForAsync(admin, MigrationPhases.CuttingOver);
            return (await (await admin.PostAsync("/api/retention/run", null, Ct)).Content.ReadFromJsonAsync<RetentionRun>(Ct))!;
        }, Ct);
        var acknowledged = new List<string>();
        var slowest = TimeSpan.Zero;
        for (var i = 0; !cutover.IsCompleted; i++)
        {
            var sent = Stopwatch.StartNew();
            (await PostEventAsync(server, $"during the cutover {i}", T0.AddDays(i % 3))).EnsureSuccessStatusCode();
            acknowledged.Add($"during the cutover {i}");
            slowest = TimeSpan.FromTicks(Math.Max(slowest.Ticks, sent.Elapsed.Ticks));
        }

        Assert.Equal(HttpStatusCode.NoContent, (await cutover).StatusCode);
        Assert.True(slowest > TimeSpan.FromSeconds(1), $"No ingest request waited for the cutover (slowest {slowest}).");
        var skipped = await retention;
        Assert.True(skipped.Paused);
        Assert.Equal(0, skipped.SegmentsDeleted);
        Assert.Superset(segments.ToHashSet(), (await store.ListSegmentsAsync(Ct)).Select(s => s.Id).ToHashSet());
        var status = (await StatusAsync(admin)).Status;
        Assert.Equal(MigrationPhases.CutOver, status.Phase);
        Assert.All(status.Verification!.Days, d => Assert.Equal(d.Embedded, d.ClickHouse));

        var embedded = await server.Services.GetRequiredService<StoreReads>().Events.SearchAsync(new EventSearch { Limit = 1000 }, Ct);
        foreach (var message in acknowledged)
        {
            Assert.Equal(1L, await CountAsync(ch, $"SELECT count() FROM events WHERE message = '{message}'"));
            Assert.Single(embedded, e => e.Message == message);
        }
    }

    [Fact]
    public async Task After_the_cutover_a_batch_ClickHouse_can_not_take_fails_and_is_not_acknowledged()
    {
        var (connection, database) = Connection();
        using var ch = clickHouse.Client(database);
        using var proxy = new TcpProxy(connection.Host!, connection.Port!.Value);
        connection = connection with { Host = "127.0.0.1", Port = proxy.Port };
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        await SealedSegmentsAsync(server, server.Services.GetRequiredService<DuckDbEventStore>());
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(Api, connection, Ct)).StatusCode);
        await WaitForAsync(admin, MigrationPhases.Ready);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/cutover", null, Ct)).StatusCode);

        proxy.Down();
        Assert.Equal(HttpStatusCode.InternalServerError, (await PostEventAsync(server, "while ClickHouse is down", T0)).StatusCode);
        var query = server.Services.GetRequiredService<StoreReads>().Events;
        Assert.DoesNotContain(await query.SearchAsync(new EventSearch { Limit = 100 }, Ct), e => e.Message == "while ClickHouse is down");

        // The client's retry, once ClickHouse is back.
        proxy.Up();
        (await PostEventAsync(server, "while ClickHouse is down", T0)).EnsureSuccessStatusCode();
        Assert.Equal(1L, await CountAsync(ch, "SELECT count() FROM events WHERE message = 'while ClickHouse is down'"));
        Assert.Single(await query.SearchAsync(new EventSearch { Limit = 100 }, Ct), e => e.Message == "while ClickHouse is down");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_lets_a_cutover_finish_or_interrupts_it_with_nothing_switched_and_audits_it(bool outOfTime)
    {
        var (connection, database) = Connection();
        using var ch = clickHouse.Client(database);
        Action<IServiceCollection> shutdown = s => s.Configure<HostOptions>(o => o.ShutdownTimeout = outOfTime ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(30));
        await using (var server = TellTailFactory.WithDataPath(_dataPath, services: shutdown))
        {
            var admin = server.CreateAuthenticatedClient();
            await SealedSegmentsAsync(server, server.Services.GetRequiredService<DuckDbEventStore>());
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(Api, connection, Ct)).StatusCode);
            await WaitForAsync(admin, MigrationPhases.Ready);
            await SlowCopiesAsync(database, seconds: 2);
            await IngestAsync(server, "hot", T0);

            // Stopped while the cutover copies the sealed hot rows, ingest held.
            var cutover = admin.PostAsync($"{Api}/cutover", null, Ct);
            await WaitUntilAsync(ch, "SELECT count() FROM system.processes WHERE startsWith(query_id, 'telltail-migration:')", running => running > 0);
            await server.DisposeAsync();
            await cutover.ContinueWith(_ => { }, Ct);
        }

        Assert.Equal(outOfTime ? EventMigrationPhase.Backfilling : EventMigrationPhase.CutOver, EventMigrationState.Read(_dataPath)!.Phase);
        await using (var server = TellTailFactory.WithDataPath(_dataPath, new Dictionary<string, string> { ["Storage:Provider"] = "Embedded" }))
        {
            var admin = server.CreateAuthenticatedClient();
            var audit = await admin.GetStringAsync($"/api/audit?action={AuditActions.StorageCutOver}", Ct);
            Assert.Contains(outOfTime ? "The server shut down during the cutover; nothing was switched." : "Verified and switched", audit);
            if (outOfTime)
            {
                // Resumed with the server; then the cutover is redone (its interrupted insert stopped first).
                await WaitForAsync(admin, MigrationPhases.Ready);
                Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/cutover", null, Ct)).StatusCode);
                Assert.Equal(1L, await CountAsync(ch, "SELECT count() FROM events WHERE message = 'hot'"));
            }
        }
    }

    [Fact]
    public async Task An_unreadable_state_file_does_not_stop_the_server_and_the_wizard_says_why()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(EventMigrationState.PathIn(_dataPath))!);
        await File.WriteAllTextAsync(EventMigrationState.PathIn(_dataPath), "{ not json", Ct);
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        await IngestAsync(server, "still ingesting", T0);

        var status = (await StatusAsync(admin)).Status;
        Assert.Equal(MigrationPhases.Failed, status.Phase);
        Assert.Contains("can't be read", status.Error);
        foreach (var action in new[] { "resume", "pause", "cutover" })
        {
            var refused = await admin.PostAsync($"{Api}/{action}", null, Ct);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("can't be read", await refused.Content.ReadAsStringAsync(Ct));
        }

        var audit = await admin.GetStringAsync("/api/audit?action=storage", Ct);
        Assert.Contains(AuditActions.StorageCutOver, audit);
        Assert.Contains("can't be read", audit);
    }

    // #280 r3, r4: profile segments whose frames files were lost by hand: one deleted, its names all in the hot table (which the
    // server's copy looks in): copied whole. The other's damaged, its "lost" named nowhere: the copy stops there, says which file,
    // why and how to go on, and the wizard offers placeholders; resumed with them, it copies "lost" as <unknown frame …>.
    [Fact]
    public async Task Lost_profile_frame_names_come_from_the_hot_table_or_as_placeholders_once_asked()
    {
        var (connection, database) = Connection();
        using var ch = clickHouse.Client(database);
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        await store.AppendAsync([Profile(1, "main", "hot")], Ct);
        var hot = (await store.SealProfilesAsync(Ct))!;
        await store.AppendAsync([Profile(2, "main", "lost")], Ct);
        var lost = (await store.SealProfilesAsync(Ct))!;
        await store.AppendAsync([Profile(4, "main", "hot")], Ct);
        File.Delete(Path.Combine(_dataPath, hot.Frames!));
        await File.WriteAllTextAsync(Path.Combine(_dataPath, lost.Frames!), "not a frames file", Ct);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(Api, connection, Ct)).StatusCode);
        MigrationStatus failed;
        for (var deadline = DateTime.UtcNow.AddSeconds(60); (failed = (await StatusAsync(admin)).Status).Phase != MigrationPhases.Failed; await Task.Delay(100, Ct))
        {
            Assert.True(DateTime.UtcNow < deadline, $"Still {failed.Phase}");
        }

        Assert.True(failed.LostFrameNames);
        Assert.Contains($"its frames file {Path.Combine(_dataPath, lost.Frames!)} can't be read (", failed.Error);
        Assert.DoesNotContain("didn't search the hot table", failed.Error);
        Assert.Contains("--unknown-frames placeholder", failed.Error);
        Assert.Contains("Resume with placeholders", failed.Error);

        var invalid = await admin.PostAsync($"{Api}/resume?unknownFrames=maybe", null, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("\"unknownFrames\"", await invalid.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/resume?unknownFrames=placeholder", null, Ct)).StatusCode);
        Assert.False((await WaitForAsync(admin, MigrationPhases.Ready)).LostFrameNames);

        using var reader = await ch.ExecuteReaderAsync("SELECT arrayStringConcat(stack, ';'), value FROM profile_samples ORDER BY value", null, null, Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add($"{reader.GetString(0)} {Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)}");
        }

        Assert.Equal(["main;hot 1", $"main;<unknown frame {ProfileSample.FrameId("lost"):x16}> 2"], rows);
        Assert.Contains("lost profile frame names as placeholders", await admin.GetStringAsync("/api/audit?action=storage", Ct));
    }

    // #334 (council r5, Sol): a profile segment copied with "lost" as a placeholder and "found" from an older segment's
    // frames file, deleted since; ClickHouse lost its row, so the cutover stages it again and stops at "found". The wizard
    // offers placeholders: the resume has nothing left to copy, so its choice holds for the cutover that follows, which
    // copies the row back with both as placeholders.
    [Fact]
    public async Task A_cutover_stopped_by_a_name_lost_since_the_copy_goes_on_once_resumed_with_placeholders()
    {
        var (connection, database) = Connection();
        using var ch = clickHouse.Client(database);
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        await store.AppendAsync([Profile(1, "found") with { Timestamp = T0.AddDays(-2), EndTime = T0.AddDays(-2) }], Ct);
        var older = (await store.SealProfilesAsync(Ct))!;
        await store.AppendAsync([Profile(2, "found", "lost")], Ct);
        var lost = (await store.SealProfilesAsync(Ct))!;
        File.Delete(Path.Combine(_dataPath, lost.Frames!));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(Api, connection, Ct)).StatusCode);
        MigrationStatus failed;
        for (var deadline = DateTime.UtcNow.AddSeconds(60); (failed = (await StatusAsync(admin)).Status).Phase != MigrationPhases.Failed; await Task.Delay(100, Ct))
        {
            Assert.True(DateTime.UtcNow < deadline, $"Still {failed.Phase}");
        }

        Assert.True(failed.LostFrameNames);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/resume?unknownFrames=placeholder", null, Ct)).StatusCode);
        await WaitForAsync(admin, MigrationPhases.Ready);

        File.Delete(Path.Combine(_dataPath, older.Frames!));
        await ch.ExecuteNonQueryAsync("ALTER TABLE profile_samples DELETE WHERE value = 2 SETTINGS mutations_sync = 1", null, null, Ct);
        var stopped = await admin.PostAsync($"{Api}/cutover", null, Ct);
        Assert.Equal(HttpStatusCode.InternalServerError, stopped.StatusCode);
        Assert.Contains($"(one: {ProfileSample.FrameId("found"):x16})", await stopped.Content.ReadAsStringAsync(Ct));
        Assert.True((await StatusAsync(admin)).Status.LostFrameNames);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/resume?unknownFrames=placeholder", null, Ct)).StatusCode);
        await WaitForAsync(admin, MigrationPhases.Ready);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/cutover", null, Ct)).StatusCode);
        Assert.Equal(1L, Convert.ToInt64(
            await ch.ExecuteScalarAsync(
                $"SELECT count() FROM profile_samples WHERE value = 2 AND stack = ['<unknown frame {ProfileSample.FrameId("found"):x16}>', " +
                $"'<unknown frame {ProfileSample.FrameId("lost"):x16}>']",
                null, null, Ct),
            CultureInfo.InvariantCulture));
    }

    // Council r6 (Neon): after a cutover stopped at a name lost since the copy and was resumed with placeholders, the
    // migration is started over (its state file deleted, the frames file back, a new database) without a restart. The new
    // migration's cutover isn't told to use placeholders: it stops at a name lost since its own copy, as unasked.
    [Fact]
    public async Task A_migration_started_over_is_not_told_an_earlier_one_s_placeholder_choice()
    {
        var (connection, database) = Connection();
        using var ch = clickHouse.Client(database);
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        await store.AppendAsync([Profile(1, "found") with { Timestamp = T0.AddDays(-2), EndTime = T0.AddDays(-2) }], Ct);
        var older = (await store.SealProfilesAsync(Ct))!;
        await store.AppendAsync([Profile(2, "found")], Ct);
        var lost = (await store.SealProfilesAsync(Ct))!;
        File.Delete(Path.Combine(_dataPath, lost.Frames!));
        var olderFrames = Path.Combine(_dataPath, older.Frames!);
        var kept = await File.ReadAllBytesAsync(olderFrames, Ct);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(Api, connection, Ct)).StatusCode);
        await WaitForAsync(admin, MigrationPhases.Ready);
        File.Delete(olderFrames);
        await ch.ExecuteNonQueryAsync("ALTER TABLE profile_samples DELETE WHERE value = 2 SETTINGS mutations_sync = 1", null, null, Ct);
        Assert.Equal(HttpStatusCode.InternalServerError, (await admin.PostAsync($"{Api}/cutover", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/resume?unknownFrames=placeholder", null, Ct)).StatusCode);
        await WaitForAsync(admin, MigrationPhases.Ready);

        File.Delete(Path.Combine(_dataPath, "migration", "clickhouse.json"));
        await File.WriteAllBytesAsync(olderFrames, kept, Ct);
        var (again, againDatabase) = Connection();
        using var chAgain = clickHouse.Client(againDatabase);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(Api, again, Ct)).StatusCode);
        await WaitForAsync(admin, MigrationPhases.Ready);

        File.Delete(olderFrames);
        await chAgain.ExecuteNonQueryAsync("ALTER TABLE profile_samples DELETE WHERE value = 2 SETTINGS mutations_sync = 1", null, null, Ct);
        var stopped = await admin.PostAsync($"{Api}/cutover", null, Ct);
        Assert.Equal(HttpStatusCode.InternalServerError, stopped.StatusCode);
        Assert.Contains($"(one: {ProfileSample.FrameId("found"):x16})", await stopped.Content.ReadAsStringAsync(Ct));
    }

    // #347: the placeholder choice made after a cutover stopped at a name lost since the copy is saved in the state: it
    // holds through a cutover refused for something to wait out (a mutation still running: 409, as the other refusals)
    // and a restart, until a cutover switches. The status says the cutover stopped, not the copy, and what the next one does.
    [Fact]
    public async Task The_cutover_s_placeholder_choice_holds_through_a_refused_cutover_and_a_restart_until_one_switches()
    {
        var (connection, database) = Connection();
        using var ch = clickHouse.Client(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var admin = server.CreateAuthenticatedClient();
            await CutOverStoppedAtALostNameAsync(admin, server.Services.GetRequiredService<DuckDbEventStore>(), ch, connection);

            Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/resume?unknownFrames=placeholder", null, Ct)).StatusCode);
            var ready = await WaitForAsync(admin, MigrationPhases.Ready);
            Assert.Equal((true, false), (ready.CutOverPlaceholders, ready.CutOverStopped));
            Assert.Equal(UnknownFrameNames.Placeholder, EventMigrationState.Read(_dataPath)!.CutOverUnknownFrames);

            // A mutation ClickHouse still runs (failing on every part, retried): a refusal to wait out, not a failure.
            await ch.ExecuteNonQueryAsync(
                "ALTER TABLE profile_samples UPDATE profile_id = concat(profile_id, toString(throwIf(value > 0, 'held'))) WHERE 1", null, null, Ct);
            var refused = await admin.PostAsync($"{Api}/cutover", null, Ct);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            var problem = await refused.Content.ReadAsStringAsync(Ct);
            Assert.Contains("The cutover stopped; nothing was switched. ClickHouse is still running a mutation of the profile_samples table", problem);
            Assert.Contains("then cut over again", problem);
            Assert.Contains("\"retryable\":true", problem);
            var status = (await StatusAsync(admin)).Status;
            Assert.Equal((MigrationPhases.Ready, true, null), (status.Phase, status.CutOverPlaceholders, status.Error));
            Assert.Contains("still running a mutation", await admin.GetStringAsync("/api/audit?action=storage", Ct));
        }

        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var admin = server.CreateAuthenticatedClient();
            Assert.True((await WaitForAsync(admin, MigrationPhases.Ready)).CutOverPlaceholders);
            await ch.ExecuteNonQueryAsync("KILL MUTATION WHERE database = currentDatabase() AND table = 'profile_samples' SYNC", null, null, Ct);

            Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/cutover", null, Ct)).StatusCode);
            Assert.Equal(1L, Convert.ToInt64(
                await ch.ExecuteScalarAsync(
                    $"SELECT count() FROM profile_samples WHERE value = 2 AND stack = ['<unknown frame {ProfileSample.FrameId("found"):x16}>', " +
                    $"'<unknown frame {ProfileSample.FrameId("lost"):x16}>']",
                    null, null, Ct),
                CultureInfo.InvariantCulture));
            var state = EventMigrationState.Read(_dataPath)!;
            Assert.Equal((EventMigrationPhase.CutOver, UnknownFrameNames.Fail), (state.Phase, state.CutOverUnknownFrames));
        }
    }

    // #347: a copy stopped at lost frame names drops the cutovers' placeholder choice (it offers a choice of its own, for that copy only).
    [Fact]
    public async Task A_copy_error_drops_the_cutover_s_placeholder_choice()
    {
        var (connection, database) = Connection();
        using var ch = clickHouse.Client(database);
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        await CutOverStoppedAtALostNameAsync(admin, store, ch, connection);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/resume?unknownFrames=placeholder", null, Ct)).StatusCode);
        Assert.True((await WaitForAsync(admin, MigrationPhases.Ready)).CutOverPlaceholders);

        // Sealed since, its frames file lost and its name nowhere else: the copy stops there.
        await store.AppendAsync([Profile(3, "gone")], Ct);
        var gone = (await store.SealProfilesAsync(Ct))!;
        File.Delete(Path.Combine(_dataPath, gone.Frames!));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/resume", null, Ct)).StatusCode);
        var failed = await WaitForFailureAsync(admin);
        Assert.Equal((true, false, false), (failed.LostFrameNames, failed.CutOverStopped, failed.CutOverPlaceholders));
        Assert.Equal(UnknownFrameNames.Fail, EventMigrationState.Read(_dataPath)!.CutOverUnknownFrames);
    }

    // Copies a profile segment whose frames file is lost ("lost" as a placeholder, "found" from an older segment's frames
    // file), then deletes that file and the segment's row in ClickHouse: the cutover stages the segment again and stops at
    // "found", a failure the status shows as the cutover's, with placeholders offered.
    private async Task CutOverStoppedAtALostNameAsync(HttpClient admin, DuckDbEventStore store, ClickHouseClient ch, ConnectionRequest connection)
    {
        await store.AppendAsync([Profile(1, "found") with { Timestamp = T0.AddDays(-2), EndTime = T0.AddDays(-2) }], Ct);
        var older = (await store.SealProfilesAsync(Ct))!;
        await store.AppendAsync([Profile(2, "found", "lost")], Ct);
        var lost = (await store.SealProfilesAsync(Ct))!;
        File.Delete(Path.Combine(_dataPath, lost.Frames!));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(Api, connection, Ct)).StatusCode);
        var copyFailed = await WaitForFailureAsync(admin);
        Assert.Equal((true, false), (copyFailed.LostFrameNames, copyFailed.CutOverStopped));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/resume?unknownFrames=placeholder", null, Ct)).StatusCode);
        Assert.False((await WaitForAsync(admin, MigrationPhases.Ready)).CutOverPlaceholders); // a copy's choice is for that copy

        File.Delete(Path.Combine(_dataPath, older.Frames!));
        await ch.ExecuteNonQueryAsync("ALTER TABLE profile_samples DELETE WHERE value = 2 SETTINGS mutations_sync = 1", null, null, Ct);
        Assert.Equal(HttpStatusCode.InternalServerError, (await admin.PostAsync($"{Api}/cutover", null, Ct)).StatusCode);
        var stopped = (await StatusAsync(admin)).Status;
        Assert.Equal((MigrationPhases.Failed, true, true, false), (stopped.Phase, stopped.LostFrameNames, stopped.CutOverStopped, stopped.CutOverPlaceholders));
        Assert.Contains($"(one: {ProfileSample.FrameId("found"):x16})", stopped.Error);
    }

    private static async Task<MigrationStatus> WaitForFailureAsync(HttpClient admin)
    {
        MigrationStatus status;
        for (var deadline = DateTime.UtcNow.AddSeconds(60); (status = (await StatusAsync(admin)).Status).Phase != MigrationPhases.Failed; await Task.Delay(100, Ct))
        {
            Assert.True(DateTime.UtcNow < deadline, $"Still {status.Phase}");
        }

        return status;
    }

    // Ingested now, so the background sealer leaves the hot one hot.
    private static ProfileSample Profile(long value, params string[] stack) => new()
    {
        Timestamp = T0,
        EndTime = T0,
        Service = "checkout",
        Type = "cpu",
        Unit = "nanoseconds",
        Stack = stack,
        Value = value,
        ProfileId = "p" + value.ToString(CultureInfo.InvariantCulture),
        IngestedAt = DateTimeOffset.UtcNow,
    };

    // The cutover copies the rollups' buckets as built, with the builder paused from before ingest is held; once switched it
    // stays paused (the buckets are built on ClickHouse after the restart, from the copy). A cutover that fails resumes it.
    [Fact]
    public async Task The_cutover_copies_the_rollups_with_their_builder_paused_until_the_restart()
    {
        var (connection, database) = Connection();
        using var ch = clickHouse.Client(database);
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        await SealedSegmentsAsync(server, store);
        (await admin.PostAsJsonAsync("/api/rollups", new { name = "messages", query = "select count(*) group by @Message", interval = "1h" }, Ct)).EnsureSuccessStatusCode();
        var runner = server.Services.GetRequiredService<RollupRunner>();
        var built = await runner.RunAsync(T0.AddDays(3), Ct);
        Assert.Equal((null, 1, false), (built.Error, built.Started, built.Paused));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(Api, connection, Ct)).StatusCode);
        await WaitForAsync(admin, MigrationPhases.Ready);

        // A row stored twice in ClickHouse: refused, nothing switched, and the builder builds again. Both copies deleted,
        // the next cutover's check copies the row back.
        await ch.ExecuteNonQueryAsync("INSERT INTO events SELECT * FROM events WHERE message = 'segment 0 a'", null, null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"{Api}/cutover", null, Ct)).StatusCode);
        Assert.False((await runner.RunAsync(T0.AddDays(3), Ct)).Paused);
        await ch.ExecuteNonQueryAsync("ALTER TABLE events DELETE WHERE message = 'segment 0 a' SETTINGS mutations_sync = 1", null, null, Ct);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/cutover", null, Ct)).StatusCode);
        Assert.True((await runner.RunAsync(T0.AddDays(4), Ct)).Paused);
        using var target = ClickHouseEventStore.Connect(clickHouse.ConnectionString(database));
        var copied = await target.ListRollupsAsync(Ct);
        Assert.Equal(await store.ListRollupsAsync(Ct), copied);
        Assert.Equal(4L, await CountAsync(ch, "SELECT count() FROM rollup_rows FINAL"));
    }

    private (ConnectionRequest Request, string Database) Connection()
    {
        var database = "w" + Guid.NewGuid().ToString("N");
        var settings = new ClickHouseClientSettings(clickHouse.ConnectionString(database));
        return (new ConnectionRequest(settings.Host, settings.Port, false, database, settings.Username, settings.Password), database);
    }

    /// <summary>Two event segments over two days, one span segment: 5 rows.</summary>
    private static async Task SealedSegmentsAsync(TellTailFactory server, DuckDbEventStore store)
    {
        for (var i = 0; i < 2; i++)
        {
            await IngestAsync(server, $"segment {i} a", T0.AddDays(i));
            await IngestAsync(server, $"segment {i} b", T0.AddDays(i));
            await store.SealAsync(Ct);
        }

        await store.AppendAsync(
            [new TellTail.Core.Traces.Span
            {
                TraceId = "4bf92f3577b34da6a3ce929d0e0e4736", SpanId = "00f067aa0ba902b7", Name = "op", Kind = "Server", Start = T0,
                DurationNs = 1000, Status = "Ok", IngestedAt = T0,
            }],
            Ct);
        await store.SealSpansAsync(Ct);
    }

    /// <summary>The migration's inserts (by query id) into events and spans take <paramref name="seconds"/> per block before writing it.</summary>
    private async Task SlowCopiesAsync(string database, double seconds)
    {
        await ClickHouseSchema.MigrateAsync(new ClickHouseOptions { ConnectionString = clickHouse.ConnectionString(database) }, Ct);
        using var ch = clickHouse.Client(database);
        foreach (var table in new[] { "events", "spans" })
        {
            await ch.ExecuteNonQueryAsync(
                $"ALTER TABLE {table} ADD COLUMN slow UInt8 DEFAULT if(startsWith(queryID(), 'telltail-migration:'), sleep({seconds.ToString(CultureInfo.InvariantCulture)}), 0)",
                null, null, Ct);
        }
    }

    private static async Task WaitUntilAsync(ClickHouseClient client, string count, Func<long, bool> done)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(30); !done(await CountAsync(client, count)); await Task.Delay(50, Ct))
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting on {count}");
        }
    }

    private static LogEvent Event(string message, DateTimeOffset at) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = at,
        IngestedAt = DateTimeOffset.UtcNow,
        Level = "Information",
        MessageTemplate = message,
        Message = message,
        TemplateHash = 1,
    };

    private static async Task IngestAsync(TellTailFactory server, string message, DateTimeOffset at) =>
        (await PostEventAsync(server, message, at)).EnsureSuccessStatusCode();

    private static async Task<HttpResponseMessage> PostEventAsync(TellTailFactory server, string message, DateTimeOffset at)
    {
        using var content = new StringContent($$"""[{ "timestamp": "{{at:O}}", "message": "{{message}}" }]""", System.Text.Encoding.UTF8, "application/json");
        return await server.CreateClient().PostAsync("/api/ingest/json", content, Ct);
    }

    private static async Task<MigrationStatusDto> StatusAsync(HttpClient admin) =>
        (await admin.GetFromJsonAsync<MigrationStatusDto>(Api, Ct))!;

    private static async Task<MigrationStatus> WaitForAsync(HttpClient admin, string phase)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(60); ; await Task.Delay(100, Ct))
        {
            var status = (await StatusAsync(admin)).Status;
            Assert.True(status.Error is null, status.Error);
            if (status.Phase == phase)
            {
                return status;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Still {status.Phase}");
        }
    }

    private static async Task<long> CountAsync(ClickHouseClient client, string sql) =>
        Convert.ToInt64(await client.ExecuteScalarAsync(sql, null, null, Ct), CultureInfo.InvariantCulture);
}
