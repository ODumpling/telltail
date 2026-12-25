using System.Diagnostics;
using ClickHouse.Driver;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Storage.ClickHouse;

namespace TellTail.Server;

/// <summary>
/// <c>Query:*</c> limits on the read endpoints (<see cref="QueryLimitOptions"/>). Errors are problem details with a
/// <c>code</c> the web app shows: 503 <see cref="TimeoutCode"/>, 400 <see cref="RangeCode"/> (also for a
/// <see cref="QueryTooLargeException"/>, such as one needing more archived data than <c>Storage:Archive:MaxQueryBytes</c>,
/// and for one ClickHouse stops at its memory cap),
/// 400 <see cref="SignalsCode"/>.
/// </summary>
public static partial class QueryLimits
{
    public const string TimeoutCode = "query_timeout";
    public const string RangeCode = "range_too_large";

    /// <summary>400: selected signals and the filter with them are too large to run together (<see cref="SignalsTooLarge"/>).</summary>
    public const string SignalsCode = "signals_too_large";

    /// <summary>
    /// 503: a query waited too long for its turn: a rate change analysis (<see cref="RateChangeGate"/>), or any query past
    /// <c>Query:MaxConcurrent</c> (<see cref="QueryGate"/>); also a query ClickHouse stopped because the user's or the
    /// server's memory was used up (other queries' too), with <c>Retry-After: 5</c>.
    /// </summary>
    public const string BusyCode = "busy";

    internal static void AddQueryLimits(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<QueryLimitOptions>().BindConfiguration(QueryLimitOptions.SectionName)
            .Validate(o => o.MaxRows > 0, "Query:MaxRows must be at least 1.")
            .Validate(o => o.MaxRange is not { } range || range > TimeSpan.Zero, "Query:MaxRange must be positive.")
            .Validate(o => o.MaxConcurrent >= 0, "Query:MaxConcurrent must not be negative (0: no limit).")
            .ValidateOnStart();
        builder.Services.AddSingleton<QueryGate>();
    }

