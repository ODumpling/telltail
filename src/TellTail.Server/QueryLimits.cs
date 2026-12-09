using Microsoft.Extensions.Options;
using TellTail.Core.Events;

namespace TellTail.Server;

/// <summary>
/// <c>Query:*</c> limits on the read endpoints (<see cref="QueryLimitOptions"/>). Errors are problem details with a
/// <c>code</c> the web app shows: 503 <see cref="TimeoutCode"/>, 400 <see cref="RangeCode"/> (also for a
/// <see cref="QueryTooLargeException"/>, such as one needing more archived data than <c>Storage:Archive:MaxQueryBytes</c>),
/// 400 <see cref="SignalsCode"/>.
/// </summary>
public static partial class QueryLimits
{
    public const string TimeoutCode = "query_timeout";
    public const string RangeCode = "range_too_large";

    /// <summary>400: selected signals and the filter with them are too large to run together (<see cref="SignalsTooLarge"/>).</summary>
    public const string SignalsCode = "signals_too_large";

    /// <summary>503: a rate change analysis waited too long for its turn (<see cref="RateChangeGate"/>).</summary>
    public const string BusyCode = "busy";

    internal static void AddQueryLimits(this IHostApplicationBuilder builder) =>
        builder.Services.AddOptions<QueryLimitOptions>().BindConfiguration(QueryLimitOptions.SectionName)
            .Validate(o => o.MaxRows > 0, "Query:MaxRows must be at least 1.")
            .Validate(o => o.MaxRange is not { } range || range > TimeSpan.Zero, "Query:MaxRange must be positive.")
            .ValidateOnStart();

    /// <summary>
    /// Runs the endpoint under <c>Query:Timeout</c>: its <see cref="CancellationToken"/> parameter (bound to
    /// <c>RequestAborted</c>, so a client that goes away stops the query) also cancels when the timeout passes, which
    /// becomes a 503 <see cref="TimeoutCode"/> (as does a <see cref="QueryTimeoutException"/> from a shared query), or an
    /// aborted connection if the endpoint already started streaming its response.
    /// </summary>
    public static RouteHandlerBuilder WithQueryLimits(this RouteHandlerBuilder builder) =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var timeout = http.RequestServices.GetRequiredService<IOptions<QueryLimitOptions>>().Value.Timeout;
            try
            {
                return await QueryTimeout.RunAsync(timeout, token =>
                {
                    for (var i = 0; i < context.Arguments.Count; i++)
                    {
                        if (context.Arguments[i] is CancellationToken)
                        {
                            context.Arguments[i] = token;
                        }
                    }

                    return next(context).AsTask();
                }, http.RequestAborted);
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
                LogTooLarge(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(QueryLimits)), http.Request.Path.Value, ex.Message);
                if (http.Response.HasStarted)
                {
                    http.Abort();
                    return TypedResults.Empty;
                }

                return TypedResults.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Query too large",
                    detail: ex.Message,
                    extensions: new Dictionary<string, object?> { ["code"] = RangeCode });
            }
        });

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
}
