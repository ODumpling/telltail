namespace TellTail.Storage.Embedded;

/// <summary>
/// Deletes segment files dropped from the catalog once no query can still be reading them.
/// </summary>
/// <remarks>
/// A query enters before it reads the catalog and exits when it has finished with the files. Retiring
/// files (after their catalog rows are gone) starts a new epoch: the files are deleted once every query
/// that entered in an earlier epoch, and so may have listed them, has exited. Later queries can't list
/// them. A delete that fails (on Windows a file open elsewhere can't be deleted) is retried on the next
/// exit or retire; files still left at shutdown are uncataloged, so the next open deletes them.
/// </remarks>
internal sealed class SegmentFileReaper(string dataPath)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<long, int> _active = [];
    private readonly List<(long Epoch, string Path)> _retired = [];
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
    public void Retire(IEnumerable<string> relativePaths)
    {
        lock (_gate)
        {
            _epoch++;
            _retired.AddRange(relativePaths.Select(p => (_epoch, Path.GetFullPath(p, dataPath))));
        }

        DeleteUnreferenced();
    }

    /// <summary>Deletes the retired files no running query can be reading; keeps the ones that fail.</summary>
    public void DeleteUnreferenced()
    {
        List<(long Epoch, string Path)> due;
        lock (_gate)
        {
            var oldestReader = _active.Count == 0 ? long.MaxValue : _active.Keys.Min();
            due = _retired.Where(r => r.Epoch <= oldestReader).ToList();
            if (due.Count == 0)
            {
                return;
            }

            _retired.RemoveAll(r => r.Epoch <= oldestReader);
        }

        var failed = due.Where(r => !TryDelete(r.Path)).ToList();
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

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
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
