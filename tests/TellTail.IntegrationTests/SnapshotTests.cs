using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Core.Traces;
using TellTail.Data.Users;
using TellTail.Query;
using TellTail.Server;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Event data snapshots of the embedded store: consistent while ingest and compaction run, incremental, never listed
/// when incomplete, retention that keeps what kept snapshots need, checksums on restore, and archived segments.
/// </summary>
public sealed class SnapshotStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T12:00:00Z", CultureInfo.InvariantCulture);
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-snapshot-data-").FullName;
    private readonly string _restorePath = Directory.CreateTempSubdirectory("telltail-snapshot-restore-").FullName;
    private readonly string _destination = Directory.CreateTempSubdirectory("telltail-snapshot-dest-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var folder in new[] { _dataPath, _restorePath, _destination })
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_snapshot_taken_while_ingesting_and_compacting_restores_a_consistent_store()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        for (var hour = 0; hour < 6; hour++)
        {
            await Seal(store, Now.AddDays(-3).AddHours(hour), "history", 3);
        }

        await store.AppendAsync([Span(TraceId, "00f067aa0ba902b7", Now.AddDays(-3))], Ct);
        await store.SealSpansAsync(Ct);
        await store.AppendAsync([Event(Now.AddMinutes(-5), "unsealed", "hot 1"), Event(Now.AddMinutes(-4), "unsealed", "hot 2")], Ct);
        await store.AppendAsync([Span(TraceId, "00f067aa0ba902b8", Now.AddMinutes(-5))], Ct);
        var history = await store.ListSegmentsAsync(Ct);

        // Batches of 5 events, each appended in one transaction; some sealed as they go.
        var acknowledged = new ConcurrentBag<int>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var ingest = Task.Run(
            async () =>
            {
                for (var i = 0; !stop.IsCancellationRequested; i++)
                {
                    await store.AppendAsync([.. Enumerable.Range(0, 5).Select(n => Event(Now.AddSeconds(i), $"batch-{i}", $"event {n}"))], CancellationToken.None);
                    acknowledged.Add(i);
                    if (i % 3 == 0)
                    {
                        await store.SealAsync(CancellationToken.None);
                    }

                    await Task.Yield();
                }
            },
            CancellationToken.None);
        while (acknowledged.Count < 5)
        {
            await Task.Delay(10, Ct);
        }

        // Compaction merges the history segments, and retires their files, while the snapshot copies them.
        CompactionResult? compacted = null;
        var compacting = 0;
        var target = new HookTarget(new DirectorySnapshotTarget(_destination))
        {
            BeforePut = async key =>
            {
                if (key.StartsWith(EventSnapshots.FilesPrefix, StringComparison.Ordinal) && Interlocked.Exchange(ref compacting, 1) == 0)
                {
                    compacted = await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, CancellationToken.None);
                }
            },
        };
        var before = acknowledged.ToHashSet();
        var manifest = await EventSnapshots.CreateAsync(store, target, Now, "test", Ct);
        await stop.CancelAsync();
        await ingest;

        Assert.NotNull(compacted);
        Assert.True(compacted.SegmentsMerged >= history.Count, "Compaction merged the history while the snapshot was taken.");
        Assert.All(history, s => Assert.False(File.Exists(Path.Combine(_dataPath, s.Path)), "Once the snapshot is done, the merged segments' files are deleted."));
        Assert.True(manifest.HotRows >= 3, "The unsealed events and span are in it.");

        await EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct);
        using var restored = DuckDbEventStore.Open(_restorePath);
        var events = await SearchAll(restored);
        Assert.Equal(events.Count, events.Select(e => e.Id).Distinct().Count());
        var batches = events.Where(e => e.Service!.StartsWith("batch-", StringComparison.Ordinal)).GroupBy(e => e.Service!).ToDictionary(g => g.Key, g => g.Count());
        Assert.All(batches.Values, count => Assert.Equal(5, count));
        Assert.All(before, i => Assert.True(batches.ContainsKey($"batch-{i}"), $"batch {i}, appended before the snapshot started, is in it"));
        Assert.Equal(18, events.Count(e => e.Service == "history"));
        Assert.Equal(["hot 1", "hot 2"], events.Where(e => e.Service == "unsealed").Select(e => e.Message).Order());
        Assert.Equal(2, (await restored.GetTraceAsync(TraceId, cancellationToken: Ct)).Count);
        Assert.Equal(manifest.HotRows, restored.HotRowCount + restored.SpanHotRowCount);

        // Quiet now: a second snapshot restores to the same answers as the store gives.
        var restoredAgain = Directory.CreateTempSubdirectory("telltail-snapshot-again-").FullName;
        try
        {
            await EventSnapshots.CreateAsync(store, new DirectorySnapshotTarget(_destination), Now.AddMinutes(1), "test", Ct);
            await EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, restoredAgain, null, Ct);
            using var again = DuckDbEventStore.Open(restoredAgain);
            Assert.Equal(await Answers(store), await Answers(again));
        }
        finally
        {
            Directory.Delete(restoredAgain, recursive: true);
        }
    }

    [Fact]
    public async Task A_second_snapshot_copies_only_new_segments_and_both_restore_on_their_own()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-2), "alpha", 4);
        await Seal(store, Now.AddDays(-1), "beta", 4);
        var target = new DirectorySnapshotTarget(_destination);
        var first = await EventSnapshots.CreateAsync(store, target, Now, "test", Ct);
        var firstFiles = await FileKeys(target);
        Assert.Equal(first.Files.Count, first.CopiedFiles);

        var added = await Seal(store, Now.AddHours(-1), "gamma", 4);
        var second = await EventSnapshots.CreateAsync(store, target, Now.AddMinutes(1), "test", Ct);

        string[] expected = [added.Path, .. added.Bloom is { } bloom ? [bloom] : Array.Empty<string>()];
        Assert.Equal(expected.Length, second.CopiedFiles);
        Assert.Equal(expected.Order(StringComparer.Ordinal), (await FileKeys(target)).Except(firstFiles).Select(k => k[EventSnapshots.FilesPrefix.Length..]).Order(StringComparer.Ordinal));
        Assert.Equal(first.Files.Count + expected.Length, second.Files.Count);
        Assert.Equal(2, (await EventSnapshots.ListAsync(target, Ct)).Snapshots.Count);

        await EventSnapshots.RestoreAsync(target, first.Id, _restorePath, null, Ct);
        using (var restored = DuckDbEventStore.Open(_restorePath))
        {
            Assert.Equal(8, (await SearchAll(restored)).Count);
        }

        var latest = Directory.CreateTempSubdirectory("telltail-snapshot-latest-").FullName;
        try
        {
            await EventSnapshots.RestoreAsync(target, null, latest, null, Ct);
            using var restored = DuckDbEventStore.Open(latest);
            Assert.Equal(await Answers(store), await Answers(restored));
        }
        finally
        {
            Directory.Delete(latest, recursive: true);
        }
    }

    [Fact]
    public async Task A_failed_snapshot_is_never_listed_and_leaves_nothing_behind()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-2), "alpha", 4);
        var target = new DirectorySnapshotTarget(_destination);
        var first = await EventSnapshots.CreateAsync(store, target, Now, "test", Ct);
        var before = await AllKeys(target);

        await Seal(store, Now.AddDays(-1), "beta", 4);
        var failing = new HookTarget(target)
        {
            BeforePut = key => key.StartsWith(EventSnapshots.ManifestsPrefix, StringComparison.Ordinal)
                ? throw new IOException("The disk is full.")
                : Task.CompletedTask,
        };
        var error = await Assert.ThrowsAsync<IOException>(() => EventSnapshots.CreateAsync(store, failing, Now.AddMinutes(1), "test", Ct));

        Assert.Equal("The disk is full.", error.Message);
        Assert.Equal([first.Id], (await EventSnapshots.ListAsync(target, Ct)).Snapshots.Select(s => s.Id));
        Assert.Equal(before, await AllKeys(target));
        Assert.False(Directory.Exists(Path.Combine(_dataPath, EventSnapshots.WorkFolder)));

        // What a crash leaves (no manifest names it, partial files) goes with the next snapshot's retention.
        foreach (var leftover in new[] { "files/segments/events/2026/12/01/seg-crashed.parquet", "snapshots/20261201-000000-000-aaaaaa/hot/events.parquet", "files/x.parquet.tmp-1234" })
        {
            var path = Path.Combine(_destination, leftover);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "partial", Ct);
        }

        var next = await EventSnapshots.CreateAsync(store, target, Now.AddMinutes(2), "test", Ct);
        var pruned = await EventSnapshots.PruneAsync(target, 7, TimeSpan.Zero, Now.AddMinutes(2), next.Id, Ct);

        Assert.Equal(3, pruned.FilesDeleted);
        Assert.Equal(0, pruned.SnapshotsDeleted);
        var kept = await EventSnapshots.ListAsync(target, Ct);
        var referenced = kept.Snapshots.SelectMany(s => s.Files.Select(f => EventSnapshots.FilesPrefix + f.Path).Concat(s.Tables.Select(t => t.Key))).ToHashSet();
        Assert.Equal(referenced.Order(StringComparer.Ordinal), (await AllKeys(target)).Where(k => !k.StartsWith(EventSnapshots.ManifestsPrefix, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Retention_deletes_only_files_no_kept_snapshot_needs()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var target = new DirectorySnapshotTarget(_destination);
        var a = await Seal(store, Now.AddDays(-3).AddHours(1), "alpha", 3);
        var b = await Seal(store, Now.AddDays(-3).AddHours(2), "alpha", 3);
        var kept = await Seal(store, Now.AddDays(-2), "beta", 3);
        var oldest = await EventSnapshots.CreateAsync(store, target, Now, "test", Ct);

        // a and b merged into one: only the oldest snapshot has their files.
        Assert.Equal(2, (await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, Ct)).SegmentsMerged);
        var middle = await EventSnapshots.CreateAsync(store, target, Now.AddHours(1), "test", Ct);
        await Seal(store, Now.AddDays(-1), "gamma", 3);
        var newest = await EventSnapshots.CreateAsync(store, target, Now.AddHours(2), "test", Ct);

        var pruned = await EventSnapshots.PruneAsync(target, 2, TimeSpan.Zero, Now.AddHours(2), newest.Id, Ct);

        Assert.Equal(1, pruned.SnapshotsDeleted);
        Assert.Equal([newest.Id, middle.Id], (await EventSnapshots.ListAsync(target, Ct)).Snapshots.Select(s => s.Id));
        var files = (await FileKeys(target)).Select(k => k[EventSnapshots.FilesPrefix.Length..]).ToHashSet();
        Assert.DoesNotContain(a.Path, files);
        Assert.DoesNotContain(b.Path, files);
        Assert.Contains(kept.Path, files);
        Assert.False(Directory.Exists(Path.Combine(_destination, "snapshots", oldest.Id)));

        // By age too: the one just taken always stays.
        Assert.Equal(1, (await EventSnapshots.PruneAsync(target, 7, TimeSpan.FromMinutes(30), Now.AddHours(2), newest.Id, Ct)).SnapshotsDeleted);
        Assert.Equal([newest.Id], (await EventSnapshots.ListAsync(target, Ct)).Snapshots.Select(s => s.Id));

        await EventSnapshots.RestoreAsync(target, newest.Id, _restorePath, null, Ct);
        using var restored = DuckDbEventStore.Open(_restorePath);
        Assert.Equal(await Answers(store), await Answers(restored));
    }

    [Fact]
    public async Task A_damaged_file_is_refused_and_the_restore_leaves_the_folder_empty()
    {
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await Seal(store, Now.AddDays(-2), "alpha", 4);
            await Seal(store, Now.AddDays(-1), "beta", 4);
            await EventSnapshots.CreateAsync(store, new DirectorySnapshotTarget(_destination), Now, "test", Ct);
        }

        var segment = Directory.EnumerateFiles(Path.Combine(_destination, "files"), "*.parquet", SearchOption.AllDirectories).Last();
        var bytes = await File.ReadAllBytesAsync(segment, Ct);
        bytes[bytes.Length / 2] ^= 0xFF;
        await File.WriteAllBytesAsync(segment, bytes, Ct);

        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct));

        Assert.Equal(SnapshotError.Damaged, error.Error);
        Assert.Contains("SHA-256", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_restorePath, "segments"), "*", SearchOption.AllDirectories));
        using (var empty = DuckDbEventStore.Open(_restorePath))
        {
            Assert.Empty(await SearchAll(empty));
        }

        // A missing file too.
        File.Delete(segment);
        var missing = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct));
        Assert.Equal(SnapshotError.Damaged, missing.Error);
        Assert.Contains("missing", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restore_needs_an_empty_store_that_is_not_open()
    {
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await Seal(store, Now.AddDays(-1), "alpha", 2);
            await EventSnapshots.CreateAsync(store, new DirectorySnapshotTarget(_destination), Now, "test", Ct);
            await Assert.ThrowsAsync<DataFolderInUseException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _dataPath, null, Ct));
        }

        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _dataPath, null, Ct));
        Assert.Equal(SnapshotError.NotEmpty, error.Error);

        var unknown = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), "20200101-000000-000-ffffff", _restorePath, null, Ct));
        Assert.Equal(SnapshotError.NotFound, unknown.Error);
        var none = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_restorePath + "-none"), null, _restorePath, null, Ct));
        Assert.Equal(SnapshotError.NotFound, none.Error);
    }

    [Fact]
    public async Task A_manifest_naming_files_outside_the_segments_is_refused()
    {
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await Seal(store, Now.AddDays(-1), "alpha", 2);
            await EventSnapshots.CreateAsync(store, new DirectorySnapshotTarget(_destination), Now, "test", Ct);
        }

        var manifest = Directory.EnumerateFiles(Path.Combine(_destination, "manifests")).Single();
        var json = await File.ReadAllTextAsync(manifest, Ct);
        await File.WriteAllTextAsync(manifest, json.Replace("\"path\": \"segments/", "\"path\": \"../../segments/", StringComparison.Ordinal), Ct);

        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct));
        Assert.Equal(SnapshotError.Damaged, error.Error);
    }

    [Fact]
    public async Task Archived_segments_are_copied_from_the_bucket_and_restored_as_local_ones()
    {
        var archive = new FakeSegmentArchive();
        var bucket = new FakeSegmentArchive();
        var target = new ObjectStorageSnapshotTarget(bucket, "backups", "/telltail/snapshots");
        IReadOnlyList<string> expected;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            store.UseArchive(archive, "archive/", ArchiveOptions.DefaultCacheBytes);
            await Seal(store, Now.AddDays(-30), "alpha", 3);
            await Seal(store, Now.AddDays(-20), "beta", 3);
            await Seal(store, Now.AddDays(-1), "gamma", 3);
            await store.AppendAsync([Span(TraceId, "00f067aa0ba902b7", Now.AddDays(-25))], Ct);
            await store.SealSpansAsync(Ct);
            Assert.Equal(3, (await store.ArchiveAsync(Now.AddDays(-7), RetentionPolicy.KeepForever, Now, Ct)).SegmentsArchived);
            expected = await Answers(store);

            var manifest = await EventSnapshots.CreateAsync(store, target, Now, "test", Ct);
            Assert.Equal("s3://backups/telltail/snapshots/", target.Location);
            Assert.All(bucket.Objects.Keys, k => Assert.StartsWith("telltail/snapshots/", k, StringComparison.Ordinal));
            Assert.Equal(manifest.Files.Count + manifest.Tables.Count + 1, bucket.Objects.Count);

            // The second copies nothing: archived segments are known by path and size, not downloaded again.
            var downloads = archive.Downloads;
            Assert.Equal(0, (await EventSnapshots.CreateAsync(store, target, Now.AddMinutes(1), "test", Ct)).CopiedFiles);
            Assert.Equal(downloads, archive.Downloads);
        }

        // Restored without an archive: every segment is local.
        await EventSnapshots.RestoreAsync(target, null, _restorePath, null, Ct);
        using var restored = DuckDbEventStore.Open(_restorePath);
        Assert.All(await restored.ListSegmentsAsync(Ct), s => Assert.Null(s.ArchiveKey));
        Assert.All(await restored.ListSpanSegmentsAsync(Ct), s => Assert.Null(s.ArchiveKey));
        Assert.Equal(expected, await Answers(restored));
        Assert.Single(await restored.GetTraceAsync(TraceId, cancellationToken: Ct));
    }

    [Fact]
    public async Task A_damaged_archived_segment_fails_the_snapshot()
    {
        var archive = new FakeSegmentArchive();
        using var store = DuckDbEventStore.Open(_dataPath);
        store.UseArchive(archive, "archive/", ArchiveOptions.DefaultCacheBytes);
        await Seal(store, Now.AddDays(-30), "alpha", 3);
        await store.ArchiveAsync(Now.AddDays(-7), RetentionPolicy.KeepForever, Now, Ct);
        var key = archive.Objects.Keys.Single();
        archive.Objects[key] = [.. archive.Objects[key].Select((b, i) => i == 10 ? (byte)(b ^ 0xFF) : b)];

        var error = await Assert.ThrowsAsync<SegmentArchiveException>(() => EventSnapshots.CreateAsync(store, new DirectorySnapshotTarget(_destination), Now, "test", Ct));

        Assert.Contains("MD5", error.Message, StringComparison.Ordinal);
        Assert.Empty((await EventSnapshots.ListAsync(new DirectorySnapshotTarget(_destination), Ct)).Snapshots);
    }

    private static async Task<IReadOnlyList<string>> FileKeys(ISnapshotTarget target) =>
        [.. (await target.ListAsync(EventSnapshots.FilesPrefix, Ct)).Select(o => o.Key).Order(StringComparer.Ordinal)];

    private static async Task<IReadOnlyList<string>> AllKeys(ISnapshotTarget target) =>
        [.. (await target.ListAsync("", Ct)).Select(o => o.Key).Order(StringComparer.Ordinal)];

    /// <summary>What a few reads return, as text: a search, an aggregate per service, and the trace.</summary>
    internal static async Task<IReadOnlyList<string>> Answers(DuckDbEventStore store)
    {
        var lines = (await SearchAll(store)).Select(e => $"{e.Id} {e.Timestamp:O} {e.Service} {e.Message}").ToList();
        var aggregate = await store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select count(*) group by @Service"), Limit = 100 }, Ct);
        lines.AddRange(aggregate.Rows.Select(r => string.Join(',', r)).Order(StringComparer.Ordinal));
        lines.AddRange((await store.GetTraceAsync(TraceId, cancellationToken: Ct)).Select(s => $"{s.SpanId} {s.Start:O}").Order(StringComparer.Ordinal));
        return lines;
    }

    private static async Task<IReadOnlyList<LogEvent>> SearchAll(DuckDbEventStore store) =>
        await store.SearchAsync(new EventSearch { Limit = EventSearch.MaxLimit }, Ct);

    private static async Task<SegmentInfo> Seal(DuckDbEventStore store, DateTimeOffset at, string service, int count)
    {
        await store.AppendAsync([.. Enumerable.Range(0, count).Select(i => Event(at.AddMinutes(i), service, $"{service} {i}"))], Ct);
        return (await store.SealAsync(Ct))!;
    }

    internal static LogEvent Event(DateTimeOffset timestamp, string service, string message) => new()
    {
        Id = Guid.CreateVersion7(timestamp),
        Timestamp = timestamp,
        IngestedAt = timestamp,
        Level = LogLevels.Information,
        MessageTemplate = message,
        Message = message,
        TemplateHash = 1,
        Service = service,
        Attributes = new Dictionary<string, JsonElement> { ["Order"] = JsonSerializer.SerializeToElement(42) },
        Resource = new Dictionary<string, string> { ["host"] = "web-1" },
    };

    private static Span Span(string traceId, string spanId, DateTimeOffset start) => new()
    {
        TraceId = traceId,
        SpanId = spanId,
        Name = "op",
        Kind = SpanKinds.Server,
        Start = start,
        DurationNs = 1_000,
        Status = SpanStatuses.Ok,
        IngestedAt = start,
        Service = "checkout",
        Attributes = new Dictionary<string, JsonElement>(),
    };
}