    /// <summary>
    /// Runs the endpoint under <c>Query:Timeout</c>: its <see cref="CancellationToken"/> parameter (bound to
    /// <c>RequestAborted</c>, so a client that goes away stops the query) also cancels when the timeout passes, which
    /// becomes a 503 <see cref="TimeoutCode"/> (as does a <see cref="QueryTimeoutException"/> from a shared query), or an
    /// aborted connection if the endpoint already started streaming its response. Under <c>Query:MaxConcurrent</c> the
    /// endpoint first waits for its turn (<see cref="QueryGate"/>), within the same timeout: one not let in by then is a 503
    /// <see cref="BusyCode"/> with <c>Retry-After: 1</c>. It holds its turn until it returns, so an export until it is sent.
    /// </summary>
    public static RouteHandlerBuilder WithQueryLimits(this RouteHandlerBuilder builder) =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var timeout = http.RequestServices.GetRequiredService<IOptions<QueryLimitOptions>>().Value.Timeout;
            var gate = http.RequestServices.GetRequiredService<QueryGate>();
            http.Items[StartedKey] = Stopwatch.GetTimestamp();
            try
            {
                return await QueryTimeout.RunAsync(timeout, async token =>
                {
                    using var turn = await gate.EnterAsync(token, http.RequestAborted);
                    for (var i = 0; i < context.Arguments.Count; i++)
                    {
                        if (context.Arguments[i] is CancellationToken)
                        {
                            context.Arguments[i] = token;
                        }
                    }

                    return await next(context);
                }, http.RequestAborted);
            }
            catch (QueryTimeoutException ex) when (ex.InnerException is QueryGate.NoTurnException)
            {
                LogBusy(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(QueryLimits)), http.Request.Path.Value, gate.MaxConcurrent);
                http.Response.Headers.RetryAfter = "1";
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Too many queries at once",
                    detail: "Other queries took every turn until this one ran out of time. Try again in a moment.",
                    extensions: new Dictionary<string, object?> { ["code"] = BusyCode });
            }
            catch (QueryTimeoutException ex)
            {
                LogTimedOut(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(QueryLimits)), http.Request.Path.Value, ex.Timeout);
                if (http.Response.HasStarted)
                {
                    // A streamed response (export) is cut off: drop the connection so the client sees a failure, not a short file.
                    http.Abort();
                    return TypedResults.Empty;
                }

                return TypedResults.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Query timed out",
                    detail: $"{ex.Message} Narrow the time range or the filter, then try again.",
                    extensions: new Dictionary<string, object?> { ["code"] = TimeoutCode });
            }
            catch (QueryTooLargeException ex)
            {
                // E.g. more archived data than one query may download: refused before reading it, like a range too wide.
                return TooLarge(http, ex.Message);
            }
            catch (ClickHouseServerException ex) when (ClickHouseEventStore.ServerErrorCode(ex) == MemoryLimitExceeded && OthersMemory(ex.Message))
            {
                // The user's or the server's memory, used up by other queries too (or the overcommit tracker picked this
                // one): the query may run in a moment, so busy, not too large.
                LogBusyMemory(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(QueryLimits)), http.Request.Path.Value);
                if (http.Response.HasStarted)
                {
                    http.Abort();
                    return TypedResults.Empty;
                }

                http.Response.Headers.RetryAfter = "5";
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Storage busy",
                    detail: "ClickHouse stopped the query: other queries are using the memory it may use. Try again in a moment.",
                    extensions: new Dictionary<string, object?> { ["code"] = BusyCode });
            }
            catch (ClickHouseServerException ex) when (ClickHouseEventStore.ServerErrorCode(ex) == MemoryLimitExceeded)
            {
                // Past the memory one query may use (an operator's max_memory_usage, Storage:ClickHouse:QuerySettings, or
                // the profile's) even after the store's spill retries: the query asks too much, not the server failing.
                return TooLarge(http, "ClickHouse stopped the query: it needed more memory than a query may use there. Narrow the time range or the filter.");
            }
        });

    // MEMORY_LIMIT_EXCEEDED for the user's or the server's memory ("Memory limit (for user) exceeded", "(total)", "User
    // memory limit", the overcommit tracker), not this query's own cap ("(for query)", "Query memory limit").
    private static bool OthersMemory(string message) =>
        message.Contains("(total)", StringComparison.OrdinalIgnoreCase) || message.Contains("for user", StringComparison.OrdinalIgnoreCase)
        || message.Contains("user memory", StringComparison.OrdinalIgnoreCase) || message.Contains("overcommit", StringComparison.OrdinalIgnoreCase);

    private const int MemoryLimitExceeded = 241;

    private static readonly object StartedKey = new();

    /// <summary>
    /// When the request's <c>Query:Timeout</c> started (a <see cref="Stopwatch"/> timestamp): before any wait for a
    /// <see cref="QueryGate"/> turn, so an endpoint that splits the timeout (<see cref="RateChangeGate"/>) counts that
    /// wait too. Now, outside <see cref="WithQueryLimits"/>.
    /// </summary>
    public static long Started(HttpContext http) => http.Items.TryGetValue(StartedKey, out var started) && started is long at ? at : Stopwatch.GetTimestamp();

    private static IResult TooLarge(HttpContext http, string reason)
    {
        LogTooLarge(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(QueryLimits)), http.Request.Path.Value, reason);
        if (http.Response.HasStarted)
        {
            http.Abort();
            return TypedResults.Empty;
        }

        return TypedResults.Problem(
            statusCode: StatusCodes.Status400BadRequest,
            title: "Query too large",
            detail: reason,
            extensions: new Dictionary<string, object?> { ["code"] = RangeCode });
    }

    /// <summary>A 400 <see cref="RangeCode"/> if <c>Query:MaxRange</c> is set and the range is wider (no <c>from</c> = all time, no <c>to</c> = now).</summary>
    public static IResult? CheckRange(this QueryLimitOptions options, DateTimeOffset? from, DateTimeOffset? to, TimeProvider time)
    {
        if (options.MaxRange is not { } max || (from is { } start && (to ?? time.GetUtcNow()) - start <= max))
        {
            return null;
        }

        return TypedResults.Problem(
            statusCode: StatusCodes.Status400BadRequest,
            title: "Time range too large",
            detail: $"Queries can cover at most {QueryLimitOptions.Describe(max)}. Pick a shorter time range.",
            extensions: new Dictionary<string, object?> { ["code"] = RangeCode });
    }

    /// <summary>
    /// The 400 for selected signals and a filter (or, <paramref name="query"/>, an aggregate query) that are too large to
    /// run together (<see cref="Data.Signals.SignalFilter.Combine"/>): code <see cref="SignalsCode"/>, the reason as its
    /// <c>detail</c> and, as for the other signal errors, <c>errors.signals</c>.
    /// </summary>
    public static IResult SignalsTooLarge(string reason, bool query = false) =>
        TypedResults.ValidationProblem(
            new Dictionary<string, string[]> { ["signals"] = [reason] },
            detail: reason,
            title: query ? "Signals and query too large" : "Signals and filter too large",
            extensions: new Dictionary<string, object?> { ["code"] = SignalsCode });

    /// <summary><paramref name="limit"/> capped at <c>Query:MaxRows</c>.</summary>
    public static int CapRows(this QueryLimitOptions options, int limit) => Math.Min(limit, options.MaxRows);

    [LoggerMessage(LogLevel.Warning, "Query on {Path} ran longer than {Timeout} and was stopped")]
    private static partial void LogTimedOut(ILogger logger, string? path, TimeSpan timeout);

    [LoggerMessage(LogLevel.Information, "Query on {Path} refused: {Reason}")]
    private static partial void LogTooLarge(ILogger logger, string? path, string reason);

    [LoggerMessage(LogLevel.Information, "Query on {Path} refused: ClickHouse's memory for the user or the server was used up")]
    private static partial void LogBusyMemory(ILogger logger, string? path);

    [LoggerMessage(LogLevel.Information, "Query on {Path} refused: no turn came free in time ({MaxConcurrent} at once, Query:MaxConcurrent)")]
    private static partial void LogBusy(ILogger logger, string? path, int maxConcurrent);
}

