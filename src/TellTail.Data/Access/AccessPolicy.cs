using TellTail.Core.Access;

namespace TellTail.Data.Access;

/// <summary>
/// An access policy (#181): what the callers it applies to may read. Its <see cref="Filter"/> is ANDed into every read
/// of events and spans (search, aggregates, piped queries, exports, live tail, traces, the alerts they create), and its
/// <see cref="HiddenAttributes"/> are never returned to them, nor can their queries read them. It applies to users of
/// <see cref="Roles"/> (Viewer, Editor), to users in <see cref="Groups"/>, to <see cref="UserIds"/> and to the read API
/// keys <see cref="ApiKeyIds"/>; never to an Admin. A caller several policies apply to gets all of them at once (<see cref="AccessScope"/>): policies
/// only take away.
/// </summary>
public sealed class AccessPolicy
{
    public const int MaxNameLength = 100;
    public const int MaxDescriptionLength = 500;

    /// <summary>Most hidden names one policy holds.</summary>
    public const int MaxHidden = 100;

    /// <summary>Longest hidden name, as TQL writes it.</summary>
    public const int MaxHiddenLength = 500;

    /// <summary>Most users, and most API keys, one policy lists.</summary>
    public const int MaxMembers = 1000;

    /// <summary>Most groups one policy lists.</summary>
    public const int MaxGroups = 100;

    /// <summary>Longest group a policy lists.</summary>
    public const int MaxGroupLength = 512;

    public int Id { get; set; }

    public required string Name { get; set; }

    public string? Description { get; set; }

    /// <summary>A TQL filter on events and spans (it must parse for both); null for every row.</summary>
    public string? Filter { get; set; }

    /// <summary>Attributes and resource attributes hidden, as TQL names them (<c>Email</c>, <c>`user.email`</c>, <c>@Resource.host.name</c>).</summary>
    public List<string> HiddenAttributes { get; set; } = [];

    /// <summary>The roles (<c>Viewer</c>, <c>Editor</c>) whose users it applies to.</summary>
    public List<string> Roles { get; set; } = [];

    /// <summary>
    /// The single sign-on and directory groups whose users it applies to (#363), as <see cref="PolicyGroups.Matches"/>
    /// compares them with the groups stored at each user's last sign-in (<see cref="Users.TellTailUser.Groups"/>).
    /// </summary>
    public List<string> Groups { get; set; } = [];

    /// <summary>The users it applies to, by id (also when their role isn't in <see cref="Roles"/>).</summary>
    public List<string> UserIds { get; set; } = [];

    /// <summary>The read API keys it applies to, by id.</summary>
    public List<int> ApiKeyIds { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Raised on every change: a concurrency token, and part of the scope's key (a live tail sees its policy changed).</summary>
    public int Version { get; set; }

    /// <summary>The policy as a scope reads it.</summary>
    public AccessRule ToRule() => new(Id, Name, Filter, HiddenAttributes);
}
