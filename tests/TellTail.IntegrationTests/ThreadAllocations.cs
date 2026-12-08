using System.Collections.Concurrent;

namespace TellTail.IntegrationTests;

/// <summary>
/// What an async call allocates, counted on the one thread its own code runs on, so tests allocating on other threads at
/// the same time don't count (#299: the process-wide count failed under xUnit's parallel collections). The call runs on a
/// thread of its own whose synchronization context runs every continuation posted to it there, and that thread's
/// allocations are read before and after. Work a library moves to other threads (<c>ConfigureAwait(false)</c>,
/// <c>Task.Run</c>) isn't counted: a test using this must check that what it means to count is allocated by code that
/// runs on the calling thread, for example by asserting a lower bound the work it measures can't come in under.
/// </summary>
internal static class ThreadAllocations
{
    public static Task<(T Result, long Allocated)> MeasureAsync<T>(Func<Task<T>> call)
    {
        var done = new TaskCompletionSource<(T, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var context = new OneThreadContext();
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                var task = call();
                context.RunUntil(task);
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                done.SetResult((task.GetAwaiter().GetResult(), allocated));
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        })
        { IsBackground = true, Name = nameof(ThreadAllocations) };
        thread.Start();
        return done.Task;
    }

    private sealed class OneThreadContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

        // A continuation posted after the call has finished (none is expected) runs on the thread pool instead.
        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                _queue.Add((d, state));
            }
            catch (InvalidOperationException)
            {
                ThreadPool.QueueUserWorkItem(_ => d(state));
            }
        }

        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

        public void RunUntil(Task task)
        {
            task.ContinueWith(_ => _queue.CompleteAdding(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                callback(state);
            }
        }
    }
}
