namespace TellTail.Server;

/// <summary>
/// The memory budget of syslog messages received but not yet queued for storage (<see cref="SyslogOptions.MaxBufferedBytes"/>).
/// A message is always let in while nothing else is held, so one larger than the budget still gets through.
/// </summary>
public sealed class SyslogByteBudget(long limit)
{
    private long _used;
    private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Bytes held now.</summary>
    public long Used => Interlocked.Read(ref _used);

    /// <summary>A rough size of a parsed message in memory: its text (UTF-16) and properties, from its size on the wire.</summary>
    public static long Estimate(int messageBytes) => 512 + (4L * messageBytes);

    /// <summary>Takes <paramref name="size"/> bytes if they fit; false (nothing taken) if not.</summary>
    public bool TryTake(long size)
    {
        var used = Interlocked.Add(ref _used, size);
        if (used <= limit || used == size)
        {
            return true;
        }

        Interlocked.Add(ref _used, -size);
        return false;
    }

    /// <summary>Takes <paramref name="size"/> bytes, waiting until they fit.</summary>
    public async ValueTask TakeAsync(long size, CancellationToken cancellationToken)
    {
        while (true)
        {
            // Read before trying, so a release between the two isn't missed.
            var released = Volatile.Read(ref _released);
            if (TryTake(size))
            {
                return;
            }

            await released.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>Gives back bytes taken, waking whoever waits.</summary>
    public void Release(long size)
    {
        if (size == 0)
        {
            return;
        }

        Interlocked.Add(ref _used, -size);
        Interlocked.Exchange(ref _released, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }
}
