using System.IO.Compression;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Ingest.Gelf;

namespace TellTail.Server;

/// <summary>
/// GELF over HTTP (<c>POST /ingest/gelf</c>): one GELF message per request, authenticated like every other ingest
/// endpoint. The body may be compressed (<c>Content-Encoding: gzip</c> or <c>deflate</c>, or a GZIP or ZLIB body without
/// the header). <c>202</c> once stored; errors are problem details.
/// </summary>
public static class GelfEndpoints
{
    public static IEndpointRouteBuilder MapGelfIngest(this IEndpointRouteBuilder app)
    {
        app.MapPost("/ingest/gelf", Ingest).WithName("IngestGelf").RequireAuthorization(ApiKeyAuthentication.IngestPolicy);
        return app;
    }

    /// <summary>
    /// Stores the message (unless below the key's minimum level): 202. 400 when it is invalid, 413 larger than
    /// <see cref="GelfOptions.HttpMaxMessageSize"/> (raw or decompressed; with a public key, also its body cap), 415 for
    /// another Content-Encoding; 429 and 503 as for all ingest.
    /// </summary>
    private static async Task<IResult> Ingest(HttpContext http, IOptions<GelfOptions> options, CancellationToken cancellationToken)
    {
        // A public key caps the body, raw and decompressed, at its own (lower) limit.
        var cap = BrowserIngest.PublicKeyBodyCap(http);
        var max = (int)Math.Min(options.Value.HttpMaxMessageSize, cap ?? int.MaxValue);
        var setting = cap < options.Value.HttpMaxMessageSize ? "Ingest:Browser:MaxBodyBytes" : "Ingest:Gelf:HttpMaxMessageSize";
        var contentEncoding = http.Request.Headers.ContentEncoding.ToString().Trim();
        Stream body;
        switch (contentEncoding.ToLowerInvariant())
        {
            case "" or "identity":
                body = http.Request.Body;
                break;
            case "gzip":
                body = new GZipStream(http.Request.Body, CompressionMode.Decompress, leaveOpen: true);
                break;
            case "deflate":
                body = new ZLibStream(http.Request.Body, CompressionMode.Decompress, leaveOpen: true);
                break;
            default:
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status415UnsupportedMediaType,
                    title: $"Content-Encoding '{contentEncoding}' is not supported; use gzip, deflate or none.");
        }

        ReadOnlyMemory<byte> json;
        await using (body)
        {
            try
            {
                if (await ReadAsync(body, max, cancellationToken) is not { } payload)
                {
                    return TooLarge(max, setting);
                }

                switch (GelfPayload.TryDecode(payload, max, out json))
                {
                    case GelfPayloadError.TooLarge:
                        return TooLarge(max, setting);
                    case GelfPayloadError.Invalid:
                        return Invalid("The body is not valid GZIP or ZLIB data.");
                }
            }
            catch (InvalidDataException)
            {
                return Invalid($"The body is not valid {contentEncoding} data.");
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return TooLarge(max, setting);
            }
        }

        if (!GelfParser.TryParse(json, DateTimeOffset.UtcNow, out var e, out var error))
        {
            return Invalid(error);
        }

        var key = http.GetApiKey();
        IReadOnlyList<LogEvent> accepted = key is null ? [e] : ApiKeyIngest.Apply([e], key);
        return await http.StoreAsync(accepted, cancellationToken) ?? TypedResults.StatusCode(StatusCodes.Status202Accepted);
    }

    /// <summary>The body, or null when it is longer than <paramref name="max"/> bytes.</summary>
    private static async Task<ReadOnlyMemory<byte>?> ReadAsync(Stream body, int max, CancellationToken cancellationToken)
    {
        var buffer = new byte[Math.Min(max + 1, 16 * 1024)];
        var length = 0;
        while (true)
        {
            if (length == buffer.Length)
            {
                if (length > max)
                {
                    return null;
                }

                Array.Resize(ref buffer, (int)Math.Min((long)max + 1, buffer.Length * 2L));
            }

            var read = await body.ReadAsync(buffer.AsMemory(length), cancellationToken);
            if (read == 0)
            {
                return length > max ? null : buffer.AsMemory(0, length);
            }

            length += read;
        }
    }

    private static IResult TooLarge(int max, string setting) =>
        TypedResults.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: $"The message is larger than {max} bytes ({setting}).");

    private static IResult Invalid(string title) => TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: title);
}
