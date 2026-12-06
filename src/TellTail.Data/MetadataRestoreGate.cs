namespace TellTail.Data;

/// <summary>
/// Keeps this node's background writers (alert evaluations, HTTP check runs) from saving state they read before a
/// metadata restore onto the restored rows. A writer takes <see cref="Generation"/> before it reads, and saves through
/// <see cref="TryEnterAsync"/>, which waits while a restore runs and refuses once the generation changed;
/// <see cref="PauseAsync"/> (a restore) changes the generation, waits for saves in progress and holds new ones back until
/// it ends (when the generation changes again, so what was read meanwhile isn't saved either). Only this node pauses: in
/// scaled mode alert evaluations and scheduled HTTP check runs are the leader's, so a restore on another node doesn't
/// hold them back, and the leader may still save one it had read before the restore (the next evaluation or run reads
/// the restored rows). There is deliberately no cross-node epoch: restore through the leader to avoid that.
/// </summary>
public sealed class MetadataRestoreGate
{
    private readonly Lock _lock = new();
    private long _generation;
    private int _saving;
    private TaskCompletionSource? _resumed;
    private TaskCompletionSource? _drained;

    /// <summary>Changes when a restore starts and when it ends.</summary>
    public long Generation
    {
        get
        {
            lock (_lock)
            {
                return _generation;
            }
        }
    }

    /// <summary>
    /// Waits while a restore runs, then returns a hold to save under (dispose it when saved), or null if a restore
    /// started since <paramref name="generation"/> was read: what was read then mustn't be saved.
    /// </summary>
    public async Task<IDisposable?> TryEnterAsync(long generation, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task resumed;
            lock (_lock)
            {
                if (_generation != generation)
                {
                    return null;
                }

                if (_resumed is null)
                {
                    _saving++;
                    return new Hold(this);
                }

                resumed = _resumed.Task;
            }

            await resumed.WaitAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Holds saves back (and invalidates what was read so far) until the result is disposed, once the saves in progress
    /// have finished. One pause at a time.
    /// </summary>
    public async Task<IDisposable> PauseAsync(CancellationToken cancellationToken)
    {
        Task drained;
        lock (_lock)
        {
            if (_resumed is not null)
            {
                throw new InvalidOperationException("The metadata is already paused for a restore.");
            }

            _generation++;
            _resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_saving == 0)
            {
                _drained.SetResult();
            }

            drained = _drained.Task;
        }

        try
        {
            await drained.WaitAsync(cancellationToken);
        }
        catch
        {
            Resume();
            throw;
        }

        return new Pause(this);
    }

    private void Resume()
    {
        TaskCompletionSource? resumed;
        lock (_lock)
        {
            _generation++;
            resumed = _resumed;
            _resumed = null;
            _drained = null;
        }

        resumed?.TrySetResult();
    }

    private void Release()
    {
        lock (_lock)
        {
            if (--_saving == 0)
            {
                _drained?.TrySetResult();
            }
        }
    }

    private sealed class Hold(MetadataRestoreGate gate) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                gate.Release();
            }
        }
    }

    private sealed class Pause(MetadataRestoreGate gate) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                gate.Resume();
            }
        }
    }
}
