using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DuckDB.NET.Data;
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
/// Event data snapshots of the embedded store: exactly the data acknowledged when one starts while ingest and every kind
/// of maintenance run, incremental, never listed when incomplete, retention that keeps what kept snapshots need and
/// deletes only what TellTail wrote, one owner per destination (claims, take-overs and the fences that stop an old
/// server), checks before reuse and on restore, links, and archived segments.
/// </summary>
public sealed class SnapshotStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T12:00:00Z", CultureInfo.InvariantCulture);
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-snapshot-data-").FullName;
    private readonly string _restorePath = Directory.CreateTempSubdirectory("telltail-snapshot-restore-").FullName;
    private readonly string _destination = Directory.CreateTempSubdirectory("telltail-snapshot-dest-").FullName;
    private readonly string _scratch = Directory.CreateTempSubdirectory("telltail-snapshot-scratch-").FullName;
    private readonly List<string> _links = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        // The links first, not what they point to (a recursive delete can't take a junction).
        foreach (var link in _links)
        {
            Directory.Delete(link);
        }

        foreach (var folder in new[] { _dataPath, _restorePath, _destination, _scratch })
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_snapshot_taken_while_ingesting_and_compacting_holds_exactly_what_was_acknowledged_when_it_started()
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

        // Batches of 5 events, each appended in one transaction; some sealed as they go. The producer stops at a
        // controlled point while the snapshot starts, and goes on once its view of the store is taken.
        var batches = new ConcurrentDictionary<int, LogEvent[]>();
        var pause = 0;
        using var paused = new SemaphoreSlim(0);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var ingest = Task.Run(
            async () =>
            {
                for (var i = 0; !stop.IsCancellationRequested; i++)
                {
                    if (Interlocked.CompareExchange(ref pause, 2, 1) == 1)
                    {
                        paused.Release();
                        await resume.Task;
                    }

                    LogEvent[] batch = [.. Enumerable.Range(0, 5).Select(n => Event(Now.AddSeconds(i), $"batch-{i}", $"event {n}"))];
                    await store.AppendAsync(batch, CancellationToken.None);
                    batches[i] = batch;
                    if (i % 3 == 0)
                    {
                        await store.SealAsync(CancellationToken.None);
                    }

                    await Task.Yield();
                }
            },
            CancellationToken.None);
        try
        {
            while (batches.Count < 5)
            {
                await Task.Delay(10, Ct);
            }

            Volatile.Write(ref pause, 1);
            await paused.WaitAsync(Ct);
            var before = batches.Keys.ToHashSet();

            // Once the view is taken (the first file is copied after it): ingest goes on, and compaction merges the
            // history segments, retiring their files, while the snapshot copies them.
            CompactionResult? compacted = null;
            var hooked = 0;
            var target = new HookTarget(new DirectorySnapshotTarget(_destination))
            {
                BeforePut = async key =>
                {
                    if (key.StartsWith(EventSnapshots.FilesPrefix, StringComparison.Ordinal) && Interlocked.Exchange(ref hooked, 1) == 0)
                    {
                        resume.SetResult();
                        compacted = await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, CancellationToken.None);
                    }
                },
            };
            var manifest = await EventSnapshots.CreateAsync(store, target, Now, "test", Ct);
            while (batches.Count < before.Count + 3)
            {
                await Task.Delay(10, Ct);
            }

            await stop.CancelAsync();
            await ingest;

            Assert.NotNull(compacted);
            Assert.True(compacted.SegmentsMerged >= history.Count, "Compaction merged the history while the snapshot was taken.");
            Assert.All(history, s => Assert.False(File.Exists(Path.Combine(_dataPath, s.Path)), "Once copied, the merged segments' files are deleted."));

            await EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct);
            using var restored = DuckDbEventStore.Open(_restorePath);
            Assert.NotEqual(store.SnapshotStoreId, restored.SnapshotStoreId);
            var events = await SearchAll(restored);

            // Exactly the batches acknowledged before it started, every event as appended; none appended after.
            var expected = before.SelectMany(i => batches[i]).Select(e => (e.Id, e.Service, e.Message)).Order().ToList();
            var actual = events.Where(e => e.Service!.StartsWith("batch-", StringComparison.Ordinal)).Select(e => (e.Id, e.Service, e.Message)).Order().ToList();
            Assert.Equal(expected, actual);
            Assert.Equal(18, events.Count(e => e.Service == "history"));
            Assert.Equal(["hot 1", "hot 2"], events.Where(e => e.Service == "unsealed").Select(e => e.Message).Order());
            Assert.Equal(2, (await restored.GetTraceAsync(TraceId, cancellationToken: Ct)).Count);
            Assert.Equal(manifest.HotRows, restored.HotRowCount + restored.SpanHotRowCount);
        }
        finally
        {
            await stop.CancelAsync();
            resume.TrySetResult();
            await ingest;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Snapshots_taken_under_every_kind_of_concurrent_maintenance_restore_exactly(bool objectStorage)
    {
        // Ingest, seals, compaction, retention (whole segments and per-filter rewrites) and archiving all run in loops,
        // and once more while files are copied; every kept snapshot is restored and checked.
        var archive = new FakeSegmentArchive();
        ISnapshotTarget inner = objectStorage
            ? new ObjectStorageSnapshotTarget(new FakeSegmentArchive(), "b", "snaps")
            : new DirectorySnapshotTarget(_destination);
        var policy = new RetentionPolicy(TimeSpan.FromDays(90), null)
        {
            EventRules = [new RetentionRule(TqlParser.Parse("@Level = 'Debug'"), TimeSpan.FromDays(10))],
        };
        DuckDbEventStore? hooked = null;
        var forced = 0;
        var puts = 0;
        var target = new HookTarget(inner)
        {
            BeforePut = async key =>
            {
                if (hooked is { } h && key.StartsWith(EventSnapshots.FilesPrefix, StringComparison.Ordinal) && Interlocked.Increment(ref puts) % 3 == 1)
                {
                    await h.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, CancellationToken.None);
                    await h.ApplyRetentionAsync(policy, Now, CancellationToken.None);
                    try
                    {
                        await h.ArchiveAsync(Now.AddDays(-7), policy, Now, CancellationToken.None);
                    }
                    catch (SegmentArchiveException)
                    {
                        // Racing the archive loop.
                    }

                    Interlocked.Increment(ref forced);
                }
            },
        };

        using var store = DuckDbEventStore.Open(_dataPath);
        hooked = store;
        store.UseArchive(archive, "archive/", ArchiveOptions.DefaultCacheBytes);

        // keep: 30 segments x 4 events, 40 days old (archived, compacted, never expired).
        // mixed: 10 segments of 3 Info + 2 Debug, 30 days old (Debug rewritten away).
        // doomed: 10 segments x 3, 100 days old (deleted whole).
        for (var i = 0; i < 30; i++)
        {
            await SealBatch(store, Now.AddDays(-40).AddHours(i), "keep", 4, LogLevels.Information);
        }

        for (var i = 0; i < 10; i++)
        {
            var at = Now.AddDays(-30).AddHours(i);
            await store.AppendAsync(
                [
                    .. Enumerable.Range(0, 3).Select(n => Leveled(at.AddMinutes(n), "mixed", $"info {i}-{n}", LogLevels.Information)),
                    .. Enumerable.Range(0, 2).Select(n => Leveled(at.AddMinutes(10 + n), "mixed-dbg", $"dbg {i}-{n}", LogLevels.Debug)),
                ],
                Ct);
            await store.SealAsync(Ct);
            await SealBatch(store, Now.AddDays(-100).AddHours(i), "doomed", 3, LogLevels.Information);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var acknowledged = new ConcurrentDictionary<int, bool>();
        var errors = new ConcurrentBag<Exception>();
        async Task Loop(Func<int, Task> body)
        {
            for (var i = 0; !stop.IsCancellationRequested; i++)
            {
                try
                {
                    await body(i);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Add(ex);
                }

                await Task.Delay(Random.Shared.Next(0, 15), CancellationToken.None);
            }
        }

        Task[] loops =
        [
            Task.Run(() => Loop(async i =>
            {
                await store.AppendAsync([.. Enumerable.Range(0, 5).Select(n => Leveled(Now.AddSeconds(i), $"batch-{i}", $"event {n}", LogLevels.Information))], CancellationToken.None);
                acknowledged[i] = true;
                if (i % 2 == 0)
                {
                    await store.SealAsync(CancellationToken.None);
                }
            }), CancellationToken.None),
            Task.Run(() => Loop(async _ => await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, CancellationToken.None)), CancellationToken.None),
            Task.Run(() => Loop(async _ => await store.ApplyRetentionAsync(policy, Now, CancellationToken.None)), CancellationToken.None),
            Task.Run(() => Loop(async _ => await store.ArchiveAsync(Now.AddDays(-7), policy, Now, CancellationToken.None)), CancellationToken.None),
        ];

        var taken = new List<(SnapshotManifest Manifest, HashSet<int> Before, int MaxAfter)>();
        try
        {
            for (var s = 0; s < 6; s++)
            {
                var before = acknowledged.Keys.ToHashSet();
                var manifest = await EventSnapshots.CreateAsync(store, target, Now.AddMinutes(s), "test", Ct);
                var after = acknowledged.Keys.DefaultIfEmpty(-1).Max();
                taken.Add((manifest, before, after));
                await EventSnapshots.PruneAsync(store, target, new SnapshotRetention { Retain = 4, Now = Now.AddMinutes(s), Keep = manifest.Id }, Ct);
                await Task.Delay(Random.Shared.Next(20, 80), Ct);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(loops);
        }

        Assert.DoesNotContain(errors, e => e is not SegmentArchiveException);
        Assert.True(forced >= 3, $"Maintenance ran while files were copied {forced} times.");
        Assert.True(archive.Uploads > 0);
        hooked = null;
        var kept = (await EventSnapshots.ListAsync(target, Ct)).Snapshots.Select(m => m.Id).ToHashSet();
        Assert.Equal(4, kept.Count);
        foreach (var (manifest, before, maxAfter) in taken.Where(t => kept.Contains(t.Manifest.Id)))
        {
            var restorePath = Path.Combine(_scratch, "restore-" + manifest.Id);
            await EventSnapshots.RestoreAsync(target, manifest.Id, restorePath, null, Ct);
            using var restored = DuckDbEventStore.Open(restorePath);
            var events = await SearchAll(restored);
            Assert.True(events.Count < EventSearch.MaxLimit);
            Assert.Equal(events.Count, events.Select(e => e.Id).Distinct().Count());
            Assert.Equal(120, events.Count(e => e.Service == "keep"));
            Assert.Equal(30, events.Count(e => e.Service == "mixed"));
            Assert.InRange(events.Count(e => e.Service == "mixed-dbg"), 0, 20);
            Assert.InRange(events.Count(e => e.Service == "doomed"), 0, 30);
            var batches = events.Where(e => e.Service!.StartsWith("batch-", StringComparison.Ordinal))
                .GroupBy(e => int.Parse(e.Service!["batch-".Length..], CultureInfo.InvariantCulture)).ToDictionary(g => g.Key, g => g.Count());
            Assert.All(batches, b => Assert.Equal(5, b.Value));
            Assert.All(before, i => Assert.True(batches.ContainsKey(i), $"Snapshot {manifest.Id}: batch {i}, acknowledged before it started, is missing."));
            Assert.All(batches.Keys, i => Assert.True(i <= maxAfter, $"Batch {i}, acknowledged after it ended, is in it."));
        }

        // Quiet: a last snapshot restores to exactly the store's answers.
        var final = await EventSnapshots.CreateAsync(store, target, Now.AddHours(1), "test", Ct);
        var finalPath = Path.Combine(_scratch, "restore-final");
        await EventSnapshots.RestoreAsync(target, final.Id, finalPath, null, Ct);
        using var finalStore = DuckDbEventStore.Open(finalPath);
        Assert.Equal(await Answers(store), await Answers(finalStore));
    }

    [Fact]
    public async Task Each_file_is_let_go_as_soon_as_it_is_copied()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var a = await Seal(store, Now.AddDays(-3).AddHours(1), "alpha", 3);
        var b = await Seal(store, Now.AddDays(-3).AddHours(2), "alpha", 3);
        bool? goneBeforeItEnded = null;
        var target = new HookTarget(new DirectorySnapshotTarget(_destination))
        {
            BeforePut = async key =>
            {
                // Every file is copied by the time the manifest is written: merging them now deletes their files at once.
                if (key.StartsWith(EventSnapshots.ManifestsPrefix, StringComparison.Ordinal))
                {
                    Assert.Equal(2, (await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, CancellationToken.None)).SegmentsMerged);
                    goneBeforeItEnded = !File.Exists(Path.Combine(_dataPath, a.Path)) && !File.Exists(Path.Combine(_dataPath, b.Path));
                }
            },
        };

        var manifest = await EventSnapshots.CreateAsync(store, target, Now, "test", Ct);

        Assert.True(goneBeforeItEnded);
        await EventSnapshots.RestoreAsync(target, manifest.Id, _restorePath, null, Ct);
        using var restored = DuckDbEventStore.Open(_restorePath);
        Assert.Equal(6, (await SearchAll(restored)).Count);
        Assert.Equal(2, (await restored.ListSegmentsAsync(Ct)).Count);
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
        Assert.InRange(second.VerifiedFiles, 1, first.Files.Count);
        Assert.Equal(2, (await EventSnapshots.ListAsync(target, Ct)).Snapshots.Count);

        await EventSnapshots.RestoreAsync(target, first.Id, _restorePath, null, Ct);
        using (var restored = DuckDbEventStore.Open(_restorePath))
        {
            Assert.Equal(8, (await SearchAll(restored)).Count);
        }

        var latest = Path.Combine(_scratch, "latest");
        await EventSnapshots.RestoreAsync(target, null, latest, null, Ct);
        using var again = DuckDbEventStore.Open(latest);
        Assert.Equal(await Answers(store), await Answers(again));
    }

    // #312 council r1: a profile segment's row group size, when cut (SegmentInfo.RowGroupRows), is restored with the catalog;
    // an uncut one's stays null.
    [Fact]
    public async Task A_restore_keeps_which_profile_segments_were_cut_into_smaller_row_groups()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.RowGroupIdBytes = 1_000; // 1,968 frames of 2-bit indices: groups of 2,048 two-frame stacks
        async Task<SegmentInfo> SealProfilesAsync(string frame, int rows)
        {
            var at = Now.AddHours(-1);
            foreach (var batch in Enumerable.Range(0, rows).Chunk(1_000))
            {
                await store.AppendAsync([.. batch.Select(_ => new Core.Profiles.ProfileSample
                {
                    Timestamp = at,
                    EndTime = at,
                    Service = "checkout",
                    Type = "cpu",
                    Unit = "nanoseconds",
                    Stack = ["main", frame],
                    Value = 1,
                    ProfileId = frame,
                    IngestedAt = at,
                })], Ct);
            }

            return (await store.SealProfilesAsync(Ct))!;
        }

        var cut = await SealProfilesAsync("deep", 5_000);
        var whole = await SealProfilesAsync("shallow", 1);
        Assert.Equal((2_048, (int?)null), (cut.RowGroupRows, whole.RowGroupRows));
        var target = new DirectorySnapshotTarget(_destination);
        var snapshot = await EventSnapshots.CreateAsync(store, target, Now, "test", Ct);

        await EventSnapshots.RestoreAsync(target, snapshot.Id, _restorePath, null, Ct);
        using var restored = DuckDbEventStore.Open(_restorePath);
        var segments = await restored.ListProfileSegmentsAsync(Ct);
        Assert.Equal(2, segments.Count);
        Assert.Equal(2_048, Assert.Single(segments, s => s.Id == cut.Id).RowGroupRows);
        Assert.Null(Assert.Single(segments, s => s.Id == whole.Id).RowGroupRows);
        var usage = await restored.GetUsageAsync(Ct);
        Assert.Equal((1, cut.Bytes), (usage.CutProfileSegmentCount, usage.CutProfileSegmentBytes));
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
        Assert.Empty(Directory.EnumerateDirectories(_dataPath, EventSnapshots.WorkFolder + "*"));

        // What a crash leaves (files its journal records that no manifest names, partly written ones) goes with a later
        // retention pass, once older than the grace period, and the journal with them; nothing TellTail has no record of
        // writing is ever deleted, whatever its name.
        string[] leftovers =
        [
            "files/segments/events/2026/12/01/seg-crashed.parquet", "snapshots/20261201-000000-000-aaaaaa/hot/events.parquet",
            "files/segments/events/2026/12/01/seg-partial.parquet.tmp-0123abcd", "manifests/20261201-000000-000-aaaaaa.json.tmp-89abcdef",
            "telltail-snapshots.json.tmp-0123abcd", "repairs/20261201-000000-000-aaaaaa.json.tmp-0123abcd", "runs/20261201-000000-000-bbbbbb.json.tmp-0123abcd",
        ];
        string[] foreign =
        [
            "files/notes.txt", "files/segments/events/../../escape.parquet.tmp-1", "snapshots/vm-2026-01-01/disk.img", "snapshots/20261201-000000-000-aaaaaa/hot/other.parquet",
            "runs/notes.txt", "manifests/notes.txt", "files/segments/events/2026/12/01/seg-foreign.parquet", "snapshots/20261201-000000-000-cccccc/hot/events.parquet",
        ];
        foreach (var name in leftovers.Concat(foreign))
        {
            var path = Path.GetFullPath(Path.Combine(_destination, name));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "partial", Ct);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-2));
        }

        var journal = await Journal(
            target,
            "20261201-000000-000-aaaaaa",
            "files/segments/events/2026/12/01/seg-crashed.parquet",
            "files/segments/events/2026/12/01/seg-partial.parquet",
            "snapshots/20261201-000000-000-aaaaaa/hot/events.parquet",
            "manifests/20261201-000000-000-aaaaaa.json");

        var next = await EventSnapshots.CreateAsync(store, target, Now.AddMinutes(2), "test", Ct);
        var fresh = Path.Combine(_destination, "files", "segments", "fresh.parquet.tmp-01234567");
        await File.WriteAllTextAsync(fresh, "being written", Ct);
        var pruned = await EventSnapshots.PruneAsync(store, target, new SnapshotRetention { Retain = 7, Now = Now.AddMinutes(2), Keep = next.Id }, Ct);

        Assert.Equal(leftovers.Length, pruned.FilesDeleted);
        Assert.Equal(0, pruned.SnapshotsDeleted);
        Assert.False(File.Exists(Path.Combine(_destination, journal)), "Its journal goes once what it records is gone.");
        Assert.True(File.Exists(fresh), "A file written in the last hour is kept (a defense in depth: one store writes here, one thing at a time).");
        File.Delete(fresh);
        var kept = await EventSnapshots.ListAsync(target, Ct);
        var referenced = kept.Snapshots.SelectMany(s => s.Files.Select(f => EventSnapshots.FilesPrefix + f.Path).Concat(s.Tables.Select(t => t.Key))).ToHashSet();
        var others = foreign.Select(f => Path.GetRelativePath(_destination, Path.GetFullPath(Path.Combine(_destination, f))).Replace('\\', '/')).ToHashSet();
        Assert.Equal(
            referenced.Concat(others).Order(StringComparer.Ordinal),
            (await AllKeys(target)).Where(k => !(k.StartsWith(EventSnapshots.ManifestsPrefix, StringComparison.Ordinal) && k.EndsWith(".json", StringComparison.Ordinal)) && k != EventSnapshots.OwnerKey));
        Assert.All(others, o => Assert.True(File.Exists(Path.Combine(_destination, o)), o));
    }

    [Fact]
    public async Task A_snapshot_never_writes_over_an_object_tellTail_has_no_record_of_writing()
    {
        // A destination taken over holds a foreign file just where this store's next segment goes: journaled by a run that
        // then failed, retention would delete it.
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-2), "a", 2);
        await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct);
        var segment = await Seal(store, Now.AddDays(-1), "a", 2);
        var foreign = Path.Combine(_destination, "files", segment.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        await File.WriteAllTextAsync(foreign, "someone else's", Ct);
        var keys = await AllKeys(dest);

        var refused = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.CreateAsync(store, dest, Now.AddMinutes(1), "test", Ct));

        Assert.Equal(SnapshotError.NotOwner, refused.Error);
        Assert.Contains("files/" + segment.Path, refused.Message, StringComparison.Ordinal);
        Assert.Equal(keys, await AllKeys(dest));
        Assert.Equal("someone else's", await File.ReadAllTextAsync(foreign, Ct));
        await EventSnapshots.PruneAsync(store, dest, new SnapshotRetention { Retain = 7, Now = Now, Grace = TimeSpan.Zero }, Ct);
        Assert.True(File.Exists(foreign));
        Assert.Contains("files/" + segment.Path, (await EventSnapshots.VerifyAsync(dest, new SnapshotVerifyOptions(), Ct)).Unknown);

        // Moved away: the snapshot goes ahead.
        File.Delete(foreign);
        await EventSnapshots.CreateAsync(store, dest, Now.AddMinutes(2), "test", Ct);
    }

    [Theory]
    [InlineData("Files")]
    [InlineData("files/Segments")]
    public async Task A_snapshot_never_writes_over_a_file_spelled_otherwise_where_the_file_system_ignores_case(string spelling)
    {
        // A destination taken over holds, spelled otherwise, a file just where this store's segment goes: on a file system
        // that ignores case (Windows, macOS, most shares) writing it would replace that file.
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        var segment = await Seal(store, Now.AddDays(-1), "a", 2);
        var key = EventSnapshots.FilesPrefix + segment.Path;
        var foreign = Path.Combine(_destination, spelling + key[spelling.Length..]);
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        await File.WriteAllTextAsync(foreign, "someone else's", Ct);
        await EventSnapshots.TakeOverAsync(store, dest, Now, "test", Ct);

        if (FileSystemIgnoresCase())
        {
            var refused = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.CreateAsync(store, dest, Now, "test", Ct));
            Assert.Equal(SnapshotError.NotOwner, refused.Error);
            Assert.Contains(key, refused.Message, StringComparison.Ordinal);
            await EventSnapshots.PruneAsync(store, dest, new SnapshotRetention { Retain = 7, Now = Now, Grace = TimeSpan.Zero }, Ct);
        }
        else
        {
            // Another file here: the snapshot goes ahead beside it.
            await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct);
        }

        Assert.Equal("someone else's", await File.ReadAllTextAsync(foreign, Ct));
    }

    private bool FileSystemIgnoresCase()
    {
        var probe = Path.Combine(_scratch, "case-probe");
        File.WriteAllText(probe, "");
        return File.Exists(Path.Combine(_scratch, "CASE-PROBE"));
    }

    [Fact]
    public async Task A_snapshot_id_given_twice_is_refused_and_the_snapshot_with_it_is_kept()
    {
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "a", 2);
        await EventSnapshots.CreateAsync(store, dest, new SnapshotCreateOptions { Now = Now, Id = "manual-1" }, Ct);
        var keys = await AllKeys(dest);
        await Seal(store, Now.AddHours(-1), "b", 2);

        await Assert.ThrowsAsync<ArgumentException>(() => EventSnapshots.CreateAsync(store, dest, new SnapshotCreateOptions { Now = Now.AddMinutes(1), Id = "manual-1" }, Ct));

        // Neither written over nor deleted by the failed run's cleanup.
        Assert.Equal(keys, await AllKeys(dest));
        await EventSnapshots.RestoreAsync(dest, "manual-1", _restorePath, null, Ct);
        using var restored = DuckDbEventStore.Open(_restorePath);
        Assert.Equal(2, (await SearchAll(restored)).Count);
    }

    [Theory]
    [InlineData("runs/IMPORT.json")]
    [InlineData("runs/import.json")]
    public async Task A_file_where_a_runs_journal_would_go_is_never_written_over_nor_deleted(string at)
    {
        // A destination taken over holds an import's notes just where the journal of a snapshot given the id IMPORT goes
        // (or would, where the file system ignores case).
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "a", 2);
        var foreign = Path.Combine([_destination, .. at.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        await File.WriteAllTextAsync(foreign, "an import's notes", Ct);
        File.SetLastWriteTimeUtc(foreign, DateTime.UtcNow.AddDays(-2));
        await EventSnapshots.TakeOverAsync(store, dest, Now, "test", Ct);

        Task Create() => EventSnapshots.CreateAsync(store, dest, new SnapshotCreateOptions { Now = Now, Id = "IMPORT" }, Ct);
        if (at == "runs/IMPORT.json" || FileSystemIgnoresCase())
        {
            var refused = await Assert.ThrowsAsync<ArgumentException>(Create);
            Assert.Contains("runs/IMPORT.json", refused.Message, StringComparison.Ordinal);
            Assert.Empty((await EventSnapshots.ListAsync(dest, Ct)).Snapshots);
        }
        else
        {
            // Another file here: the snapshot goes ahead beside it, and its own journal goes once it is published.
            await Create();
            Assert.Equal(["runs/import.json"], (await dest.ListAsync(EventSnapshots.RunsPrefix, Ct)).Select(o => o.Key));
        }

        await EventSnapshots.PruneAsync(store, dest, new SnapshotRetention { Retain = 7, Now = Now, Grace = TimeSpan.Zero }, Ct);
        Assert.Equal("an import's notes", await File.ReadAllTextAsync(foreign, Ct));
    }

    [Fact]
    public async Task An_interrupted_runs_id_is_never_used_again_so_its_journal_is_kept()
    {
        // A run with an id given stops (its manifest's write and every delete fail): its journal is the only record of
        // what it wrote.
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "a", 2);
        var failing = new HookTarget(dest)
        {
            BeforePut = key => key.StartsWith(EventSnapshots.ManifestsPrefix, StringComparison.Ordinal) ? throw new IOException("The network went.") : Task.CompletedTask,
            BeforeDelete = _ => throw new IOException("The network went."),
        };
        await Assert.ThrowsAsync<IOException>(() => EventSnapshots.CreateAsync(store, failing, new SnapshotCreateOptions { Now = Now, Id = "nightly" }, Ct));
        var journal = Path.Combine(_destination, "runs", "nightly.json");
        var recorded = await File.ReadAllTextAsync(journal, Ct);
        var written = await FileKeys(dest);
        Assert.NotEmpty(written);

        var again = await Assert.ThrowsAsync<ArgumentException>(() => EventSnapshots.CreateAsync(store, dest, new SnapshotCreateOptions { Now = Now.AddMinutes(1), Id = "nightly" }, Ct));
        Assert.Contains("never used twice", again.Message, StringComparison.Ordinal);
        Assert.Equal(recorded, await File.ReadAllTextAsync(journal, Ct));

        // So retention still reclaims what the run left, then its journal.
        await EventSnapshots.PruneAsync(store, dest, new SnapshotRetention { Retain = 7, Now = Now, Grace = TimeSpan.Zero }, Ct);
        Assert.Empty(await FileKeys(dest));
        Assert.Empty(await dest.ListAsync(EventSnapshots.RunsPrefix, Ct));
    }

    [Fact]
    public async Task An_empty_folder_spelled_otherwise_where_a_snapshot_writes_is_refused_by_name_until_moved()
    {
        // The foreign file was moved away as the error said, but its folder spelled otherwise stayed: on a file system
        // that ignores case, the snapshot's file would go into it, under a name its own listing doesn't know.
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        var segment = await Seal(store, Now.AddDays(-1), "a", 2);
        var key = EventSnapshots.FilesPrefix + segment.Path;
        var foreign = Path.Combine(_destination, "files", "Segments" + key["files/segments".Length..]);
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        await File.WriteAllTextAsync(foreign, "someone else's", Ct);
        await EventSnapshots.TakeOverAsync(store, dest, Now, "test", Ct);
        File.Delete(foreign);

        if (FileSystemIgnoresCase())
        {
            var refused = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.CreateAsync(store, dest, Now, "test", Ct));
            Assert.Equal(SnapshotError.NotOwner, refused.Error);
            Assert.Contains(key, refused.Message, StringComparison.Ordinal);
            Assert.Contains("an empty folder too", refused.Message, StringComparison.Ordinal);
            Directory.Delete(Path.Combine(_destination, "files", "Segments"), recursive: true);
        }

        var taken = await EventSnapshots.CreateAsync(store, dest, Now.AddMinutes(1), "test", Ct);
        Assert.Contains(key, await FileKeys(dest));
        await EventSnapshots.RestoreAsync(dest, taken.Id, _restorePath, null, Ct);
    }

    [Fact]
    public async Task A_folder_listing_folds_case_only_where_the_file_system_ignores_it()
    {
        // Two journals differing only in case can both be there where case matters; each is listed as itself.
        Directory.CreateDirectory(Path.Combine(_destination, "runs"));
        await File.WriteAllTextAsync(Path.Combine(_destination, "runs", "import.json"), "{}", Ct);
        var dest = new DirectorySnapshotTarget(_destination);

        var listed = (await dest.ListAsync("runs/IMPORT.json", Ct)).Select(o => o.Key).ToList();

        Assert.Equal(FileSystemIgnoresCase() ? ["runs/IMPORT.json"] : [], listed);
        Assert.Equal(["runs/import.json"], (await dest.ListAsync("runs/", Ct)).Select(o => o.Key));
    }

    [Fact]
    public async Task Work_folders_are_new_each_time_and_a_folder_already_there_is_never_deleted()
    {
        // An operator's folder by the work folder's name, one by a work folder's name without TellTail's mark, and one a
        // crash left (with the mark).
        var dest = new DirectorySnapshotTarget(_destination);
        var mine = Path.Combine(_dataPath, EventSnapshots.WorkFolder, "notes.txt");
        var unmarked = Path.Combine(_dataPath, EventSnapshots.WorkFolder + "-" + new string('a', 32), "notes.txt");
        var left = Path.Combine(_dataPath, EventSnapshots.WorkFolder + "-" + new string('b', 32));
        foreach (var path in new[] { mine, unmarked, Path.Combine(left, "tables", "events.parquet") })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "kept?", Ct);
        }

        await File.WriteAllTextAsync(Path.Combine(left, EventSnapshots.WorkMarker), "", Ct);
        string id;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await Seal(store, Now.AddDays(-1), "a", 2);
            id = (await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct)).Id;
            await EventSnapshots.PruneAsync(store, dest, new SnapshotRetention { Retain = 7, Now = Now }, Ct);
        }

        Assert.True(File.Exists(mine));
        Assert.True(File.Exists(unmarked));
        Assert.False(Directory.Exists(left));
        Assert.Equal(
            [Path.Combine(_dataPath, EventSnapshots.WorkFolder), Path.GetDirectoryName(unmarked)!],
            Directory.EnumerateDirectories(_dataPath, EventSnapshots.WorkFolder + "*").Order(StringComparer.Ordinal));

        // restore --take-over: the take-over comes after the restore committed, and is refused while another store's
        // lease is fresh. The folder by its name in the new data folder is kept either way.
        var other = Path.Combine(_destination, "leases", "other-store.json");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        await File.WriteAllTextAsync(other, JsonSerializer.Serialize(new SnapshotLease { StoreId = "other-store", Operation = "taking snapshot x", HeartbeatAt = DateTimeOffset.UtcNow }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Ct);
        var theirs = Path.Combine(_restorePath, EventSnapshots.WorkFolder, "notes.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(theirs)!);
        await File.WriteAllTextAsync(theirs, "kept", Ct);
        await EventSnapshots.RestoreAsync(dest, id, _restorePath, null, Ct);
        using var restored = DuckDbEventStore.Open(_restorePath);
        Assert.Equal(SnapshotError.InUse, (await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.TakeOverAsync(restored, dest, Now, "test", Ct))).Error);
        Assert.Equal("kept", await File.ReadAllTextAsync(theirs, Ct));
        File.Delete(other);
        await EventSnapshots.TakeOverAsync(restored, dest, Now, "test", Ct);
        Assert.Equal("kept", await File.ReadAllTextAsync(theirs, Ct));
        Assert.Equal([Path.Combine(_restorePath, EventSnapshots.WorkFolder)], Directory.EnumerateDirectories(_restorePath, EventSnapshots.WorkFolder + "*"));
    }

    [Fact]
    public async Task A_work_folder_whose_deletion_stops_part_way_keeps_its_mark_and_is_reclaimed_later()
    {
        // A crash left a work folder; a file in it is still held open (an antivirus scan, say), so deleting it fails part-way
        // on Windows. Its mark goes last, so the next run still knows it as TellTail's.
        var dest = new DirectorySnapshotTarget(_destination);
        var left = Path.Combine(_dataPath, EventSnapshots.WorkFolder + "-" + new string('c', 32));
        Directory.CreateDirectory(Path.Combine(left, "tables"));
        await File.WriteAllTextAsync(Path.Combine(left, EventSnapshots.WorkMarker), "", Ct);
        await File.WriteAllTextAsync(Path.Combine(left, "tables", "events.parquet"), "exported", Ct);
        await File.WriteAllTextAsync(Path.Combine(left, "tables", "spans.parquet"), "exported", Ct);
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "a", 2);

        using (new FileStream(Path.Combine(left, "tables", "spans.parquet"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct);
            if (OperatingSystem.IsWindows())
            {
                Assert.True(File.Exists(Path.Combine(left, EventSnapshots.WorkMarker)));
                Assert.False(File.Exists(Path.Combine(left, "tables", "events.parquet")));
            }
        }

        await EventSnapshots.PruneAsync(store, dest, new SnapshotRetention { Retain = 7, Now = Now }, Ct);
        Assert.False(Directory.Exists(left));
    }

    [Fact]
    public void Deleting_a_work_folder_never_enters_a_file_system_mounted_in_it()
    {
        // A bind mount (Linux) or mounted volume inside a work folder: what is on it stays, and so do the folder and its
        // mark (it isn't empty).
        var folder = Path.Combine(_dataPath, EventSnapshots.WorkFolder + "-" + new string('d', 32));
        var mounted = Path.Combine(folder, "tables", "mnt");
        Directory.CreateDirectory(mounted);
        File.WriteAllText(Path.Combine(folder, EventSnapshots.WorkMarker), "");
        File.WriteAllText(Path.Combine(mounted, "theirs.txt"), "on another file system");
        File.WriteAllText(Path.Combine(folder, "tables", "events.parquet"), "exported");

        EventSnapshots.DeleteFolder(folder, new HashSet<string>(StringComparer.Ordinal) { mounted });

        Assert.True(File.Exists(Path.Combine(mounted, "theirs.txt")));
        Assert.False(File.Exists(Path.Combine(folder, "tables", "events.parquet")));
        Assert.True(File.Exists(Path.Combine(folder, EventSnapshots.WorkMarker)));

        // Unmounted: it all goes.
        EventSnapshots.DeleteFolder(folder, new HashSet<string>());
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task A_restore_refuses_a_data_folder_holding_an_old_servers_store_id()
    {
        // The old server's store files were removed as the error says, but not its id: the restored server would be that
        // store, owner of the old destination.
        await TakeOne();
        Directory.CreateDirectory(_restorePath);
        await File.WriteAllTextAsync(Path.Combine(_restorePath, DuckDbEventStore.StoreIdFile), "old-store", Ct);

        var refused = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct));

        Assert.Equal(SnapshotError.NotEmpty, refused.Error);
        Assert.Contains(DuckDbEventStore.StoreIdFile, refused.Message, StringComparison.Ordinal);
        Assert.Equal([Path.Combine(_restorePath, DuckDbEventStore.StoreIdFile)], Directory.EnumerateFileSystemEntries(_restorePath));
        File.Delete(Path.Combine(_restorePath, DuckDbEventStore.StoreIdFile));
        await EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct);
        using var restored = DuckDbEventStore.Open(_restorePath);
        Assert.NotEqual("old-store", restored.SnapshotStoreId);
    }

    [Fact]
    public async Task Only_the_owners_well_formed_journals_count_and_the_others_are_reported()
    {
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "a", 2);
        var taken = await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct);

        // Foreign snapshot-shaped files, "journaled" by journals another store wrote, or named for another run.
        string[] shaped = ["files/segments/events/2026/11/01/seg-x.parquet", "files/segments/events/2026/11/01/seg-y.parquet"];
        foreach (var key in shaped)
        {
            var path = Path.Combine(_destination, key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "not TellTail's", Ct);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        }

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Directory.CreateDirectory(Path.Combine(_destination, "runs"));
        await File.WriteAllTextAsync(Path.Combine(_destination, "runs", "20261101-000000-000-aaaaaa.json"), JsonSerializer.Serialize(new SnapshotJournal("20261101-000000-000-aaaaaa", Now, "another-store", [shaped[0]]), options), Ct);
        await File.WriteAllTextAsync(Path.Combine(_destination, "runs", "20261101-000000-000-bbbbbb.json"), JsonSerializer.Serialize(new SnapshotJournal("20261101-000000-000-cccccc", Now, store.SnapshotStoreId, [shaped[1]]), options), Ct);

        var pruned = await EventSnapshots.PruneAsync(store, dest, new SnapshotRetention { Retain = 7, Now = Now, Keep = taken.Id, Grace = TimeSpan.Zero }, Ct);

        Assert.Equal(0, pruned.FilesDeleted);
        Assert.All(shaped, key => Assert.True(File.Exists(Path.Combine(_destination, key)), key));
        var unknown = (await EventSnapshots.VerifyAsync(dest, new SnapshotVerifyOptions(), Ct)).Unknown;
        Assert.Equal([.. shaped, "runs/20261101-000000-000-aaaaaa.json", "runs/20261101-000000-000-bbbbbb.json"], unknown);
    }

    [Fact]
    public async Task A_manifest_written_though_its_answer_was_lost_is_a_published_snapshot()
    {
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "a", 2);
        var lost = new HookTarget(dest)
        {
            AfterPut = key => key.StartsWith(EventSnapshots.ManifestsPrefix, StringComparison.Ordinal) ? throw new HttpRequestException("The connection was reset.") : Task.CompletedTask,
        };

        var manifest = await EventSnapshots.CreateAsync(store, lost, Now, "test", Ct);

        Assert.Equal([manifest.Id], (await EventSnapshots.ListAsync(dest, Ct)).Snapshots.Select(s => s.Id));
        Assert.Empty(await dest.ListAsync(EventSnapshots.RunsPrefix, Ct));
        await EventSnapshots.RestoreAsync(dest, manifest.Id, _restorePath, null, Ct);
    }

    [Fact]
    public async Task A_failed_snapshot_whose_manifest_may_be_there_deletes_nothing_it_names()
    {
        // The manifest's write went through but its answer was lost, reading it back to tell fails, and so does deleting it:
        // listed again, it is a snapshot, and its tables and files stay.
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "a", 2);
        bool IsManifest(string key) => key.StartsWith(EventSnapshots.ManifestsPrefix, StringComparison.Ordinal);
        var reads = 0;
        var broken = new HookTarget(dest)
        {
            AfterPut = key => IsManifest(key) ? throw new HttpRequestException("The connection was reset.") : Task.CompletedTask,
            BeforeGet = key => IsManifest(key) && Interlocked.Increment(ref reads) == 1 ? throw new HttpRequestException("The connection was reset.") : Task.CompletedTask,
            BeforeDelete = key => IsManifest(key) ? throw new HttpRequestException("The connection was reset.") : Task.CompletedTask,
        };

        await Assert.ThrowsAsync<HttpRequestException>(() => EventSnapshots.CreateAsync(store, broken, Now, "test", Ct));

        var listed = Assert.Single((await EventSnapshots.ListAsync(dest, Ct)).Snapshots);
        Assert.All(listed.Tables, t => Assert.True(File.Exists(Path.Combine(_destination, t.Key)), t.Key));
        await EventSnapshots.RestoreAsync(dest, listed.Id, _restorePath, null, Ct);
    }

    [Theory]
    [InlineData(-1L, 0L)]
    [InlineData(long.MaxValue, 0L)]
    [InlineData(EventSnapshots.MaxSequence + 1, 0L)]
    [InlineData(5L, 6L)]
    [InlineData(5L, -1L)]
    public async Task A_manifest_recording_an_impossible_sequence_is_refused_and_numbers_go_on(long sequence, long verifiedIn)
    {
        await TakeOne();
        await EditManifest(json =>
        {
            var manifest = JsonNode.Parse(json)!;
            manifest["sequence"] = sequence;
            manifest["files"]![0]!["verifiedIn"] = verifiedIn;
            return manifest.ToJsonString();
        });

        var dest = new DirectorySnapshotTarget(_destination);
        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(dest, null, _restorePath, null, Ct));
        Assert.Equal(SnapshotError.Damaged, error.Error);
        Assert.Contains("impossible sequence", error.Message, StringComparison.Ordinal);
        Assert.Single((await EventSnapshots.VerifyAsync(dest, new SnapshotVerifyOptions(), Ct)).Invalid);

        using var store = DuckDbEventStore.Open(_dataPath);
        var next = await EventSnapshots.CreateAsync(store, dest, Now.AddMinutes(1), "test", Ct);
        Assert.InRange(next.Sequence, 1, EventSnapshots.MaxSequence);
        Assert.Equal(next.Id, (await EventSnapshots.ListAsync(dest, Ct)).Snapshots[0].Id);
    }

    [Fact]
    public async Task What_an_interrupted_snapshot_left_goes_with_retention_once_the_store_moved_on()
    {
        var bucket = new FakeSegmentArchive();
        var dest = new ObjectStorageSnapshotTarget(bucket, "backups", "snaps");
        using var store = DuckDbEventStore.Open(_dataPath);
        for (var i = 0; i < 6; i++)
        {
            await Seal(store, Now.AddDays(-1).AddHours(i), "a", 2);
        }

        // The connection fails part way, and stays down for the cleanup.
        var puts = 0;
        var down = false;
        var failing = new HookTarget(dest)
        {
            BeforePut = key =>
            {
                if (key.StartsWith(EventSnapshots.FilesPrefix, StringComparison.Ordinal) && Interlocked.Increment(ref puts) == 4)
                {
                    Volatile.Write(ref down, true);
                }

                return Volatile.Read(ref down) ? throw new IOException("The connection was reset.") : Task.CompletedTask;
            },
            BeforeDelete = _ => Volatile.Read(ref down) ? throw new IOException("The network is down.") : Task.CompletedTask,
        };
        await Assert.ThrowsAsync<IOException>(() => EventSnapshots.CreateAsync(store, failing, Now, "test", Ct));
        Assert.NotEmpty(await dest.ListAsync(EventSnapshots.RunsPrefix, Ct));
        Assert.NotEmpty(await dest.ListAsync(EventSnapshots.FilesPrefix, Ct));

        // Compacted since: the files it copied are no longer the store's.
        await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, Ct);
        var next = await EventSnapshots.CreateAsync(store, dest, Now.AddMinutes(1), "test", Ct);
        await EventSnapshots.PruneAsync(store, dest, new SnapshotRetention { Retain = 7, Now = Now.AddMinutes(1), Keep = next.Id, Grace = TimeSpan.Zero }, Ct);

        Assert.Empty((await EventSnapshots.VerifyAsync(dest, new SnapshotVerifyOptions(), Ct)).Unknown);
        Assert.Empty(await dest.ListAsync(EventSnapshots.RunsPrefix, Ct));
        var named = next.Files.Select(f => EventSnapshots.FilesPrefix + f.Path).ToHashSet();
        Assert.All(await dest.ListAsync(EventSnapshots.FilesPrefix, Ct), o => Assert.Contains(o.Key, named));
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

        var pruned = await Prune(store, target, 2, Now.AddHours(2), newest.Id);

        Assert.Equal(1, pruned.SnapshotsDeleted);
        Assert.Equal([newest.Id, middle.Id], (await EventSnapshots.ListAsync(target, Ct)).Snapshots.Select(s => s.Id));
        var files = (await FileKeys(target)).Select(k => k[EventSnapshots.FilesPrefix.Length..]).ToHashSet();
        Assert.DoesNotContain(a.Path, files);
        Assert.DoesNotContain(b.Path, files);
        Assert.Contains(kept.Path, files);
        Assert.False(Directory.Exists(Path.Combine(_destination, "snapshots", oldest.Id)));

        // By age too: the one just taken always stays.
        Assert.Equal(1, (await EventSnapshots.PruneAsync(
            store, target, new SnapshotRetention { Retain = 7, MaxAge = TimeSpan.FromMinutes(30), Now = Now.AddHours(2), Keep = newest.Id, Grace = TimeSpan.Zero }, Ct)).SnapshotsDeleted);
        Assert.Equal([newest.Id], (await EventSnapshots.ListAsync(target, Ct)).Snapshots.Select(s => s.Id));

        await EventSnapshots.RestoreAsync(target, newest.Id, _restorePath, null, Ct);
        using var restored = DuckDbEventStore.Open(_restorePath);
        Assert.Equal(await Answers(store), await Answers(restored));
    }

    [Fact]
    public async Task Retention_never_expires_a_manifest_of_another_format_nor_deletes_what_it_may_name()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var target = new DirectorySnapshotTarget(_destination);
        var a = await Seal(store, Now.AddDays(-3).AddHours(1), "alpha", 3);
        var b = await Seal(store, Now.AddDays(-3).AddHours(2), "alpha", 3);
        var oldest = await EventSnapshots.CreateAsync(store, target, Now, "test", Ct);
        Assert.Equal(2, (await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, Ct)).SegmentsMerged);
        var middle = await EventSnapshots.CreateAsync(store, target, Now.AddHours(1), "test", Ct);
        var newest = await EventSnapshots.CreateAsync(store, target, Now.AddHours(2), "test", Ct);

        // The oldest rewritten by a newer server (then this one put back): it reads, but isn't this version's to judge.
        var manifest = Path.Combine(_destination, "manifests", oldest.Id + ".json");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(manifest, Ct))!;
        json["format"] = EventSnapshots.Format + 1;
        await File.WriteAllTextAsync(manifest, json.ToJsonString(), Ct);

        var pruned = await EventSnapshots.PruneAsync(store, target, new SnapshotRetention { Retain = 1, Now = Now.AddHours(2), Keep = newest.Id, Grace = TimeSpan.Zero }, Ct);

        Assert.Equal(1, pruned.SnapshotsDeleted);
        Assert.Equal(1, pruned.Unreadable);
        Assert.Equal([newest.Id, oldest.Id], (await EventSnapshots.ListAsync(target, Ct)).Snapshots.Select(s => s.Id));
        Assert.DoesNotContain(middle.Id, (await EventSnapshots.ListAsync(target, Ct)).Snapshots.Select(s => s.Id));
        var files = (await FileKeys(target)).Select(k => k[EventSnapshots.FilesPrefix.Length..]).ToHashSet();
        Assert.Contains(a.Path, files);
        Assert.Contains(b.Path, files);
        Assert.True(Directory.Exists(Path.Combine(_destination, "snapshots", oldest.Id)));
    }

    [Fact]
    public async Task On_request_snapshots_never_push_scheduled_ones_out()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "alpha", 2);
        var target = new DirectorySnapshotTarget(_destination);
        var ids = new List<(string Id, bool Scheduled)>();
        foreach (var (minute, scheduled) in new[] { (0, true), (1, true), (2, false), (3, false), (4, false) })
        {
            var taken = await EventSnapshots.CreateAsync(store, target, new SnapshotCreateOptions { Now = Now.AddMinutes(minute), Scheduled = scheduled }, Ct);
            ids.Add((taken.Id, scheduled));
        }

        var pruned = await Prune(store, target, 2, Now.AddMinutes(4), ids[^1].Id);

        Assert.Equal(1, pruned.SnapshotsDeleted);
        Assert.Equal([ids[4].Id, ids[3].Id, ids[1].Id, ids[0].Id], (await EventSnapshots.ListAsync(target, Ct)).Snapshots.Select(s => s.Id));
    }

    [Fact]
    public async Task A_destination_belongs_to_the_store_that_first_took_a_snapshot_there()
    {
        // Two servers configured with one destination (a server restored on a new host while the old one still runs).
        var dest = new DirectorySnapshotTarget(_destination);
        using var a = DuckDbEventStore.Open(_dataPath);
        using var b = DuckDbEventStore.Open(Path.Combine(_scratch, "b"));
        var bSegment = await Seal(b, Now.AddDays(-1), "b", 3);
        await Seal(a, Now.AddDays(-1), "a", 2);
        var aSnap = await EventSnapshots.CreateAsync(a, dest, Now, "test", Ct);
        Assert.Equal(a.SnapshotStoreId, (await EventSnapshots.ReadOwnerAsync(dest, Ct))!.StoreId);

        // An old leftover with B's segment's path (A's crashed run wrote it), and one that sorts first: A's retention deletes them, and
        // B's snapshot, tried in the middle of that, is refused before it writes anything, so it can't publish a snapshot
        // naming a file A's retention then deletes.
        var orphan = Path.Combine(_destination, "files", bSegment.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
        File.Copy(Path.Combine(b.DataPath, bSegment.Path), orphan);
        var first = Path.Combine(_destination, "files", "segments", "0-first.parquet");
        await File.WriteAllTextAsync(first, "x", Ct);
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddHours(-3));
        File.SetLastWriteTimeUtc(first, DateTime.UtcNow.AddHours(-3));
        SnapshotException? refused = null;
        var hook = new HookTarget(dest)
        {
            BeforeDelete = async key =>
            {
                if (key == "files/segments/0-first.parquet")
                {
                    refused = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.CreateAsync(b, dest, Now.AddMinutes(1), "test", CancellationToken.None));
                }
            },
        };
        var journal = await Journal(dest, "20261201-000000-000-aaaaaa", "files/segments/0-first.parquet", "files/" + bSegment.Path);
        var keysBefore = (await AllKeys(dest)).Except([journal]).ToList();
        var pruned = await EventSnapshots.PruneAsync(a, hook, new SnapshotRetention { Retain = 7, Now = Now }, Ct);

        Assert.Equal(SnapshotError.NotOwner, refused!.Error);
        Assert.Contains(a.SnapshotStoreId, refused.Message, StringComparison.Ordinal);
        Assert.Contains("snapshot take-over", refused.Message, StringComparison.Ordinal);
        Assert.Equal(2, pruned.FilesDeleted);
        Assert.Equal(keysBefore.Except(["files/segments/0-first.parquet", "files/" + bSegment.Path]), await AllKeys(dest));
        Assert.Equal([aSnap.Id], (await EventSnapshots.ListAsync(dest, Ct)).Snapshots.Select(s => s.Id));

        // B's retention, verify's reports aside, changes nothing there either.
        var prune = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.PruneAsync(b, dest, new SnapshotRetention { Retain = 1, Now = Now }, Ct));
        Assert.Equal(SnapshotError.NotOwner, prune.Error);
        Assert.Equal(keysBefore.Except(["files/segments/0-first.parquet", "files/" + bSegment.Path]), await AllKeys(dest));
        await EventSnapshots.RestoreAsync(dest, aSnap.Id, _restorePath, null, Ct);
        using var restored = DuckDbEventStore.Open(_restorePath);
        Assert.Equal(await Answers(a), await Answers(restored));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_destination_holding_other_things_is_refused_and_once_taken_over_they_are_never_deleted(bool objectStorage)
    {
        var bucket = new FakeSegmentArchive();
        ISnapshotTarget dest = objectStorage ? new ObjectStorageSnapshotTarget(bucket, "backups", "") : new DirectorySnapshotTarget(_destination);
        string[] foreign =
        [
            "snapshots/vm-2026-01-01/disk.img", "files/segments/report.pdf", "files/segments/a/b.parquet.bak", "manifests/readme.txt", "notes.txt",
            "files/segments/import/customer.parquet", "snapshots/20260101-000000-000-abcdef/hot/events.parquet",
        ];
        var source = Path.Combine(_scratch, "foreign.bin");
        await File.WriteAllTextAsync(source, "precious", Ct);
        foreach (var key in foreign)
        {
            await dest.PutAsync(key, source, null, Ct);
        }

        if (objectStorage)
        {
            foreach (var key in foreign)
            {
                bucket.Touch(key, DateTimeOffset.UtcNow.AddDays(-30));
            }
        }
        else
        {
            foreach (var key in foreign)
            {
                File.SetLastWriteTimeUtc(Path.Combine(_destination, key), DateTime.UtcNow.AddDays(-30));
            }
        }

        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "a", 3);
        var deletes = new ConcurrentQueue<string>();
        var refused = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.CreateAsync(
            store, new HookTarget(dest) { BeforeDelete = key => { deletes.Enqueue(key); return Task.CompletedTask; } }, Now, "test", Ct));
        Assert.Equal(SnapshotError.NotOwner, refused.Error);
        Assert.Contains("isn't empty", refused.Message, StringComparison.Ordinal);
        Assert.Equal(foreign.Order(StringComparer.Ordinal), await AllKeys(dest));
        Assert.Empty(deletes);

        // Taken over on purpose: snapshots go there, and retention deletes only what snapshots wrote.
        Assert.Null(await EventSnapshots.TakeOverAsync(store, dest, Now, "test", Ct));
        var first = await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct);
        await Seal(store, Now.AddHours(-1), "a", 2);
        await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, Ct);
        var second = await EventSnapshots.CreateAsync(store, dest, Now.AddMinutes(1), "test", Ct);
        var pruned = await Prune(store, dest, 1, Now.AddMinutes(1), second.Id);

        Assert.Equal(1, pruned.SnapshotsDeleted);
        Assert.True(pruned.FilesDeleted > 0);
        var left = await AllKeys(dest);
        Assert.All(foreign, key => Assert.Contains(key, left));
        Assert.DoesNotContain(first.Id, (await EventSnapshots.ListAsync(dest, Ct)).Snapshots.Select(s => s.Id));

        // Checking says which files nothing accounts for (those under files/ and snapshots/).
        var check = await EventSnapshots.VerifyAsync(dest, new SnapshotVerifyOptions(), Ct);
        Assert.Equal(foreign.Where(k => k.StartsWith("files/", StringComparison.Ordinal) || k.StartsWith("snapshots/", StringComparison.Ordinal)).Order(StringComparer.Ordinal), check.Unknown);
    }

    [Fact]
    public async Task A_restored_server_takes_the_destination_over_and_carries_on_its_snapshots()
    {
        var dest = new DirectorySnapshotTarget(_destination);
        using var original = DuckDbEventStore.Open(_dataPath);
        await Seal(original, Now.AddDays(-2), "a", 3);
        await Seal(original, Now.AddDays(-1), "a", 3);
        var old = await EventSnapshots.CreateAsync(original, dest, Now, "test", Ct);
        await EventSnapshots.RestoreAsync(dest, old.Id, _restorePath, null, Ct);
        using var restored = DuckDbEventStore.Open(_restorePath);
        Assert.NotEqual(original.SnapshotStoreId, restored.SnapshotStoreId);

        // A store of its own: refused until it takes over.
        var refused = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.CreateAsync(restored, dest, Now.AddMinutes(1), "test", Ct));
        Assert.Equal(SnapshotError.NotOwner, refused.Error);
        var previous = await EventSnapshots.TakeOverAsync(restored, dest, Now.AddMinutes(1), "test", Ct);
        Assert.Equal(original.SnapshotStoreId, previous!.StoreId);
        var owner = (await EventSnapshots.ReadOwnerAsync(dest, Ct))!;
        Assert.Equal((restored.SnapshotStoreId, original.SnapshotStoreId), (owner.StoreId, owner.PreviousStoreId));

        // Its segments are the same files: nothing is copied again, and its retention treats the old snapshots as its own.
        var carried = await EventSnapshots.CreateAsync(restored, dest, Now.AddMinutes(2), "test", Ct);
        Assert.Equal(0, carried.CopiedFiles);
        Assert.Equal(1, (await Prune(restored, dest, 1, Now.AddMinutes(2), carried.Id)).SnapshotsDeleted);
        Assert.Equal([carried.Id], (await EventSnapshots.ListAsync(dest, Ct)).Snapshots.Select(s => s.Id));

        // The original server, still running, can no longer write or delete there.
        var gone = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.CreateAsync(original, dest, Now.AddMinutes(3), "test", Ct));
        Assert.Equal(SnapshotError.NotOwner, gone.Error);
        Assert.Contains(restored.SnapshotStoreId, gone.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<SnapshotException>(() => Prune(original, dest, 1, Now.AddMinutes(3), old.Id));
        var again = Path.Combine(_scratch, "again");
        await EventSnapshots.RestoreAsync(dest, carried.Id, again, null, Ct);
        using var check = DuckDbEventStore.Open(again);
        Assert.Equal(await Answers(original), await Answers(check));
    }

    [Fact]
    public async Task Two_stores_claiming_an_empty_destination_at_once_leave_one_owner()
    {
        var dest = new DirectorySnapshotTarget(_destination);
        using var a = DuckDbEventStore.Open(_dataPath);
        using var b = DuckDbEventStore.Open(Path.Combine(_scratch, "b"));
        await Seal(a, Now.AddDays(-1), "a", 2);
        await Seal(b, Now.AddDays(-1), "b", 2);

        // Both find it empty before either writes the owner file: the second write of it (a conditional one) loses.
        var bothChecked = new Barrier(2);
        var gated = new Func<DuckDbEventStore, HookTarget>(store =>
        {
            var first = 1;
            return new HookTarget(dest)
            {
                BeforePut = key =>
                {
                    // The first write of the owner file (the winner writes it again, to check the second is refused).
                    if (key == EventSnapshots.OwnerKey && Interlocked.Exchange(ref first, 0) == 1)
                    {
                        bothChecked.SignalAndWait(TimeSpan.FromSeconds(30), CancellationToken.None);
                    }

                    return Task.CompletedTask;
                },
            };
        });
        async Task<(DuckDbEventStore Store, SnapshotManifest? Manifest, SnapshotException? Error)> Take(DuckDbEventStore store)
        {
            try
            {
                return (store, await EventSnapshots.CreateAsync(store, gated(store), Now, "test", Ct), null);
            }
            catch (SnapshotException ex)
            {
                return (store, null, ex);
            }
        }

        var runs = new[] { a, b }.Select(store => Task.Run(() => Take(store), Ct)).ToList();
        var results = new List<(DuckDbEventStore Store, SnapshotManifest? Manifest, SnapshotException? Error)>();
        foreach (var run in runs)
        {
            results.Add(await run);
        }

        var winner = Assert.Single(results, r => r.Manifest is not null);
        var loser = Assert.Single(results, r => r.Error is not null);
        Assert.Equal(SnapshotError.NotOwner, loser.Error!.Error);
        Assert.Equal(winner.Store.SnapshotStoreId, (await EventSnapshots.ReadOwnerAsync(dest, Ct))!.StoreId);
        Assert.Equal([winner.Manifest!.Id], (await EventSnapshots.ListAsync(dest, Ct)).Snapshots.Select(s => s.Id));
    }

    [Fact]
    public async Task Two_stores_on_a_service_that_ignores_conditional_writes_are_both_refused()
    {
        // The service lets each server's conditional write of the owner file through, the second over the first: each
        // would read back its own (the other's came first), and both would take snapshots there.
        var bucket = new FakeSegmentArchive { Conditions = ConditionalWrites.Ignored };
        var dest = new ObjectStorageSnapshotTarget(bucket, "backups", "snaps");
        using var a = DuckDbEventStore.Open(_dataPath);
        using var b = DuckDbEventStore.Open(Path.Combine(_scratch, "b"));
        await Seal(a, Now.AddDays(-1), "a", 2);
        await Seal(b, Now.AddDays(-1), "b", 2);
        var bothChecked = new Barrier(2);
        HookTarget Gated()
        {
            var first = 1;
            return new HookTarget(dest)
            {
                BeforePut = key =>
                {
                    if (key == EventSnapshots.OwnerKey && Interlocked.Exchange(ref first, 0) == 1)
                    {
                        bothChecked.SignalAndWait(TimeSpan.FromSeconds(30), CancellationToken.None);
                    }

                    return Task.CompletedTask;
                },
            };
        }

        async Task<SnapshotException> Refused(DuckDbEventStore store, HookTarget target) =>
            await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.CreateAsync(store, target, Now, "test", CancellationToken.None));

        var runs = new[] { (a, Gated()), (b, Gated()) }.Select(r => Task.Run(() => Refused(r.Item1, r.Item2), Ct)).ToList();
        foreach (var run in runs)
        {
            Assert.Equal(SnapshotError.Unsupported, (await run).Error);
        }

        Assert.Empty((await EventSnapshots.ListAsync(dest, Ct)).Snapshots);
        Assert.DoesNotContain(bucket.Objects.Keys, k => k.StartsWith("snaps/" + EventSnapshots.FilesPrefix, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(ConditionalWrites.Ignored)]
    [InlineData(ConditionalWrites.Refused)]
    public async Task A_service_without_working_conditional_writes_is_refused_with_a_clear_error(ConditionalWrites conditions)
    {
        var bucket = new FakeSegmentArchive { Conditions = conditions };
        var dest = new ObjectStorageSnapshotTarget(bucket, "backups", "snaps");
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "a", 2);

        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.CreateAsync(store, dest, Now, "test", Ct));

        Assert.Equal(SnapshotError.Unsupported, error.Error);
        Assert.Contains("conditional writes", error.Message, StringComparison.Ordinal);

        // Ignoring conditions, the claim went through: it is left (deleting it only if still this claim would take a
        // conditional delete), and the message says so. Nothing else is written.
        Assert.Equal(conditions == ConditionalWrites.Ignored ? new[] { "snaps/" + EventSnapshots.OwnerKey } : [], bucket.Objects.Keys);
        Assert.Equal(conditions == ConditionalWrites.Ignored, error.Message.Contains("delete it", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_take_over_is_refused_while_the_old_server_writes_and_once_forced_stops_it_before_it_publishes()
    {
        var dest = new DirectorySnapshotTarget(_destination);
        using var old = DuckDbEventStore.Open(_dataPath);
        await Seal(old, Now.AddDays(-2), "a", 3);
        var first = await EventSnapshots.CreateAsync(old, dest, Now, "test", Ct);
        var segment = await Seal(old, Now.AddDays(-1), "a", 3);

        var uploading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = new HookTarget(dest)
        {
            BeforePut = async key =>
            {
                if (key.StartsWith(EventSnapshots.FilesPrefix, StringComparison.Ordinal))
                {
                    uploading.TrySetResult();
                    await release.Task;
                }
            },
        };
        var running = EventSnapshots.CreateAsync(old, paused, Now.AddMinutes(1), "test", Ct);
        await uploading.Task.WaitAsync(Ct);

        // The old server is restored elsewhere while it uploads: its lease is fresh, so the take-over is refused.
        await EventSnapshots.RestoreAsync(dest, first.Id, _restorePath, null, Ct);
        using var successor = DuckDbEventStore.Open(_restorePath);
        var busy = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.TakeOverAsync(successor, dest, Now.AddMinutes(1), "test", Ct));
        Assert.Equal(SnapshotError.InUse, busy.Error);
        Assert.Contains(old.SnapshotStoreId, busy.Message, StringComparison.Ordinal);
        Assert.Contains("taking snapshot", busy.Message, StringComparison.Ordinal);
        Assert.Contains("--force", busy.Message, StringComparison.Ordinal);
        Assert.Equal(old.SnapshotStoreId, (await EventSnapshots.ReadOwnerAsync(dest, Ct))!.StoreId);

        // Forced (the operator's word that the old server is stopped, wrongly here): while the old lease is fresh, the new
        // owner's retention deletes nothing.
        var previous = await EventSnapshots.TakeOverAsync(successor, dest, new SnapshotTakeOverOptions { Now = Now.AddMinutes(1), Force = true }, Ct);
        Assert.Equal(old.SnapshotStoreId, previous!.StoreId);
        var draining = await EventSnapshots.PruneAsync(successor, dest, new SnapshotRetention { Retain = 7, Now = Now.AddMinutes(2), Grace = TimeSpan.Zero }, Ct);
        Assert.True(draining.Draining);
        Assert.Equal(0, draining.FilesDeleted);

        // The old server goes on: the write it was in goes through, and it stops at its next fence, before it publishes.
        release.SetResult();
        var stopped = await Assert.ThrowsAsync<SnapshotException>(() => running);
        Assert.Equal(SnapshotError.NotOwner, stopped.Error);
        Assert.Contains(successor.SnapshotStoreId, stopped.Message, StringComparison.Ordinal);
        Assert.Equal([first.Id], (await EventSnapshots.ListAsync(dest, Ct)).Snapshots.Select(s => s.Id));
        Assert.Equal(successor.SnapshotStoreId, (await EventSnapshots.ReadOwnerAsync(dest, Ct))!.StoreId);
        Assert.Empty(await dest.ListAsync(EventSnapshots.LeasesPrefix, Ct));

        // It deleted nothing (no longer its destination). What it uploaded, its journal records: once its lease is let go,
        // the new owner's retention deletes it after the grace period.
        var uploaded = EventSnapshots.FilesPrefix + segment.Path;
        Assert.Contains(uploaded, await FileKeys(dest));
        var fresh = await EventSnapshots.PruneAsync(successor, dest, new SnapshotRetention { Retain = 7, Now = Now.AddMinutes(2) }, Ct);
        Assert.False(fresh.Draining);
        Assert.Contains(uploaded, await FileKeys(dest));
        await EventSnapshots.PruneAsync(
            successor, dest, new SnapshotRetention { Retain = 7, Now = Now.AddMinutes(2), Clock = new ShiftedClock(TimeSpan.FromHours(2)) }, Ct);
        Assert.DoesNotContain(uploaded, await FileKeys(dest));
        Assert.Empty(await dest.ListAsync(EventSnapshots.RunsPrefix, Ct));
        Assert.Empty((await EventSnapshots.VerifyAsync(dest, new SnapshotVerifyOptions(), Ct)).Unknown);
        await EventSnapshots.RestoreAsync(dest, first.Id, Path.Combine(_scratch, "again"), null, Ct);
    }

    [Fact]
    public async Task A_take_over_is_refused_while_the_old_servers_retention_runs_and_once_forced_stops_it_at_its_next_fence()
    {
        var dest = new DirectorySnapshotTarget(_destination);
        using var old = DuckDbEventStore.Open(_dataPath);
        await Seal(old, Now.AddDays(-3), "a", 3);
        await Seal(old, Now.AddDays(-2), "a", 3);
        var first = await EventSnapshots.CreateAsync(old, dest, Now, "test", Ct);
        await old.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, Ct);
        var second = await EventSnapshots.CreateAsync(old, dest, Now.AddMinutes(1), "test", Ct);
        var before = await AllKeys(dest);

        // The old server's retention (keeping one: it would delete the first snapshot and the files only it names) has
        // listed the destination, and not deleted anything yet.
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = new HookTarget(dest)
        {
            AfterList = async prefix =>
            {
                if (prefix == EventSnapshots.ManifestsPrefix && listed.TrySetResult())
                {
                    await release.Task;
                }
            },
        };
        var pruning = Prune(old, paused, 1, Now.AddMinutes(1), second.Id);
        await listed.Task.WaitAsync(Ct);
        await EventSnapshots.RestoreAsync(dest, second.Id, _restorePath, null, Ct);
        using var successor = DuckDbEventStore.Open(_restorePath);
        var busy = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.TakeOverAsync(successor, dest, Now.AddMinutes(2), "test", Ct));
        Assert.Equal(SnapshotError.InUse, busy.Error);
        Assert.Contains("applying retention", busy.Message, StringComparison.Ordinal);

        await EventSnapshots.TakeOverAsync(successor, dest, new SnapshotTakeOverOptions { Now = Now.AddMinutes(2), Force = true }, Ct);
        release.SetResult();

        var stopped = await Assert.ThrowsAsync<SnapshotException>(() => pruning);
        Assert.Equal(SnapshotError.NotOwner, stopped.Error);
        Assert.Equal(before, await AllKeys(dest));
        Assert.Equal([second.Id, first.Id], (await EventSnapshots.ListAsync(dest, Ct)).Snapshots.Select(s => s.Id));
    }

    [Fact]
    public async Task A_lease_left_by_a_server_that_stopped_goes_stale_and_then_no_longer_holds_anything_up()
    {
        // The old server stops (crashes, or its host goes) while it holds its lease: the lease isn't let go.
        var dest = new DirectorySnapshotTarget(_destination);
        using var old = DuckDbEventStore.Open(_dataPath);
        await Seal(old, Now.AddDays(-1), "a", 3);
        var crashing = new HookTarget(dest)
        {
            BeforeDelete = key => key.StartsWith(EventSnapshots.LeasesPrefix, StringComparison.Ordinal) ? throw new IOException("The host is gone.") : Task.CompletedTask,
        };
        var first = await EventSnapshots.CreateAsync(old, crashing, Now, "test", Ct);
        var left = Assert.Single(await dest.ListAsync(EventSnapshots.LeasesPrefix, Ct));
        Assert.Equal(EventSnapshots.LeasesPrefix + old.SnapshotStoreId + ".json", left.Key);

        await EventSnapshots.RestoreAsync(dest, first.Id, _restorePath, null, Ct);
        using var successor = DuckDbEventStore.Open(_restorePath);
        var soon = new ShiftedClock(EventSnapshots.LeaseExpiry - TimeSpan.FromMinutes(5));
        var busy = await Assert.ThrowsAsync<SnapshotException>(() =>
            EventSnapshots.TakeOverAsync(successor, dest, new SnapshotTakeOverOptions { Now = Now, Clock = soon }, Ct));
        Assert.Equal(SnapshotError.InUse, busy.Error);

        // Stale: taken over without --force, and the new owner's retention deletes it and goes on.
        var later = new ShiftedClock(EventSnapshots.LeaseExpiry + TimeSpan.FromMinutes(1));
        Assert.Equal(old.SnapshotStoreId, (await EventSnapshots.TakeOverAsync(successor, dest, new SnapshotTakeOverOptions { Now = Now, Clock = later }, Ct))!.StoreId);
        var pruned = await EventSnapshots.PruneAsync(successor, dest, new SnapshotRetention { Retain = 7, Now = Now, Clock = later }, Ct);
        Assert.False(pruned.Draining);
        Assert.Empty(await dest.ListAsync(EventSnapshots.LeasesPrefix, Ct));
    }

    [Fact]
    public async Task A_lease_is_judged_by_when_the_destination_stored_it_not_by_its_writers_clock()
    {
        // The old server's clock ran a day ahead when it stopped holding its lease.
        var dest = new DirectorySnapshotTarget(_destination);
        using var old = DuckDbEventStore.Open(_dataPath);
        await Seal(old, Now.AddDays(-1), "a", 3);
        var crashing = new HookTarget(dest)
        {
            BeforeDelete = key => key.StartsWith(EventSnapshots.LeasesPrefix, StringComparison.Ordinal) ? throw new IOException("The host is gone.") : Task.CompletedTask,
        };
        var first = await EventSnapshots.CreateAsync(old, crashing, new SnapshotCreateOptions { Now = Now, Clock = new ShiftedClock(TimeSpan.FromDays(1)) }, Ct);
        var lease = Path.Combine(_destination, "leases", old.SnapshotStoreId + ".json");
        Assert.True(File.Exists(lease));

        await EventSnapshots.RestoreAsync(dest, first.Id, _restorePath, null, Ct);
        using var successor = DuckDbEventStore.Open(_restorePath);
        var busy = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.TakeOverAsync(successor, dest, new SnapshotTakeOverOptions { Now = Now }, Ct));
        Assert.Equal(SnapshotError.InUse, busy.Error);

        // Stale once it was stored a lease's lifetime ago, not a day later (when the old server's clock said it was renewed).
        var later = new ShiftedClock(EventSnapshots.LeaseExpiry + TimeSpan.FromMinutes(1));
        Assert.Equal(old.SnapshotStoreId, (await EventSnapshots.TakeOverAsync(successor, dest, new SnapshotTakeOverOptions { Now = Now, Clock = later }, Ct))!.StoreId);

        // Stored further ahead than a lease lasts (the destination's clock, or a time set by hand): no lease anyone renews.
        File.SetLastWriteTimeUtc(lease, DateTime.UtcNow.AddDays(1));
        var pruned = await EventSnapshots.PruneAsync(successor, dest, new SnapshotRetention { Retain = 7, Now = Now }, Ct);
        Assert.False(pruned.Draining);
        Assert.False(File.Exists(lease));
    }

    [Fact]
    public async Task A_take_over_is_refused_over_a_lease_stored_far_ahead_unless_forced()
    {
        // A live server whose clock (setting the share's file times) is a day ahead: its lease looks stored in the future.
        var dest = new DirectorySnapshotTarget(_destination);
        string id;
        using (var old = DuckDbEventStore.Open(_dataPath))
        {
            await Seal(old, Now.AddDays(-1), "a", 2);
            id = (await EventSnapshots.CreateAsync(old, dest, Now, "test", Ct)).Id;
            var lease = Path.Combine(_destination, "leases", old.SnapshotStoreId + ".json");
            Directory.CreateDirectory(Path.GetDirectoryName(lease)!);
            await File.WriteAllTextAsync(lease, JsonSerializer.Serialize(new SnapshotLease { StoreId = old.SnapshotStoreId, Operation = "taking snapshot y", HeartbeatAt = DateTimeOffset.UtcNow.AddDays(1) }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Ct);
            File.SetLastWriteTimeUtc(lease, DateTime.UtcNow.AddDays(1));
        }

        await EventSnapshots.RestoreAsync(dest, id, _restorePath, null, Ct);
        using var successor = DuckDbEventStore.Open(_restorePath);
        var busy = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.TakeOverAsync(successor, dest, new SnapshotTakeOverOptions { Now = Now }, Ct));

        Assert.Equal(SnapshotError.InUse, busy.Error);
        Assert.Contains("in the future", busy.Message, StringComparison.Ordinal);
        Assert.Contains("--force", busy.Message, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"-\d+ minute", busy.Message);
        Assert.NotNull(await EventSnapshots.TakeOverAsync(successor, dest, new SnapshotTakeOverOptions { Now = Now, Force = true }, Ct));
    }

    [Fact]
    public async Task A_server_stops_once_its_wall_clock_says_the_lease_lapsed_though_its_monotonic_clock_doesnt()
    {
        // A suspended Linux VM: its monotonic clock didn't count the suspension, its wall clock did.
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        for (var i = 0; i < 4; i++)
        {
            await Seal(store, Now.AddDays(-1).AddHours(i), "a", 3);
        }

        var clock = new WallJumpClock();
        var resumed = 0;
        var target = new HookTarget(dest)
        {
            AfterPut = key =>
            {
                if (key.StartsWith(EventSnapshots.FilesPrefix, StringComparison.Ordinal) && Interlocked.Exchange(ref resumed, 1) == 0)
                {
                    clock.Jump(EventSnapshots.LeaseHold + TimeSpan.FromMinutes(1));
                }

                return Task.CompletedTask;
            },
        };

        var error = await Assert.ThrowsAsync<SnapshotException>(() =>
            EventSnapshots.CreateAsync(store, target, new SnapshotCreateOptions { Now = Now, Clock = clock }, Ct));

        Assert.Equal(SnapshotError.NotOwner, error.Error);
        Assert.Contains("couldn't renew its lease", error.Message, StringComparison.Ordinal);
        Assert.Empty((await EventSnapshots.ListAsync(dest, Ct)).Snapshots);
    }

    [Fact]
    public async Task A_server_that_cant_renew_its_lease_stops_before_another_could_take_the_destination_over()
    {
        // The process is paused (or the destination unreachable for renewals) longer than a lease is held: it stops at
        // its next write, before it publishes.
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        for (var i = 0; i < 4; i++)
        {
            await Seal(store, Now.AddDays(-1).AddHours(i), "a", 3);
        }

        var clock = new PausableClock();
        var paused = 0;
        var target = new HookTarget(dest)
        {
            AfterPut = key =>
            {
                if (key.StartsWith(EventSnapshots.FilesPrefix, StringComparison.Ordinal) && Interlocked.Exchange(ref paused, 1) == 0)
                {
                    clock.Skip(EventSnapshots.LeaseHold + TimeSpan.FromMinutes(1));
                }

                return Task.CompletedTask;
            },
        };

        var error = await Assert.ThrowsAsync<SnapshotException>(() =>
            EventSnapshots.CreateAsync(store, target, new SnapshotCreateOptions { Now = Now, Clock = clock }, Ct));

        Assert.Equal(SnapshotError.NotOwner, error.Error);
        Assert.Contains("couldn't renew its lease", error.Message, StringComparison.Ordinal);
        Assert.Empty((await EventSnapshots.ListAsync(dest, Ct)).Snapshots);
        Assert.Empty(await dest.ListAsync(EventSnapshots.LeasesPrefix, Ct));

        // What it wrote, its journal records: the next pass of retention deletes it (after the grace period).
        await EventSnapshots.PruneAsync(store, dest, new SnapshotRetention { Retain = 7, Now = Now, Grace = TimeSpan.Zero }, Ct);
        Assert.Empty(await FileKeys(dest));
        Assert.Empty(await dest.ListAsync(EventSnapshots.RunsPrefix, Ct));
    }

    [Theory]
    [InlineData(ConditionalWrites.Honored)]
    [InlineData(ConditionalWrites.Ignored)]
    public async Task A_claim_whose_check_of_conditional_writes_was_interrupted_is_checked_again(ConditionalWrites conditions)
    {
        var bucket = new FakeSegmentArchive { Conditions = conditions };
        var dest = new ObjectStorageSnapshotTarget(bucket, "backups", "snaps");
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "a", 2);

        // The claim is written; the second conditional write, the check, fails on its way (a dropped connection).
        var writes = 0;
        var flaky = new HookTarget(dest)
        {
            BeforePut = key => key == EventSnapshots.OwnerKey && Interlocked.Increment(ref writes) == 2 ? throw new HttpRequestException("503 Slow Down") : Task.CompletedTask,
        };
        await Assert.ThrowsAsync<HttpRequestException>(() => EventSnapshots.CreateAsync(store, flaky, Now, "test", Ct));
        var owner = await EventSnapshots.ReadOwnerAsync(dest, Ct);
        Assert.Equal(store.SnapshotStoreId, owner!.StoreId);
        Assert.False(owner.Probed);

        if (conditions == ConditionalWrites.Honored)
        {
            await EventSnapshots.CreateAsync(store, dest, Now.AddMinutes(1), "test", Ct);
            Assert.True((await EventSnapshots.ReadOwnerAsync(dest, Ct))!.Probed);
            return;
        }

        // The next snapshot checks again and finds the service ignores conditions: refused, and every one after it.
        var refused = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.CreateAsync(store, dest, Now.AddMinutes(1), "test", Ct));
        Assert.Equal(SnapshotError.Unsupported, refused.Error);
        Assert.Equal(new[] { "snaps/" + EventSnapshots.OwnerKey }, bucket.Objects.Keys);
        Assert.False((await EventSnapshots.ReadOwnerAsync(dest, Ct))!.Probed);
        Assert.Equal(SnapshotError.Unsupported, (await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.CreateAsync(store, dest, Now.AddMinutes(2), "test", Ct))).Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_volume_root_or_a_consoles_folder_marker_counts_as_empty(bool objectStorage)
    {
        ISnapshotTarget dest;
        if (objectStorage)
        {
            var bucket = new FakeSegmentArchive();
            bucket.Objects["snaps/"] = [];
            dest = new ObjectStorageSnapshotTarget(bucket, "backups", "snaps");
        }
        else
        {
            foreach (var entry in new[] { "lost+found", "System Volume Information", "$RECYCLE.BIN", ".snapshot", "#recycle" })
            {
                Directory.CreateDirectory(Path.Combine(_destination, entry));
            }

            dest = new DirectorySnapshotTarget(_destination);
        }

        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "a", 2);
        var taken = await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct);
        Assert.Equal([taken.Id], (await EventSnapshots.ListAsync(dest, Ct)).Snapshots.Select(s => s.Id));

        // Anything more is still in use.
        var other = new FakeSegmentArchive();
        other.Objects["snaps/"] = [];
        other.Objects["snaps/report.pdf"] = [1];
        var refused = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.CreateAsync(store, new ObjectStorageSnapshotTarget(other, "backups", "snaps"), Now, "test", Ct));
        Assert.Equal(SnapshotError.NotOwner, refused.Error);
    }

    [Fact]
    public async Task Only_well_formed_repair_reports_naming_snapshot_files_are_acted_on()
    {
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "a", 2);
        await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct);
        var repairs = Path.Combine(_destination, "repairs");
        Directory.CreateDirectory(repairs);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        // 50,000 paths no snapshot names: nothing to check or report, and the report is used up.
        await File.WriteAllTextAsync(
            Path.Combine(repairs, "20261203-000000-000-aaaaaa.json"),
            JsonSerializer.Serialize(new SnapshotRepairReport(Now, [.. Enumerable.Range(0, 50_000).Select(i => $"segments/events/x/seg-{i:D6}.parquet")]), json),
            Ct);

        // Not reports: left alone.
        string[] others = ["20261203-000000-000-bbbbbb.json", "20261203-000000-000-cccccc.json", "not a report.json", "20261203-000000-000-dddddd.txt"];
        await File.WriteAllTextAsync(Path.Combine(repairs, others[0]), "{}", Ct);
        await File.WriteAllTextAsync(Path.Combine(repairs, others[1]), "null", Ct);
        await File.WriteAllTextAsync(Path.Combine(repairs, others[2]), JsonSerializer.Serialize(new SnapshotRepairReport(Now, ["segments/x.parquet"]), json), Ct);
        await File.WriteAllTextAsync(Path.Combine(repairs, others[3]), "{}", Ct);

        var next = await EventSnapshots.CreateAsync(store, dest, Now.AddMinutes(1), "test", Ct);

        Assert.Empty(next.UnrepairedFiles);
        Assert.Empty(next.RepairedFiles);
        Assert.Equal(others.Select(o => "repairs/" + o).Order(StringComparer.Ordinal), (await dest.ListAsync(EventSnapshots.RepairsPrefix, Ct)).Select(o => o.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_manifest_with_an_entry_missing_or_impossible_is_never_followed_or_reused()
    {
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "a", 2);
        var first = await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct);

        // A file without its SHA-256: can't be read as a manifest (and checking it doesn't fail).
        await EditManifest(json =>
        {
            var manifest = JsonNode.Parse(json)!;
            manifest["files"]![0]!.AsObject().Remove("sha256");
            return manifest.ToJsonString();
        });
        var check = await EventSnapshots.VerifyAsync(dest, new SnapshotVerifyOptions(), Ct);
        Assert.Equal([$"manifests/{first.Id}.json"], check.Unreadable);
        await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.VerifyAsync(dest, new SnapshotVerifyOptions { Id = first.Id }, Ct));

        // One that isn't a SHA-256: refused like a restore would, and its files aren't reused (they're copied again).
        await EditManifest(json =>
        {
            var manifest = JsonNode.Parse(json)!;
            manifest["files"]![0]!["sha256"] = "not-a-digest";
            return manifest.ToJsonString();
        });
        check = await EventSnapshots.VerifyAsync(dest, new SnapshotVerifyOptions(), Ct);
        Assert.Contains(check.Invalid, i => i.StartsWith(first.Id + ":", StringComparison.Ordinal) && i.Contains("SHA-256", StringComparison.Ordinal));
        var next = await EventSnapshots.CreateAsync(store, dest, Now.AddMinutes(1), "test", Ct);
        Assert.Equal(next.Files.Count, next.CopiedFiles);
        await EventSnapshots.RestoreAsync(dest, next.Id, _restorePath, null, Ct);
    }

    [Fact]
    public async Task Each_reused_file_is_still_checked_in_turn_after_the_clock_is_set_back()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        for (var i = 0; i < 5; i++)
        {
            await Seal(store, Now.AddDays(-2).AddHours(i), "alpha", 2);
        }

        var dest = new DirectorySnapshotTarget(_destination);
        var first = await EventSnapshots.CreateAsync(store, dest, new SnapshotCreateOptions { Now = Now, VerifyPercent = 10 }, Ct);
        var files = first.Files.Count;
        Assert.Equal(1, EventSnapshots.VerifyCount(files, 10));

        // A week later the clock goes back a day: each snapshot still checks the file checked longest ago.
        var checkedFiles = new HashSet<string>();
        for (var i = 0; i < files; i++)
        {
            var at = i == 0 ? Now.AddDays(7) : Now.AddDays(6).AddMinutes(i);
            var taken = await EventSnapshots.CreateAsync(store, dest, new SnapshotCreateOptions { Now = at, VerifyPercent = 10 }, Ct);
            Assert.Equal(1, taken.VerifiedFiles);
            checkedFiles.Add(Assert.Single(taken.Files, f => f.VerifiedIn == taken.Sequence).Path);
            Assert.Equal(taken.Id, (await EventSnapshots.ListAsync(dest, Ct)).Snapshots[0].Id);
        }

        Assert.Equal(first.Files.Select(f => f.Path).Order(StringComparer.Ordinal), checkedFiles.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(100, 7, 7)]
    [InlineData(10, 10, 1)]
    [InlineData(14, 10, 2)]
    [InlineData(1, 10, 1)]
    [InlineData(0, 10, 0)]
    [InlineData(3, 100, 3)]
    [InlineData(3, 250, 3)]
    [InlineData(5, 0, 0)]
    public void The_share_of_files_checked_is_rounded_up_in_whole_numbers(int files, int percent, int expected) =>
        Assert.Equal(expected, EventSnapshots.VerifyCount(files, percent));

    [Fact]
    public async Task Retention_and_a_take_over_wait_for_a_snapshot_in_progress()
    {
        // Two runs of one store (on request and scheduled): one at a time, by the store's snapshot lock.
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-2), "a", 3);
        var first = await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct);
        await Seal(store, Now.AddDays(-1), "a", 3);
        await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, Ct);

        var uploading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = new HookTarget(dest)
        {
            BeforePut = async key =>
            {
                if (key.StartsWith(EventSnapshots.FilesPrefix, StringComparison.Ordinal))
                {
                    uploading.TrySetResult();
                    await release.Task;
                }
            },
        };
        var second = EventSnapshots.CreateAsync(store, paused, Now.AddMinutes(1), "test", Ct);
        await uploading.Task.WaitAsync(Ct);

        // Retention keeping one (it would delete the first snapshot and every file only it names), a take-over, and a
        // second snapshot: none starts while the first is uploading.
        var prune = Prune(store, dest, 1, Now.AddMinutes(1), first.Id);
        var takeOver = EventSnapshots.TakeOverAsync(store, dest, Now.AddMinutes(1), "test", Ct);
        var third = EventSnapshots.CreateAsync(store, dest, Now.AddMinutes(2), "test", Ct);
        Assert.Equal(0, store.SnapshotLock.CurrentCount);
        Assert.False(prune.IsCompleted || takeOver.IsCompleted || third.IsCompleted);

        release.SetResult();
        await second;
        Assert.Equal(1, (await prune).SnapshotsDeleted);
        Assert.Null(await takeOver);
        var last = await third;

        // Retention ran after the second snapshot was complete (and deleted it, keeping the first): what's left restores.
        Assert.Equal([last.Id, first.Id], (await EventSnapshots.ListAsync(dest, Ct)).Snapshots.Select(s => s.Id));
        await EventSnapshots.RestoreAsync(dest, first.Id, Path.Combine(_scratch, "restore-first"), null, Ct);
        await EventSnapshots.RestoreAsync(dest, last.Id, _restorePath, null, Ct);
        using var restored = DuckDbEventStore.Open(_restorePath);
        Assert.Equal(await Answers(store), await Answers(restored));
    }

    [Fact]
    public async Task Checking_a_destination_while_a_snapshot_is_taken_changes_nothing_and_the_next_snapshot_repairs()
    {
        // The verify command from another host, while the server takes a snapshot.
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        var segment = await Seal(store, Now.AddDays(-2), "a", 4);
        var first = await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct);
        var copy = Path.Combine(_destination, "files", segment.Path);
        await Damage(copy);
        await Seal(store, Now.AddDays(-1), "a", 4);

        var uploading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = new HookTarget(dest)
        {
            BeforePut = async key =>
            {
                if (key.StartsWith(EventSnapshots.FilesPrefix, StringComparison.Ordinal))
                {
                    uploading.TrySetResult();
                    await release.Task;
                }
            },
        };
        var running = EventSnapshots.CreateAsync(store, paused, new SnapshotCreateOptions { Now = Now.AddMinutes(1), VerifyPercent = 0 }, Ct);
        await uploading.Task.WaitAsync(Ct);
        var keys = await AllKeys(dest);
        var check = await EventSnapshots.VerifyAsync(dest, new SnapshotVerifyOptions { Report = true, Now = Now.AddMinutes(1) }, Ct);
        Assert.Equal([EventSnapshots.FilesPrefix + segment.Path], check.Damaged);
        Assert.Equal([first.Id], check.Unrestorable);
        Assert.Equal(keys.Append(check.Report!).Order(StringComparer.Ordinal), await AllKeys(dest));
        release.SetResult();

        // That snapshot read the reports before this one was written: it reused the damaged copy. The next one acts on it.
        Assert.Empty((await running).RepairedFiles);
        var repaired = await EventSnapshots.CreateAsync(store, dest, new SnapshotCreateOptions { Now = Now.AddMinutes(2), VerifyPercent = 0 }, Ct);
        Assert.Equal([segment.Path], repaired.RepairedFiles);
        Assert.Empty(await dest.ListAsync(EventSnapshots.RepairsPrefix, Ct));
        var after = await EventSnapshots.VerifyAsync(dest, new SnapshotVerifyOptions(), Ct);
        Assert.Empty(after.Damaged);
        await EventSnapshots.RestoreAsync(dest, first.Id, _restorePath, null, Ct);
    }

    [Fact]
    public async Task Retention_interrupted_after_deleting_a_manifest_finishes_on_the_next_pass()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var dest = new DirectorySnapshotTarget(_destination);
        var a = await Seal(store, Now.AddDays(-3).AddHours(1), "alpha", 3);
        await Seal(store, Now.AddDays(-3).AddHours(2), "alpha", 3);
        await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct);
        await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, Ct);
        var newest = await EventSnapshots.CreateAsync(store, dest, Now.AddMinutes(1), "test", Ct);
        var interrupted = new HookTarget(dest)
        {
            BeforeDelete = key => key.StartsWith(EventSnapshots.FilesPrefix, StringComparison.Ordinal) ? throw new IOException("Connection reset.") : Task.CompletedTask,
        };

        await Assert.ThrowsAsync<IOException>(() => Prune(store, interrupted, 1, Now.AddMinutes(1), newest.Id));

        Assert.Equal([newest.Id], (await EventSnapshots.ListAsync(dest, Ct)).Snapshots.Select(s => s.Id));
        Assert.Contains(EventSnapshots.FilesPrefix + a.Path, await FileKeys(dest));
        var next = await Prune(store, dest, 1, Now.AddMinutes(1), newest.Id);
        Assert.True(next.FilesDeleted > 0);
        Assert.DoesNotContain(EventSnapshots.FilesPrefix + a.Path, await FileKeys(dest));
        await EventSnapshots.RestoreAsync(dest, newest.Id, _restorePath, null, Ct);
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
        await Damage(segment);

        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct));

        Assert.Equal(SnapshotError.Damaged, error.Error);
        Assert.Contains("SHA-256", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_restorePath, "segments"), "*", SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(_restorePath, DuckDbEventStore.FileName)), "The store it opened is gone too: the folder can be restored into again.");

        // A missing file too.
        File.Delete(segment);
        var missing = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct));
        Assert.Equal(SnapshotError.Damaged, missing.Error);
        Assert.Contains("missing", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reused_file_damaged_in_the_destination_is_found_and_copied_again()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var segment = await Seal(store, Now.AddDays(-2), "alpha", 4);
        await Seal(store, Now.AddDays(-1), "beta", 4);
        var dest = new DirectorySnapshotTarget(_destination);
        var first = await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct);
        var copy = Path.Combine(_destination, "files", segment.Path);
        await Damage(copy);

        // Same size: only checking its contents finds it. The longest unchecked first, so all of them here.
        var second = await EventSnapshots.CreateAsync(store, dest, new SnapshotCreateOptions { Now = Now.AddMinutes(1), VerifyPercent = 100 }, Ct);

        Assert.Equal([segment.Path], second.RepairedFiles);
        Assert.Equal(first.Files.Count - 1, second.VerifiedFiles);
        Assert.Equal(1, second.CopiedFiles);
        await EventSnapshots.RestoreAsync(dest, first.Id, _restorePath, null, Ct);

        // The verify command's check finds it too, changing nothing; with --repair it records it, and the next snapshot
        // (checking no reused file of its own accord) checks and copies it again.
        await Damage(copy);
        var keys = await AllKeys(dest);
        var found = await EventSnapshots.VerifyAsync(dest, new SnapshotVerifyOptions(), Ct);
        Assert.Equal([EventSnapshots.FilesPrefix + segment.Path], found.Damaged);
        Assert.Equal(new[] { second.Id, first.Id }.Order(StringComparer.Ordinal), found.Unrestorable);
        Assert.Null(found.Report);
        Assert.Equal(keys, await AllKeys(dest));
        var reported = await EventSnapshots.VerifyAsync(dest, new SnapshotVerifyOptions { Report = true, Now = Now.AddMinutes(2) }, Ct);
        Assert.Equal(keys.Append(reported.Report!).Order(StringComparer.Ordinal), await AllKeys(dest));
        var third = await EventSnapshots.CreateAsync(store, dest, new SnapshotCreateOptions { Now = Now.AddMinutes(2), VerifyPercent = 0 }, Ct);
        Assert.Equal([segment.Path], third.RepairedFiles);
        Assert.Equal(1, third.CopiedFiles);
        Assert.Empty(await dest.ListAsync(EventSnapshots.RepairsPrefix, Ct));
        Assert.Empty((await EventSnapshots.VerifyAsync(dest, new SnapshotVerifyOptions(), Ct)).Damaged);
    }

    [Fact]
    public async Task A_folder_file_rewritten_since_it_was_copied_is_copied_again()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var segment = await Seal(store, Now.AddDays(-2), "alpha", 4);
        var dest = new DirectorySnapshotTarget(_destination);
        await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct);

        // Same size, new contents, and a new last-written time: no longer the file the snapshot copied, checked or not.
        var copy = Path.Combine(_destination, "files", segment.Path);
        var bytes = await File.ReadAllBytesAsync(copy, Ct);
        bytes[^10] ^= 0xFF;
        await File.WriteAllBytesAsync(copy, bytes, Ct);
        File.SetLastWriteTimeUtc(copy, DateTime.UtcNow.AddMinutes(5));
        var second = await EventSnapshots.CreateAsync(store, dest, new SnapshotCreateOptions { Now = Now.AddMinutes(1), VerifyPercent = 0 }, Ct);

        Assert.Equal(1, second.CopiedFiles);
        await EventSnapshots.RestoreAsync(dest, second.Id, _restorePath, null, Ct);
    }

    [Fact]
    public async Task Entity_tags_that_arent_the_md5_still_let_snapshots_reuse_files()
    {
        // SSE-KMS or SSE-C: an object's entity tag isn't its MD5; it's compared with the tag the service gave for it.
        var bucket = new FakeSegmentArchive { KmsETags = true };
        var target = new ObjectStorageSnapshotTarget(bucket, "backups", "snaps");
        using var store = DuckDbEventStore.Open(_dataPath);
        for (var i = 0; i < 5; i++)
        {
            await Seal(store, Now.AddDays(-2).AddHours(i), "alpha", 3);
        }

        var first = await EventSnapshots.CreateAsync(store, target, Now, "test", Ct);
        await Seal(store, Now.AddDays(-1), "alpha", 3);
        var second = await EventSnapshots.CreateAsync(store, target, new SnapshotCreateOptions { Now = Now.AddMinutes(1), VerifyPercent = 0 }, Ct);

        var added = second.Files.Count - first.Files.Count;
        Assert.True(added > 0);
        Assert.Equal(added, second.CopiedFiles);
        Assert.All(first.Files, f => Assert.Equal(32, f.Version!.Length));

        // Written again (a new tag): copied again.
        var key = "snaps/" + EventSnapshots.FilesPrefix + first.Files[0].Path;
        var rewrite = Path.Combine(_scratch, "rewrite");
        await File.WriteAllBytesAsync(rewrite, bucket.Objects[key], Ct);
        await bucket.UploadAsync(key, rewrite, System.Security.Cryptography.MD5.HashData(bucket.Objects[key]), Ct);
        Assert.Equal(1, (await EventSnapshots.CreateAsync(store, target, new SnapshotCreateOptions { Now = Now.AddMinutes(2), VerifyPercent = 0 }, Ct)).CopiedFiles);
    }

    [Fact]
    public async Task Each_reused_file_is_checked_within_ten_snapshots_at_ten_percent()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        for (var i = 0; i < 14; i++)
        {
            await Seal(store, Now.AddDays(-2).AddHours(i), "alpha", 2);
        }

        var dest = new DirectorySnapshotTarget(_destination);
        var first = await EventSnapshots.CreateAsync(store, dest, new SnapshotCreateOptions { Now = Now, VerifyPercent = 10 }, Ct);

        // A tenth of the files (rounded up) a snapshot, the longest unchecked first: with 14 segments (and any sidecars),
        // every one within ten snapshots, not one file a run.
        var files = first.Files.Count;
        var each = (files + 9) / 10;
        var needed = (files + each - 1) / each;
        Assert.InRange(needed, 1, 10);
        var checkedOnce = new HashSet<string>();
        for (var run = 1; run <= needed; run++)
        {
            var taken = await EventSnapshots.CreateAsync(store, dest, new SnapshotCreateOptions { Now = Now.AddMinutes(run), VerifyPercent = 10 }, Ct);
            Assert.Equal(each, taken.VerifiedFiles);
            checkedOnce.UnionWith(taken.Files.Where(f => f.VerifiedAt == Now.AddMinutes(run)).Select(f => f.Path));
        }

        Assert.Equal(first.Files.Select(f => f.Path).Order(StringComparer.Ordinal), checkedOnce.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Checking_follows_no_manifest_a_restore_would_refuse_and_reports_snapshots_that_disagree()
    {
        var dest = new DirectorySnapshotTarget(_destination);
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "a", 3);
        var victim = await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct);
        var other = await EventSnapshots.CreateAsync(store, dest, Now.AddMinutes(1), "test", Ct);
        var third = await EventSnapshots.CreateAsync(store, dest, Now.AddMinutes(2), "test", Ct);

        // A crafted manifest naming another manifest through "..": not followed, nothing deleted.
        var otherPath = Path.Combine(_destination, "manifests", other.Id + ".json");
        var node = JsonNode.Parse(await File.ReadAllTextAsync(otherPath, Ct))!;
        node["files"]!.AsArray().Add(new JsonObject { ["path"] = $"../manifests/{victim.Id}.json", ["size"] = 1, ["sha256"] = new string('0', 64) });
        await File.WriteAllTextAsync(otherPath, node.ToJsonString(), Ct);

        // And one disagreeing about a file's checksum with the others.
        var thirdPath = Path.Combine(_destination, "manifests", third.Id + ".json");
        var edited = JsonNode.Parse(await File.ReadAllTextAsync(thirdPath, Ct))!;
        var disputed = (string)edited["files"]![0]!["path"]!;
        edited["files"]![0]!["sha256"] = new string('1', 64);
        await File.WriteAllTextAsync(thirdPath, edited.ToJsonString(), Ct);
        var keys = await AllKeys(dest);

        var result = await EventSnapshots.VerifyAsync(dest, new SnapshotVerifyOptions { Report = true }, Ct);

        Assert.Contains(result.Invalid, i => i.StartsWith(other.Id + ":", StringComparison.Ordinal));
        Assert.Equal([EventSnapshots.FilesPrefix + disputed], result.Conflicts);
        Assert.Equal([EventSnapshots.FilesPrefix + disputed], result.Damaged);
        Assert.Equal([third.Id], result.Unrestorable);
        Assert.Equal(keys.Append(result.Report!).Order(StringComparer.Ordinal), await AllKeys(dest));
        Assert.True(File.Exists(Path.Combine(_destination, "manifests", victim.Id + ".json")));
        await EventSnapshots.RestoreAsync(dest, victim.Id, _restorePath, null, Ct);
    }

    [Fact]
    public async Task An_object_whose_entity_tag_doesnt_match_is_copied_again()
    {
        var bucket = new FakeSegmentArchive();
        var target = new ObjectStorageSnapshotTarget(bucket, "backups", "snaps");
        using var store = DuckDbEventStore.Open(_dataPath);
        var segment = await Seal(store, Now.AddDays(-2), "alpha", 4);
        await EventSnapshots.CreateAsync(store, target, Now, "test", Ct);
        var key = "snaps/" + EventSnapshots.FilesPrefix + segment.Path;
        bucket.Objects[key] = [.. bucket.Objects[key].Select((b, i) => i == 20 ? (byte)(b ^ 0xFF) : b)];

        var second = await EventSnapshots.CreateAsync(store, target, new SnapshotCreateOptions { Now = Now.AddMinutes(1), VerifyPercent = 0 }, Ct);

        Assert.Equal(1, second.CopiedFiles);
        await EventSnapshots.RestoreAsync(target, second.Id, _restorePath, null, Ct);
    }

    [Fact]
    public async Task A_snapshot_or_restore_that_wouldnt_fit_is_refused()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "alpha", 4);
        var full = new DirectorySnapshotTarget(_destination) { FreeSpace = _ => 1024 };

        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.CreateAsync(store, full, Now, "test", Ct));

        Assert.Equal(SnapshotError.NoSpace, error.Error);
        Assert.Equal([EventSnapshots.OwnerKey], await AllKeys(full)); // claimed, nothing more

        var dest = new DirectorySnapshotTarget(_destination);
        await EventSnapshots.CreateAsync(store, dest, Now, "test", Ct);
        var refused = await Assert.ThrowsAsync<SnapshotException>(() =>
            EventSnapshots.RestoreAsync(dest, _restorePath, new SnapshotRestoreOptions { FreeSpace = _ => 1024 }, Ct));
        Assert.Equal(SnapshotError.NoSpace, refused.Error);
    }

    [Fact]
    public async Task A_restore_needs_a_data_folder_without_a_store()
    {
        // Open (the server running) or not, a data folder with a store is refused before anything there is opened.
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await Seal(store, Now.AddDays(-1), "alpha", 2);
            await EventSnapshots.CreateAsync(store, new DirectorySnapshotTarget(_destination), Now, "test", Ct);
            var open = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _dataPath, null, Ct));
            Assert.Equal(SnapshotError.NotEmpty, open.Error);
        }

        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _dataPath, null, Ct));
        Assert.Equal(SnapshotError.NotEmpty, error.Error);
        Assert.Contains("already holds an event store", error.Message, StringComparison.Ordinal);

        // An empty store too (its database may be a hard link to another file, which opening it would write), and files in
        // the segments folder (which opening it would delete).
        var empty = Path.Combine(_scratch, "empty");
        DuckDbEventStore.Open(empty).Dispose();
        Assert.Equal(SnapshotError.NotEmpty, (await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, empty, null, Ct))).Error);
        var stray = Path.Combine(_scratch, "stray");
        Directory.CreateDirectory(Path.Combine(stray, "segments", "events"));
        await File.WriteAllTextAsync(Path.Combine(stray, "segments", "events", "keep.parquet"), "someone's", Ct);
        var refused = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, stray, null, Ct));
        Assert.Equal(SnapshotError.NotEmpty, refused.Error);
        Assert.Contains("in its segments folder", refused.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(stray, "segments", "events", "keep.parquet")));
        Assert.False(File.Exists(Path.Combine(stray, DuckDbEventStore.FileName)));

        // Any signal's segments are swept on open, not only events'.
        foreach (var signal in new[] { "spans", "metrics", "profiles" })
        {
            var other = Path.Combine(_scratch, "stray-" + signal);
            var kept = Path.Combine(other, "segments", signal, "2026", "12", "01", "seg-x.parquet");
            Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
            await File.WriteAllTextAsync(kept, "someone's", Ct);
            Assert.Equal(SnapshotError.NotEmpty, (await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, other, null, Ct))).Error);
            Assert.True(File.Exists(kept));
            Assert.Equal([Path.Combine(other, "segments")], Directory.EnumerateFileSystemEntries(other));
        }

        // Empty folders there are fine.
        var folders = Path.Combine(_scratch, "folders");
        Directory.CreateDirectory(Path.Combine(folders, "segments", "metrics", "2026"));
        await EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, folders, null, Ct);

        var unknown = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), "20200101-000000-000-ffffff", _restorePath, null, Ct));
        Assert.Equal(SnapshotError.NotFound, unknown.Error);
        var none = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_restorePath + "-none"), null, _restorePath, null, Ct));
        Assert.Equal(SnapshotError.NotFound, none.Error);
    }

    [Fact]
    public async Task A_restore_holds_the_data_folder_from_its_checks_to_its_cleanup()
    {
        await TakeOne();
        var source = new DirectorySnapshotTarget(_destination);

        // Held by another restore (or a server starting): refused, and nothing is made there.
        using (DuckDbEventStore.LockFolder(_restorePath))
        {
            await Assert.ThrowsAsync<DataFolderInUseException>(() => EventSnapshots.RestoreAsync(source, null, _restorePath, null, Ct));
            Assert.Equal([Path.Combine(_restorePath, DuckDbEventStore.LockFileName)], Directory.EnumerateFileSystemEntries(_restorePath));
        }

        // One started while another copies: refused, and the other's store is left whole.
        var copying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new HookTarget(source)
        {
            BeforeGet = async key =>
            {
                if (key.StartsWith(EventSnapshots.FilesPrefix, StringComparison.Ordinal))
                {
                    copying.TrySetResult();
                    await go.Task;
                }
            },
        };
        var first = Task.Run(() => EventSnapshots.RestoreAsync(slow, null, _restorePath, null, Ct), Ct);
        await copying.Task.WaitAsync(Ct);
        await Assert.ThrowsAnyAsync<IOException>(async () =>
        {
            try
            {
                await EventSnapshots.RestoreAsync(source, null, _restorePath, null, Ct);
            }
            catch (SnapshotException ex)
            {
                Assert.Equal(SnapshotError.NotEmpty, ex.Error);
                throw new IOException(ex.Message, ex);
            }
        });
        Assert.True(File.Exists(Path.Combine(_restorePath, DuckDbEventStore.FileName)));
        go.SetResult();
        await first;

        using var restored = DuckDbEventStore.Open(_restorePath);
        Assert.Equal(2, (await SearchAll(restored)).Count);
    }

    [Fact]
    public async Task A_failed_restore_can_be_retried_and_never_deletes_a_folder_it_didnt_make()
    {
        await TakeOne();
        var source = new DirectorySnapshotTarget(_destination);

        // The operator's own folder, by the name a restore's work folder starts with.
        var mine = Path.Combine(_restorePath, EventSnapshots.RestoreFolder, "notes.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(mine)!);
        await File.WriteAllTextAsync(mine, "mine", Ct);
        var failing = new HookTarget(source)
        {
            BeforeGet = key => key.StartsWith(EventSnapshots.FilesPrefix, StringComparison.Ordinal) ? throw new IOException("The network went.") : Task.CompletedTask,
        };

        await Assert.ThrowsAnyAsync<IOException>(() => EventSnapshots.RestoreAsync(failing, null, _restorePath, null, Ct));
        Assert.False(File.Exists(Path.Combine(_restorePath, DuckDbEventStore.FileName)));
        Assert.False(File.Exists(Path.Combine(_restorePath, DuckDbEventStore.FileName + ".wal")));

        await EventSnapshots.RestoreAsync(source, null, _restorePath, null, Ct);
        Assert.Equal("mine", await File.ReadAllTextAsync(mine, Ct));
        Assert.Equal([Path.Combine(_restorePath, EventSnapshots.RestoreFolder)], Directory.EnumerateDirectories(_restorePath, EventSnapshots.RestoreFolder + "*"));
    }

    [Fact]
    public async Task The_newest_snapshot_isnt_guessed_while_a_manifest_cant_be_read()
    {
        string id;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await Seal(store, Now.AddDays(-1), "alpha", 2);
            id = (await EventSnapshots.CreateAsync(store, new DirectorySnapshotTarget(_destination), Now, "test", Ct)).Id;
        }

        await File.WriteAllTextAsync(Path.Combine(_destination, "manifests", "20991231-000000-000-ffffff.json"), "{ not json", Ct);

        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct));
        Assert.Equal(SnapshotError.Damaged, error.Error);
        Assert.Contains("can't be read", error.Message, StringComparison.Ordinal);

        await EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), id, _restorePath, null, Ct);
    }

    [Fact]
    public async Task A_manifest_naming_files_outside_the_segments_is_refused()
    {
        await TakeOne();
        await EditManifest(json => json.Replace("\"path\": \"segments/", "\"path\": \"../../segments/", StringComparison.Ordinal));

        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct));
        Assert.Equal(SnapshotError.Damaged, error.Error);
    }

    [Theory]
    [InlineData("segments/events/./x.parquet")]
    [InlineData("segments/events//x.parquet")]
    [InlineData("segments/events/x.parquet.")]
    [InlineData("segments/events. /x.parquet")]
    [InlineData("segments/events /x.parquet")]
    [InlineData("segments/ events/x.parquet")]
    [InlineData("segments/CON/x.parquet")]
    [InlineData("segments/events/nul.parquet")]
    [InlineData("segments/events/x\u0001.parquet")]
    [InlineData("segments/events\\x.parquet")]
    [InlineData("segments/events/x:y.parquet")]
    [InlineData("segments/events/x.parquet.tmp")]
    [InlineData("segments")]
    [InlineData("other/x.parquet")]
    public async Task A_manifest_naming_a_path_two_ways_or_not_plainly_is_refused(string path)
    {
        Assert.False(EventSnapshots.IsSegmentPath(path));
        await TakeOne();
        await EditManifest(json =>
        {
            var manifest = JsonNode.Parse(json)!;
            manifest["files"]![0]!["path"] = path;
            return manifest.ToJsonString();
        });

        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct));
        Assert.Equal(SnapshotError.Damaged, error.Error);
        Assert.Contains("isn't a plain path", error.Message, StringComparison.Ordinal);
        Assert.True(EventSnapshots.IsSegmentPath("segments/events/2026/12/03/seg-0193.parquet"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData(null)]
    public async Task A_manifest_of_no_known_format_is_refused(string? format)
    {
        await TakeOne();
        await EditManifest(json =>
        {
            var manifest = JsonNode.Parse(json)!.AsObject();
            manifest.Remove("format");
            if (format is not null)
            {
                manifest["format"] = int.Parse(format, CultureInfo.InvariantCulture);
            }

            // Without the tables it would otherwise need: no format skips no check.
            var tables = manifest["tables"]!.AsArray();
            tables.Remove(tables.Single(t => (string)t!["name"]! == "spans"));
            return manifest.ToJsonString();
        });

        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct));
        Assert.Equal(SnapshotError.Damaged, error.Error);
        Assert.Contains("manifest format", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("segments", "spans/2026/12/01/seg-other.parquet")]
    [InlineData("segments/events", "2026/12/01/seg-other.parquet")]
    [InlineData("segments/spans", "2026/12/01/seg-other.parquet")]
    [InlineData("segments/profiles/2026", "12/01/seg-other.parquet")]
    public async Task A_restore_never_opens_or_writes_into_a_data_folder_holding_a_link_where_segments_go(string at, string file)
    {
        await TakeOne();

        // Segments of another store (or anything else) behind a link where any signal's restored segments would go (the
        // segments folder, or a folder in it): opening the store deletes the segment files it doesn't know of, so the
        // restore refuses before it opens it.
        var elsewhere = Path.Combine(_scratch, "elsewhere");
        var precious = Path.Combine([elsewhere, .. file.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(precious)!);
        await File.WriteAllTextAsync(precious, "another store's", Ct);
        var link = Path.Combine([_restorePath, .. at.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Link(link, elsewhere);

        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct));

        Assert.Equal(SnapshotError.UnsafePath, error.Error);
        Assert.Contains("link", error.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(precious));
        Assert.Equal([precious], Directory.EnumerateFiles(elsewhere, "*", SearchOption.AllDirectories));
        Assert.Equal([Path.Combine(_restorePath, "segments")], Directory.EnumerateFileSystemEntries(_restorePath));
    }

    [Fact]
    public async Task A_restore_looks_only_where_it_writes_so_a_volume_root_or_a_linked_data_folder_is_fine()
    {
        await TakeOne();

        // The data folder at a volume's root, with what the system keeps there (unreadable to the server, as lost+found is
        // on Linux), and a link of the operator's beside it: none is where a restore or the store writes.
        var root = Path.Combine(_scratch, "volume");
        var lostFound = Path.Combine(root, "lost+found");
        Directory.CreateDirectory(lostFound);
        var backups = Path.Combine(_scratch, "backups");
        Directory.CreateDirectory(backups);
        Link(Path.Combine(root, "backups"), backups);
        Deny(lostFound);
        try
        {
            await EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, root, null, Ct);
        }
        finally
        {
            Allow(lostFound);
        }

        using (var restored = DuckDbEventStore.Open(root))
        {
            Assert.NotEmpty(await SearchAll(restored));
        }

        // The data folder itself a link: the operator's choice.
        var real = Path.Combine(_scratch, "real");
        Directory.CreateDirectory(real);
        var linked = Path.Combine(_scratch, "linked");
        Link(linked, real);
        await EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, linked, null, Ct);
        Assert.True(File.Exists(Path.Combine(real, DuckDbEventStore.FileName)));
    }

    /// <summary>Makes <paramref name="folder"/> unreadable to this process (undone by <see cref="Allow"/>).</summary>
    private static void Deny(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            Icacls(folder, "/deny", $"{Environment.UserName}:(RD)");
        }
        else
        {
            File.SetUnixFileMode(folder, UnixFileMode.None);
        }

        Assert.ThrowsAny<UnauthorizedAccessException>(() => Directory.EnumerateFileSystemEntries(folder).ToList());
    }

    private static void Allow(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            Icacls(folder, "/remove:d", Environment.UserName);
        }
        else
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void Icacls(params string[] args)
    {
        using var icacls = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("icacls", args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        icacls.WaitForExit();
        Assert.True(icacls.ExitCode == 0, $"icacls failed: {icacls.StandardError.ReadToEnd()}");
    }

    [Fact]
    public async Task A_store_whose_segments_are_on_another_disk_through_a_link_deletes_the_files_it_retires()
    {
        // The data folder's segments folder linked to another volume: a store works there as anywhere.
        var disk = Path.Combine(_scratch, "disk2");
        Directory.CreateDirectory(disk);
        var data = Path.Combine(_scratch, "data");
        Directory.CreateDirectory(data);
        Link(Path.Combine(data, "segments"), disk);
        using var store = DuckDbEventStore.Open(data);
        var a = await Seal(store, Now.AddDays(-1).AddHours(1), "alpha", 3);
        var b = await Seal(store, Now.AddDays(-1).AddHours(2), "alpha", 3);
        Assert.True(File.Exists(Path.Combine(disk, Path.GetRelativePath("segments", a.Path))));

        Assert.Equal(2, (await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, Ct)).SegmentsMerged);

        Assert.False(File.Exists(Path.Combine(disk, Path.GetRelativePath("segments", a.Path))));
        Assert.False(File.Exists(Path.Combine(disk, Path.GetRelativePath("segments", b.Path))));
        Assert.Equal(6, (await SearchAll(store)).Count);

        // Only files inside the data folder, by path.
        var outside = Path.Combine(_scratch, "outside.parquet");
        await File.WriteAllTextAsync(outside, "not the store's", Ct);
        var reaper = new SegmentFileReaper(data);
        reaper.Retire(["../outside.parquet"]);
        Assert.True(File.Exists(outside));
        Assert.Equal(0, reaper.PendingCount);
    }

    [Fact]
    public void Paths_inside_a_folder_are_told_apart_at_a_file_system_root_too()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        var data = Path.Combine(root, "data");
        Assert.True(DuckDbEventStore.IsInside(root, Path.Combine(root, "segments", "x.parquet")));
        Assert.True(DuckDbEventStore.IsInside(root, root));
        Assert.True(DuckDbEventStore.IsInside(data, Path.Combine(data, "segments")));
        Assert.True(DuckDbEventStore.IsInside(data + Path.DirectorySeparatorChar, data));
        Assert.False(DuckDbEventStore.IsInside(data, data + "base"));
        Assert.False(DuckDbEventStore.IsInside(Path.Combine(data, "segments"), data));
    }

    [Fact]
    public void Folders_are_flushed_where_the_platform_can_and_a_failure_isnt_ignored()
    {
        var nested = Path.Combine(_scratch, "a", "b", "c");
        DurableFolder.CreateDirectory(nested);
        Assert.True(Directory.Exists(nested));
        DurableFolder.Flush(nested);
        if (OperatingSystem.IsWindows())
        {
            DurableFolder.Flush(Path.Combine(_scratch, "missing"));
        }
        else
        {
            Assert.Throws<IOException>(() => DurableFolder.Flush(Path.Combine(_scratch, "missing")));
        }
    }

    [Theory]
    [InlineData("spans")]
    [InlineData("rollup_rows")]
    [InlineData("rollup_state")]
    [InlineData("rollup_segments")]
    public async Task A_manifest_lacking_a_table_is_refused(string table)
    {
        await TakeOne();
        await EditManifest(json =>
        {
            var manifest = JsonNode.Parse(json)!;
            var tables = manifest["tables"]!.AsArray();
            tables.Remove(tables.Single(t => (string)t!["name"]! == table));
            return manifest.ToJsonString();
        });

        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct));
        Assert.Equal(SnapshotError.Damaged, error.Error);
        Assert.Contains($"lacks the table {table}", error.Message, StringComparison.Ordinal);
    }

    // A snapshot holds each rollup's buckets and progress (watermark, floor, layout) as of its events, and a restore marks
    // them restored then. One an older version took (format 1, without them) restores with none, the rollups then built
    // again from the events, and expires as this version's snapshots do.
    [Fact]
    public async Task Rollups_are_restored_with_the_events_and_snapshots_taken_before_them_still_restore()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "alpha", 4);
        var shape = TellTail.Query.Rollups.RollupShape.Parse("select count(*)", TimeSpan.FromHours(1));
        var key = Guid.NewGuid();
        var (start, end) = (Now.AddDays(-2), Now);
        await store.StartRollupAsync(key, shape.Signature, start, floor: start, Ct);
        await store.WriteRollupAsync(new TellTail.Core.Rollups.RollupWrite(key, shape, start, end, Advance: true), Ct);
        var built = (await store.ListRollupsAsync(Ct))[key];
        Assert.Null(built.Restored);

        var target = new DirectorySnapshotTarget(_destination);
        var older = await EventSnapshots.CreateAsync(store, target, Now, "test", Ct);
        var newer = await EventSnapshots.CreateAsync(store, target, Now.AddMinutes(1), "test", Ct);
        Assert.Equal((EventSnapshots.Format, 1L, 0L), (newer.Format, newer.Rollups, newer.HotRows));

        var restoredAt = Now.AddHours(1);
        await EventSnapshots.RestoreAsync(target, _restorePath, new SnapshotRestoreOptions { Id = newer.Id, Now = restoredAt }, Ct);
        using (var restored = DuckDbEventStore.Open(_restorePath))
        {
            Assert.Equal(built with { Restored = restoredAt }, Assert.Single(await restored.ListRollupsAsync(Ct)).Value);

            // From the rows alone (no events read): what the store built.
            var query = TqlParser.ParseAggregate("select count(*)");
            var aggregation = new TellTail.Core.Rollups.RollupAggregation
            {
                Key = key,
                Match = TellTail.Query.Rollups.RollupMatcher.Match(query, shape)!,
                Events = new EventAggregation { Query = query, From = start, To = end },
                RowsFrom = start,
                RowsTo = end,
            };
            Assert.Equal(4L, Convert.ToInt64((await restored.AggregateRollupAsync(aggregation, Ct)).Rows.Single()[0], CultureInfo.InvariantCulture));

            await restored.AdoptRollupAsync(key, Ct);
            Assert.Equal(built, (await restored.ListRollupsAsync(Ct))[key]);
        }

        // Taken before snapshots held rollups.
        var path = Path.Combine(_destination, "manifests", older.Id + ".json");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(path, Ct))!;
        manifest["format"] = 1;
        var tables = manifest["tables"]!.AsArray();
        foreach (var table in tables.Where(t => ((string)t!["name"]!).StartsWith("rollup_", StringComparison.Ordinal)).ToList())
        {
            tables.Remove(table);
        }

        await File.WriteAllTextAsync(path, manifest.ToJsonString(), Ct);
        var old = Path.Combine(_scratch, "old");
        await EventSnapshots.RestoreAsync(target, old, new SnapshotRestoreOptions { Id = older.Id }, Ct);
        using (var restored = DuckDbEventStore.Open(old))
        {
            Assert.Empty(await restored.ListRollupsAsync(Ct));
            Assert.Equal(4, (await SearchAll(restored)).Count);
        }

        var pruned = await Prune(store, target, 1, Now.AddMinutes(2), newer.Id);
        Assert.Equal((1, 0), (pruned.SnapshotsDeleted, pruned.Unreadable));
        Assert.Equal([newer.Id], (await EventSnapshots.ListAsync(target, Ct)).Snapshots.Select(s => s.Id));
    }

    // From format 4 on a snapshot holds the rollups' sealed buckets: their catalog (rollup_segments) and files, copied as
    // segment files are, and read as before once restored. One of format 3 (every bucket hot then) restores as it did.
    [Fact]
    public async Task Sealed_rollup_buckets_are_restored_with_their_files_and_format_3_snapshots_still_restore()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var day = new DateTimeOffset(Now.UtcDateTime.Date.AddDays(-12), TimeSpan.Zero);
        await Seal(store, day.AddHours(3), "alpha", 3);
        await Seal(store, day.AddDays(1).AddHours(5), "alpha", 2);
        var shape = TellTail.Query.Rollups.RollupShape.Parse("select count(*)", TimeSpan.FromHours(1));
        var key = Guid.NewGuid();
        await store.StartRollupAsync(key, shape.Signature, day, cancellationToken: Ct);
        await store.WriteRollupAsync(new TellTail.Core.Rollups.RollupWrite(key, shape, day, day.AddDays(2), Advance: true), Ct);
        var target = new DirectorySnapshotTarget(_destination);
        var older = await EventSnapshots.CreateAsync(store, target, Now, "test", Ct);

        Assert.Equal(2, (await store.SealRollupsAsync(Now, Ct)).Sealed);
        var files = await store.ListRollupSegmentsAsync(key, Ct);
        var newer = await EventSnapshots.CreateAsync(store, target, Now.AddMinutes(1), "test", Ct);
        Assert.Equal(EventSnapshots.Format, newer.Format);
        Assert.Equal(files.Count, newer.Tables.Single(t => t.Name == "rollup_segments").Rows);
        Assert.Equal(files.Select(f => f.Path).Order(), newer.Files.Select(f => f.Path).Where(p => p.StartsWith("segments/rollups/", StringComparison.Ordinal)).Order());
        Assert.Equal(2L, newer.Segments);

        var query = TqlParser.ParseAggregate("select count(*)");
        var aggregation = new TellTail.Core.Rollups.RollupAggregation
        {
            Key = key,
            Match = TellTail.Query.Rollups.RollupMatcher.Match(query, shape)!,
            Events = new EventAggregation { Query = query, From = day, To = day.AddDays(2) },
            RowsFrom = day,
            RowsTo = day.AddDays(2),
        };
        await EventSnapshots.RestoreAsync(target, _restorePath, new SnapshotRestoreOptions { Id = newer.Id }, Ct);
        using (var restored = DuckDbEventStore.Open(_restorePath))
        {
            Assert.Equal(files, await restored.ListRollupSegmentsAsync(key, Ct));
            Assert.All(files, f => Assert.True(File.Exists(Path.Combine(_restorePath, f.Path)), f.Path));
            Assert.Equal(5L, Convert.ToInt64((await restored.AggregateRollupAsync(aggregation, Ct)).Rows.Single()[0], CultureInfo.InvariantCulture));
        }

        // Taken before rollups had sealed buckets: every one hot.
        var path = Path.Combine(_destination, "manifests", older.Id + ".json");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(path, Ct))!;
        manifest["format"] = 3;
        var tables = manifest["tables"]!.AsArray();
        tables.Remove(tables.Single(t => (string)t!["name"]! == "rollup_segments"));
        await File.WriteAllTextAsync(path, manifest.ToJsonString(), Ct);
        var old = Path.Combine(_scratch, "old");
        await EventSnapshots.RestoreAsync(target, old, new SnapshotRestoreOptions { Id = older.Id }, Ct);
        using (var restored = DuckDbEventStore.Open(old))
        {
            Assert.Empty(await restored.ListRollupSegmentsAsync(null, Ct));
            Assert.Equal(5L, Convert.ToInt64((await restored.AggregateRollupAsync(aggregation, Ct)).Rows.Single()[0], CultureInfo.InvariantCulture));
            Assert.Equal(2, (await restored.SealRollupsAsync(Now, Ct)).Sealed);
            Assert.Equal(5L, Convert.ToInt64((await restored.AggregateRollupAsync(aggregation, Ct)).Rows.Single()[0], CultureInfo.InvariantCulture));
        }
    }

    // From format 3 on a snapshot holds how far its server's retention may have deleted the events (read once the tables
    // are exported), which a restore keeps for the restored server's record. One of format 2 restores without it; one of
    // format 3 lacking it is refused.
    [Fact]
    public async Task How_far_retention_may_have_deleted_events_is_restored_and_older_snapshots_restore_without_it()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "alpha", 2);
        var target = new DirectorySnapshotTarget(_destination);
        IReadOnlyList<TellTail.Core.Rollups.RetentionReach> reach = [new("@Level = 'Debug'", Now.AddDays(-1), Now), new(null, Now.AddDays(-3), Now.AddDays(-2))];
        var exported = false;
        var taken = await EventSnapshots.CreateAsync(
            store,
            target,
            new SnapshotCreateOptions
            {
                Now = Now,
                Retention = _ =>
                {
                    exported = Directory.EnumerateFiles(_dataPath, "*.parquet", SearchOption.AllDirectories).Any(f => f.Contains(EventSnapshots.WorkFolder, StringComparison.Ordinal));
                    return Task.FromResult(reach);
                },
            },
            Ct);
        Assert.True(exported);
        Assert.Equal(reach, taken.Retention);
        var older = await EventSnapshots.CreateAsync(store, target, new SnapshotCreateOptions { Now = Now.AddMinutes(1) }, Ct);
        Assert.Equal((EventSnapshots.Format, 0), (older.Format, older.Retention!.Count));

        await EventSnapshots.RestoreAsync(target, _restorePath, new SnapshotRestoreOptions { Id = taken.Id }, Ct);
        using (var restored = DuckDbEventStore.Open(_restorePath))
        {
            Assert.Equal(reach, await restored.ListRestoredRetentionAsync(Ct));
            await restored.ClearRestoredRetentionAsync(Ct);
            Assert.Empty(await restored.ListRestoredRetentionAsync(Ct));
            Assert.Equal(2, (await SearchAll(restored)).Count);
        }

        // Taken before snapshots held it.
        var path = Path.Combine(_destination, "manifests", older.Id + ".json");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(path, Ct))!.AsObject();

        // One reaching past when it was taken would hold late events back for good (or overflow): damaged.
        manifest["retention"] = new JsonArray(new JsonObject { ["filter"] = null, ["before"] = "9999-12-31T00:00:00Z", ["settled"] = "9999-12-31T00:00:00Z" });
        await File.WriteAllTextAsync(path, manifest.ToJsonString(), Ct);
        var future = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(target, Path.Combine(_scratch, "future"), new SnapshotRestoreOptions { Id = older.Id }, Ct));
        Assert.Equal(SnapshotError.Damaged, future.Error);
        Assert.Contains("impossible retention reach", future.Message, StringComparison.Ordinal);

        manifest.Remove("retention");
        await File.WriteAllTextAsync(path, manifest.ToJsonString(), Ct);
        var lacking = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(target, Path.Combine(_scratch, "lacking"), new SnapshotRestoreOptions { Id = older.Id }, Ct));
        Assert.Equal(SnapshotError.Damaged, lacking.Error);
        Assert.Contains("lacks how far retention may have deleted its events", lacking.Message, StringComparison.Ordinal);

        manifest["format"] = 2;
        var segmentsTable = manifest["tables"]!.AsArray();
        segmentsTable.Remove(segmentsTable.Single(t => (string)t!["name"]! == "rollup_segments"));
        await File.WriteAllTextAsync(path, manifest.ToJsonString(), Ct);
        var old = Path.Combine(_scratch, "old");
        await EventSnapshots.RestoreAsync(target, old, new SnapshotRestoreOptions { Id = older.Id }, Ct);
        using (var restored = DuckDbEventStore.Open(old))
        {
            Assert.Empty(await restored.ListRestoredRetentionAsync(Ct));
            Assert.Equal(2, (await SearchAll(restored)).Count);
        }
    }

    [Fact]
    public async Task A_catalog_naming_a_file_outside_the_data_folder_is_never_committed()
    {
        // A crafted catalog (consistent checksums) whose segment is a file outside the data folder: restoring it would
        // let the store's retention delete that file.
        var canary = Path.Combine(_scratch, "canary.parquet");
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            var segment = await Seal(store, Now.AddDays(-200), "x", 1);
            File.Copy(Path.Combine(_dataPath, segment.Path), canary);
            await EventSnapshots.CreateAsync(store, new DirectorySnapshotTarget(_destination), Now, "test", Ct);
        }

        await EditManifest(json =>
        {
            var manifest = JsonNode.Parse(json)!;
            var table = manifest["tables"]!.AsArray().Single(t => (string)t!["name"]! == "segments")!;
            var file = Path.Combine(_destination, (string)table["key"]!);
            var edited = file + ".edited.parquet";
            using (var db = new DuckDBConnection("DataSource=:memory:"))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText =
                    $"COPY (SELECT * REPLACE ('{canary.Replace("\\", "/", StringComparison.Ordinal)}' AS path, NULL::VARCHAR AS bloom) FROM read_parquet('{file.Replace("\\", "/", StringComparison.Ordinal)}')) TO '{edited.Replace("\\", "/", StringComparison.Ordinal)}' (FORMAT parquet)";
                command.ExecuteNonQuery();
            }

            File.Move(edited, file, overwrite: true);
            var bytes = File.ReadAllBytes(file);
            table["size"] = bytes.Length;
            table["sha256"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            return manifest.ToJsonString();
        });

        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct));

        Assert.Equal(SnapshotError.Damaged, error.Error);
        Assert.Contains("manifest doesn't have", error.Message, StringComparison.Ordinal);
        using (var restored = DuckDbEventStore.Open(_restorePath))
        {
            Assert.Empty(await restored.ListSegmentsAsync(Ct));
            await restored.ApplyRetentionAsync(new RetentionPolicy(TimeSpan.FromDays(30), null), Now, Ct);
        }

        Assert.True(File.Exists(canary));
    }

    // A crafted rollup_segments catalog (consistent checksums) naming a file outside segments/rollups/, or one the manifest
    // lacks: refused, nothing committed, the file named untouched.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_rollup_catalog_naming_a_file_the_snapshot_lacks_is_refused(bool outside)
    {
        var canary = Path.Combine(_scratch, "canary.parquet");
        Guid key;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            var day = new DateTimeOffset(Now.UtcDateTime.Date.AddDays(-12), TimeSpan.Zero);
            await Seal(store, day.AddHours(3), "alpha", 3);
            var shape = TellTail.Query.Rollups.RollupShape.Parse("select count(*)", TimeSpan.FromHours(1));
            key = Guid.NewGuid();
            await store.StartRollupAsync(key, shape.Signature, day, cancellationToken: Ct);
            await store.WriteRollupAsync(new TellTail.Core.Rollups.RollupWrite(key, shape, day, day.AddDays(1), Advance: true), Ct);
            Assert.Equal(1, (await store.SealRollupsAsync(Now, Ct)).Sealed);
            File.Copy(Path.Combine(_dataPath, (await store.ListRollupSegmentsAsync(key, Ct)).Single().Path), canary);
            await EventSnapshots.CreateAsync(store, new DirectorySnapshotTarget(_destination), Now, "test", Ct);
        }

        var named = outside ? canary.Replace("\\", "/", StringComparison.Ordinal) : $"segments/rollups/{key:D}/seg-not-in-the-snapshot.parquet";
        await EditManifest(json =>
        {
            var manifest = JsonNode.Parse(json)!;
            var table = manifest["tables"]!.AsArray().Single(t => (string)t!["name"]! == "rollup_segments")!;
            var file = Path.Combine(_destination, (string)table["key"]!);
            var edited = file + ".edited.parquet";
            using (var db = new DuckDBConnection("DataSource=:memory:"))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText =
                    $"COPY (SELECT * REPLACE ('{named}' AS path) FROM read_parquet('{file.Replace("\\", "/", StringComparison.Ordinal)}')) TO '{edited.Replace("\\", "/", StringComparison.Ordinal)}' (FORMAT parquet)";
                command.ExecuteNonQuery();
            }

            File.Move(edited, file, overwrite: true);
            var bytes = File.ReadAllBytes(file);
            table["size"] = bytes.Length;
            table["sha256"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            return manifest.ToJsonString();
        });

        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, null, Ct));

        Assert.Equal(SnapshotError.Damaged, error.Error);
        Assert.Contains("rollup segment file its manifest doesn't have", error.Message, StringComparison.Ordinal);
        using (var restored = DuckDbEventStore.Open(_restorePath))
        {
            Assert.Empty(await restored.ListRollupSegmentsAsync(null, Ct));
            await restored.ExpireRollupAsync(key, Now, Ct);
        }

        Assert.True(File.Exists(canary));
    }

    [Fact]
    public async Task Once_the_catalog_is_committed_a_failure_after_it_keeps_the_files()
    {
        IReadOnlyList<string> expected;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await Seal(store, Now.AddDays(-2), "alpha", 4);
            await store.AppendAsync([Event(Now, "unsealed", "hot")], Ct);
            await EventSnapshots.CreateAsync(store, new DirectorySnapshotTarget(_destination), Now, "test", Ct);
            expected = await Answers(store);
        }

        var progress = new Reporter(line =>
        {
            if (line.StartsWith("Restored", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The terminal went away.");
            }
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => EventSnapshots.RestoreAsync(new DirectorySnapshotTarget(_destination), null, _restorePath, progress, Ct));

        using var restored = DuckDbEventStore.Open(_restorePath);
        Assert.Equal(expected, await Answers(restored));
        Assert.Equal(1, restored.HotRowCount);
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
            Assert.Equal(manifest.Files.Count + manifest.Tables.Count + 2, bucket.Objects.Count);

            // The second copies nothing: archived segments are known by path, size and MD5, not downloaded again.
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

    private static Task<SnapshotPruneResult> Prune(DuckDbEventStore store, ISnapshotTarget target, int retain, DateTimeOffset now, string keep) =>
        EventSnapshots.PruneAsync(store, target, new SnapshotRetention { Retain = retain, Now = now, Keep = keep, Grace = TimeSpan.Zero }, Ct);

    /// <summary>Writes a journal recording <paramref name="keys"/> (as a run that crashed would leave), long enough ago.</summary>
    private async Task<string> Journal(ISnapshotTarget target, string id, params string[] keys)
    {
        var key = EventSnapshots.RunsPrefix + id + ".json";
        var path = Path.Combine(_scratch, "journal-" + id + ".json");
        var owner = (await EventSnapshots.ReadOwnerAsync(target, Ct))!.StoreId;
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new SnapshotJournal(id, Now, owner, keys), new JsonSerializerOptions(JsonSerializerDefaults.Web)), Ct);
        await target.PutAsync(key, path, null, Ct);
        if (target is DirectorySnapshotTarget)
        {
            File.SetLastWriteTimeUtc(Path.Combine(_destination, key), DateTime.UtcNow.AddHours(-2));
        }

        return key;
    }

    private async Task TakeOne()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-1), "alpha", 2);
        await EventSnapshots.CreateAsync(store, new DirectorySnapshotTarget(_destination), Now, "test", Ct);
    }

    private async Task EditManifest(Func<string, string> edit)
    {
        var manifest = Directory.EnumerateFiles(Path.Combine(_destination, "manifests")).Single();
        await File.WriteAllTextAsync(manifest, edit(await File.ReadAllTextAsync(manifest, Ct)), Ct);
    }

    /// <summary>Flips a byte, keeping the file's size and last-written time (as bit rot would): only reading it finds it.</summary>
    private static async Task Damage(string path)
    {
        var written = File.GetLastWriteTimeUtc(path);
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        bytes[bytes.Length / 2] ^= 0xFF;
        await File.WriteAllBytesAsync(path, bytes, Ct);
        File.SetLastWriteTimeUtc(path, written);
    }

    /// <summary>
    /// Makes <paramref name="link"/> a link to the folder <paramref name="target"/>: a symbolic link, or on Windows without
    /// the privilege, a junction (which needs none). Skips the test where neither can be made.
    /// </summary>
    private void Link(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            _links.Add(link);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Skip($"Can't make a symbolic link here ({ex.Message}).");
            }
        }

        using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        mklink.WaitForExit();
        Assert.True(mklink.ExitCode == 0 && Directory.Exists(link), $"mklink /J failed: {mklink.StandardError.ReadToEnd()}");
        _links.Add(link);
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

    private static async Task SealBatch(DuckDbEventStore store, DateTimeOffset at, string service, int count, string level)
    {
        await store.AppendAsync([.. Enumerable.Range(0, count).Select(i => Leveled(at.AddMinutes(i), service, $"{service} {at:O} {i}", level))], Ct);
        await store.SealAsync(Ct);
    }

    private static LogEvent Leveled(DateTimeOffset at, string service, string message, string level) => Event(at, service, message) with { Level = level };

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

    /// <summary>The system clock, shifted (to see past a grace period without waiting).</summary>
    private sealed class ShiftedClock(TimeSpan shift) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + shift;
    }

    /// <summary>The system clock, whose monotonic time can be moved on (as if the process had been paused).</summary>
    private sealed class PausableClock : TimeProvider
    {
        private long _skipped;

        public void Skip(TimeSpan time) => Interlocked.Add(ref _skipped, (long)(time.TotalSeconds * TimestampFrequency));

        public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref _skipped);

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + TimeSpan.FromSeconds(Interlocked.Read(ref _skipped) / (double)TimestampFrequency);
    }

    /// <summary>The system clock, whose wall time can jump on while its monotonic time doesn't (a suspended Linux VM).</summary>
    private sealed class WallJumpClock : TimeProvider
    {
        private long _jumped;

        public void Jump(TimeSpan time) => Interlocked.Add(ref _jumped, time.Ticks);

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _jumped));
    }

    /// <summary>Reports on the calling thread.</summary>
    private sealed class Reporter(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}

