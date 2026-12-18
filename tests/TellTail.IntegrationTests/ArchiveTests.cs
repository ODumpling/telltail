using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
using TellTail.Core.Rollups;
using TellTail.Core.Storage;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Query.Rollups;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Tiered storage in the embedded store: archiving segments to object storage (a fake), reading them through the cache,
/// pruning, an archive pass stopped at each step, eviction, retention, restart and cancellation.
/// </summary>
public sealed class ArchiveStoreTests : IDisposable
{
    private const string Prefix = "telltail/";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T12:00:00Z");
    private static readonly DateTimeOffset Before = Now.AddDays(-7);

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-archive-").FullName;
    private readonly FakeSegmentArchive _archive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Archived_segments_read_the_same_as_local_ones()
    {
        using var store = Open();
        var old = await Seal(store, Now.AddDays(-30), "alpha", "first");
        await Seal(store, Now.AddDays(-20), "beta", "second");
        await Seal(store, Now.AddDays(-10), "alpha", "third");
        var recent = await Seal(store, Now.AddDays(-1), "beta", "fourth");
        await store.AppendAsync([Event(Now.AddHours(-1), "alpha", "hot")], Ct);
        var expected = await Snapshot(store);

        var result = await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);

        Assert.Equal(3, result.SegmentsArchived);
        Assert.False(result.Paused);
        var segments = await store.ListSegmentsAsync(Ct);
        Assert.Equal([null], segments.Where(s => s.Id == recent.Id).Select(s => s.ArchiveKey));
        foreach (var segment in segments.Where(s => s.Id != recent.Id))
        {
            Assert.Equal(Prefix + segment.Path, segment.ArchiveKey);
            Assert.False(File.Exists(Local(segment.Path)), "The local file is deleted once archived.");
            Assert.True(File.Exists(Local(segment.Bloom!)), "Sidecars stay local.");
            Assert.Equal(segment.Bytes, _archive.Objects[segment.ArchiveKey!].Length);
        }

        Assert.Equal(result.BytesArchived, segments.Where(s => s.ArchiveKey is not null).Sum(s => s.Bytes));
        Assert.Equal((3, result.BytesArchived), store.ArchivedTotals);
        Assert.Empty(await store.ListPendingArchiveDeletesAsync(Ct));

        Assert.Equal(expected, await Snapshot(store));
        Assert.Equal(3, store.ArchiveCache!.Misses);
        Assert.Equal(expected, await Snapshot(store));
        Assert.Equal(3, store.ArchiveCache.Misses);
        Assert.True(store.ArchiveCache.Hits > 0);

