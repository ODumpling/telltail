namespace TellTail.Shipping;

/// <summary>The request body a receiver takes (<see cref="ForwardingEncoding"/>).</summary>
public enum ShippingKind
{
    /// <summary>Newline-delimited CLEF, as CLEF ingest endpoints take it.</summary>
    Clef,

    /// <summary>OTLP/HTTP logs, binary protobuf.</summary>
    Otlp,
}

/// <summary>Where and how <see cref="ShippingSender"/> POSTs: the URL, the body's kind and the API key (with the header it goes in).</summary>
/// <param name="ApiKeyHeader">Null or empty: <see cref="ShippingSender.DefaultApiKeyHeader"/>.</param>
public sealed record ShippingTarget(ShippingKind Kind, string Url, string? ApiKey, string? ApiKeyHeader)
{
    /// <summary>The path a URL with none gets: <c>/ingest/clef</c> for CLEF, <c>/v1/logs</c> for OTLP.</summary>
    public static string DefaultPath(ShippingKind kind) => kind == ShippingKind.Otlp ? "/v1/logs" : "/ingest/clef";

    /// <summary>
    /// A receiver URL as used: absolute http(s) without credentials or a fragment; with no path (and no query),
    /// <see cref="DefaultPath"/> for the kind, otherwise exactly as given. Null with <paramref name="error"/> when it can't be.
    /// </summary>
    public static string? NormalizeUrl(string text, ShippingKind kind, out string? error)
    {
        error = null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "Enter an absolute http:// or https:// URL.";
            return null;
        }

        if (uri.UserInfo.Length > 0)
        {
            error = "Put credentials in the API key, not the URL.";
            return null;
        }

        if (uri.Fragment.Length > 0)
        {
            error = "Remove the #fragment: it isn't sent.";
            return null;
        }

        return uri.AbsolutePath == "/" && uri.Query.Length == 0 ? new UriBuilder(uri) { Path = DefaultPath(kind) }.Uri.AbsoluteUri : text;
    }
}

/// <summary>How long to wait before retrying a failed request.</summary>
public static class RetryBackoff
{
    /// <summary>
    /// Exponential from <paramref name="initial"/> (doubling per failure) with jitter (50–100 %), at most
    /// <paramref name="max"/>; or the receiver's <paramref name="retryAfter"/> when longer (so <c>Retry-After: 0</c> can't make
    /// a sender retry in a loop), also at most <paramref name="max"/>.
    /// </summary>
    /// <param name="failures">Failures in a row, from 1.</param>
    public static TimeSpan Delay(int failures, TimeSpan initial, TimeSpan max, TimeSpan? retryAfter)
    {
        var exponential = initial.TotalMilliseconds * Math.Pow(2, Math.Min(Math.Max(failures, 1) - 1, 30));
        var capped = Math.Min(exponential, max.TotalMilliseconds);
        var delay = TimeSpan.FromMilliseconds(capped * (0.5 + (Random.Shared.NextDouble() * 0.5)));
        if (retryAfter is { } wait && wait > delay)
        {
            delay = wait < max ? wait : max;
        }

        return delay;
    }
}
