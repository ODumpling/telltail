namespace TellTail.Data.Tenants;

/// <summary>
/// A SAML assertion or sign-in request of the super-admins' console's single sign-on already used, kept until it could no
/// longer be accepted anyway, so it can't be used again (replayed) on any node sharing the registry. The console's own,
/// as its identity provider is: no tenant's are here, nor these in a tenant's. Never copied when the registry moves.
/// </summary>
public sealed class ConsoleSamlMessage
{
    /// <summary>Length of <see cref="Id"/>: lowercase hex SHA-256.</summary>
    public const int IdLength = 64;

    /// <summary>Lowercase hex SHA-256 of what was used (the kind, the identity provider and the message's ID).</summary>
    public required string Id { get; set; }

    /// <summary>When the message would be refused anyway (expired); the row may be deleted after that.</summary>
    public DateTimeOffset ExpiresAt { get; set; }
}
