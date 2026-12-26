using TellTail.Core;
using TellTail.Data.Access;

namespace TellTail.Server;

/// <summary>
/// Looks up the <c>DOMAIN\Group</c> names access policies list (#403) through
/// <see cref="WindowsGroupSids.FindForPolicyAsync"/>: afresh, apart from the answers Windows sign-in's role mapping keeps
/// (a save never makes sign-ins wait for, or fail on, a domain controller), given up after
/// <c>Auth:Windows:GroupLookupTimeout</c>. Only a name a sign-in can be matched by is taken: a group whose SID a Windows
/// sign-in records, never a user's or computer's account (not among a token's groups) nor one that says how a user
/// logged on (<see cref="WindowsGroups.DescribesTheLogon"/>, not recorded), which would make the policy apply to nobody.
/// Registered with Windows sign-in only.
/// </summary>
internal sealed class PolicyWindowsGroups(WindowsGroupSids sids, IWindowsGroupLookup lookup, FailureText failures, ILogger<PolicyWindowsGroups> logger)
    : IWindowsGroupNames
{
    public async Task<WindowsGroupName> LookUpAsync(string name, CancellationToken cancellationToken)
    {
        if (!lookup.Available)
        {
            return WindowsGroupName.Failed("DOMAIN\\Group names are looked up only on a server on Windows: list the group's SID or DN.");
        }

        WindowsAccountSid? account;
        try
        {
            account = await sids.FindForPolicyAsync(name, cancellationToken);
        }
        catch (WindowsGroupLookupException e)
        {
            if (e.InnerException is TimeoutException)
            {
                // A failure the lookup itself logged; a timeout, only this save knows of.
                logger.LogWarning(e, "Couldn't look up the SID of Windows group {Group} for an access policy", name);
            }

            return WindowsGroupName.Failed($"couldn't look up its SID ({failures.Of(e.InnerException ?? e)}): try again, or list the group's SID.");
        }

        return account switch
        {
            null => WindowsGroupName.Failed("no Windows group has this name (renamed or deleted?): list its current name, or its SID."),
            { IsGroup: false } => WindowsGroupName.Failed("a user's or computer's account, not a group: list the user under Users, or a group they are in."),
            { Sid: var sid } when IsAnAccountsOwn(sid) =>
                WindowsGroupName.Failed("a service's, the system's or an anonymous logon's own SID (or a placeholder), never a group of a sign-in: list another group."),
            { Sid: var sid } when WindowsGroups.DescribesTheLogon(sid) =>
                WindowsGroupName.Failed("says how a user logged on, not who they are, so no sign-in records it: list another group."),
            { Sid: var sid } => WindowsGroupName.Found(sid),
        };
    }

    /// <summary>
    /// Whether <paramref name="sid"/> is one Windows calls a well-known group but that is an account's own SID, or a
    /// placeholder, so never among the groups of a sign-in's token: anonymous logon (<c>S-1-5-7</c>), principal self
    /// (<c>-10</c>), SYSTEM, LOCAL SERVICE, NETWORK SERVICE (<c>-18</c> to <c>-20</c>), the creator placeholders
    /// (<c>S-1-3-*</c>), and virtual accounts: services (<c>S-1-5-80-*</c>), application pools (<c>-82-*</c>), virtual
    /// machines (<c>-83-*</c>), Window Manager (<c>-90-*</c>) and font driver hosts (<c>-96-*</c>).
    /// </summary>
    internal static bool IsAnAccountsOwn(string sid)
    {
        var value = sid.Trim().ToUpperInvariant();
        return value is "S-1-5-7" or "S-1-5-10" or "S-1-5-18" or "S-1-5-19" or "S-1-5-20"
            || value.StartsWith("S-1-3-", StringComparison.Ordinal)
            || value.StartsWith("S-1-5-80-", StringComparison.Ordinal)
            || value.StartsWith("S-1-5-82-", StringComparison.Ordinal)
            || value.StartsWith("S-1-5-83-", StringComparison.Ordinal)
            || value.StartsWith("S-1-5-90-", StringComparison.Ordinal)
            || value.StartsWith("S-1-5-96-", StringComparison.Ordinal);
    }
}
