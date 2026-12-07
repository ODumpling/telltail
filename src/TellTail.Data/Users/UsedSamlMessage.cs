namespace TellTail.Data.Users;

/// <summary>
/// A SAML assertion or sign-in request already used, kept until it could no longer be accepted anyway, so it can't be
/// used again (replayed) on any node sharing the metadata store. Never backed up.
/// </summary>
public sealed class UsedSamlMessage
{
    /// <summary>Length of <see cref="Id"/>: lowercase hex SHA-256.</summary>
    public const int IdLength = 64;

    /// <summary>Lowercase hex SHA-256 of what was used (the kind, the identity provider and the message's ID).</summary>
    public required string Id { get; set; }

    /// <summary>When the message would be refused anyway (expired); the row may be deleted after that.</summary>
    public DateTimeOffset ExpiresAt { get; set; }
}
