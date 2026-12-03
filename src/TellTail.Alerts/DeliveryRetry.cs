namespace TellTail.Alerts;

/// <summary>
/// Runs delivery attempts with exponential backoff until one succeeds, fails for good, or attempts run out.
/// Cancellation stops the waits between attempts, not an attempt in progress (it has its own timeout): a receiver
/// that has the notification gets to say so, or a stopping server would leave it to be sent again.
/// </summary>
public static class DeliveryRetry
{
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

            bool retry;
            (error, retry) = await attempt(CancellationToken.None);
            if (error is null)
            {
                return new DeliveryResult(n, null);
            }

            onFailure(n, error);
            if (!retry)
            {
                return new DeliveryResult(n, error);
            }
        }

        return new DeliveryResult(attempts, attempts > 1 ? $"{error} (after {attempts} attempts)" : error);
    }
}
