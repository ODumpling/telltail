using System.Text.Json;
using Microsoft.Extensions.Logging;
using TellTail.Core.Events;
using TellTail.Shipping;

namespace TellTail.Agent;

/// <summary>
/// Sends the buffer to the server: a batch at a time from the oldest, removed only once the server accepted it
/// (at-least-once). Failures are retried with exponential back-off and jitter, honoring <c>Retry-After</c>; a <c>413</c>
/// halves the batch, and a single event the server still rejects as too large is dropped. The same rules as the
/// server's event forwarding.
/// </summary>
internal sealed partial class Shipper(EventBuffer buffer, ShippingSender sender, AgentConfig config, TimeProvider time, ILogger logger)
{
    private long _sent;
    private long _dropped;

    /// <summary>Events the server accepted.</summary>
    public long Sent => Interlocked.Read(ref _sent);

    /// <summary>Events dropped here: unreadable from the buffer, or rejected as too large.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        var failures = 0;
        var limit = config.Server.MaxBatchEvents;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                (failures, limit) = await SendNextAsync(failures, limit, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogSendLoopFailed(logger, ex);
                try
                {
                    await BackOffAsync(++failures, null, "unexpected error", stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    /// <summary>One step: waits for events, or sends the next batch and handles the outcome; returns the updated state.</summary>
    internal async Task<(int Failures, int Limit)> SendNextAsync(int failures, int limit, CancellationToken stoppingToken)
    {
        ForwardingQueue.Batch? batch;
        try
        {
            batch = buffer.Queue.Peek(limit, config.Server.MaxBatchBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogBufferReadFailed(logger, ex);
            await BackOffAsync(++failures, null, "the buffer couldn't be read", stoppingToken);
            return (failures, limit);
        }

        if (batch is null)
        {
            await buffer.WaitForAppendAsync(TimeSpan.FromSeconds(1), stoppingToken);
            return (failures, limit);
        }

        var events = new List<LogEvent>(batch.Records.Count);
        foreach (var record in batch.Records)
        {
            try
            {
                events.Add(ForwardingEncoding.Deserialize(record.Payload));
            }
            catch (JsonException)
            {
                break;
            }
        }

        if (events.Count == 0)
        {
            // Damaged at the cursor (a torn record after a crash), or an event that can't be read back: skipped.
            var skipped = batch.Records.Count == 0 ? buffer.Queue.Commit(batch, 0) : buffer.Queue.Commit(batch, 1) + 1;
            Drop(skipped, "damaged in the buffer");
            return (failures, limit);
        }

        var result = await sender.SendAsync(config.Target, events, stoppingToken);
        switch (result.Outcome)
        {
            case SendOutcome.Sent:
                Drop(buffer.Queue.Commit(batch, events.Count), "damaged in the buffer");
                Interlocked.Add(ref _sent, events.Count);
                if (failures > 0)
                {
                    LogRecovered(logger, failures);
                }

                return (0, (int)Math.Min(config.Server.MaxBatchEvents, (long)limit * 2));
            case SendOutcome.TooLarge when events.Count > 1:
                LogTooLarge(logger, result.Error, events.Count / 2);
                return (failures, Math.Max(1, events.Count / 2));
            case SendOutcome.TooLarge:
                Drop(buffer.Queue.Commit(batch, 1) + 1, $"{result.Error}: larger than the server accepts");
                return (failures, limit);
            default:
                await BackOffAsync(++failures, result.RetryAfter, result.Error, stoppingToken);
                return (failures, limit);
        }
    }

    private void Drop(long events, string reason)
    {
        if (events > 0)
        {
            Interlocked.Add(ref _dropped, events);
            LogDropped(logger, events, reason);
        }
    }

    private async Task BackOffAsync(int failures, TimeSpan? retryAfter, string? error, CancellationToken stoppingToken)
    {
        var delay = RetryBackoff.Delay(failures, config.Server.RetryDelay, config.Server.MaxRetryDelay, retryAfter);
        LogSendFailed(logger, error, buffer.Queue.Events, delay);
        await Task.Delay(delay, time, stoppingToken);
    }

    [LoggerMessage(LogLevel.Warning, "Sending failed ({Error}); {Buffered} events buffered, retrying in {Delay}")]
    private static partial void LogSendFailed(ILogger logger, string? error, long buffered, TimeSpan delay);

    [LoggerMessage(LogLevel.Information, "Sending again after {Failures} failed attempts")]
    private static partial void LogRecovered(ILogger logger, int failures);

    [LoggerMessage(LogLevel.Warning, "{Error}: sending {Events} events per request")]
    private static partial void LogTooLarge(ILogger logger, string? error, int events);

    [LoggerMessage(LogLevel.Warning, "Dropped {Events} events: {Reason}")]
    private static partial void LogDropped(ILogger logger, long events, string reason);

    [LoggerMessage(LogLevel.Error, "Reading the buffer failed")]
    private static partial void LogBufferReadFailed(ILogger logger, Exception ex);

    [LoggerMessage(LogLevel.Error, "Sending failed unexpectedly")]
    private static partial void LogSendLoopFailed(ILogger logger, Exception ex);
}
