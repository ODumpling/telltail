namespace TellTail.Data.Users;

/// <summary>
/// The one-time token first-run setup needs while no user exists (one row; deleted when setup completes). Kept in the
/// metadata store so every node of a scaled deployment accepts the same token.
/// </summary>
public sealed class SetupToken
{
    public const int SingletonId = 1;

    public const int MaxLength = 64;

    public int Id { get; set; } = SingletonId;

    public required string Token { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
