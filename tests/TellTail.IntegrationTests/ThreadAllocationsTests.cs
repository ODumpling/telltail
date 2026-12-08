namespace TellTail.IntegrationTests;

// The measuring helper's own paths: a call's outcome comes back as it ended, and nothing is left on a stopped pump.
public sealed class ThreadAllocationsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Counts_what_the_call_allocates_on_its_thread_across_awaits()
    {
        var (result, allocated) = await ThreadAllocations.MeasureAsync(async () =>
        {
            var thread = Environment.CurrentManagedThreadId;
            await Task.Delay(1, Ct);
            var array = new byte[1024 * 1024];
            return (Same: thread == Environment.CurrentManagedThreadId, array.Length);
        }).WaitAsync(Timeout, Ct);

        Assert.True(result.Same);
        Assert.InRange(allocated, 1024 * 1024, 2 * 1024 * 1024);
    }

    [Fact]
    public async Task A_cancelled_call_ends_cancelled_with_its_token()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        var measuring = ThreadAllocations.MeasureAsync(async () =>
        {
            await Task.Yield();
            cancel.Token.ThrowIfCancellationRequested();
            return 1;
        });

        var e = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => measuring.WaitAsync(Timeout, Ct));
        Assert.True(measuring.IsCanceled);
        Assert.Equal(cancel.Token, e.CancellationToken);
    }

    [Fact]
    public async Task A_faulted_call_keeps_every_exception()
    {
        var first = new InvalidOperationException("first");
        var second = new ArgumentException("second");

        var measuring = ThreadAllocations.MeasureAsync(() => Task.WhenAll(Task.FromException<int>(first), Task.FromException<int>(second)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => measuring.WaitAsync(Timeout, Ct));
        Assert.Equal(new Exception[] { first, second }, measuring.Exception!.InnerExceptions);
    }

    [Fact]
    public async Task A_call_throwing_before_its_task_stops_the_pump_and_later_posts_run_on_the_pool()
    {
        SynchronizationContext? context = null;
        var thrown = new InvalidOperationException();

        var measuring = ThreadAllocations.MeasureAsync<int>(() =>
        {
            context = SynchronizationContext.Current;
            throw thrown;
        });

        Assert.Same(thrown, await Assert.ThrowsAsync<InvalidOperationException>(() => measuring.WaitAsync(Timeout, Ct)));
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context!.Post(_ => ran.SetResult(), null);
        await ran.Task.WaitAsync(Timeout, Ct);
    }

    [Fact]
    public async Task A_throwing_continuation_sends_what_is_still_queued_to_the_pool()
    {
        var thrown = new InvalidOperationException();
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var measuring = ThreadAllocations.MeasureAsync(() =>
        {
            var context = SynchronizationContext.Current!;
            context.Post(_ => throw thrown, null);
            context.Post(_ => ran.SetResult(), null);
            return new TaskCompletionSource<int>().Task;
        });

        Assert.Same(thrown, await Assert.ThrowsAsync<InvalidOperationException>(() => measuring.WaitAsync(Timeout, Ct)));
        await ran.Task.WaitAsync(Timeout, Ct);
    }

    [Fact]
    public async Task The_context_copies_as_itself_and_sends_inline_only_on_its_own_thread()
    {
        var ((copy, sentOn, thread, elsewhere), _) = await ThreadAllocations.MeasureAsync(async () =>
        {
            var context = SynchronizationContext.Current!;
            var sentOn = 0;
            context.Send(_ => sentOn = Environment.CurrentManagedThreadId, null);
            var elsewhere = await Task.Run(() => Record.Exception(() => context.Send(_ => { }, null)), Ct);
            return (Copy: ReferenceEquals(context, context.CreateCopy()), sentOn, Environment.CurrentManagedThreadId, elsewhere);
        }).WaitAsync(Timeout, Ct);

        Assert.True(copy);
        Assert.Equal(thread, sentOn);
        Assert.IsType<NotSupportedException>(elsewhere);
    }
}
