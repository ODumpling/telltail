namespace TellTail.Data.HttpChecks;

/// <summary>
/// A synthetic HTTP check: a request the server makes every <see cref="IntervalSeconds"/> (on the cluster leader), judged
/// by its status code and optionally its body. Every run is stored as an event (see the docs' HTTP checks page), so
/// checks work with searches, dashboards and alert rules. The header values are credentials: the API never returns them
/// and the audit log never records them.
/// </summary>
public sealed class HttpCheck
{
    public const int MaxNameLength = 200;
    public const int MaxUrlLength = 2000;
    public const int MaxHeaders = 20;
    public const int MaxHeaderNameLength = 100;
    public const int MaxHeaderValueLength = 4000;
    public const int MaxBodyLength = 16 * 1024;
    public const int MaxContentTypeLength = 200;
    public const int MaxExpectedStatusLength = 200;
    public const int MaxExpectedBodyLength = 1000;
    public const int MaxProperties = 20;
    public const int MaxPropertyNameLength = 100;
    public const int MaxPropertyValueLength = 1000;
    public const int MaxErrorLength = 500;
    public const int MinIntervalSeconds = 10;
    public const int MaxIntervalSeconds = 86_400;
    public const int MinTimeoutSeconds = 1;
    public const int MaxTimeoutSeconds = 60;

    public int Id { get; set; }

    /// <summary>Unique (ignoring case); the events' <c>CheckName</c>.</summary>
    public required string Name { get; set; }

    /// <summary>Absolute http(s) URL, without user info or a fragment.</summary>
    public required string Url { get; set; }

    /// <summary>
    /// <c>GET</c>, <c>HEAD</c>, <c>POST</c>, <c>PUT</c>, <c>PATCH</c> or <c>OPTIONS</c>, among those the server allows
    /// (<c>HttpChecks:AllowedMethods</c>; a run with one it no longer allows is blocked).
    /// </summary>
    public string Method { get; set; } = "GET";

    /// <summary>Request headers, sent as given (values are write-only in the API).</summary>
    public List<HttpCheckHeader> Headers { get; set; } = [];

    /// <summary>Request body (POST, PUT, PATCH only); null sends none.</summary>
    public string? Body { get; set; }

    /// <summary>The body's <c>Content-Type</c>; null with a body: <c>application/json</c>.</summary>
    public string? ContentType { get; set; }

    public int IntervalSeconds { get; set; } = 60;

    /// <summary>
    /// From the start of the request to the end of the response or the first 64 KiB of its body (redirects included);
    /// at most <see cref="IntervalSeconds"/>.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>Status codes that pass: codes and ranges, comma-separated (<c>200-299</c>, <c>200,204,301-302</c>).</summary>
    public string ExpectedStatus { get; set; } = "200-299";

    /// <summary>Text the response body must contain (or, with <see cref="ExpectedBodyIsRegex"/>, match); null: any body.</summary>
    public string? ExpectedBody { get; set; }

    public bool ExpectedBodyIsRegex { get; set; }

    /// <summary>Follow up to 5 redirects (each hop guarded); off: a redirect's status is judged as it is.</summary>
    public bool FollowRedirects { get; set; }

    /// <summary>Added to every event the check writes, as properties.</summary>
    public Dictionary<string, string> Properties { get; set; } = [];

    public bool Enabled { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Goes up on every save; an update sent with an older one is refused.</summary>
    public int Version { get; set; }

    /// <summary>
    /// The latest run as last saved (runs save it when the outcome changes, else at most once a minute); null: never
    /// run. The events hold every run.
    /// </summary>
    public DateTimeOffset? LastRunAt { get; set; }

    /// <summary>See <c>HttpCheckOutcome</c>: <c>ok</c>, <c>status</c>, <c>body</c>, <c>timeout</c>, ...</summary>
    public string? LastOutcome { get; set; }

    public int? LastStatusCode { get; set; }

    public int? LastDurationMs { get; set; }

    public string? LastError { get; set; }
}

/// <summary>A request header a check sends.</summary>
public sealed record HttpCheckHeader(string Name, string Value);
