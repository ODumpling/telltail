using TellTail.Core;
using TellTail.Data.Access;

namespace TellTail.Server;

/// <summary>
/// Looks up the <c>DOMAIN\Group</c> names access policies list (#403) as Windows sign-in's role mapping does, through
/// <see cref="WindowsGroupSids"/> (one lookup per name at a time, given up after <c>Auth:Windows:GroupLookupTimeout</c>), but
/// afresh: an Admin saving a policy is rare, and an answer kept for sign-ins may be from before the group was created or
/// changed. Registered with Windows sign-in only.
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

        try
        {
            return await sids.FindAsync(name, cancellationToken, again: true) is { } sid
                ? WindowsGroupName.Found(sid)
                : WindowsGroupName.Failed("no Windows group has this name (renamed or deleted?): list its current name, or its SID.");
        }
        catch (WindowsGroupLookupException e)
        {
            logger.LogWarning(e, "Couldn't look up the SID of Windows group {Group} for an access policy", name);
            return WindowsGroupName.Failed($"couldn't look up its SID ({failures.Of(e.InnerException ?? e)}): try again, or list the group's SID.");
        }
    }
}