/// <summary>A target that awaits its hooks (which may throw) around each call.</summary>
internal sealed class HookTarget(ISnapshotTarget inner) : ISnapshotTarget
{
    public Func<string, Task>? BeforePut { get; init; }

    /// <summary>Awaited once a write has gone through, before it returns (a throw loses its answer).</summary>
    public Func<string, Task>? AfterPut { get; init; }

    public Func<string, Task>? BeforeGet { get; init; }

    public Func<string, Task>? BeforeDelete { get; init; }

    /// <summary>Awaited after each listing, with its prefix, before it is returned.</summary>
    public Func<string, Task>? AfterList { get; init; }

    public string Location => inner.Location;

    public long? AvailableBytes => inner.AvailableBytes;

    public async Task<IReadOnlyList<ArchiveObject>> ListAsync(string prefix, CancellationToken cancellationToken)
    {
        var listed = await inner.ListAsync(prefix, cancellationToken);
        if (AfterList is { } after)
        {
            await after(prefix);
        }

        return listed;
    }

    public Task<bool> AnyAsync(string prefix, CancellationToken cancellationToken) => inner.AnyAsync(prefix, cancellationToken);

    public Task<IReadOnlyList<SnapshotAlias>> AliasedAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken) => inner.AliasedAsync(keys, cancellationToken);

    public async Task<string?> PutAsync(string key, string localPath, byte[]? md5, CancellationToken cancellationToken)
    {
        if (BeforePut is { } before)
        {
            await before(key);
        }

        var version = await inner.PutAsync(key, localPath, md5, cancellationToken);
        if (AfterPut is { } after)
        {
            await after(key);
        }

        return version;
    }

    public async Task<bool> PutIfAbsentAsync(string key, string localPath, CancellationToken cancellationToken)
    {
        if (BeforePut is { } before)
        {
            await before(key);
        }

        return await inner.PutIfAbsentAsync(key, localPath, cancellationToken);
    }

    public async Task GetAsync(string key, Stream destination, CancellationToken cancellationToken)
    {
        if (BeforeGet is { } before)
        {
            await before(key);
        }

        await inner.GetAsync(key, destination, cancellationToken);
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        if (BeforeDelete is { } before)
        {
            await before(key);
        }

        await inner.DeleteAsync(key, cancellationToken);
    }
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
            var started = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString();
            var run = await server.Services.GetRequiredService<EventSnapshotService>().Current!;
            Assert.True(run.Succeeded, run.Error);
            Assert.Equal(started, run.Id);

            var status = await admin.GetFromJsonAsync<JsonElement>("/api/admin/snapshots", Ct);
            Assert.True(status.GetProperty("supported").GetBoolean());
            Assert.True(status.GetProperty("configured").GetBoolean());
            Assert.Equal(JsonValueKind.Null, status.GetProperty("currentId").ValueKind);
            Assert.Equal(_destination, status.GetProperty("destination").GetString());
            Assert.False(status.GetProperty("running").GetBoolean());
            Assert.True(status.GetProperty("lastRun").GetProperty("succeeded").GetBoolean());
            var snapshot = status.GetProperty("snapshots").EnumerateArray().Single();
            id = snapshot.GetProperty("id").GetString()!;
            Assert.Equal(run.Id, id);
            Assert.Equal(1, snapshot.GetProperty("segments").GetInt64());
            Assert.Equal(1, snapshot.GetProperty("hotRows").GetInt64());
            Assert.False(snapshot.GetProperty("scheduled").GetBoolean());
            Assert.True(snapshot.GetProperty("own").GetBoolean());
            Assert.Equal(run.Id, status.GetProperty("recentRuns")[0].GetProperty("id").GetString());

            // Taken on request: who asked, before it started; the result (as the system) when it ended.
            var audit = await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=snapshot.create", Ct);
            var entries = audit.GetProperty("entries").EnumerateArray().ToList();
            var asked = Assert.Single(entries, e => e.GetProperty("actor").GetProperty("type").GetString() == "user");
            var result = Assert.Single(entries, e => e.GetProperty("actor").GetProperty("type").GetString() == "system");
            Assert.Equal($"Started snapshot {id}, to {_destination}", asked.GetProperty("details").GetString());
            Assert.Contains(id, result.GetProperty("details").GetString()!, StringComparison.Ordinal);
            Assert.True(asked.GetProperty("id").GetInt64() < result.GetProperty("id").GetInt64());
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
        Assert.Equal(0, await SnapshotCommand.RunAsync(["snapshot", "restore", "--snapshot", id, "--take-over"], config, _restorePath, output, error, Ct));
        Assert.Contains($"Restored snapshot {id}", output.ToString(), StringComparison.Ordinal);

        // A store of its own, which took the destination over: the original server can no longer write there.
        var restoredId = (await File.ReadAllTextAsync(Path.Combine(_restorePath, DuckDbEventStore.StoreIdFile), Ct)).Trim();
        var owner = await EventSnapshots.ReadOwnerAsync(new DirectorySnapshotTarget(_destination), Ct);
        Assert.Equal(restoredId, owner!.StoreId);
        Assert.NotNull(owner.PreviousStoreId);
        Assert.NotEqual(restoredId, owner.PreviousStoreId);
        Assert.Contains("taken over from store " + owner.PreviousStoreId, output.ToString(), StringComparison.Ordinal);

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
        Assert.Contains("already holds an event store", refused.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, await SnapshotCommand.RunAsync(["snapshot", "restore", "--bogus"], config, _restorePath, new StringWriter(), new StringWriter(), Ct));
        Assert.Equal(2, await SnapshotCommand.RunAsync(["snapshot", "restore", "--force"], config, _restorePath, new StringWriter(), new StringWriter(), Ct));

        // Taken over already: again is a no-op, forced or not.
        Assert.Equal(0, await SnapshotCommand.RunAsync(["snapshot", "take-over", "--force"], config, _restorePath, new StringWriter(), new StringWriter(), Ct));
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
        var ids = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            await store.AppendAsync([SnapshotStoreTests.Event(Old.AddHours(i), "api", $"batch {i}")], Ct);
            await store.SealAsync(Ct);
            var run = await snapshots.RunScheduledAsync(Ct);
            Assert.True(run is { Succeeded: true, Scheduled: true }, run.Error);
            ids.Add(run.Id!);
        }

        // Every run is found by its id, not only the last (a client waiting on one that another followed at once).
        Assert.Subset(snapshots.RecentRuns.Select(r => r.Id!).ToHashSet(), ids.ToHashSet());
        Assert.Equal(snapshots.LastRun, snapshots.RecentRuns[0]);

        Assert.Equal("snapshots-bucket", opened);
        var status = await admin.GetFromJsonAsync<JsonElement>("/api/admin/snapshots", Ct);
        Assert.Equal("s3://snapshots-bucket/prod/", status.GetProperty("destination").GetString());
        Assert.True(status.GetProperty("schedule").GetProperty("enabled").GetBoolean());
        Assert.Equal(2, status.GetProperty("schedule").GetProperty("retain").GetInt32());
        Assert.Equal(2, status.GetProperty("snapshots").GetArrayLength());
        Assert.Equal(snapshots.RecentRuns.Count, status.GetProperty("recentRuns").GetArrayLength());
        Assert.Contains("prod/" + EventSnapshots.OwnerKey, bucket.Objects.Keys);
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
        Assert.NotNull(run.Id);
        Assert.Equal("Degraded", await server.CreateClient().GetStringAsync("/health/ready", Ct));

        // The audit log says it failed, not what the destination said (the server's log has that).
        var audit = await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=snapshot.create&outcome=failure", Ct);
        var details = Assert.Single(audit.GetProperty("entries").EnumerateArray()).GetProperty("details").GetString()!;
        Assert.EndsWith("failed; see the server log", details, StringComparison.Ordinal);
        Assert.DoesNotContain(run.Error!, details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_destination_no_snapshot_is_taken()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string>());
        var admin = server.CreateAuthenticatedClient();

        var status = await admin.GetFromJsonAsync<JsonElement>("/api/admin/snapshots", Ct);
        Assert.True(status.GetProperty("supported").GetBoolean());
        Assert.False(status.GetProperty("configured").GetBoolean());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("destination").ValueKind);

        var response = await admin.PostAsync("/api/admin/snapshots", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("not_configured", problem.GetProperty("code").GetString());
        Assert.Contains("Snapshots:Destination", problem.GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(server.DataPath, "snapshots")));
        var audit = await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=snapshot.create&outcome=failure", Ct);
        Assert.Single(audit.GetProperty("entries").EnumerateArray());
    }

    [Fact]
    public async Task A_second_request_while_one_runs_is_refused_and_shutdown_waits_for_the_run()
    {
        var bucket = new FakeSegmentArchive();
        var uploading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bucket.BeforeUpload = async (key, token) =>
        {
            if (key.Contains("/files/", StringComparison.Ordinal))
            {
                uploading.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
        };
        Task<SnapshotRun> run;
        await using (var server = TellTailFactory.With(
            new Dictionary<string, string> { ["Snapshots:Destination"] = "s3://snapshots-bucket/prod" },
            s => s.AddSingleton<SnapshotBucketClient>(_ => _ => bucket)))
        {
            var admin = server.CreateAuthenticatedClient();
            var store = server.Services.GetRequiredService<DuckDbEventStore>();
            await store.AppendAsync([SnapshotStoreTests.Event(Old, "api", "one")], Ct);
            await store.SealAsync(Ct);

            var first = await admin.PostAsync("/api/admin/snapshots", null, Ct);
            Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
            var id = (await first.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString();
            await uploading.Task.WaitAsync(Ct);
            var status = await admin.GetFromJsonAsync<JsonElement>("/api/admin/snapshots", Ct);
            Assert.True(status.GetProperty("running").GetBoolean());
            Assert.Equal(id, status.GetProperty("currentId").GetString());

            var second = await admin.PostAsync("/api/admin/snapshots", null, Ct);
            Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
            Assert.Equal("busy", (await second.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
            run = server.Services.GetRequiredService<EventSnapshotService>().Current!;
        }

        // Stopping the server stopped the run, and waited for it before closing the store.
        Assert.True(run.IsCompleted);
        Assert.DoesNotContain(bucket.Objects.Keys, k => k.StartsWith("prod/manifests/", StringComparison.Ordinal));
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
    [InlineData("Snapshots:Destination", "snapshots", "Snapshots:Destination must be an absolute folder path")]
    [InlineData("Snapshots:Destination", ".", "Snapshots:Destination must be an absolute folder path")]
    [InlineData("Snapshots:Enabled", "true", "Snapshots:Destination must be set to take scheduled snapshots")]
    [InlineData("Snapshots:VerifyPercent", "101", "Snapshots:VerifyPercent must be from 0 to 100.")]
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
        var data = _restorePath;

        Assert.Null(SnapshotDestinations.Check("s3://shared/snapshots", archive, data));
        Assert.Null(SnapshotDestinations.Check("s3://other", archive, data));
        Assert.NotNull(SnapshotDestinations.Check("s3://shared", archive, data));
        Assert.NotNull(SnapshotDestinations.Check("s3://shared/segments-archive/snaps", archive, data));
        Assert.NotNull(SnapshotDestinations.Check("s3://shared/x", new ArchiveOptions { Bucket = "shared" }, data));

        // A folder of its own, by its absolute path: neither the data folder nor inside it, nor holding it (whose
        // retention could reach the store's files, as with the data folder /srv/snapshots and the destination /srv).
        Assert.Null(SnapshotDestinations.Check(_destination, archive, data));
        Assert.NotNull(SnapshotDestinations.Check("snapshots", archive, data));
        Assert.NotNull(SnapshotDestinations.Check(data, archive, data));
        Assert.NotNull(SnapshotDestinations.Check(Path.Combine(data, "segments"), archive, data));
        Assert.NotNull(SnapshotDestinations.Check(Path.Combine(data, "backups"), archive, data));
        Assert.NotNull(SnapshotDestinations.Check(Path.GetDirectoryName(data)!, archive, data));
        Assert.NotNull(SnapshotDestinations.Check(Path.GetPathRoot(data)!, archive, data));
        var parent = Path.Combine(_destination, "srv");
        Assert.NotNull(SnapshotDestinations.Check(parent, archive, Path.Combine(parent, "snapshots")));
        Assert.Null(SnapshotDestinations.Check(Path.Combine(parent, "snapshots-2"), archive, Path.Combine(parent, "snapshots")));
        Assert.NotNull(SnapshotDestinations.Check(" ", archive, data));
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
