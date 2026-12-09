namespace TellTail.Storage.Embedded;

/// <summary>
/// Deletes segment files dropped from the catalog once no query can still be reading them.
/// </summary>
/// <remarks>
/// A query enters before it reads the catalog and exits when it has finished with the files. Retiring
/// files (after their catalog rows are gone) starts a new epoch: the files are deleted once every query
/// that entered in an earlier epoch, and so may have listed them, has exited. Later queries can't list
/// them. A delete that fails (on Windows a file open elsewhere can't be deleted) is retried on the next
/// exit or retire; files still left at shutdown are uncataloged, so the next open deletes them. A profile segment's
/// frames file is deleted only once its segment file is gone (the reverse of the order they're written in), so no
/// segment file is ever left without its names.
/// Archived segments (in object storage, DuckDbEventStore.Archive.cs) retire the same way, by their path: once no
/// query can be reading one, <c>archivedDue</c> is called with it (the object itself is deleted by the archive job,
/// which finds it in the <c>archive_deletes</c> table).
/// </remarks>
internal sealed class SegmentFileReaper(string dataPath, Action<string>? archivedDue = null)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<long, int> _active = [];
    private readonly List<(long Epoch, string Path)> _retired = [];
    private readonly List<(long Epoch, string Path)> _retiredArchived = [];
    private long _epoch;

    /// <summary>Files retired but not deleted yet.</summary>
    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _retired.Count;
            }
        }
    }

    /// <summary>Registers a query; dispose the result when it no longer reads segment files.</summary>
    public Reader Enter()
    {
        lock (_gate)
        {
            _active[_epoch] = _active.GetValueOrDefault(_epoch) + 1;
            return new Reader(this, _epoch);
        }
    }

    /// <summary>Schedules files (relative to the data folder) whose catalog rows are committed as deleted.</summary>
    public void Retire(IEnumerable<string> relativePaths) => Retire(relativePaths, []);

    /// <summary>
    /// Schedules local files (relative to the data folder) and archived segments (by their cataloged path) whose catalog
    /// rows are committed as deleted, or (local files) as archived.
    /// </summary>
    public void Retire(IEnumerable<string> relativePaths, IEnumerable<string> archivedPaths)
    {
        lock (_gate)
        {
            _epoch++;
            _retired.AddRange(relativePaths.Select(p => (_epoch, Path.GetFullPath(p, dataPath))));
            _retiredArchived.AddRange(archivedPaths.Select(p => (_epoch, p)));
        }

        DeleteUnreferenced();
    }

    /// <summary>Deletes the retired files no running query can be reading; keeps the ones that fail.</summary>
    public void DeleteUnreferenced()
    {
        List<(long Epoch, string Path)> due;
        List<(long Epoch, string Path)> dueArchived;
        lock (_gate)
        {
            var oldestReader = _active.Count == 0 ? long.MaxValue : _active.Keys.Min();
            due = _retired.Where(r => r.Epoch <= oldestReader).ToList();
            dueArchived = _retiredArchived.Where(r => r.Epoch <= oldestReader).ToList();
            if (due.Count == 0 && dueArchived.Count == 0)
            {
                return;
            }

            _retired.RemoveAll(r => r.Epoch <= oldestReader);
            _retiredArchived.RemoveAll(r => r.Epoch <= oldestReader);
        }

        foreach (var (_, path) in dueArchived)
        {
            archivedDue?.Invoke(path);
        }

        // Segment files first, then the frames files whose segment file is gone: a delete of a segment file that fails
        // (retried later) never leaves it without its names, for a reader of segment files (an event migration).
        // An archived segment's leftover local segment file (archived after a crash, its delete at open failing as the file
        // was held) keeps its frames file here too, until an open deletes both: harmless, a small uncataloged file that
        // nothing reads, and the order still holds.
        var failed = due.Where(r => !IsFramesFile(r.Path) && !TryDelete(r.Path)).ToList();
        failed.AddRange(due.Where(r => IsFramesFile(r.Path) && (Path.Exists(Path.ChangeExtension(r.Path, ".parquet")) || !TryDelete(r.Path))));
        if (failed.Count > 0)
        {
            lock (_gate)
            {
                _retired.AddRange(failed);
            }
        }
    }

    private void Exit(long epoch)
    {
        lock (_gate)
        {
            if (--_active[epoch] == 0)
            {
                _active.Remove(epoch);
            }
        }

        DeleteUnreferenced();
    }

    private static bool IsFramesFile(string path) => path.EndsWith(DuckDbEventStore.FramesExtension, StringComparison.Ordinal);

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public readonly struct Reader(SegmentFileReaper reaper, long epoch) : IDisposable
    {
        public void Dispose() => reaper.Exit(epoch);
    }
}