/// <summary>
/// <c>Query:MaxConcurrent</c>: turns for the read endpoints' queries (<see cref="QueryLimits.WithQueryLimits"/>), on this
/// node and, in a tenant, for its own (each tenant's container has its own gate). Those that wait are let in as turns come
/// free. Not disposable: a request still running as its container is disposed (a slow export past the shutdown timeout)
/// ends its turn on a semaphore that never made a wait handle, so has nothing to dispose.
/// </summary>
public sealed class QueryGate
{
    private readonly SemaphoreSlim? _turns;

    public QueryGate(IOptions<QueryLimitOptions> options)
    {
        MaxConcurrent = options.Value.MaxConcurrent;
        _turns = MaxConcurrent > 0 ? new SemaphoreSlim(MaxConcurrent, MaxConcurrent) : null;
    }

    /// <summary>Queries at once; 0 for no limit.</summary>
    public int MaxConcurrent { get; }

    /// <summary>Queries running now (0 without a limit: they aren't counted).</summary>
    public int Running => _turns is null ? 0 : MaxConcurrent - _turns.CurrentCount;

    /// <summary>
    /// A turn, once one is free; disposing it ends the turn. <paramref name="token"/> cancelled while waiting (the query's
    /// timeout) is a <see cref="NoTurnException"/>, and <paramref name="requestAborted"/> a plain cancellation.
    /// </summary>
    public async Task<IDisposable?> EnterAsync(CancellationToken token, CancellationToken requestAborted)
    {
        if (_turns is null)
        {
            return null;
        }

        try
        {
            await _turns.WaitAsync(token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new NoTurnException();
        }

        return new Turn(_turns);
    }

    /// <summary>No turn came free before the query's time ran out.</summary>
    internal sealed class NoTurnException() : Exception("No query turn came free in time.");

    private sealed class Turn(SemaphoreSlim turns) : IDisposable
    {
        private int _ended;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                turns.Release();
            }
        }
    }
}
