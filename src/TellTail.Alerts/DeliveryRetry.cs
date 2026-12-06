namespace TellTail.Alerts;

/// <summary>
/// Runs delivery attempts with exponential backoff until one succeeds, fails for good, or attempts run out.
/// Cancellation stops the waits between attempts at once, but gives an attempt in progress up to
/// <see cref="StopGrace"/> to finish: a receiver that has the notification gets to say so, or a stopping server would
/// leave it to be sent again.
/// </summary>
public static class DeliveryRetry
{
    /// <summary>
    /// How long an attempt in progress may go on after cancellation: past the default webhook timeout (10 s), so a
    /// webhook answers as usual, and within the host's shutdown timeout (30 s), leaving time to save the outcome.
    /// </summary>
    public static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(15);

    /// <param name="attempt">Returns null when delivered, else the error and whether it is worth retrying.</param>
    /// <param name="onFailure">Called with the attempt number and error of each failed attempt (logging).</param>
    /// <param name="gate">
    /// Asked before each attempt; a reason stops the delivery there (<see cref="DeliveryResult.Stopped"/>), e.g. the
    /// rule was muted while a retry waited.
    /// </param>
    public static async Task<DeliveryResult> RunAsync(
        int maxAttempts,
        TimeSpan retryDelay,
        TimeProvider time,
        Func<CancellationToken, Task<(string? Error, bool Retry)>> attempt,
        Action<int, string> onFailure,
        DeliveryGate? gate,
        CancellationToken cancellationToken)
    {
        var attempts = Math.Max(1, maxAttempts);
        string? error = null;
        for (var n = 1; n <= attempts; n++)
        {
            if (n > 1)
            {
                await Task.Delay(retryDelay * Math.Pow(2, n - 2), time, cancellationToken);
            }

            if (gate is not null && await gate(cancellationToken) is { } stop)
            {
                return new DeliveryResult(n - 1, error is null ? $"Not sent: {stop}." : $"{error} (not retried: {stop})", Stopped: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            using var attemptStop = new CancellationTokenSource(Timeout.InfiniteTimeSpan, time);
            using var stopping = cancellationToken.Register(() => attemptStop.CancelAfter(StopGrace));
            bool retry;
            (error, retry) = await attempt(attemptStop.Token);
            if (error is null)
            {
                return new DeliveryResult(n, null);
            }

            // Taken as the attempt ends; one that fails just as the grace runs out errs toward sending again.
            var stopped = cancellationToken.IsCancellationRequested && (attemptStop.IsCancellationRequested || (retry && n < attempts));
            onFailure(n, error);
            if (stopped)
            {
                // Cut off by the grace, or the stop prevents a retry: not tried out, so it says nothing about the channel.
                return new DeliveryResult(n, error, Stopped: true);
            }

            if (!retry)
            {
                return new DeliveryResult(n, error);
            }
        }

        return new DeliveryResult(attempts, attempts > 1 ? $"{error} (after {attempts} attempts)" : error, Retryable: true);
    }
}
