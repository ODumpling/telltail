namespace TellTail.Data.Access;

/// <summary>
/// Looks up the SID of a Windows <c>DOMAIN\Group</c> name an access policy lists, when the policy is saved (#403). The
/// server registers one only with Windows sign-in on; without one, a policy can list Windows groups by SID or DN only.
/// </summary>
public interface IWindowsGroupNames
{
    /// <summary>
    /// The SID of the group named <paramref name="name"/>, or why there is none (no group has that name, the lookup failed
    /// or timed out, the server isn't on Windows), asked afresh: not an answer kept from an earlier lookup.
    /// </summary>
    Task<WindowsGroupName> LookUpAsync(string name, CancellationToken cancellationToken);
}

/// <summary>What looking up a <c>DOMAIN\Group</c> name found: its <see cref="Sid"/>, or the <see cref="Error"/> to show.</summary>
public sealed record WindowsGroupName(string? Sid, string? Error)
{
    public static WindowsGroupName Found(string sid) => new(sid, null);

    public static WindowsGroupName Failed(string error) => new(null, error);
}

/// <summary>
/// The SIDs of the <c>DOMAIN\Group</c> names an access policy save lists, by name (ignoring case), looked up before the
/// save's transaction (<see cref="AccessPolicyService.LookUpGroupsAsync"/>): a lookup may take seconds, and must not hold
/// the metadata store's write lock meanwhile.
/// </summary>
public sealed class PolicyGroupLookups
{
    internal PolicyGroupLookups(Dictionary<string, WindowsGroupName> found)
    {
        Found = found;
    }

    /// <summary>No <c>DOMAIN\Group</c> name was listed.</summary>
    public static PolicyGroupLookups None { get; } = new(new Dictionary<string, WindowsGroupName>(StringComparer.OrdinalIgnoreCase));

    internal IReadOnlyDictionary<string, WindowsGroupName> Found { get; }
}
