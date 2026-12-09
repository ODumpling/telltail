using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Storage;
using TellTail.Server;
using TellTail.Storage.Embedded;
using static TellTail.Server.RetentionEndpoints;
using static TellTail.Server.StorageAdminEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>Retention in the embedded store: which segments go, files and catalog, concurrent queries.</summary>
public sealed class RetentionStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T12:00:00Z");
    private static readonly RetentionPolicy SevenDays = new(TimeSpan.FromDays(7), null);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-retention-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Deletes_only_segments_whose_newest_event_is_older_than_the_cutoff()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var expired = await Seal(store, Now.AddDays(-30), Now.AddDays(-8), "expired");
        var straddling = await Seal(store, Now.AddDays(-9), Now.AddDays(-6));
        var recent = await Seal(store, Now.AddHours(-2), Now.AddHours(-1));
        await store.AppendAsync([Event(Now.AddDays(-20))], Ct);

        var result = await store.ApplyRetentionAsync(SevenDays, Now, Ct);

        Assert.Equal(new RetentionResult(Now.AddDays(-7), 1, expired.Rows, expired.Bytes), result);
        Assert.False(File.Exists(SegmentFile(expired)));
        Assert.True(File.Exists(SegmentFile(straddling)));
        Assert.True(File.Exists(SegmentFile(recent)));
        Assert.Equal([recent.Id, straddling.Id], (await store.ListSegmentsAsync(Ct)).Select(s => s.Id));
        Assert.Equal([recent.Id, straddling.Id], (await store.GetUsageAsync(Ct)).Segments.Select(s => s.Id));

        // Older events in a kept segment, and in hot, wait for a later pass; nothing newer than the cutoff is gone.
        var remaining = await SearchAll(store);
        Assert.Equal(1 + straddling.Rows + recent.Rows, remaining.Count);
        Assert.DoesNotContain(remaining, e => e.Service == "expired");
        Assert.Equal(0, store.PendingSegmentDeletes);

        // Once the old hot row is sealed, the next pass removes its segment.
        var sealedLater = (await store.SealAsync(Ct))!;
        Assert.Equal(1, (await store.ApplyRetentionAsync(SevenDays, Now, Ct)).SegmentsDeleted);
        Assert.False(File.Exists(SegmentFile(sealedLater)));
        Assert.Equal([recent.Id, straddling.Id], (await store.ListSegmentsAsync(Ct)).Select(s => s.Id));
    }

    [Fact]
    public async Task Keep_forever_and_nothing_expired_delete_nothing()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var segment = await Seal(store, Now.AddYears(-5), Now.AddYears(-4));

        Assert.Equal(RetentionResult.Nothing, await store.ApplyRetentionAsync(RetentionPolicy.KeepForever, Now, Ct));
        Assert.Equal(
            new RetentionResult(Now - TimeSpan.FromDays(3653), 0, 0, 0),
            await store.ApplyRetentionAsync(new(TimeSpan.FromDays(3653), null), Now, Ct));
        Assert.True(File.Exists(SegmentFile(segment)));
        Assert.Single(await store.ListSegmentsAsync(Ct));

        // Longer than the time since 1970, as on ClickHouse: nothing is that old.
        var longest = TimeSpan.FromDays(TellTail.Data.Retention.RetentionSettings.MaxDays);
        Assert.Equal(
            new RetentionResult(Now - longest, 0, 0, 0, Now - longest),
            await store.ApplyRetentionAsync(new(longest, longest), Now, Ct));
        Assert.Single(await store.ListSegmentsAsync(Ct));
    }

    [Fact]
    public async Task A_pause_skips_passes_once_the_running_one_finishes_and_ends_when_disposed()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var expired = await Seal(store, Now.AddDays(-30), Now.AddDays(-8));

        using (await store.PauseRetentionAsync(Ct))
        {
            var paused = await store.ApplyRetentionAsync(SevenDays, Now, Ct);
            Assert.True(paused.Paused);
            Assert.Equal((0, 0L), (paused.SegmentsDeleted, paused.RowsDeleted));
            Assert.True(File.Exists(SegmentFile(expired)));
        }

        var result = await store.ApplyRetentionAsync(SevenDays, Now, Ct);
        Assert.False(result.Paused);
        Assert.Equal(1, result.SegmentsDeleted);
        Assert.False(File.Exists(SegmentFile(expired)));
    }

    [Fact]
    public async Task A_pause_waits_for_a_pass_already_running()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var expired = await Seal(store, Now.AddDays(-30), Now.AddDays(-8));

        // A pass that has started (holding the maintenance lock) and waits to delete.
        await store.SealLock.WaitAsync(Ct);
        var pass = Task.Run(() => store.ApplyRetentionAsync(SevenDays, Now, Ct), Ct);
        while (!store.MaintenanceRunning)
        {
            await Task.Delay(10, Ct);
        }

        var pause = store.PauseRetentionAsync(Ct);
        await Task.Delay(200, Ct);
        Assert.False(pause.IsCompleted);

        store.SealLock.Release();
        using (await pause)
        {
            Assert.Equal(1, (await pass).SegmentsDeleted);
            Assert.False(File.Exists(SegmentFile(expired)));
            Assert.True((await store.ApplyRetentionAsync(SevenDays, Now, Ct)).Paused);
        }
    }

    [Fact]
    public async Task A_query_that_listed_a_segment_keeps_its_file_until_it_finishes()
    {
        var file = Path.Combine(_dataPath, "seg.parquet");
        await File.WriteAllTextAsync(file, "x", Ct);
        var reaper = new SegmentFileReaper(_dataPath);

        var before = reaper.Enter();
        reaper.Retire(["seg.parquet"]);
        var after = reaper.Enter();

        Assert.True(File.Exists(file));
        Assert.Equal(1, reaper.PendingCount);
        before.Dispose();
        Assert.False(File.Exists(file));
        Assert.Equal(0, reaper.PendingCount);
        after.Dispose();
    }

    [Fact]
    public void A_failed_delete_is_retried_later()
    {
        // A directory can't be deleted as a file: stands in for a file another process holds open on Windows.
        var path = Path.Combine(_dataPath, "seg.parquet");
        Directory.CreateDirectory(path);
        var reaper = new SegmentFileReaper(_dataPath);

        reaper.Retire(["seg.parquet"]);
        Assert.Equal(1, reaper.PendingCount);

        Directory.Delete(path);
        reaper.DeleteUnreferenced();
        Assert.Equal(0, reaper.PendingCount);
    }

    // #280 r2: a profile segment's frames file goes only after its segment file, the reverse of the order they're written
    // in, so a segment file whose delete fails is never left without its names (an event migration would fail on it).
    [Fact]
    public void A_frames_file_waits_for_its_segment_file()
    {
        var segment = Path.Combine(_dataPath, "seg.parquet");
        var frames = Path.Combine(_dataPath, "seg" + DuckDbEventStore.FramesExtension);
        var other = Path.Combine(_dataPath, "other" + DuckDbEventStore.FramesExtension);
        Directory.CreateDirectory(segment); // can't be deleted as a file, as above
        File.WriteAllText(frames, "names");
        File.WriteAllText(other, "names of an archived segment, whose segment file is long gone");
        var reaper = new SegmentFileReaper(_dataPath);

        reaper.Retire(["seg" + DuckDbEventStore.FramesExtension, "seg.parquet", "other" + DuckDbEventStore.FramesExtension]);

        Assert.Equal(2, reaper.PendingCount);
        Assert.True(File.Exists(frames));
        Assert.False(File.Exists(other));

        Directory.Delete(segment);
        reaper.DeleteUnreferenced();
        Assert.Equal(0, reaper.PendingCount);
        Assert.False(File.Exists(frames));
    }

    [Fact]
    public async Task Queries_and_seals_running_during_retention_never_fail_or_see_partial_segments()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        const int Groups = 40;
        const int PerGroup = 25;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        // Group g is sealed as one segment whose events are all g + 2 days old; retention eats them oldest first.
        var writer = Task.Run(async () =>
        {
            for (var g = Groups - 1; g >= 0; g--)
            {
                var day = Now.AddDays(-g - 2);
                await store.AppendAsync([.. Enumerable.Range(0, PerGroup).Select(i => Event(day.AddSeconds(i), $"g{g}"))], Ct);
                await store.SealAsync(Ct);
            }
        }, Ct);

        var retention = Task.Run(async () =>
        {
            for (var keepDays = Groups; keepDays >= 1 && !stop.IsCancellationRequested; keepDays--)
            {
                await store.ApplyRetentionAsync(new(TimeSpan.FromDays(keepDays), null), Now, Ct);
                await Task.Delay(5, Ct);
            }
        }, Ct);

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            var searches = 0;
            while (!retention.IsCompleted || !writer.IsCompleted)
            {
                var events = await SearchAll(store);
                foreach (var group in events.GroupBy(e => e.Service))
                {
                    Assert.Equal(PerGroup, group.Count());
                }

                searches++;
            }

            return searches;
        }, Ct)).ToList();

        await Task.WhenAll([writer, retention, .. readers]);
        Assert.All(readers, r => Assert.True(r.Result > 0));

        await store.ApplyRetentionAsync(new(TimeSpan.FromDays(1), null), Now, Ct);
        Assert.Empty(await store.ListSegmentsAsync(Ct));
        Assert.Equal(0, store.PendingSegmentDeletes);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_dataPath, DuckDbEventStore.SegmentsFolder), "*", SearchOption.AllDirectories));
    }

    private static async Task<SegmentInfo> Seal(DuckDbEventStore store, DateTimeOffset oldest, DateTimeOffset newest, string service = "svc")
    {
        await store.AppendAsync([Event(oldest, service), Event(oldest + (newest - oldest) / 2, service), Event(newest, service)], Ct);
        return (await store.SealAsync(Ct))!;
    }

    private string SegmentFile(SegmentInfo segment) => Path.Combine(_dataPath, segment.Path);

    private static async Task<IReadOnlyList<LogEvent>> SearchAll(DuckDbEventStore store) =>
        await store.SearchAsync(new EventSearch { Limit = EventSearch.MaxLimit }, Ct);

    private static LogEvent Event(DateTimeOffset timestamp, string service = "svc") => new()
    {
        Id = Guid.CreateVersion7(timestamp),
        Timestamp = timestamp,
        IngestedAt = Now,
        Level = LogLevels.Information,
        MessageTemplate = "Hello",
        Message = "Hello",
        TemplateHash = 1,
        Service = service,
    };
}

