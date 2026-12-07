namespace TellTail.Data.Assistant;

/// <summary>The API the assistant's language model endpoint speaks.</summary>
public enum AssistantProvider
{
    /// <summary>
    /// A chat completions API (<c>POST {BaseUrl}/chat/completions</c>), as self-hosted model servers and many hosted
    /// services offer it.
    /// </summary>
    OpenAiCompatible,

    /// <summary>The Anthropic Messages API (<c>POST {BaseUrl}/v1/messages</c>).</summary>
    Anthropic,
}

/// <summary>
/// The natural-language assistant's endpoint (Admins; one row, off until an Admin turns it on). <see cref="ApiKey"/> is a
/// credential: the API never returns it and the audit log never records it. <see cref="DataSharing"/> is a separate switch:
/// until it is on, nothing from stored events or spans is sent (only questions, queries and property names).
/// </summary>
public sealed class AssistantSettings
{
    public const int SingletonId = 1;
    public const int MaxUrlLength = 2000;
    public const int MaxModelLength = 200;
    public const int MaxApiKeyLength = 1000;

    public int Id { get; set; } = SingletonId;

    public bool Enabled { get; set; }

    public AssistantProvider Provider { get; set; } = AssistantProvider.OpenAiCompatible;

    /// <summary>
    /// The API's base URL: for <see cref="AssistantProvider.OpenAiCompatible"/> up to and including the version
    /// (<c>http://models:8000/v1</c>); for <see cref="AssistantProvider.Anthropic"/> without it (null: the public API).
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>The model name the endpoint expects; null for Anthropic uses the server's default.</summary>
    public string? Model { get; set; }

    /// <summary>Sent as a bearer token (chat completions) or <c>x-api-key</c> (Anthropic); none when null.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Whether "explain this event / trace" may send stored data (redacted, capped) to the endpoint.</summary>
    public bool DataSharing { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>Goes up on every save. A concurrency token: a save based on an older read is refused.</summary>
    public int Version { get; set; }
}
