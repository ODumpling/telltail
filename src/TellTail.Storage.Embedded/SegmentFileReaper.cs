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
/// A long reader that knows which files it needs (an event data snapshot, which copies them one by one) holds a
/// <see cref="Pin"/> instead: taken while it is still entered (so none of them can have been deleted), it keeps only
/// the files it names, each until it is released, and lets every other retired file go.
/// Only files inside the data folder are ever deleted, and never through a link (a symbolic link or junction on the way).
/// </remarks>
internal sealed class SegmentFileReaper(string dataPath, Action<string>? archivedDue = null)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<long, int> _active = [];
    private readonly List<(long Epoch, string Path)> _retired = [];
    private readonly List<(long Epoch, string Path)> _retiredArchived = [];
    private readonly List<Pin> _pins = [];
    private readonly string _folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataPath));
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

    /// <summary>
    /// Keeps the files <paramref name="relativePaths"/> names (local, or archived by their cataloged path) until each is
    /// released or the pin is disposed. Take it while entered (<see cref="Enter"/>), from the catalog read since.
    /// </summary>
    public Pin Hold(IEnumerable<string> relativePaths)
    {
        var pin = new Pin(this, relativePaths, dataPath);
        lock (_gate)
        {
            _pins.Add(pin);
        }

        return pin;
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

            // A path outside the data folder (a damaged or crafted catalog) is never deleted.
            _retired.AddRange(relativePaths.Select(p => Path.GetFullPath(p, dataPath))
                .Where(p => DuckDbEventStore.IsInside(_folder, p) && !string.Equals(Path.TrimEndingDirectorySeparator(p), _folder, DuckDbEventStore.PathComparison))
                .Select(p => (_epoch, p)));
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
            due = _retired.Where(r => r.Epoch <= oldestReader && !_pins.Any(p => p.HoldsFile(r.Path))).ToList();
            dueArchived = _retiredArchived.Where(r => r.Epoch <= oldestReader && !_pins.Any(p => p.HoldsArchived(r.Path))).ToList();
            if (due.Count == 0 && dueArchived.Count == 0)
            {
                return;
            }

            _retired.RemoveAll(due.Contains);
            _retiredArchived.RemoveAll(dueArchived.Contains);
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
        var failed = due.Where(r => !IsFramesFile(r.Path) && !TryDelete(_folder, r.Path)).ToList();
        failed.AddRange(due.Where(r => IsFramesFile(r.Path) && (Path.Exists(Path.ChangeExtension(r.Path, ".parquet")) || !TryDelete(_folder, r.Path))));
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

    private static bool TryDelete(string folder, string path)
    {
        // Through a link the file may be anywhere: leave it (an uncataloged file there is harmless).
        if (DuckDbEventStore.HasLink(folder, path))
        {
            return true;
        }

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

    /// <summary>Files kept for a long reader (<see cref="Hold"/>), each until released.</summary>
    public sealed class Pin : IDisposable
    {
        private readonly SegmentFileReaper _reaper;
        private readonly HashSet<string> _relative;
        private readonly HashSet<string> _full;
        private readonly string _dataPath;

        internal Pin(SegmentFileReaper reaper, IEnumerable<string> relativePaths, string dataPath)
        {
            _reaper = reaper;
            _dataPath = dataPath;
            _relative = new HashSet<string>(relativePaths, StringComparer.Ordinal);
            _full = new HashSet<string>(_relative.Select(p => Path.GetFullPath(p, dataPath)), StringComparer.Ordinal);
        }

        /// <summary>Stops keeping the file <paramref name="relativePath"/>: it is deleted now if it was retired meanwhile.</summary>
        public void Release(string relativePath)
        {
            lock (_reaper._gate)
            {
                if (!_relative.Remove(relativePath))
                {
                    return;
                }

                _full.Remove(Path.GetFullPath(relativePath, _dataPath));
            }

            _reaper.DeleteUnreferenced();
        }

        public void Dispose()
        {
            lock (_reaper._gate)
            {
                if (!_reaper._pins.Remove(this))
                {
                    return;
                }

                _relative.Clear();
                _full.Clear();
            }

            _reaper.DeleteUnreferenced();
        }

        // Called under the reaper's lock.
        internal bool HoldsFile(string fullPath) => _full.Contains(fullPath);

        internal bool HoldsArchived(string relativePath) => _relative.Contains(relativePath);
    }
}