/// <summary><c>/api/retention</c>: settings persistence, validation, auth, and a run through the HTTP API.</summary>
public sealed class RetentionApiTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-retention-api-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Keeps_everything_until_set_and_the_setting_survives_a_restart()
    {
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var client = server.CreateAuthenticatedClient();
            var initial = await client.GetFromJsonAsync<RetentionDto>("/api/retention", Ct);
            Assert.Null(initial!.EventsDays);
            Assert.Null(initial.SpansDays);

            var saved = await client.PutAsJsonAsync("/api/retention", new { eventsDays = 30, spansDays = 7 }, Ct);
            saved.EnsureSuccessStatusCode();
            Assert.Equal((30, 7), Days((await saved.Content.ReadFromJsonAsync<RetentionDto>(Ct))!));
        }

        await using var restarted = TellTailFactory.WithDataPath(_dataPath);
        var restartedClient = restarted.CreateAuthenticatedClient();
        Assert.Equal((30, 7), Days((await restartedClient.GetFromJsonAsync<RetentionDto>("/api/retention", Ct))!));

        (await restartedClient.PutAsJsonAsync("/api/retention", new { eventsDays = (int?)null, spansDays = 14 }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal((null, 14), Days((await restartedClient.GetFromJsonAsync<RetentionDto>("/api/retention", Ct))!));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(36_501)]
    public async Task Rejects_out_of_range_days(int days)
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var client = server.CreateAuthenticatedClient();

        var response = await client.PutAsJsonAsync("/api/retention", new { eventsDays = 1, spansDays = days }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("spansDays", await response.Content.ReadAsStringAsync(Ct));
        Assert.Null((await client.GetFromJsonAsync<RetentionDto>("/api/retention", Ct))!.EventsDays);
    }

    [Fact]
    public async Task Requires_a_signed_in_user_and_the_csrf_header()
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var anonymous = server.CreateClient();
        anonymous.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/retention", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PutAsJsonAsync("/api/retention", new { eventsDays = 1 }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/retention/run", null, Ct)).StatusCode);

        var signedIn = server.CreateAuthenticatedClient();
        signedIn.DefaultRequestHeaders.Remove(UserAuthentication.CsrfHeader);
        Assert.Equal(HttpStatusCode.BadRequest, (await signedIn.PutAsJsonAsync("/api/retention", new { eventsDays = 1 }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await signedIn.PostAsync("/api/retention/run", null, Ct)).StatusCode);
        Assert.Null((await server.CreateAuthenticatedClient().GetFromJsonAsync<RetentionDto>("/api/retention", Ct))!.EventsDays);
    }

    [Fact]
    public async Task A_run_deletes_expired_segments_and_shows_on_the_storage_page()
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var client = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var now = DateTimeOffset.UtcNow;

        await Ingest(client, now.AddDays(-40), "old");
        var old = (await store.SealAsync(Ct))!;
        await Ingest(client, now.AddMinutes(-5), "recent");
        var recent = (await store.SealAsync(Ct))!;
        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 30 }, Ct)).EnsureSuccessStatusCode();

        var response = await client.PostAsync("/api/retention/run", null, Ct);

        response.EnsureSuccessStatusCode();
        var run = (await response.Content.ReadFromJsonAsync<RetentionRun>(Ct))!;
        Assert.Null(run.Error);
        Assert.Equal((1, old.Rows, old.Bytes), (run.SegmentsDeleted, run.RowsDeleted, run.BytesDeleted));
        Assert.InRange(run.EventsCutoff!.Value, now.AddDays(-30), DateTimeOffset.UtcNow.AddDays(-30));
        Assert.False(File.Exists(Path.Combine(_dataPath, old.Path)));
        Assert.True(File.Exists(Path.Combine(_dataPath, recent.Path)));

        var storage = (await client.GetFromJsonAsync<StorageDto>("/api/admin/storage", Ct))!;
        Assert.Equal([recent.Id], storage.Segments.Select(s => s.Id));
        Assert.Equal(run, storage.LastRetentionRun);
        Assert.Equal(run, (await client.GetFromJsonAsync<RetentionDto>("/api/retention", Ct))!.LastRun);

        var page = await client.GetFromJsonAsync<EventPageDto>("/api/events", Ct);
        Assert.All(page!.Events, e => Assert.Equal("recent", e.Message));
        Assert.Equal(recent.Rows, page.Events.Count);
    }

    [Fact]
    public async Task Metric_points_have_their_own_age_saved_audited_and_applied_by_a_run()
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var client = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var now = DateTimeOffset.UtcNow;
        MetricPoint Point(string name, DateTimeOffset at) =>
            new() { Name = name, Type = TellTail.Query.MetricType.Gauge, Timestamp = at, Value = 1, IngestedAt = now };

        await store.AppendAsync([Point("old", now.AddDays(-10)), Point("old", now.AddDays(-9))], Ct);
        var old = (await store.SealMetricsAsync(Ct))!;
        await store.AppendAsync([Point("recent", now.AddDays(-1))], Ct);
        var recent = (await store.SealMetricsAsync(Ct))!;

        var invalid = await client.PutAsJsonAsync("/api/retention", new { metricsDays = 0 }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("metricsDays", await invalid.Content.ReadAsStringAsync(Ct));
        var saved = await client.PutAsJsonAsync("/api/retention", new { spansDays = 30, metricsDays = 7 }, Ct);
        Assert.Equal(7, (await saved.Content.ReadFromJsonAsync<RetentionDto>(Ct))!.MetricsDays);
        Assert.Contains("Metrics: forever → 7 days", await client.GetStringAsync("/api/audit?action=retention.update", Ct));

        var run = (await (await client.PostAsync("/api/retention/run", null, Ct)).Content.ReadFromJsonAsync<RetentionRun>(Ct))!;

        Assert.Null(run.Error);
        Assert.Equal((1, 2L, 2L), (run.SegmentsDeleted, run.RowsDeleted, run.MetricPointsDeleted));
        Assert.False(File.Exists(Path.Combine(_dataPath, old.Path)));
        Assert.True(File.Exists(Path.Combine(_dataPath, recent.Path)));
        Assert.Equal(["recent"], (await store.ListMetricsAsync(new MetricListQuery(), Ct)).Select(m => m.Name));
        Assert.Equal(7, (await client.GetFromJsonAsync<RetentionDto>("/api/retention", Ct))!.MetricsDays);
    }

    [Fact]
    public async Task Profile_samples_have_their_own_age_saved_audited_and_applied_by_a_run()
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var client = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var now = DateTimeOffset.UtcNow;
        ProfileSample Sample(string frame, DateTimeOffset at) => new()
        {
            Timestamp = at,
            EndTime = at.AddSeconds(10),
            Service = "api",
            Type = "cpu",
            Unit = "nanoseconds",
            Stack = ["main", frame],
            Value = 10,
            ProfileId = frame,
            IngestedAt = now,
        };

        await store.AppendAsync(new[] { Sample("old", now.AddDays(-10)), Sample("older", now.AddDays(-9)) }, Ct);
        var old = (await store.SealProfilesAsync(Ct))!;
        await store.AppendAsync(new[] { Sample("recent", now.AddDays(-1)) }, Ct);
        var recent = (await store.SealProfilesAsync(Ct))!;

        var invalid = await client.PutAsJsonAsync("/api/retention", new { profilesDays = 0 }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("profilesDays", await invalid.Content.ReadAsStringAsync(Ct));
        var saved = await client.PutAsJsonAsync("/api/retention", new { spansDays = 30, profilesDays = 7 }, Ct);
        Assert.Equal(7, (await saved.Content.ReadFromJsonAsync<RetentionDto>(Ct))!.ProfilesDays);
        Assert.Contains("Profiles: forever → 7 days", await client.GetStringAsync("/api/audit?action=retention.update", Ct));

        var run = (await (await client.PostAsync("/api/retention/run", null, Ct)).Content.ReadFromJsonAsync<RetentionRun>(Ct))!;

        Assert.Null(run.Error);
        Assert.Equal((1, 2L, 2L), (run.SegmentsDeleted, run.RowsDeleted, run.ProfileSamplesDeleted));
        Assert.False(File.Exists(Path.Combine(_dataPath, old.Path)));
        Assert.True(File.Exists(Path.Combine(_dataPath, recent.Path)));
        var types = await store.ListProfileTypesAsync(new ProfileTypeQuery(), Ct);
        Assert.Equal(10, Assert.Single(types).Total);
        Assert.Equal(7, (await client.GetFromJsonAsync<RetentionDto>("/api/retention", Ct))!.ProfilesDays);
    }

    [Fact]
    public async Task Event_rules_are_validated_saved_audited_and_applied_by_a_run()
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var client = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var now = DateTimeOffset.UtcNow;

        var invalid = await client.PutAsJsonAsync(
            "/api/retention", new { eventsDays = 30, eventRules = new object[] { new { filter = "@Level = ", days = 3 }, new { filter = "@Level = 'Error'", days = 0 } } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var problem = await invalid.Content.ReadAsStringAsync(Ct);
        Assert.Contains("eventRules[0].filter", problem);
        Assert.Contains("eventRules[1].days", problem);

        var rules = new[] { new EventRuleDto("@Level = 'Debug'", 3), new EventRuleDto("@Level = 'Error'", 90) };
        var saved = (await (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 30, eventRules = rules }, Ct)).Content.ReadFromJsonAsync<RetentionDto>(Ct))!;
        Assert.Equal(rules, saved.EventRules);
        Assert.True(saved.EventRulesSupported);

        // Omitted rules are kept; the change is audited.
        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 30, spansDays = 7 }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(rules, (await client.GetFromJsonAsync<RetentionDto>("/api/retention", Ct))!.EventRules);
        var audit = await client.GetStringAsync("/api/audit?action=retention.update", Ct);
        Assert.Contains("Event rules: none → @Level = 'Debug' (3 days), @Level = 'Error' (90 days)", audit);

        foreach (var (level, days) in new[] { ("Debug", 1), ("Debug", 10), ("Error", 60), ("Information", 60) })
        {
            var batch = Enumerable.Range(0, 3).Select(i => new { message = $"{level} {days}", level, timestamp = now.AddDays(-days).AddSeconds(i) });
            (await client.PostAsJsonAsync("/api/ingest/json", batch, Ct)).EnsureSuccessStatusCode();
        }

        await store.SealAsync(Ct);
        var run = (await (await client.PostAsync("/api/retention/run", null, Ct)).Content.ReadFromJsonAsync<RetentionRun>(Ct))!;

        Assert.Null(run.Error);
        Assert.Equal((0, 1, 6L), (run.SegmentsDeleted, run.SegmentsRewritten, run.RowsDeleted));
        var page = (await client.GetFromJsonAsync<EventPageDto>("/api/events", Ct))!;
        Assert.Equal(["Debug 1", "Error 60"], page.Events.Select(e => e.Message).Distinct().Order());
    }

    private static (int?, int?) Days(RetentionDto dto) => (dto.EventsDays, dto.SpansDays);

    private static async Task Ingest(HttpClient client, DateTimeOffset start, string message)
    {
        var batch = Enumerable.Range(0, 3).Select(i => new { message, timestamp = start.AddSeconds(i) });
        (await client.PostAsJsonAsync("/api/ingest/json", batch, Ct)).EnsureSuccessStatusCode();
    }
}
