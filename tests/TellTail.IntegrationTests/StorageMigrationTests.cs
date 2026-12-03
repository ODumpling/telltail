using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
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

            // Paused, then a segment is sealed: it stays uncopied across the restart.
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{Api}/pause", null, Ct)).StatusCode);
            Assert.Equal(MigrationPhases.Paused, (await StatusAsync(admin)).Status.Phase);
            await store.SealAsync(Ct);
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
            // The new segment's row was dual-written: copied without a second copy.
            Assert.Equal(1L, await CountAsync(ch, "SELECT count() FROM events WHERE message = 'dual-written'"));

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
            embedded = await server.Services.GetRequiredService<IEventQuery>().SearchAsync(new EventSearch { Limit = 100 }, Ct);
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
            var migrated = await server.Services.GetRequiredService<IEventQuery>().SearchAsync(new EventSearch { Limit = 100 }, Ct);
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
        await ch.ExecuteNonQueryAsync("ALTER TABLE events DELETE WHERE message = 'segment 0 a' SETTINGS mutations_sync = 1", null, null, Ct);

        var refused = await admin.PostAsync($"{Api}/cutover", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("nothing was switched", await refused.Content.ReadAsStringAsync(Ct));
        var status = (await StatusAsync(admin)).Status;
        Assert.Equal(MigrationPhases.Ready, status.Phase);
        Assert.False(status.Verification!.Passed);
        var failed = Assert.Single(status.Verification.Days, d => d.Failed);
        Assert.Equal(("events", 2L, 1L), (failed.Signal, failed.Embedded, failed.ClickHouse));
        Assert.Equal(EventMigrationPhase.Backfilling, EventMigrationState.Read(_dataPath)!.Phase);

        // Ingest was only held during the attempt.
        await IngestAsync(server, "after the refusal", T0);
        Assert.Equal(1L, await CountAsync(ch, "SELECT count() FROM events WHERE message = 'after the refusal'"));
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

    private static async Task IngestAsync(TellTailFactory server, string message, DateTimeOffset at)
    {
        using var content = new StringContent($$"""[{ "timestamp": "{{at:O}}", "message": "{{message}}" }]""", System.Text.Encoding.UTF8, "application/json");
        (await server.CreateClient().PostAsync("/api/ingest/json", content, Ct)).EnsureSuccessStatusCode();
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