        // Archived already: a second pass has nothing to do.
        Assert.Equal(ArchiveResult.None, await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct));
        Assert.Equal(3, _archive.Uploads);
        Assert.NotNull(old);
    }

    [Fact]
    public async Task Searches_download_only_archived_segments_that_can_match()
    {
        using var store = Open();
        var first = await Seal(store, Now.AddDays(-30), "alpha", "apples ripen");
        await Seal(store, Now.AddDays(-20), "alpha", "bananas ripen");
        await Seal(store, Now.AddDays(-10), "alpha", "cherries ripen");
        await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);

        // By time: only the segment in range.
        Assert.Equal(3, (await store.SearchAsync(new EventSearch { From = Now.AddDays(-21), To = Now.AddDays(-19), Limit = 100 }, Ct)).Count);
        Assert.Equal(1, store.ArchiveCache!.Misses);

        // By text: the bloom sidecar (local) rules the others out.
        Assert.Equal(3, (await store.SearchAsync(new EventSearch { Filter = TqlParser.Parse("'cherries'"), Limit = 100 }, Ct)).Count);
        Assert.Equal(2, store.ArchiveCache.Misses);

        // By id: the id range recorded when archived rules the others out.
        var id = (await store.SearchAsync(new EventSearch { From = first.MinTimestamp, To = first.MaxTimestamp.AddSeconds(1), Limit = 1 }, Ct)).Single().Id;
        var misses = store.ArchiveCache.Misses;
        var found = await store.SearchAsync(new EventSearch { Filter = TqlParser.Parse($"@Id = '{id}'"), Limit = 1 }, Ct);
        Assert.Equal(id, found.Single().Id);
        Assert.Equal(misses, store.ArchiveCache.Misses);
        Assert.Equal(3, _archive.Downloads);

        // A tail query stops at the newest segment once its page is full.
        Assert.Equal(2, (await store.SearchAsync(new EventSearch { Limit = 2 }, Ct)).Count);
        Assert.Equal(3, _archive.Downloads);
    }

    [Fact]
    public async Task Trace_lookups_download_only_archived_span_segments_holding_the_trace()
    {
        using var store = Open();
        var traces = new[] { "4bf92f3577b34da6a3ce929d0e0e4736", "0af7651916cd43dd8448eb211c80319c", "a3ce929d0e0e47364bf92f3577b34da6" };
        for (var i = 0; i < traces.Length; i++)
        {
            await store.AppendAsync([Span(traces[i], "00f067aa0ba902b" + i, Now.AddDays(-30 + (i * 5)))], Ct);
            await store.SealSpansAsync(Ct);
        }

        await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);
        var segments = await store.ListSpanSegmentsAsync(Ct);
        Assert.All(segments, s => Assert.NotNull(s.ArchiveKey));
        Assert.All(segments, s => Assert.True(File.Exists(Local(s.Bloom!)), "Span segments get a trace id sidecar when archived."));

        Assert.Equal(traces[1], (await store.GetTraceAsync(traces[1], cancellationToken: Ct)).Single().TraceId);
        Assert.Equal(1, _archive.Downloads);
        Assert.Empty(await store.GetTraceAsync("ffffffffffffffffffffffffffffffff", cancellationToken: Ct));
        Assert.Equal(1, _archive.Downloads);

        // A trace list over one segment's range: the others hold none of its traces, so aren't downloaded.
        var listed = await store.ListTracesAsync(new TraceSearch { From = Now.AddDays(-21), To = Now.AddDays(-19) }, Ct);
        Assert.Equal([traces[2]], listed.Select(t => t.TraceId));
        Assert.Equal(2, _archive.Downloads);
    }

    [Theory]
    [InlineData("uploading")]
    [InlineData("uploaded")]
    [InlineData("swapped")]
    public async Task A_pass_stopped_at_any_step_leaves_the_data_whole_and_the_next_one_finishes(string step)
    {
        IReadOnlyList<string> expected;
        SegmentInfo segment;
        using (var store = Open())
        {
            segment = await Seal(store, Now.AddDays(-30), "alpha", "first");
            await Seal(store, Now.AddDays(-1), "beta", "second");
            expected = await Snapshot(store);
            store.ArchiveStep = s => Assert.False(s == step, "crash");
            await Assert.ThrowsAnyAsync<Exception>(() => store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct));
            Assert.Equal(expected, await Snapshot(store));
        }

        // As after a crash: the store opens again on what is on disk.
        using (var store = Open())
        {
            var current = (await store.ListSegmentsAsync(Ct)).Single(s => s.Id == segment.Id);
            if (step == "swapped")
            {
                Assert.NotNull(current.ArchiveKey);
                Assert.False(File.Exists(Local(segment.Path)), "The local copy of an archived segment is deleted on open.");
                Assert.Empty(await store.ListPendingArchiveDeletesAsync(Ct));
            }
            else
            {
                Assert.Null(current.ArchiveKey);
                Assert.True(File.Exists(Local(segment.Path)));
                Assert.Equal([Prefix + segment.Path], await store.ListPendingArchiveDeletesAsync(Ct));
            }

            Assert.Equal(expected, await Snapshot(store));

            // The next pass deletes what the stopped one uploaded, then archives the segment again.
            var result = await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);
            Assert.Equal(step == "swapped" ? 0 : 1, result.SegmentsArchived);
            Assert.Empty(await store.ListPendingArchiveDeletesAsync(Ct));
            Assert.NotNull((await store.ListSegmentsAsync(Ct)).Single(s => s.Id == segment.Id).ArchiveKey);
            Assert.Single(_archive.Objects);
            Assert.Equal(expected, await Snapshot(store));
        }
    }

    [Fact]
    public async Task An_upload_the_archive_does_not_hold_whole_is_not_swapped_in()
    {
        using var store = Open();
        var segment = await Seal(store, Now.AddDays(-30), "alpha", "first");
        _archive.Truncate = 10;

        await Assert.ThrowsAsync<SegmentArchiveException>(() => store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct));

        Assert.Null((await store.ListSegmentsAsync(Ct)).Single().ArchiveKey);
        Assert.True(File.Exists(Local(segment.Path)));
        Assert.Equal(3, (await SearchAll(store)).Count);

        _archive.Truncate = 0;
        Assert.Equal(1, (await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct)).SegmentsArchived);
        Assert.Equal(3, (await SearchAll(store)).Count);
    }

    [Fact]
    public async Task The_cache_keeps_to_its_size_dropping_the_least_recently_used()
    {
        SegmentInfo[] segments;
        using (var sizing = Open())
        {
            segments = [await Seal(sizing, Now.AddDays(-30), "a", "x"), await Seal(sizing, Now.AddDays(-20), "b", "y"), await Seal(sizing, Now.AddDays(-10), "c", "z")];
            await sizing.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);
        }

        // Room for one segment and a half.
        var capacity = segments.Max(s => s.Bytes) * 3 / 2;

        // A query may read more than the cache holds (MaxQueryBytes above CacheBytes).
        using var store = Open(capacity, maxQueryBytes: long.MaxValue);
        var cache = Path.Combine(_dataPath, "archive-cache");

        await Day(store, segments[0]);
        await Day(store, segments[1]);
        Assert.Equal(1, store.ArchiveCache!.Evictions);
        Assert.True(store.ArchiveCache.Bytes <= capacity);
        Assert.Single(Directory.EnumerateFiles(cache, "*", SearchOption.AllDirectories));

        // The most recent one stayed; the evicted one is downloaded again.
        await Day(store, segments[1]);
        Assert.Equal(2, store.ArchiveCache.Misses);
        await Day(store, segments[0]);
        Assert.Equal(3, store.ArchiveCache.Misses);

        // A query reading more than the cache holds still runs; the cache is back within its size after.
        Assert.Equal(9, (await SearchAll(store)).Count);
        Assert.True(store.ArchiveCache.Bytes <= capacity);
        Assert.Single(Directory.EnumerateFiles(cache, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Retention_deletes_archived_segments_and_their_objects_once_no_query_reads_them()
    {
        using var store = Open();
        var expired = await Seal(store, Now.AddDays(-40), "alpha", "old");
        await Seal(store, Now.AddDays(-10), "alpha", "kept");
        await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);
        var key = Prefix + expired.Path;

        // A search that has listed the expired segment, held while it downloads it.
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _archive.BeforeDownload = async (k, _) =>
        {
            if (k == key)
            {
                downloading.TrySetResult();
                await release.Task;
            }
        };
        var search = store.SearchAsync(new EventSearch { From = Now.AddDays(-41), To = Now.AddDays(-39), Limit = 100 }, Ct);
        await downloading.Task.WaitAsync(Ct);

        Assert.Equal(2, store.ArchivedTotals.Segments);
        var result = await store.ApplyRetentionAsync(new RetentionPolicy(TimeSpan.FromDays(30), null), Now, Ct);
        Assert.Equal(1, result.SegmentsDeleted);
        Assert.Equal(expired.Rows, result.RowsDeleted);
        Assert.Equal([key], await store.ListPendingArchiveDeletesAsync(Ct));

        // No longer cataloged, so no longer counted (a migration isn't refused for it), though the search still reads it.
        Assert.Equal(1, store.ArchivedTotals.Segments);
        Assert.True(File.Exists(Local(expired.Bloom!)), "Its sidecar waits for the search too.");

        // The search may still read it: the object stays.
        Assert.Equal(0, (await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct)).ObjectsDeleted);
        Assert.True(_archive.Objects.ContainsKey(key));
        release.SetResult();
        Assert.Equal(3, (await search).Count);

        Assert.Equal(1, (await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct)).ObjectsDeleted);
        Assert.False(_archive.Objects.ContainsKey(key));
        Assert.Empty(await store.ListPendingArchiveDeletesAsync(Ct));
        Assert.False(File.Exists(Local(expired.Bloom!)));
        Assert.Equal(["kept", "kept", "kept"], (await SearchAll(store)).Select(e => e.Message));
        Assert.Single(_archive.Objects);
    }

    [Fact]
    public async Task Per_filter_retention_rewrites_archived_segments_holding_expired_events()
    {
        using var store = Open();
        await store.AppendAsync(
            [Event(Now.AddDays(-20), "alpha", "chatty", LogLevels.Debug), Event(Now.AddDays(-20).AddMinutes(1), "alpha", "kept"), Event(Now.AddDays(-19), "alpha", "kept too")],
            Ct);
        var segment = (await store.SealAsync(Ct))!;
        var debugFor30Days = Policy(30);

        // Nothing expired yet: archived.
        Assert.Equal(1, (await store.ArchiveAsync(Before, debugFor30Days, Now, Ct)).SegmentsArchived);

        // Same rules, nothing newly expired: not downloaded.
        await store.ApplyRetentionAsync(debugFor30Days, Now, Ct);
        await store.ApplyRetentionAsync(debugFor30Days, Now.AddDays(1), Ct);
        Assert.Equal(0, _archive.Downloads);

        // A shorter rule: the segment is downloaded and rewritten without the debug event, locally.
        var debugFor10Days = Policy(10);
        var result = await store.ApplyRetentionAsync(debugFor10Days, Now, Ct);
        Assert.Equal(1, result.SegmentsRewritten);
        Assert.Equal(1, result.RowsDeleted);
        Assert.Equal(["kept too", "kept"], (await SearchAll(store)).Select(e => e.Message));
        var rewritten = (await store.ListSegmentsAsync(Ct)).Single();
        Assert.Null(rewritten.ArchiveKey);
        Assert.Equal([Prefix + segment.Path], await store.ListPendingArchiveDeletesAsync(Ct));

        // The next pass deletes the old object and archives the rewritten segment.
        var pass = await store.ArchiveAsync(Before, debugFor10Days, Now, Ct);
        Assert.Equal((1, 1), (pass.ObjectsDeleted, pass.SegmentsArchived));
        Assert.Equal([Prefix + rewritten.Path], _archive.Objects.Keys);
        Assert.Equal(["kept too", "kept"], (await SearchAll(store)).Select(e => e.Message));

        // An event segment holding events a rule expired stays local until retention has rewritten it.
        await store.AppendAsync([Event(Now.AddDays(-15), "beta", "chatty", LogLevels.Debug)], Ct);
        await store.SealAsync(Ct);
        var skipped = await store.ArchiveAsync(Before, debugFor10Days, Now, Ct);
        Assert.Equal((0, 1), (skipped.SegmentsArchived, skipped.SegmentsSkipped));

        static RetentionPolicy Policy(int debugDays) => new(TimeSpan.FromDays(90), null)
        {
            EventRules = [new RetentionRule(TqlParser.Parse("@Level = 'Debug'"), TimeSpan.FromDays(debugDays))],
        };
    }

    [Fact]
    public async Task Compaction_leaves_archived_segments_alone()
    {
        using var store = Open();
        await Seal(store, Now.AddDays(-30), "alpha", "first");
        await Seal(store, Now.AddDays(-30).AddMinutes(5), "alpha", "second");
        await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);

        var result = await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, Ct);

        Assert.Equal(0, result.SegmentsMerged);
        Assert.Equal(2, (await store.ListSegmentsAsync(Ct)).Count(s => s.ArchiveKey is not null));
    }

    [Fact]
    public async Task Segments_of_every_format_are_archived_read_and_rewritten()
    {
        using var store = Open();
        foreach (var format in Enumerable.Range(0, SegmentInfo.CurrentFormat + 1))
        {
            store.WriteFormat = format;
            var at = Now.AddDays(-20).AddHours(format);
            await store.AppendAsync(
                [Event(at, $"v{format}", "kept") with { ErrorGroup = "g", Pattern = "p" }, Event(at.AddMinutes(1), $"v{format}", "chatty", LogLevels.Debug)],
                Ct);
            Assert.Equal(format, (await store.SealAsync(Ct))!.Format);
        }

        store.WriteFormat = SegmentInfo.CurrentFormat;
        Assert.Equal(SegmentInfo.CurrentFormat + 1, (await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct)).SegmentsArchived);

        // Columns a format predates read NULL from its archived file too.
        string Line(LogEvent e) => $"{e.Service}|{e.Message}|{e.ErrorGroup}|{e.Pattern}";
        var expected = new[] { "v3|chatty||", "v3|kept|g|p", "v2|chatty||", "v2|kept|g|p", "v1|chatty||", "v1|kept|g|", "v0|chatty||", "v0|kept||" };
        Assert.Equal(expected, (await SearchAll(store)).Select(Line));
        Assert.Equal(
            ["v3", "v2"],
            (await store.SearchAsync(new EventSearch { Filter = TqlParser.Parse("@Pattern = 'p'"), Limit = 100 }, Ct)).Select(e => e.Service));

        // Per-filter retention rewrites each archived file into a local one of the current format.
        var policy = new RetentionPolicy(TimeSpan.FromDays(90), null)
        {
            EventRules = [new RetentionRule(TqlParser.Parse("@Level = 'Debug'"), TimeSpan.FromDays(10))],
        };
        Assert.Equal(SegmentInfo.CurrentFormat + 1, (await store.ApplyRetentionAsync(policy, Now, Ct)).SegmentsRewritten);
        Assert.All(await store.ListSegmentsAsync(Ct), s => Assert.Equal((null, SegmentInfo.CurrentFormat), (s.ArchiveKey, s.Format)));
        Assert.Equal(expected.Where(l => !l.Contains("chatty", StringComparison.Ordinal)), (await SearchAll(store)).Select(Line));
    }

    [Fact]
    public async Task After_a_restart_archived_segments_read_again_from_an_emptied_cache()
    {
        IReadOnlyList<string> expected;
        using (var store = Open())
        {
            await Seal(store, Now.AddDays(-30), "alpha", "first");
            await Seal(store, Now.AddDays(-20), "beta", "second");
            await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);
            expected = await Snapshot(store);
        }

        var cache = Path.Combine(_dataPath, "archive-cache");
        Assert.NotEmpty(Directory.EnumerateFiles(cache, "*", SearchOption.AllDirectories));
        using (var store = Open())
        {
            Assert.Empty(Directory.EnumerateFiles(cache, "*", SearchOption.AllDirectories));
            Assert.Equal(2, store.ArchivedTotals.Segments);
            Assert.Equal(expected, await Snapshot(store));
            Assert.Equal(2, store.ArchiveCache!.Misses);
        }

        // Without the archive configured, a query that needs an archived segment says so.
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            Assert.Equal(2, store.ArchivedTotals.Segments);
            var error = await Assert.ThrowsAsync<SegmentArchiveException>(() => SearchAll(store));
            Assert.Contains("Storage:Archive:Bucket", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_cancelled_query_stops_its_download()
    {
        using var store = Open();
        await Seal(store, Now.AddDays(-30), "alpha", "first");
        await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloadCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _archive.BeforeDownload = async (_, token) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                downloadCancelled.TrySetResult();
                throw;
            }
        };

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var search = store.SearchAsync(new EventSearch { Limit = 100 }, cancel.Token);
        await started.Task.WaitAsync(Ct);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
        await downloadCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(0, store.ArchiveCache!.Bytes);
        Assert.Equal(0, store.ArchiveCache.Failures);

        // Nothing left behind: the next query downloads it afresh.
        _archive.BeforeDownload = null;
        Assert.Equal(3, (await SearchAll(store)).Count);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_dataPath, "archive-cache"), "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Concurrent_queries_share_one_download()
    {
        using var store = Open();
        await Seal(store, Now.AddDays(-30), "alpha", "first");
        await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _archive.BeforeDownload = (_, _) => release.Task;

        var searches = Enumerable.Range(0, 4).Select(_ => SearchAll(store)).ToList();
        await Task.Delay(100, Ct);
        release.SetResult();

        Assert.All(await Task.WhenAll(searches), r => Assert.Equal(3, r.Count));
        Assert.Equal(1, _archive.Downloads);
    }

    [Fact]
    public async Task Passes_pause_while_retention_is_paused()
    {
        using var store = Open();
        await Seal(store, Now.AddDays(-30), "alpha", "first");

        using (await store.PauseRetentionAsync(Ct))
        {
            Assert.True((await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct)).Paused);
        }

        Assert.Equal(1, (await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct)).SegmentsArchived);
    }

    [Fact]
    public async Task A_rules_change_checks_archived_segments_a_cache_full_at_a_time()
    {
        IReadOnlyList<string> expected;
        using (var archiving = Open())
        {
            for (var i = 0; i < 8; i++)
            {
                await Seal(archiving, Now.AddDays(-40 + i), "alpha", $"day {i}");
            }

            Assert.Equal(8, (await archiving.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct)).SegmentsArchived);
            expected = await Snapshot(archiving);
        }

        // A cache of one byte: each archived segment is checked on its own, and released before the next is downloaded.
        using var store = Open(cacheBytes: 1, maxQueryBytes: long.MaxValue);
        var cache = Path.Combine(_dataPath, "archive-cache");
        var mostOnDisk = 0;
        _archive.BeforeDownload = (_, _) =>
        {
            mostOnDisk = Math.Max(mostOnDisk, CachedFiles(cache));
            return Task.CompletedTask;
        };
        var downloads = _archive.Downloads;

        // A new rule (matching nothing here): every archived event segment is a candidate.
        var result = await store.ApplyRetentionAsync(DebugFor(10), Now, Ct);

        Assert.Equal((0, 0L), (result.SegmentsRewritten, result.RowsDeleted));
        Assert.Equal(downloads + 8, _archive.Downloads);
        Assert.True(mostOnDisk <= 1, $"{mostOnDisk} archived segments were on disk at once; at most one batch (here one segment) may be.");
        Assert.True(CachedFiles(cache) <= 1);

        // Each batch was recorded as checked: the same rules don't download them again.
        await store.ApplyRetentionAsync(DebugFor(10), Now, Ct);
        Assert.Equal(downloads + 8, _archive.Downloads);
        Assert.Equal(expected, await Snapshot(store));
    }

    [Fact]
    public async Task A_pause_stops_a_rules_change_sweep_between_batches()
    {
        for (var i = 0; i < 6; i++)
        {
            using var archiving = Open();
            var at = Now.AddDays(-40 + i);
            await archiving.AppendAsync([Event(at, "alpha", $"day {i}"), Event(at.AddMinutes(1), "alpha", $"debug {i}", LogLevels.Debug)], Ct);
            await archiving.SealAsync(Ct);
            await archiving.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);
        }

        using var store = Open(cacheBytes: 1, maxQueryBytes: long.MaxValue);
        Task<IDisposable>? pausing = null;
        _archive.BeforeDownload = (_, _) =>
        {
            // During the second batch: the pause waits for it, not for the whole sweep.
            if (_archive.Downloads == 2)
            {
                pausing = store.PauseRetentionAsync(Ct);
            }

            return Task.CompletedTask;
        };

        var stopped = await store.ApplyRetentionAsync(DebugFor(10), Now, Ct);

        // It reports that it stopped, with what it removed before then.
        Assert.Equal(2, _archive.Downloads);
        Assert.Equal((true, 2, 2L), (stopped.Paused, stopped.SegmentsRewritten, stopped.RowsDeleted));
        Assert.NotNull(pausing);
        using (await pausing.WaitAsync(TimeSpan.FromSeconds(10), Ct))
        {
            Assert.Equal(RetentionResult.PausedResult, await store.ApplyRetentionAsync(DebugFor(10), Now, Ct));
        }

        // Resumed: the four left are checked; the two already done (local now) aren't downloaded again.
        _archive.BeforeDownload = null;
        var resumed = await store.ApplyRetentionAsync(DebugFor(10), Now, Ct);
        Assert.Equal(6, _archive.Downloads);
        Assert.Equal((false, 4, 4L), (resumed.Paused, resumed.SegmentsRewritten, resumed.RowsDeleted));
        Assert.Equal(Enumerable.Range(0, 6).Select(i => $"day {i}"), (await SearchAll(store)).Select(e => e.Message).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_migration_starting_during_an_upload_leaves_the_segment_local()
    {
        using var store = Open();
        var segment = await Seal(store, Now.AddDays(-30), "alpha", "first");
        var expected = await Snapshot(store);
        var migrating = false;
        store.RewritesAllowed = () => !migrating;
        store.ArchiveStep = step => migrating |= step == "uploaded";

        var result = await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);

        Assert.True(result.Paused);
        Assert.Equal(0, result.SegmentsArchived);
        Assert.Null((await store.ListSegmentsAsync(Ct)).Single().ArchiveKey);
        Assert.Equal((0, 0L), store.ArchivedTotals);
        Assert.True(File.Exists(Local(segment.Path)));
        Assert.Equal([Prefix + segment.Path], await store.ListPendingArchiveDeletesAsync(Ct));
        Assert.Equal(expected, await Snapshot(store));

        // Once allowed again, the next pass deletes the uploaded object and archives the segment afresh.
        store.ArchiveStep = null;
        migrating = false;
        var next = await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);
        Assert.Equal((1, 1), (next.ObjectsDeleted, next.SegmentsArchived));
        Assert.Equal(expected, await Snapshot(store));
    }

    [Fact]
    public async Task A_damaged_object_fails_the_query_clearly_and_is_never_read()
    {
        using var store = Open();
        var segment = await Seal(store, Now.AddDays(-30), "alpha", "first");
        await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);
        var key = Prefix + segment.Path;

        // Same size, one byte changed (a size check alone passes it).
        var original = _archive.Objects[key];
        var damaged = original.ToArray();
        damaged[damaged.Length / 2] ^= 0xFF;
        _archive.Objects[key] = damaged;

        var error = await Assert.ThrowsAsync<SegmentArchiveException>(() => SearchAll(store));

        Assert.Contains(key, error.Message, StringComparison.Ordinal);
        Assert.Contains("damaged", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_dataPath, "archive-cache"), "*", SearchOption.AllDirectories));
        Assert.Equal(1, store.ArchiveCache!.Failures);
        Assert.Equal(0, store.ArchiveCache.Bytes);

        // Remembered: the next query fails the same way without downloading the damaged object again.
        var downloads = _archive.Downloads;
        var again = await Assert.ThrowsAsync<SegmentArchiveException>(() => SearchAll(store));
        Assert.Equal(error.Message, again.Message);
        Assert.Equal(downloads, _archive.Downloads);

        // Restored (from a bucket version, say): read once the failure is no longer remembered.
        _archive.Objects[key] = original;
        store.ArchiveDamagedRetryAfter = TimeSpan.Zero;
        Assert.Equal(["first", "first", "first"], (await SearchAll(store)).Select(e => e.Message));
        Assert.Equal(downloads + 1, _archive.Downloads);
    }

    [Fact]
    public async Task A_small_or_zero_cache_still_reads_archived_data_with_MaxQueryBytes_unset()
    {
        Assert.Equal(ArchiveOptions.DefaultCacheBytes, DuckDbEventStore.DefaultMaxQueryBytes(0));
        Assert.Equal(ArchiveOptions.DefaultCacheBytes, DuckDbEventStore.DefaultMaxQueryBytes(1));
        Assert.Equal(3 * ArchiveOptions.DefaultCacheBytes, DuckDbEventStore.DefaultMaxQueryBytes(3 * ArchiveOptions.DefaultCacheBytes));

        using var store = Open(cacheBytes: 0);
        await Seal(store, Now.AddDays(-30), "alpha", "first");
        await Seal(store, Now.AddDays(-20), "beta", "second");
        var expected = await Snapshot(store);
        await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);

        Assert.Equal(expected, await Snapshot(store));
        Assert.Equal(0, store.ArchiveCache!.Bytes);
    }

    [Fact]
    public async Task A_query_needing_more_archived_data_than_allowed_fails_before_downloading_it()
    {
        SegmentInfo[] segments;
        using (var archiving = Open())
        {
            segments = [await Seal(archiving, Now.AddDays(-30), "a", "x"), await Seal(archiving, Now.AddDays(-20), "b", "y")];
            await archiving.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct);
        }

        // Room for either segment, not both.
        using var store = Open(maxQueryBytes: segments.Max(s => s.Bytes) + 1);
        await Day(store, segments[0]);
        await Day(store, segments[1]);
        var downloads = _archive.Downloads;

        var error = await Assert.ThrowsAsync<ArchivedDataLimitException>(() => store.AggregateAsync(
            new EventAggregation { Query = TqlParser.ParseAggregate("select count(*)"), Limit = 10 }, Ct));

        Assert.IsAssignableFrom<QueryTooLargeException>(error);
        Assert.Equal(segments.Sum(s => s.Bytes), error.Bytes);
        Assert.Contains("Storage:Archive:MaxQueryBytes", error.Message, StringComparison.Ordinal);
        Assert.Contains("shorter time range", error.Message, StringComparison.Ordinal);
        Assert.Equal(downloads, _archive.Downloads);

        // Retention isn't limited by it (it bounds its own downloads by the cache): it reads both, and removes service a.
        var policy = new RetentionPolicy(TimeSpan.FromDays(90), null) { EventRules = [new RetentionRule(TqlParser.Parse("@Service = 'a'"), TimeSpan.FromDays(10))] };
        Assert.Equal(1, (await store.ApplyRetentionAsync(policy, Now, Ct)).SegmentsDeleted);
        Assert.Equal([segments[1].Id], (await store.ListSegmentsAsync(Ct)).Select(s => s.Id));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    public async Task A_rollup_builds_over_more_archived_data_than_a_query_may_read_a_cache_full_at_a_time(int intervalHours)
    {
        var day = new DateTimeOffset(Now.AddDays(-30).UtcDateTime.Date, TimeSpan.Zero);
        AggregateResult expected;
        var query = TqlParser.ParseAggregate("select count(*), sum(Bytes), min(Bytes), max(Bytes) group by @Service order by @Service");
        using (var archiving = Open())
        {
            for (var i = 0; i < 4; i++)
            {
                var at = day.AddHours(i + 1);
                var service = i % 2 == 0 ? "alpha" : "beta";
                await archiving.AppendAsync(
                    [.. Enumerable.Range(0, 3).Select(m => Event(at.AddMinutes(m), service, $"hour {i}") with
                    {
                        Attributes = new Dictionary<string, JsonElement> { ["Bytes"] = JsonSerializer.SerializeToElement((i * 10) + m) },
                    })],
                    Ct);
                await archiving.SealAsync(Ct);
            }

            Assert.Equal(4, (await archiving.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct)).SegmentsArchived);
            expected = await archiving.AggregateAsync(new EventAggregation { Query = query, Limit = 10 }, Ct);
            Assert.Equal(2, expected.Rows.Count);
        }

        // A cache of one byte and a query limit of one: the day is written a bucket at a time, past the query limit (and a
        // day's bucket a segment at a time).
        using var store = Open(cacheBytes: 1, maxQueryBytes: 1);
        var cache = Path.Combine(_dataPath, "archive-cache");
        var mostOnDisk = 0;
        _archive.BeforeDownload = (_, _) =>
        {
            mostOnDisk = Math.Max(mostOnDisk, CachedFiles(cache));
            return Task.CompletedTask;
        };
        var downloads = _archive.Downloads;
        var shape = RollupShape.Parse("select count(*), sum(Bytes), min(Bytes), max(Bytes) group by @Service", TimeSpan.FromHours(intervalHours));
        var key = Guid.NewGuid();
        await store.StartRollupAsync(key, shape.Signature, day, DateTimeOffset.UtcNow, cancellationToken: Ct);

        await store.WriteRollupAsync(new RollupWrite(key, shape, day, day.AddDays(1), Advance: true), Ct);

        Assert.Equal(day.AddDays(1), (await store.ListRollupsAsync(Ct))[key].Watermark);
        Assert.Equal(downloads + 4, _archive.Downloads);
        Assert.True(mostOnDisk <= 1, $"{mostOnDisk} archived segments were on disk at once.");
        var result = await store.AggregateRollupAsync(
            new RollupAggregation
            {
                Key = key,
                Match = RollupMatcher.Match(query, shape)!,
                Events = new EventAggregation { Query = query, From = day, To = day.AddDays(1), Limit = 10 },
                RowsFrom = day,
                RowsTo = day.AddDays(1),
            },
            Ct);
        Assert.Equal(expected.Rows, result.Rows);
    }

    // Segments archived while a rollup build reads a cacheful at a time are read from their local files (kept while it
    // runs), as they were listed: the build downloads only what it was sized for.
    [Fact]
    public async Task A_rollup_build_reads_segments_archived_meanwhile_from_their_local_files()
    {
        var day = new DateTimeOffset(Now.AddDays(-30).UtcDateTime.Date, TimeSpan.Zero);
        var query = TqlParser.ParseAggregate("select count(*) group by @Service order by @Service");
        AggregateResult expected;
        using (var archiving = Open())
        {
            // The later two hours archived, the earlier two local (read last: segments are read newest first).
            foreach (var i in new[] { 2, 3, 0, 1 })
            {
                if (i == 0)
                {
                    Assert.Equal(2, (await archiving.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct)).SegmentsArchived);
                }

                await archiving.AppendAsync([.. Enumerable.Range(0, 3).Select(m => Event(day.AddHours(i + 1).AddMinutes(m), i % 2 == 0 ? "alpha" : "beta", $"hour {i}"))], Ct);
                await archiving.SealAsync(Ct);
            }

            expected = await archiving.AggregateAsync(new EventAggregation { Query = query, Limit = 10 }, Ct);
        }

        // Two archived segments, a cacheful each, then the two local ones, archived as the first download starts.
        using var store = Open(cacheBytes: 1, maxQueryBytes: 1);
        var archivedMeanwhile = -1;
        _archive.BeforeDownload = async (_, _) =>
        {
            if (archivedMeanwhile < 0)
            {
                archivedMeanwhile = 0;
                archivedMeanwhile = (await store.ArchiveAsync(Before, RetentionPolicy.KeepForever, Now, Ct)).SegmentsArchived;
            }
        };
        var downloads = _archive.Downloads;
        var shape = RollupShape.Parse("select count(*) group by @Service", TimeSpan.FromHours(1));
        var key = Guid.NewGuid();
        await store.StartRollupAsync(key, shape.Signature, day, DateTimeOffset.UtcNow, cancellationToken: Ct);

        await store.WriteRollupAsync(new RollupWrite(key, shape, day, day.AddDays(1), Advance: true), Ct);

        Assert.Equal(2, archivedMeanwhile);
        Assert.Equal(downloads + 2, _archive.Downloads);
        var result = await store.AggregateRollupAsync(
            new RollupAggregation
            {
                Key = key,
                Match = RollupMatcher.Match(query, shape)!,
                Events = new EventAggregation { Query = query, From = day, To = day.AddDays(1), Limit = 10 },
                RowsFrom = day,
                RowsTo = day.AddDays(1),
            },
            Ct);
        Assert.Equal(expected.Rows, result.Rows);
    }

    [Fact]
    public async Task A_pass_that_fails_part_way_still_counts_what_it_did()
    {
        using var store = Open();
        await Seal(store, Now.AddDays(-30), "alpha", "first");
        await Seal(store, Now.AddDays(-20), "alpha", "second");
        var uploads = 0;
        store.ArchiveStep = step => Assert.False(step == "uploading" && ++uploads == 2, "crash");
        var counted = ArchiveResult.None;

        await Assert.ThrowsAnyAsync<Exception>(() => store.ArchiveAsync(
            Before, RetentionPolicy.KeepForever, Now, r => counted = counted with
            {
                SegmentsArchived = counted.SegmentsArchived + r.SegmentsArchived,
                BytesArchived = counted.BytesArchived + r.BytesArchived,
                ObjectsDeleted = counted.ObjectsDeleted + r.ObjectsDeleted,
            },
            Ct));

        var archived = (await store.ListSegmentsAsync(Ct)).Single(s => s.ArchiveKey is not null);
        Assert.Equal((1, archived.Bytes, 0), (counted.SegmentsArchived, counted.BytesArchived, counted.ObjectsDeleted));
    }

    private static RetentionPolicy DebugFor(int days) => new(TimeSpan.FromDays(90), null)
    {
        EventRules = [new RetentionRule(TqlParser.Parse("@Level = 'Debug'"), TimeSpan.FromDays(days))],
    };

    /// <summary>Downloaded segments in the cache folder (not downloads in progress).</summary>
    private static int CachedFiles(string cache) =>
        Directory.Exists(cache) ? Directory.EnumerateFiles(cache, "*.parquet", SearchOption.AllDirectories).Count() : 0;

    private DuckDbEventStore Open(long cacheBytes = ArchiveOptions.DefaultCacheBytes, long? maxQueryBytes = null)
    {
        var store = DuckDbEventStore.Open(_dataPath);
        store.UseArchive(_archive, Prefix, cacheBytes, maxQueryBytes);
        return store;
    }

    private string Local(string relativePath) => Path.Combine(_dataPath, relativePath);

    /// <summary>Everything a few reads return, as text: a search, an aggregate and a per-service count.</summary>
    private static async Task<IReadOnlyList<string>> Snapshot(DuckDbEventStore store)
    {
        var lines = (await SearchAll(store)).Select(e => $"{e.Id} {e.Timestamp:O} {e.Service} {e.Message}").ToList();
        var aggregate = await store.AggregateAsync(
            new EventAggregation { Query = TqlParser.ParseAggregate("select count(*) group by @Service"), Limit = 100 }, Ct);
        lines.AddRange(aggregate.Rows.Select(r => string.Join(',', r)).Order(StringComparer.Ordinal));
        return lines;
    }

    private static async Task<IReadOnlyList<LogEvent>> SearchAll(DuckDbEventStore store) =>
        await store.SearchAsync(new EventSearch { Limit = EventSearch.MaxLimit }, Ct);

    /// <summary>The events of <paramref name="segment"/>'s range.</summary>
    private static async Task Day(DuckDbEventStore store, SegmentInfo segment) =>
        Assert.Equal(3, (await store.SearchAsync(new EventSearch { From = segment.MinTimestamp, To = segment.MaxTimestamp.AddSeconds(1), Limit = 100 }, Ct)).Count);

    private static async Task<SegmentInfo> Seal(DuckDbEventStore store, DateTimeOffset at, string service, string message)
    {
        await store.AppendAsync([Event(at, service, message), Event(at.AddMinutes(1), service, message), Event(at.AddMinutes(2), service, message)], Ct);
        return (await store.SealAsync(Ct))!;
    }

    private static LogEvent Event(DateTimeOffset timestamp, string service, string message, string level = LogLevels.Information) => new()
    {
        Id = Guid.CreateVersion7(timestamp),
        Timestamp = timestamp,
        IngestedAt = timestamp,
        Level = level,
        MessageTemplate = message,
        Message = message,
        TemplateHash = 1,
        Service = service,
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

/// <summary>Tiered storage in the server: settings checked at startup, the archive job, queries over the API.</summary>
public sealed class ArchiveServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Enabled", "true", "Storage:Archive:Enabled needs Storage:Archive:Bucket.")]
    [InlineData("After", "00:30:00", "Storage:Archive:After must be at least 01:00:00.")]
    [InlineData("Interval", "00:00:00", "Storage:Archive:Interval must be positive.")]
    [InlineData("StallTimeout", "00:00:05", "Storage:Archive:StallTimeout must be at least 00:00:10.")]
    [InlineData("CacheBytes", "-1", "Storage:Archive:CacheBytes can't be negative.")]
    [InlineData("ServiceUrl", "ftp://storage.internal", "Storage:Archive:ServiceUrl must be an http or https URL.")]
    [InlineData("ServiceUrl", "https://key:secret@storage.internal:9000", "Storage:Archive:ServiceUrl must not hold a user name or password")]
    [InlineData("ServiceUrl", "https://@storage.internal", "Storage:Archive:ServiceUrl must not hold a user name or password")]
    [InlineData("MaxQueryBytes", "0", "Storage:Archive:MaxQueryBytes must be positive")]
    [InlineData("AccessKeyId", "key", "Storage:Archive:AccessKeyId and SecretAccessKey go together.")]
    public void Invalid_settings_stop_the_server(string key, string value, string message)
    {
        var options = new StorageOptions();
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [$"Archive:{key}"] = value })
            .Build()
            .Bind(options);

        var result = new TellTail.Server.ArchiveOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(message, result.FailureMessage, StringComparison.Ordinal);
        Assert.False(new TellTail.Server.ArchiveOptionsValidator().Validate(null, new StorageOptions()).Failed);
    }

    [Fact]
    public void ClickHouse_users_are_pointed_at_its_own_tiered_storage()
    {
        var options = new StorageOptions { Provider = "ClickHouse", Archive = { Enabled = true, Bucket = "b" } };

        var result = new TellTail.Server.ArchiveOptionsValidator().Validate(null, options);

        Assert.Contains("ClickHouse's own tiered storage", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void After_a_cutover_switched_to_ClickHouse_archiving_is_refused_too()
    {
        // Storage:Provider unset (Embedded by default), but a cutover made the server run on ClickHouse.
        var options = new StorageOptions { Archive = { Enabled = true, Bucket = "b" } };

        var result = new TellTail.Server.ArchiveOptionsValidator(StorageOptions.ClickHouseProvider).Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("switched by a migration's cutover", result.FailureMessage, StringComparison.Ordinal);
        Assert.False(new TellTail.Server.ArchiveOptionsValidator(StorageOptions.EmbeddedProvider).Validate(null, options).Failed);
    }

    [Fact]
    public async Task A_page_needing_more_archived_data_than_allowed_says_so()
    {
        var archive = new FakeSegmentArchive();
        await using var server = TellTailFactory.With(
            new Dictionary<string, string>
            {
                ["Storage:Archive:Enabled"] = "true",
                ["Storage:Archive:Bucket"] = "bucket",
                ["Storage:Archive:After"] = "2.00:00:00",
                ["Storage:Archive:MaxQueryBytes"] = "1",
            },
            s => s.AddSingleton<ISegmentArchive>(archive));
        var client = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var old = DateTimeOffset.UtcNow.AddDays(-10);
        await store.AppendAsync(
            [new LogEvent { Id = Guid.CreateVersion7(), Timestamp = old, IngestedAt = old, Level = LogLevels.Warning, MessageTemplate = "Disk low", Message = "Disk low", TemplateHash = 7, Service = "db" }],
            Ct);
        await store.SealAsync(Ct);
        await server.Services.GetRequiredService<TellTail.Server.SegmentArchiver>().RunAsync(Ct);

        var response = await client.GetAsync("/api/events", Ct);

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        Assert.Equal("range_too_large", problem.GetProperty("code").GetString());
        Assert.Contains("Storage:Archive:MaxQueryBytes", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, archive.Downloads);
    }

    [Fact]
    public async Task Startup_fails_on_invalid_archive_settings()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Storage:Archive:Enabled"] = "true" });

        var error = Assert.ThrowsAny<Exception>(() => server.CreateClient());

        Assert.Contains("Storage:Archive:Enabled needs Storage:Archive:Bucket.", Flatten(error), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_archive_job_moves_old_segments_and_the_api_still_reads_them()
    {
        var archive = new FakeSegmentArchive();
        await using var server = TellTailFactory.With(
            new Dictionary<string, string>
            {
                ["Storage:Archive:Enabled"] = "true",
                ["Storage:Archive:Bucket"] = "bucket",
                ["Storage:Archive:Prefix"] = "/nodes/one",
                ["Storage:Archive:After"] = "2.00:00:00",
            },
            s => s.AddSingleton<ISegmentArchive>(archive));
        var client = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var old = DateTimeOffset.UtcNow.AddDays(-10);
        await store.AppendAsync(
            [new LogEvent { Id = Guid.CreateVersion7(), Timestamp = old, IngestedAt = old, Level = LogLevels.Warning, MessageTemplate = "Disk low", Message = "Disk low", TemplateHash = 7, Service = "db" }],
            Ct);
        await store.SealAsync(Ct);
        await store.AppendAsync(
            [new LogEvent { Id = Guid.CreateVersion7(), Timestamp = DateTimeOffset.UtcNow, IngestedAt = DateTimeOffset.UtcNow, Level = LogLevels.Information, MessageTemplate = "Fine", Message = "Fine", TemplateHash = 8, Service = "db" }],
            Ct);
        await store.SealAsync(Ct);

        await server.Services.GetRequiredService<TellTail.Server.SegmentArchiver>().RunAsync(Ct);

        var segments = await store.ListSegmentsAsync(Ct);
        Assert.Equal(["nodes/one/" + segments.Single(s => s.MinTimestamp < DateTimeOffset.UtcNow.AddDays(-2)).Path], archive.Objects.Keys);
        Assert.Single(segments, s => s.ArchiveKey is null);

        var page = await client.GetStringAsync("/api/events?filter=" + Uri.EscapeDataString("@Level = 'Warning'"), Ct);
        Assert.Contains("Disk low", page, StringComparison.Ordinal);
        Assert.Equal(1, store.ArchiveCache!.Misses);
    }

    [Fact]
    public async Task Uploads_send_a_plain_body_with_its_content_md5()
    {
        // A raw TCP endpoint that records each request's head and answers 200.
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var heads = new System.Collections.Concurrent.ConcurrentQueue<(string Head, long Body)>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var serving = Task.Run(() => ServeAsync(listener, heads, stop.Token), CancellationToken.None);

        var directory = Directory.CreateTempSubdirectory("telltail-s3-").FullName;
        try
        {
            var file = Path.Combine(directory, "segment.parquet");
            var content = Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray();
            await File.WriteAllBytesAsync(file, content, Ct);
            var md5 = System.Security.Cryptography.MD5.HashData(content);
            using var archive = new TellTail.Server.S3SegmentArchive(new ArchiveOptions
            {
                Bucket = "bucket",
                ServiceUrl = $"http://127.0.0.1:{port}",
                ForcePathStyle = true,
                AccessKeyId = "key",
                SecretAccessKey = "secret",
            });

            await archive.UploadAsync("telltail/segment.parquet", file, md5, Ct);

            var (head, body) = Assert.Single(heads);
            var lines = head.Split("\r\n");
            string? Header(string name) =>
                lines.Skip(1).Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => p[1].Trim()).SingleOrDefault();

            Assert.Matches(@"^PUT /bucket/telltail/segment.parquet[ ?]", lines[0]);
            Assert.Equal(Convert.ToBase64String(md5), Header("Content-MD5"));
            Assert.Equal("5000", Header("Content-Length"));
            Assert.Equal(5000, body);
            Assert.DoesNotContain("aws-chunked", head, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("STREAMING-", Header("x-amz-content-sha256") ?? "", StringComparison.Ordinal);
            Assert.Null(Header("x-amz-decoded-content-length"));
            Assert.Null(Header("x-amz-trailer"));
            Assert.Null(Header("x-amz-sdk-checksum-algorithm"));
            Assert.DoesNotContain(lines, l => l.StartsWith("x-amz-checksum-", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await serving.ContinueWith(_ => { }, TaskScheduler.Default);
            Directory.Delete(directory, recursive: true);
        }

        static async Task ServeAsync(System.Net.Sockets.TcpListener listener, System.Collections.Concurrent.ConcurrentQueue<(string, long)> heads, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                var stream = client.GetStream();
                var buffer = new byte[1 << 16];
                var received = new List<byte>();
                int end;
                while ((end = IndexOf(received, "\r\n\r\n"u8)) < 0)
                {
                    var n = await stream.ReadAsync(buffer, token);
                    if (n == 0)
                    {
                        return;
                    }

                    received.AddRange(buffer.AsSpan(0, n));
                }

                var head = System.Text.Encoding.Latin1.GetString([.. received.Take(end)]);
                long body = received.Count - end - 4;
                var length = head.Split("\r\n").Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    .Select(p => long.Parse(p[1].Trim(), System.Globalization.CultureInfo.InvariantCulture)).FirstOrDefault();
                if (head.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
                {
                    await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), token);
                }

                while (body < length)
                {
                    var n = await stream.ReadAsync(buffer, token);
                    if (n == 0)
                    {
                        break;
                    }

                    body += n;
                }

                heads.Enqueue((head, body));
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nETag: \"etag\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
                await stream.FlushAsync(token);
            }
        }

        static int IndexOf(List<byte> bytes, ReadOnlySpan<byte> value) => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(bytes).IndexOf(value);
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