/// <summary>A target that awaits <see cref="BeforePut"/> (which may throw) before each put.</summary>
internal sealed class HookTarget(ISnapshotTarget inner) : ISnapshotTarget
{
    public Func<string, Task>? BeforePut { get; init; }

    public string Location => inner.Location;

    public Task<IReadOnlyList<ArchiveObject>> ListAsync(string prefix, CancellationToken cancellationToken) => inner.ListAsync(prefix, cancellationToken);

    public async Task PutAsync(string key, string localPath, CancellationToken cancellationToken)
    {
        if (BeforePut is { } before)
        {
            await before(key);
        }

        await inner.PutAsync(key, localPath, cancellationToken);
    }

    public Task GetAsync(string key, Stream destination, CancellationToken cancellationToken) => inner.GetAsync(key, destination, cancellationToken);

    public Task DeleteAsync(string key, CancellationToken cancellationToken) => inner.DeleteAsync(key, cancellationToken);
}

/// <summary>Event data snapshots in the server: the API, the schedule with retention, the restore command, roles, audit and settings.</summary>
public sealed class SnapshotServerTests : IDisposable
{
    private static readonly DateTimeOffset Old = DateTimeOffset.UtcNow.AddDays(-3);

    private readonly string _destination = Directory.CreateTempSubdirectory("telltail-snapshot-dest-").FullName;
    private readonly string _restorePath = Directory.CreateTempSubdirectory("telltail-snapshot-restore-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_destination, recursive: true);
        Directory.Delete(_restorePath, recursive: true);
    }

