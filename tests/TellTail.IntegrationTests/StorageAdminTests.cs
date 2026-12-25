using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Profiles;
using TellTail.Core.Storage;
using TellTail.Core.Traces;
using TellTail.Data.Users;
using TellTail.Storage.Embedded;
using static TellTail.Server.StorageAdminEndpoints;

namespace TellTail.IntegrationTests;

/// <summary><c>GET /api/admin/storage</c>: totals, hot table and segment list, checked against the files on disk.</summary>
public sealed class StorageAdminTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-storage-admin-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Empty_store_reports_no_rows_or_segments()
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);

        var storage = await Get(server.CreateAuthenticatedClient());

        Assert.Equal(0, storage.TotalRows);
        Assert.Equal(0, storage.HotRows);
        Assert.Equal(0, storage.SegmentCount);
        Assert.Empty(storage.Segments);
        Assert.Equal(HotFileBytes(), storage.HotBytes);
        Assert.Equal(storage.HotBytes, storage.TotalBytes);
        Assert.Equal((0L, 0L, 0), (storage.Spans.TotalRows, storage.Spans.HotRows, storage.Spans.SegmentCount));
        Assert.Empty(storage.Spans.Segments);
    }

    // #280 r3, r4: a profile segment's frames file deleted by hand (its frames read as unknown) is listed where an operator
    // looks, by its path, and no longer once restored. A viewer sees it too.
    [Fact]
    public async Task Lists_the_frames_files_profile_segments_are_missing()
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var client = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var segments = new List<SegmentInfo>();
        foreach (var name in new[] { "a", "b" })
        {
            await store.AppendAsync([Profile(at, name)], Ct);
            segments.Add((await store.SealProfilesAsync(Ct))!);
        }

        var storage = await Get(client);
        Assert.Equal(2, storage.Profiles.SegmentCount);
        Assert.Empty(storage.Profiles.MissingFramesFiles);

        var frames = Path.Combine(_dataPath, segments[1].Frames!);
        File.Move(frames, frames + ".away");
        Assert.Equal([segments[1].Frames!], (await Get(client)).Profiles.MissingFramesFiles);
        Assert.Equal([segments[1].Frames!], (await Get(server.CreateAuthenticatedClient(Role.Viewer))).Profiles.MissingFramesFiles);

        File.Move(frames + ".away", frames);
        Assert.Empty((await Get(client)).Profiles.MissingFramesFiles);
    }

    // #303: profile segments' frames files count on their own, in the profiles' total and the store's.
    [Fact]
    public async Task Counts_profile_segments_frames_files_beside_them()
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        foreach (var name in new[] { "a", "b" })
        {
            await store.AppendAsync([Profile(DateTimeOffset.UtcNow.AddMinutes(-5), name)], Ct);
            await store.SealProfilesAsync(Ct);
        }

        var storage = await Get(server.CreateAuthenticatedClient());

        Assert.Equal(FileBytes(DuckDbEventStore.ProfileSegmentsFolder, ".parquet"), storage.Profiles.SegmentBytes);
        Assert.True(storage.Profiles.SidecarBytes > 0);
        Assert.Equal(FileBytes(DuckDbEventStore.ProfileSegmentsFolder, DuckDbEventStore.FramesExtension), storage.Profiles.SidecarBytes);
        Assert.Equal(storage.Profiles.SegmentBytes + storage.Profiles.SidecarBytes, storage.Profiles.TotalBytes);
        Assert.Equal(storage.HotBytes + storage.Profiles.TotalBytes, storage.TotalBytes);
    }

    // #356: rollup buckets sealed out of the hot database count as rollup bytes, in the store's total.
    [Fact]
    public async Task Counts_rollup_segment_files()
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var client = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        Assert.Equal(0, (await Get(client)).RollupBytes);

        var shape = TellTail.Query.Rollups.RollupShape.Parse("select count(*) group by @Service", TimeSpan.FromHours(1));
        var key = Guid.NewGuid();
        var start = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await store.StartRollupAsync(key, shape.Signature, start, cancellationToken: Ct);
        var states = string.Join(", ", Enumerable.Repeat("1.0", shape.States.Count));
        await store.RunSqlForBenchmarksAsync(
            $"INSERT INTO rollup_rows SELECT '{key:D}'::UUID, '2025-01-01 00:00:00+00'::TIMESTAMPTZ + to_hours(h), ['api'], []::DOUBLE[], [{states}] FROM range(72) t(h)", Ct);
        await store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct);

        var files = await store.ListRollupSegmentsAsync(key, Ct);
        Assert.NotEmpty(files);
        var storage = await Get(client);
        Assert.Equal(files.Sum(f => f.Bytes), storage.RollupBytes);
        Assert.Equal(FileBytes(DuckDbEventStore.RollupSegmentsFolder, ".parquet"), storage.RollupBytes);
        Assert.Equal(storage.HotBytes + storage.RollupBytes, storage.TotalBytes);
    }

    // #312: profile segments written in row groups cut below the default are counted with their bytes (part of the segments'),
    // and each lists its row group size; one not cut lists none. A viewer sees them too.
    [Fact]
    public async Task Counts_profile_segments_cut_into_smaller_row_groups()
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        store.RowGroupIdBytes = 1_000; // 1,968 frames of 2-bit indices: groups of 2,048 two-frame stacks
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        foreach (var batch in Enumerable.Range(0, 5_000).Chunk(1_000))
        {
            await store.AppendAsync([.. batch.Select(_ => Profile(at, "deep"))], Ct);
        }

        var cut = (await store.SealProfilesAsync(Ct))!;
        await store.AppendAsync([Profile(at, "shallow")], Ct);
        var whole = (await store.SealProfilesAsync(Ct))!;
        Assert.Equal((2_048, (int?)null), (cut.RowGroupRows, whole.RowGroupRows));

        foreach (var client in new[] { server.CreateAuthenticatedClient(), server.CreateAuthenticatedClient(Role.Viewer) })
        {
            var storage = await Get(client);
            Assert.Equal((2, 1, cut.Bytes), (storage.Profiles.SegmentCount, storage.Profiles.CutSegmentCount, storage.Profiles.CutSegmentBytes));
            Assert.Equal(cut.Bytes + whole.Bytes, storage.Profiles.SegmentBytes);
            Assert.Equal(2_048, Assert.Single(storage.Profiles.Segments, s => s.Id == cut.Id).RowGroupRows);
            Assert.Null(Assert.Single(storage.Profiles.Segments, s => s.Id == whole.Id).RowGroupRows);
        }

        // Left out of the JSON where it is null (the uncut segment, and every other signal's).
        var json = await server.CreateAuthenticatedClient().GetStringAsync("/api/admin/storage", Ct);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(json, "\"rowGroupRows\""));
    }

    // #303 council: a span segment's trace id filter, written as it's archived and kept local, counts as the spans' sidecar
    // bytes, in their total and the store's.
    [Fact]
    public async Task Counts_archived_span_segments_trace_id_filters_beside_them()
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var client = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        store.UseArchive(new FakeSegmentArchive(), "p/", ArchiveOptions.DefaultCacheBytes);
        await store.AppendAsync([Span("0000000000000001"), Span("0000000000000002")], Ct);
        await store.SealSpansAsync(Ct);
        Assert.Equal(0, (await Get(client)).Spans.SidecarBytes);

        Assert.Equal(1, (await store.ArchiveAsync(DateTimeOffset.UtcNow.AddDays(1), RetentionPolicy.KeepForever, DateTimeOffset.UtcNow, Ct)).SegmentsArchived);
        var storage = await Get(client);

        var archived = Assert.Single(storage.Spans.Segments);
        Assert.NotNull(archived.ArchiveKey);
        Assert.NotNull(archived.Bloom);
        Assert.True(storage.Spans.SidecarBytes > 0);
        Assert.Equal(new FileInfo(Path.Combine(_dataPath, archived.Bloom)).Length, storage.Spans.SidecarBytes);
        Assert.Equal(storage.Spans.SegmentBytes + storage.Spans.SidecarBytes, storage.Spans.TotalBytes);
        Assert.Equal(storage.HotBytes + storage.Spans.TotalBytes, storage.TotalBytes);
    }

    [Fact]
    public async Task Reports_span_segments_and_hot_spans_apart_from_events()
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var client = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();

        await Ingest(client, "2026-12-03T10:00:00Z", 2);
        await store.SealAsync(Ct);
        await store.AppendAsync([Span("0000000000000001"), Span("0000000000000002"), Span("0000000000000003")], Ct);
        var spanSegment = (await store.SealSpansAsync(Ct))!;
        await store.AppendAsync([Span("0000000000000004")], Ct);

        var storage = await Get(client);

        Assert.Equal((2L, 0L, 1), (storage.TotalRows, storage.HotRows, storage.SegmentCount));
        Assert.Equal((4L, 1L, 1, 3L), (storage.Spans.TotalRows, storage.Spans.HotRows, storage.Spans.SegmentCount, storage.Spans.SegmentRows));
        Assert.Equal([spanSegment.Id], storage.Spans.Segments.Select(s => s.Id));
        Assert.Equal(new FileInfo(Path.Combine(_dataPath, spanSegment.Path)).Length, storage.Spans.SegmentBytes);
        Assert.Equal(storage.HotBytes + storage.SegmentBytes + storage.SidecarBytes + storage.Spans.SegmentBytes, storage.TotalBytes);
    }

    [Fact]
    public async Task Reports_sealed_segments_and_hot_rows_matching_the_files_on_disk()
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var client = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();

        await Ingest(client, "2026-12-03T10:00:00Z", 3);
        var first = (await store.SealAsync(Ct))!;
        await Ingest(client, "2026-12-03T11:00:00Z", 2);
        var second = (await store.SealAsync(Ct))!;
        await Ingest(client, "2026-12-03T12:00:00Z", 4);

        var storage = await Get(client);

        Assert.Equal(9, storage.TotalRows);
        Assert.Equal(4, storage.HotRows);
        Assert.Equal(2, storage.SegmentCount);
        Assert.Equal(5, storage.SegmentRows);

        // Newest data first; rows, time range and bytes as cataloged and as on disk.
        Assert.Equal([second.Id, first.Id], storage.Segments.Select(s => s.Id));
        var newest = storage.Segments[0];
        Assert.Equal(2, newest.Rows);
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T11:00:00Z"), newest.MinTimestamp);
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T11:00:01Z"), newest.MaxTimestamp);
        Assert.Equal(3, storage.Segments[1].Rows);
        foreach (var segment in storage.Segments)
        {
            Assert.Equal(new FileInfo(Path.Combine(_dataPath, segment.Path)).Length, segment.Bytes);
        }

        Assert.Equal(FileBytes(DuckDbEventStore.SegmentsFolder, ".parquet"), storage.SegmentBytes);

        // #303: their token filters on their own, in the total too.
        Assert.True(storage.SidecarBytes > 0);
        Assert.Equal(FileBytes(DuckDbEventStore.SegmentsFolder, DuckDbEventStore.BloomExtension), storage.SidecarBytes);
        Assert.Equal(HotFileBytes(), storage.HotBytes);
        Assert.Equal(storage.HotBytes + storage.SegmentBytes + storage.SidecarBytes, storage.TotalBytes);
    }

    private static Span Span(string spanId) => new()
    {
        TraceId = "4bf92f3577b34da6a3ce929d0e0e4736",
        SpanId = spanId,
        Name = "work",
        Kind = SpanKinds.Internal,
        Start = DateTimeOffset.Parse("2026-12-03T10:00:00Z"),
        DurationNs = 1000,
        Status = SpanStatuses.Unset,
        // Now, not a fixed date: the background sealer seals hot rows ingested more than Storage:Seal:Interval ago.
        IngestedAt = DateTimeOffset.UtcNow,
    };

    private static ProfileSample Profile(DateTimeOffset at, string frame) => new()
    {
        Timestamp = at,
        EndTime = at,
        Service = "checkout",
        Type = "cpu",
        Unit = "nanoseconds",
        Stack = ["main", frame],
        Value = 1,
        ProfileId = frame,
        IngestedAt = DateTimeOffset.UtcNow,
    };

    private long HotFileBytes() =>
        new[] { DuckDbEventStore.FileName, DuckDbEventStore.FileName + ".wal" }
            .Select(name => new FileInfo(Path.Combine(_dataPath, name)))
            .Sum(file => file.Exists ? file.Length : 0);

    /// <summary>The bytes of the files ending in <paramref name="extension"/> under <paramref name="folder"/> (relative).</summary>
    private long FileBytes(string folder, string extension) =>
        Directory.EnumerateFiles(Path.Combine(_dataPath, folder), "*" + extension, SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

    private static async Task<StorageDto> Get(HttpClient client) =>
        (await client.GetFromJsonAsync<StorageDto>("/api/admin/storage", Ct))!;

    private static async Task Ingest(HttpClient client, string start, int count)
    {
        var t0 = DateTimeOffset.Parse(start);
        var batch = Enumerable.Range(0, count).Select(i => new { message = $"row {i}", timestamp = t0.AddSeconds(i) });
        (await client.PostAsJsonAsync("/api/ingest/json", batch, Ct)).EnsureSuccessStatusCode();
    }
}
