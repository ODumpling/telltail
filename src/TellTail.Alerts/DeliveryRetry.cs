namespace TellTail.Alerts;

/// <summary>Runs delivery attempts with exponential backoff until one succeeds, fails for good, or attempts run out.</summary>
public static class DeliveryRetry
{
    /// <param name="attempt">Returns null when delivered, else the error and whether it is worth retrying.</param>
    /// <param name="onFailure">Called with the attempt number and error of each failed attempt (logging).</param>
    public static async Task<DeliveryResult> RunAsync(
        int maxAttempts,
        TimeSpan retryDelay,
        TimeProvider time,
        Func<CancellationToken, Task<(string? Error, bool Retry)>> attempt,
        Action<int, string> onFailure,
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

            bool retry;
            (error, retry) = await attempt(cancellationToken);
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