    [Fact]
    public async Task A_snapshot_taken_on_request_restores_into_a_new_server()
    {
        IReadOnlyList<string> expected;
        string id;
        await using (var server = TellTailFactory.With(new Dictionary<string, string> { ["Snapshots:Destination"] = _destination }))
        {
            var admin = server.CreateAuthenticatedClient();
            var store = server.Services.GetRequiredService<DuckDbEventStore>();
            await store.AppendAsync([.. Enumerable.Range(0, 5).Select(i => SnapshotStoreTests.Event(Old.AddMinutes(i), "api", $"sealed {i}"))], Ct);
            await store.SealAsync(Ct);
            await store.AppendAsync([SnapshotStoreTests.Event(DateTimeOffset.UtcNow, "api", "not sealed yet")], Ct);
            expected = await SnapshotStoreTests.Answers(store);

            var response = await admin.PostAsync("/api/admin/snapshots", null, Ct);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var run = await server.Services.GetRequiredService<EventSnapshotService>().Current!;
            Assert.True(run.Succeeded, run.Error);

            var status = await admin.GetFromJsonAsync<JsonElement>("/api/admin/snapshots", Ct);
            Assert.True(status.GetProperty("supported").GetBoolean());
            Assert.Equal(_destination, status.GetProperty("destination").GetString());
            Assert.False(status.GetProperty("running").GetBoolean());
            Assert.True(status.GetProperty("lastRun").GetProperty("succeeded").GetBoolean());
            var snapshot = status.GetProperty("snapshots").EnumerateArray().Single();
            id = snapshot.GetProperty("id").GetString()!;
            Assert.Equal(run.Id, id);
            Assert.Equal(1, snapshot.GetProperty("segments").GetInt64());
            Assert.Equal(1, snapshot.GetProperty("hotRows").GetInt64());

            // Taken on request: who asked when it started, the result (as the system) when it ended.
            var audit = await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=snapshot.create", Ct);
            var entries = audit.GetProperty("entries").EnumerateArray().ToList();
            Assert.Contains(entries, e => e.GetProperty("actor").GetProperty("type").GetString() == "user" && e.GetProperty("details").GetString()!.StartsWith("Started", StringComparison.Ordinal));
            Assert.Contains(entries, e => e.GetProperty("actor").GetProperty("type").GetString() == "system" && e.GetProperty("details").GetString()!.Contains(id, StringComparison.Ordinal));
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:DataPath"] = _restorePath,
            ["Snapshots:Destination"] = _destination,
        }).Build();
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(0, await SnapshotCommand.RunAsync(["snapshot", "list"], config, _restorePath, output, error, Ct));
        Assert.Contains(id, output.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, await SnapshotCommand.RunAsync(["snapshot", "restore", "--snapshot", id], config, _restorePath, output, error, Ct));
        Assert.Contains($"Restored snapshot {id}", output.ToString(), StringComparison.Ordinal);

