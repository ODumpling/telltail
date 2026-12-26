namespace TellTail.Data.Tenants;

/// <summary>
/// A Data Protection key of the super-admins' console (its single sign-on's cookies and tickets, its two-factor keys), kept
/// in the registry so that every node has the same ones. No tenant's key ring is here, nor this one in a tenant's.
/// </summary>
public sealed class ConsoleProtectionKey
{
    public const int MaxNameLength = 256;

    public int Id { get; set; }

    /// <summary>The name Data Protection gives the key (<c>key-&lt;id&gt;</c>).</summary>
    public string? FriendlyName { get; set; }

    /// <summary>The key's XML, encrypted when <c>DataProtection:CertificatePath</c> is set.</summary>
    public required string Xml { get; set; }
}
