using System.Diagnostics;
using System.Globalization;
using TellTail.Migration.Events;

namespace TellTail.IntegrationTests;

/// <summary>
/// The event migration's state file and its lists of placeholder frame ids (#348), without ClickHouse: what a copy that
/// stored many frames as placeholders costs each checkpoint, and states an earlier build wrote.
/// </summary>
public sealed class EventMigrationStateTests : IDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-30T10:00:00Z", CultureInfo.InvariantCulture);

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-migration-state-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public void A_list_of_placeholder_frames_reads_back_in_order_and_is_checked()
    {
        Assert.Null(PlaceholderFrameList.Write(_dataPath, []));

        var list = PlaceholderFrameList.Write(_dataPath, [42UL, ulong.MaxValue, 7UL, 42UL])!;
        Assert.Equal(3, list.Count);
        Assert.Equal([7UL, 42UL, ulong.MaxValue], list.Read(_dataPath));
        Assert.Equal(list.Sha256 + ".bin", Path.GetFileName(list.PathIn(_dataPath)));
        Assert.True(File.Exists(Path.Combine(_dataPath, "migration", "placeholders", list.Sha256 + ".bin")));

        // The same ids are the same file; others another.
        Assert.Equal(list, PlaceholderFrameList.Write(_dataPath, [ulong.MaxValue, 42UL, 7UL]));
        Assert.NotEqual(list.Sha256, PlaceholderFrameList.Write(_dataPath, [7UL, 42UL])!.Sha256);

        // Damaged (another content, or cut short) or missing: never read as another list.
        var path = list.PathIn(_dataPath);
        var bytes = File.ReadAllBytes(path);
        bytes[3] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert.Contains("is damaged", Assert.Throws<InvalidDataException>(() => list.Read(_dataPath)).Message);
        File.WriteAllBytes(path, bytes[..16]);
        Assert.Contains("is damaged", Assert.Throws<InvalidDataException>(() => list.Read(_dataPath)).Message);

        // Written again over a damaged one.
        Assert.Equal(list, PlaceholderFrameList.Write(_dataPath, [7UL, 42UL, ulong.MaxValue]));
        Assert.Equal([7UL, 42UL, ulong.MaxValue], list.Read(_dataPath));

        File.Delete(path);
        Assert.Contains("can't be read", Assert.Throws<InvalidDataException>(() => list.Read(_dataPath)).Message);

        // A hash edited by hand names no file (never one outside the folder).
        Assert.Contains("isn't a SHA-256", Assert.Throws<InvalidDataException>(() => (list with { Sha256 = "../../segments/x" }).Read(_dataPath)).Message);
        Assert.Throws<InvalidDataException>(() => (list with { Sha256 = list.Sha256.ToUpperInvariant() }).PathIn(_dataPath));
        (list with { Sha256 = "../x" }).TryDelete(_dataPath);

        PlaceholderFrameList.DeleteAll(_dataPath);
        Assert.False(Directory.Exists(Path.Combine(_dataPath, PlaceholderFrameList.Folder)));
        PlaceholderFrameList.DeleteAll(_dataPath);
    }

    // The state file is rewritten after every segment: its size, and so each checkpoint's cost, doesn't grow with the
    // frames the copies stored as placeholders (here 100 segments of 20,000 each: some 60 KB, where the ids inline, as
    // before #348, made it some 60 MB, each checkpoint ~100 ms and each read of it by the server ~300 ms).
    [Fact]
    public void Placeholder_frames_leave_the_state_file_small()
    {
        var state = NewState();
        var copied = new Dictionary<string, SegmentCheckpoint>();
        var write = Stopwatch.StartNew();
        for (var segment = 0; segment < 100; segment++)
        {
            var path = $"segments/profiles/seg-{segment}.parquet";
            copied[path] = Checkpoint(path) with { Placeholders = PlaceholderFrameList.Write(_dataPath, Ids(segment, 20_000)) };
            state = state with { Copied = new Dictionary<string, SegmentCheckpoint>(copied) };
            state.Write(_dataPath);
        }

        write.Stop();
        Assert.InRange(new FileInfo(EventMigrationState.PathIn(_dataPath)).Length, 1, 128 * 1024);
        TestContext.Current.SendDiagnosticMessage($"100 checkpoints of 20,000 placeholder frames each: {write.ElapsedMilliseconds} ms");

        var read = EventMigrationState.Read(_dataPath)!;
        Assert.Equal(Ids(57, 20_000).Order(), read.Copied["segments/profiles/seg-57.parquet"].ReadPlaceholderFrames(_dataPath));
        Assert.All(read.Copied.Values, c => Assert.Null(c.PlaceholderFrames));
    }

    // A state the build before #348 wrote, its checkpoints holding the placeholder frame ids themselves, reads as it did,
    // and once its ids are moved out (as opening the migration does) names the same ones, in lists of their own; a
    // checkpoint with none stays so.
    [Fact]
    public void A_state_with_placeholder_frames_inline_reads_and_moves_them_out()
    {
        Directory.CreateDirectory(Path.Combine(_dataPath, "migration"));
        File.WriteAllText(EventMigrationState.PathIn(_dataPath), """
            {
              "phase": "Backfilling",
              "connectionString": "Host=localhost",
              "startedAt": "2026-11-30T10:00:00+00:00",
              "cutOverAt": null,
              "snapshot": [
                "segments/profiles/a.parquet",
                "segments/profiles/b.parquet"
              ],
              "copied": {
                "segments/profiles/a.parquet": {
                  "signal": "profile_samples",
                  "path": "segments/profiles/a.parquet",
                  "rows": 2,
                  "inserted": 2,
                  "copiedAt": "2026-11-30T10:01:00+00:00",
                  "days": [
                    {
                      "day": "2026-11-30",
                      "rows": 2,
                      "hash1": 1,
                      "hash2": 2
                    }
                  ],
                  "printVersion": 3,
                  "placeholderFrames": [
                    5,
                    18446744073709551615
                  ]
                },
                "segments/profiles/b.parquet": {
                  "signal": "profile_samples",
                  "path": "segments/profiles/b.parquet",
                  "rows": 1,
                  "inserted": 1,
                  "copiedAt": "2026-11-30T10:02:00+00:00",
                  "days": null,
                  "printVersion": 3,
                  "placeholderFrames": null
                }
              },
              "format": 1,
              "suspect": [],
              "baseline": null,
              "rollups": {}
            }
            """);

        var old = EventMigrationState.Read(_dataPath)!;
        var a = old.Copied["segments/profiles/a.parquet"];
        Assert.Equal([5UL, ulong.MaxValue], a.ReadPlaceholderFrames(_dataPath));
        Assert.Null(a.Placeholders);
        Assert.Null(old.Copied["segments/profiles/b.parquet"].ReadPlaceholderFrames(_dataPath));

        var moved = old.MovePlaceholderFramesOut(_dataPath);
        moved.Write(_dataPath);
        Assert.DoesNotContain("placeholderFrames\": [", File.ReadAllText(EventMigrationState.PathIn(_dataPath)), StringComparison.Ordinal);
        var read = EventMigrationState.Read(_dataPath)!;
        Assert.Equal(2, read.Copied["segments/profiles/a.parquet"].Placeholders!.Count);
        Assert.Equal([5UL, ulong.MaxValue], read.Copied["segments/profiles/a.parquet"].ReadPlaceholderFrames(_dataPath));
        Assert.Null(read.Copied["segments/profiles/b.parquet"].Placeholders);
        Assert.Equal(a.Days, read.Copied["segments/profiles/a.parquet"].Days);
        Assert.True(read.Copied["segments/profiles/a.parquet"].Fingerprinted);
        Assert.Same(moved, moved.MovePlaceholderFramesOut(_dataPath));
    }

    private static EventMigrationState NewState() =>
        new() { Phase = EventMigrationPhase.Backfilling, ConnectionString = "Host=localhost", StartedAt = T0, Snapshot = [], Format = EventMigrationState.CurrentFormat };

    private static SegmentCheckpoint Checkpoint(string path) =>
        new("profile_samples", path, 1000, 1000, T0, [new SegmentDay(DateOnly.FromDateTime(T0.UtcDateTime), 1000, 1, 2)], SegmentCheckpoint.CurrentPrintVersion);

    private static IEnumerable<ulong> Ids(int segment, int count) =>
        Enumerable.Range(0, count).Select(i => ((ulong)segment << 32 | (uint)i) * 0x9E3779B97F4A7C15UL);
}
