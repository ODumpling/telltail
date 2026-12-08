namespace TellTail.IntegrationTests;

/// <summary>
/// What an async call allocates, counted on the one thread its own code runs on, so tests allocating on other threads at
/// the same time don't count (#299: the process-wide count failed under xUnit's parallel collections). The call runs on a
/// thread of its own whose synchronization context runs every continuation posted to it there, and that thread's
/// allocations are read before and after. The returned task ends as the call's did: its result, its exceptions (all of
/// them) or cancelled.
/// <para>
/// Work moved off that thread isn't counted: continuations after <c>ConfigureAwait(false)</c>, <c>Task.Run</c>, and
/// whatever a driver does on threads of its own. A test using this must check that what it means to count is allocated
/// on the calling thread, for example by asserting a lower bound the work it measures can't come in under.
/// </para>
/// <para>
/// It deadlocks if the measured code blocks synchronously (<c>.Result</c>, <c>GetAwaiter().GetResult()</c>, <c>Wait()</c>)
/// on async work of its own that resumes on the context: the one thread that would run the continuation is the one
/// blocked waiting for it. Await the returned task with a timeout.
/// </para>
/// </summary>
internal static class ThreadAllocations
{
    public static Task<(T Result, long Allocated)> MeasureAsync<T>(Func<Task<T>> call)
    {
        var done = new TaskCompletionSource<(T, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var context = new OneThreadContext();
                SynchronizationContext.SetSynchronizationContext(context);
                Task<T> task;
                long allocated;
                try
                {
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    task = call();
                    context.RunUntil(task);
                    allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                }
                finally
                {
                    // Also when call() or a continuation threw: what is still queued goes to the thread pool, as does
                    // anything posted later, so no continuation waits on a thread that has stopped pumping.
                    context.Close();
                    SynchronizationContext.SetSynchronizationContext(null);
                }

                switch (task.Status)
                {
                    case TaskStatus.Canceled:
                        done.TrySetCanceled(CancellationTokenOf(task));
                        break;
                    case TaskStatus.Faulted:
                        done.SetException(task.Exception!.InnerExceptions);
                        break;
                    default:
                        done.SetResult((task.Result, allocated));
                        break;
                }
            }
            catch (Exception e)
            {
                done.TrySetException(e);
            }
        })
        { IsBackground = true, Name = nameof(ThreadAllocations) };
        thread.Start();
        return done.Task;
    }

    // The token a cancelled task was cancelled with: awaiting it rethrows the OperationCanceledException that ended it.
    private static CancellationToken CancellationTokenOf(Task task)
    {
        try
        {
            task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException e)
        {
            return e.CancellationToken;
        }

        return CancellationToken.None;
    }

    private sealed class OneThreadContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = [];
        private readonly Thread _thread = Thread.CurrentThread;
        private bool _closed;

        // A continuation posted once the pump has stopped (none is expected after the call finishes) runs on the thread
        // pool instead.
        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_queue)
            {
                if (!_closed)
                {
                    _queue.Enqueue((d, state));
                    Monitor.Pulse(_queue);
                    return;
                }
            }

            ThreadPool.QueueUserWorkItem(_ => d(state));
        }

        // On the pump's own thread a callback can run at once; another thread would have to wait for the pump to reach
        // it, which nothing here needs.
        public override void Send(SendOrPostCallback d, object? state)
        {
            if (Thread.CurrentThread != _thread)
            {
                throw new NotSupportedException("Send from another thread isn't supported.");
            }

            d(state);
        }

        // One context and one thread: copies are this one, as a capture must post back to it.
        public override SynchronizationContext CreateCopy() => this;

        /// <summary>Runs what is posted until <paramref name="task"/> has finished and nothing is queued.</summary>
        public void RunUntil(Task task)
        {
            task.ContinueWith(_ => Wake(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            while (true)
            {
                (SendOrPostCallback Callback, object? State) next;
                lock (_queue)
                {
                    while (_queue.Count == 0 && !task.IsCompleted)
                    {
                        Monitor.Wait(_queue);
                    }

                    if (!_queue.TryDequeue(out next))
                    {
                        return;
                    }
                }

                next.Callback(next.State);
            }
        }

        /// <summary>Stops taking posts: what is queued, and whatever is posted from now on, runs on the thread pool.</summary>
        public void Close()
        {
            (SendOrPostCallback Callback, object? State)[] left;
            lock (_queue)
            {
                _closed = true;
                left = [.. _queue];
                _queue.Clear();
            }

            foreach (var (callback, state) in left)
            {
                ThreadPool.QueueUserWorkItem(_ => callback(state));
            }
        }

        private void Wake()
        {
            lock (_queue)
            {
                Monitor.PulseAll(_queue);
            }
        }
    }
}
