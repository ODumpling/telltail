using System.Globalization;
using System.IO.Compression;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Profiles;
using TellTail.Ingest;
using TellTail.Ingest.Pprof;
using TellTail.Ingest.Profiles;

namespace TellTail.Server;

/// <summary>
/// Continuous profiling: pprof ingest (<c>POST /ingest/pprof</c>; OTLP profiles arrive on <see cref="OtlpEndpoints"/>)
/// and the profiles explorer's reads: the services and profile types, a flame graph, and a series over time.
/// </summary>
public static class ProfileEndpoints
{
    private const long DefaultMaxBodyBytes = 30_000_000; // Kestrel's default request body limit

    /// <summary>Most buckets a series returns: a narrower step is widened to fit.</summary>
    public const int MaxSeriesBuckets = 1000;

    private static readonly TimeSpan[] Steps =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(1), TimeSpan.FromHours(3), TimeSpan.FromHours(6), TimeSpan.FromHours(12), TimeSpan.FromDays(1), TimeSpan.FromDays(7),
    ];

    public static RouteGroupBuilder MapProfileEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/profiles/types", Types).WithName("ListProfileTypes").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Unfiltered);
        api.MapGet("/profiles/flamegraph", FlameGraphAsync).WithName("GetFlameGraph").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Unfiltered);
        api.MapGet("/profiles/series", Series).WithName("GetProfileSeries").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Unfiltered);
        return api;
    }

    public static IEndpointRouteBuilder MapPprofIngest(this IEndpointRouteBuilder app)
    {
        app.MapPost("/ingest/pprof", IngestPprof).WithName("IngestPprof").RequireAuthorization(ApiKeyAuthentication.IngestPolicy)
            .RefusePublicKeys(); // browsers send logs and traces
        return app;
    }

    /// <summary>
    /// The services and profile types (sample type and unit) with a profile starting in the optional <c>from</c>
    /// (inclusive) / <c>to</c> (exclusive) range: profiles, the samples' total and when one last started;
    /// <c>truncated</c> when more than <c>limit</c> matched.
    /// </summary>
    private static async Task<IResult> Types(
        IProfileQuery profiles, DateTimeOffset? from, DateTimeOffset? to, int? limit, IOptions<QueryLimitOptions> limits, TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (limits.Value.CheckRange(from, to, time) is { } tooWide)
        {
            return tooWide;
        }

        var rows = Math.Clamp(limits.Value.CapRows(limit ?? ProfileTypeQuery.DefaultLimit), 1, ProfileTypeQuery.MaxLimit);
        var found = await profiles.ListProfileTypesAsync(new ProfileTypeQuery { From = from, To = to, Limit = rows + 1 }, cancellationToken);
        var truncated = found.Count > rows;
        return TypedResults.Ok(new ProfileTypeListDto(truncated ? [.. found.Take(rows)] : found, truncated));
    }

    public sealed record ProfileTypeListDto(IReadOnlyList<ProfileTypeInfo> Types, bool Truncated);

    /// <summary>
    /// The samples of profile <c>type</c> (<c>sample type:unit</c>, e.g. <c>cpu:nanoseconds</c>) of profiles overlapping
    /// the range, optionally one <c>service</c>'s and one trace's or span's, merged into a call tree of at most
    /// <c>maxNodes</c> nodes, with the functions with the most self value.
    /// </summary>
    private static async Task<IResult> FlameGraphAsync(
        IProfileQuery profiles, string? type, string? service, DateTimeOffset? from, DateTimeOffset? to, string? traceId, string? spanId,
        int? maxNodes, IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
    {
        if (Filter(type, service, from, to, traceId, spanId) is not { } filter)
        {
            return Invalid(type, traceId, spanId);
        }

        if (limits.Value.CheckRange(from, to, time) is { } tooWide)
        {
            return tooWide;
        }

        var stacks = await profiles.ReadStacksAsync(filter, limits.Value.CapRows(FlameGraph.MaxStacks), FlameGraph.MaxStackSize, cancellationToken);
        return TypedResults.Ok(FlameGraph.Build(stacks, maxNodes ?? FlameGraph.DefaultMaxNodes, cancellationToken: cancellationToken));
    }

    /// <summary>
    /// The samples of profile <c>type</c> summed per <c>step</c> (seconds; by default about a hundred buckets over the
    /// range, and never more than <see cref="MaxSeriesBuckets"/>) by when each profile started in the range.
    /// </summary>
    private static async Task<IResult> Series(
        IProfileQuery profiles, string? type, string? service, DateTimeOffset? from, DateTimeOffset? to, string? traceId, string? spanId,
        int? step, IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
    {
        if (Filter(type, service, from, to, traceId, spanId) is not { } filter)
        {
            return Invalid(type, traceId, spanId);
        }

        if (step is <= 0)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["step"] = ["Enter a step of at least 1 second."] });
        }

        if (limits.Value.CheckRange(from, to, time) is { } tooWide)
        {
            return tooWide;
        }

        var span = (to ?? time.GetUtcNow()) - (from ?? DateTimeOffset.UnixEpoch);
        var width = ChooseStep(span, step is { } s ? TimeSpan.FromSeconds(s) : null);
        var points = await profiles.ReadSeriesAsync(filter, width, cancellationToken);
        return TypedResults.Ok(new ProfileSeriesDto((long)width.TotalSeconds, points));
    }

    /// <param name="Step">Bucket width in seconds.</param>
    public sealed record ProfileSeriesDto(long Step, IReadOnlyList<ProfilePoint> Points);

    /// <summary><paramref name="requested"/> (or the step giving about a hundred buckets), widened to at most <see cref="MaxSeriesBuckets"/> buckets.</summary>
    internal static TimeSpan ChooseStep(TimeSpan range, TimeSpan? requested)
    {
        var floor = range / MaxSeriesBuckets;
        if (requested is { } r && r >= floor)
        {
            return TimeSpan.FromSeconds(Math.Ceiling(r.TotalSeconds));
        }

        var target = requested is null ? range / 100 : floor;
        return Steps.FirstOrDefault(s => s >= target && s >= floor, TimeSpan.FromDays(Math.Ceiling(floor.TotalDays)));
    }

    private static ProfileFilter? Filter(string? type, string? service, DateTimeOffset? from, DateTimeOffset? to, string? traceId, string? spanId)
    {
        if (ParseType(type) is not { } parsed
            || (traceId is not null && ProfileSample.HexId(traceId, 32) is null)
            || (spanId is not null && ProfileSample.HexId(spanId, 16) is null))
        {
            return null;
        }

        return new ProfileFilter
        {
            Type = parsed.Type,
            Unit = parsed.Unit,
            Service = string.IsNullOrEmpty(service) ? null : service,
            From = from,
            To = to,
            TraceId = traceId is null ? null : ProfileSample.HexId(traceId, 32),
            SpanId = spanId is null ? null : ProfileSample.HexId(spanId, 16),
        };
    }

    /// <summary><c>sample type:unit</c>, split at the last colon; null without a colon or either part.</summary>
    internal static (string Type, string Unit)? ParseType(string? type)
    {
        var colon = type?.LastIndexOf(':') ?? -1;
        return colon > 0 && colon < type!.Length - 1 ? (type[..colon], type[(colon + 1)..]) : null;
    }

    private static IResult Invalid(string? type, string? traceId, string? spanId)
    {
        var errors = new Dictionary<string, string[]>();
        if (ParseType(type) is null)
        {
            errors["type"] = ["Pick a profile type as sample type:unit, e.g. cpu:nanoseconds."];
        }

        if (traceId is not null && ProfileSample.HexId(traceId, 32) is null)
        {
            errors["traceId"] = ["A trace id is 32 hex digits."];
        }

        if (spanId is not null && ProfileSample.HexId(spanId, 16) is null)
        {
            errors["spanId"] = ["A span id is 16 hex digits."];
        }

        return TypedResults.ValidationProblem(errors);
    }

    /// <summary>
    /// Stores one pprof profile: the body (or a <c>multipart/form-data</c> body's first file) is a <c>profile.proto</c>,
    /// gzip-compressed or not (also <c>Content-Encoding: gzip</c>). Query parameters say what the profile can't:
    /// <c>service</c>, <c>environment</c>, <c>time</c> (RFC 3339 or Unix seconds) and <c>duration</c> (seconds) override
    /// its own; each <c>label.&lt;key&gt;</c> is added to every sample. 200 with the rows stored and the samples dropped
    /// (a value negative or past 2^53); 400 malformed (a NUL in a parameter or a sample type past 256 characters too);
    /// 413 too large: the body, its rows written out (<see cref="ProfileBudget.MaxChars"/>, in proportion to the profile's
    /// size) or more rows than the ingest queue holds, refused as soon as they are built; 415 another Content-Encoding,
    /// 403 a public key; 429 and 503 as for all ingest.
    /// </summary>
    private static async Task<IResult> IngestPprof(HttpContext http, CancellationToken cancellationToken)
    {
        var query = http.Request.Query;
        var errors = new Dictionary<string, string[]>();
        var labels = query.Where(q => q.Key.StartsWith("label.", StringComparison.Ordinal) && q.Key.Length > "label.".Length)
            .ToDictionary(q => q.Key["label.".Length..], q => q.Value.ToString(), StringComparer.Ordinal);
        var options = new PprofOptions
        {
            Service = NonEmpty(query["service"]),
            Environment = NonEmpty(query["environment"]),
            Labels = labels,
        };
        foreach (var (name, value) in new[] { ("service", options.Service), ("environment", options.Environment) }
            .Concat(labels.Select(l => ((string)$"label.{l.Key}", (string?)l.Value))))
        {
            if (name.Contains('\0') || value?.Contains('\0') == true)
            {
                errors[name.Replace('\0', '?')] = ["Parameters must not contain NUL characters."];
            }
        }

        if (NonEmpty(query["time"]) is { } timeText)
        {
            if (ParseTime(timeText) is { } parsed)
            {
                options = options with { Time = parsed };
            }
            else
            {
                errors["time"] = ["Enter the time as RFC 3339 or Unix seconds."];
            }
        }

        if (NonEmpty(query["duration"]) is { } durationText)
        {
            if (double.TryParse(durationText, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0 && seconds < 86_400 * 365)
            {
                options = options with { Duration = TimeSpan.FromSeconds(seconds) };
            }
            else
            {
                errors["duration"] = ["Enter the duration in seconds."];
            }
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var limit = http.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize ?? DefaultMaxBodyBytes;
        ProfileBatch batch;
        try
        {
            if (await ReadProfileAsync(http, limit, cancellationToken) is not { } body)
            {
                return TooLarge();
            }

            batch = PprofParser.Parse(body, options, DateTimeOffset.UtcNow, http.MaxIngestRows());
        }
        catch (ProfileTooLargeException ex)
        {
            // Past the rows (the whole request) it is counted as too many records; past the expansion budget it isn't.
            var title = ex.WholeRequest ? http.TooManyRows(ex.Message).Title : ex.Message;
            return TypedResults.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: title);
        }
        catch (UnsupportedEncodingException ex)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status415UnsupportedMediaType, title: ex.Message);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return TooLarge();
        }
        catch (InvalidDataException)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The body is not valid gzip data.");
        }
        catch (InvalidEventException ex)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: ex.Message);
        }

        var key = http.GetApiKey();
        var accepted = key is null ? batch.Samples : ApiKeyIngest.Apply(batch.Samples, key);
        return await http.TryStoreAsync(accepted, cancellationToken) is { } failure
            ? TypedResults.Problem(statusCode: failure.StatusCode, title: failure.Title)
            : TypedResults.Ok(new PprofIngestResult(accepted.Count, batch.Dropped));
    }

    /// <param name="Ingested">Rows stored: distinct stacks, labels and links per sample type.</param>
    /// <param name="Dropped">Samples dropped for a value that is negative or past 2^53.</param>
    public sealed record PprofIngestResult(int Ingested, int Dropped);

    /// <summary>The uncompressed profile bytes, or null when they exceed <paramref name="limit"/>.</summary>
    private static async Task<ReadOnlyMemory<byte>?> ReadProfileAsync(HttpContext http, long limit, CancellationToken cancellationToken)
    {
        Stream source;
        if (http.Request.HasFormContentType)
        {
            var form = await http.Request.ReadFormAsync(cancellationToken);
            if ((form.Files.GetFile("profile") ?? form.Files.FirstOrDefault()) is not { } file)
            {
                throw new InvalidEventException("The form has no profile file.");
            }

            source = file.OpenReadStream();
        }
        else
        {
            var encoding = http.Request.Headers.ContentEncoding.ToString().Trim();
            source = encoding.ToLowerInvariant() switch
            {
                "" or "identity" => http.Request.Body,
                "gzip" => new GZipStream(http.Request.Body, CompressionMode.Decompress, leaveOpen: true),
                _ => throw new UnsupportedEncodingException($"Content-Encoding '{encoding}' is not supported; use gzip or none."),
            };
        }

        await using (source)
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > limit)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            // A gzip body (Go writes them so) is unpacked under the same limit, so a small body can't expand without bound.
            return PprofParser.Decompress(buffer.ToArray(), limit);
        }
    }

    private static DateTimeOffset? ParseTime(string text)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
        {
            return seconds >= 0 && seconds < 5_000_000_000 ? DateTimeOffset.UnixEpoch.AddTicks((long)(seconds * TimeSpan.TicksPerSecond)) : null;
        }

        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            ? time
            : null;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IResult TooLarge() =>
        TypedResults.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "The profile is larger than the request body limit.");

    private sealed class UnsupportedEncodingException(string message) : Exception(message);
}