        await using (var restored = TellTailFactory.WithDataPath(_restorePath))
        {
            var admin = restored.CreateAuthenticatedClient();
            Assert.Equal(expected, await SnapshotStoreTests.Answers(restored.Services.GetRequiredService<DuckDbEventStore>()));
            var events = await admin.GetFromJsonAsync<JsonElement>("/api/events?limit=100", Ct);
            Assert.Equal(6, events.GetProperty("events").GetArrayLength());
        }

        // Not over event data.
        var refused = new StringWriter();
        Assert.Equal(1, await SnapshotCommand.RunAsync(["snapshot", "restore"], config, _restorePath, new StringWriter(), refused, Ct));
        Assert.Contains("already holds event data", refused.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, await SnapshotCommand.RunAsync(["snapshot", "restore", "--bogus"], config, _restorePath, new StringWriter(), new StringWriter(), Ct));
    }

    [Fact]
    public async Task Scheduled_snapshots_keep_the_newest_and_go_to_object_storage()
    {
        var bucket = new FakeSegmentArchive();
        string? opened = null;
        await using var server = TellTailFactory.With(
            new Dictionary<string, string>
            {
                ["Snapshots:Enabled"] = "true",
                ["Snapshots:Destination"] = "s3://snapshots-bucket/prod",
                ["Snapshots:Retain"] = "2",
            },
            s => s.AddSingleton<SnapshotBucketClient>(_ => name =>
            {
                opened = name;
                return bucket;
            }));
        var admin = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var snapshots = server.Services.GetRequiredService<EventSnapshotService>();
        for (var i = 0; i < 3; i++)
        {
            await store.AppendAsync([SnapshotStoreTests.Event(Old.AddHours(i), "api", $"batch {i}")], Ct);
            await store.SealAsync(Ct);
            var run = await snapshots.RunScheduledAsync(Ct);
            Assert.True(run is { Succeeded: true, Scheduled: true }, run.Error);
        }

        Assert.Equal("snapshots-bucket", opened);
        var status = await admin.GetFromJsonAsync<JsonElement>("/api/admin/snapshots", Ct);
        Assert.Equal("s3://snapshots-bucket/prod/", status.GetProperty("destination").GetString());
        Assert.True(status.GetProperty("schedule").GetProperty("enabled").GetBoolean());
        Assert.Equal(2, status.GetProperty("schedule").GetProperty("retain").GetInt32());
        Assert.Equal(2, status.GetProperty("snapshots").GetArrayLength());
        Assert.Equal(JsonValueKind.String, status.GetProperty("nextRunAt").ValueKind);
        Assert.All(bucket.Objects.Keys, k => Assert.StartsWith("prod/", k, StringComparison.Ordinal));
        Assert.Equal(2, bucket.Objects.Keys.Count(k => k.StartsWith("prod/manifests/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_failed_scheduled_snapshot_is_reported_and_degrades_health()
    {
        // A file where the folder should be: nothing can be written.
        var blocked = Path.Combine(_destination, "blocked");
        await File.WriteAllTextAsync(blocked, "not a folder", Ct);
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Snapshots:Destination"] = blocked });
        var admin = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        await store.AppendAsync([SnapshotStoreTests.Event(Old, "api", "one")], Ct);
        await store.SealAsync(Ct);

        var run = await server.Services.GetRequiredService<EventSnapshotService>().RunScheduledAsync(Ct);

        Assert.False(run.Succeeded);
        Assert.Equal("Degraded", await server.CreateClient().GetStringAsync("/health/ready", Ct));
        var audit = await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=snapshot.create&outcome=failure", Ct);
        Assert.NotEmpty(audit.GetProperty("entries").EnumerateArray());
    }

    [Theory]
    [InlineData(Role.Viewer)]
    [InlineData(Role.Editor)]
    public async Task Only_admins_see_or_take_snapshots(string role)
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Snapshots:Destination"] = _destination });
        var client = server.CreateAuthenticatedClient(role);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/snapshots", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/admin/snapshots", null, Ct)).StatusCode);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_destination));
    }

    [Theory]
    [InlineData("Snapshots:Interval", "00:00:10", "Snapshots:Interval must be from 1 minute to 30 days.")]
    [InlineData("Snapshots:Retain", "0", "Snapshots:Retain must be at least 1")]
    [InlineData("Snapshots:Destination", "s3://", "Snapshots:Destination must be a folder or s3://bucket/prefix.")]
    [InlineData("Snapshots:Destination", "s3://archive-bucket/data/snapshots", "Snapshots:Destination is in the tiered storage bucket")]
    public async Task Startup_fails_on_invalid_snapshot_settings(string key, string value, string message)
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string>
        {
            [key] = value,
            ["Storage:Archive:Bucket"] = "archive-bucket",
            ["Storage:Archive:Prefix"] = "data",
            ["Storage:Archive:ServiceUrl"] = "http://127.0.0.1:9",
        });

        var error = Assert.ThrowsAny<Exception>(() => server.CreateClient());

        Assert.Contains(message, Flatten(error), StringComparison.Ordinal);
    }

    [Fact]
    public void The_archive_bucket_can_hold_snapshots_under_a_prefix_of_their_own()
    {
        var archive = new ArchiveOptions { Bucket = "shared", Prefix = "segments-archive/" };

        Assert.Null(SnapshotDestinations.Check("s3://shared/snapshots", archive));
        Assert.Null(SnapshotDestinations.Check("s3://other", archive));
        Assert.NotNull(SnapshotDestinations.Check("s3://shared", archive));
        Assert.NotNull(SnapshotDestinations.Check("s3://shared/segments-archive/snaps", archive));
        Assert.NotNull(SnapshotDestinations.Check("s3://shared/x", new ArchiveOptions { Bucket = "shared" }));
    }

    private static string Flatten(Exception error)
    {
        var text = new System.Text.StringBuilder();
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            text.AppendLine(e.Message);
        }

        return text.ToString();
    }
}
