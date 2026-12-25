using System.Text.RegularExpressions;
using TellTail.Core.Access;
using TellTail.Data.Users;

namespace TellTail.Data.Access;

/// <summary>
/// The single sign-on and directory groups of access policies (#363): how a policy's group names a group a user was
/// stored in at their last sign-in (<see cref="TellTailUser.Groups"/>), what a policy may list, and which of a sign-in's
/// groups are kept when there are more than <see cref="TellTailUser.MaxGroups"/>.
/// </summary>
public static partial class PolicyGroups
{
    /// <summary>What an access policy listing groups tells a user whose groups aren't known yet (#363).</summary>
    public const string SignInAgain = "Sign in again so your groups are known.";

    /// <summary>
    /// Whether the group <paramref name="listed"/> (a policy's, or a provider's role mapping's) names the stored group
    /// <paramref name="stored"/>: the same value (ordinal); for a stored DN, the same DN or its first RDN's value (case,
    /// escaping and spaces ignored, as LDAP role mapping compares them); or the same SID, ignoring case.
    /// </summary>
    public static bool Matches(string listed, string stored)
    {
        ArgumentNullException.ThrowIfNull(listed);
        ArgumentNullException.ThrowIfNull(stored);
        return new Stored([stored]).Names(listed);
    }

    /// <summary>
    /// A user's stored groups, indexed for <see cref="Names"/>: what <see cref="Matches"/> says of each of them, without
    /// parsing every DN again for every group a policy lists.
    /// </summary>
    public sealed class Stored
    {
        private readonly HashSet<string> _values;
        private readonly HashSet<string> _sids = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _dns = new(StringComparer.Ordinal);
        private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

        public Stored(IEnumerable<string> groups)
        {
            ArgumentNullException.ThrowIfNull(groups);
            _values = new HashSet<string>(groups, StringComparer.Ordinal);
            foreach (var group in _values)
            {
                if (IsSid(group))
                {
                    _sids.Add(group.Trim());
                }
                else if (DistinguishedNames.IsDn(group))
                {
                    _dns.Add(DistinguishedNames.NormalizeDn(group));
                    if (DistinguishedNames.FirstRdnValue(group) is { } name)
                    {
                        _names.Add(name);
                    }
                }
            }
        }

        /// <summary>No groups are stored.</summary>
        public bool IsEmpty => _values.Count == 0;

        /// <summary>Whether <paramref name="listed"/> names one of the groups (<see cref="Matches"/>).</summary>
        public bool Names(string listed)
        {
            if (_values.Contains(listed))
            {
                return true;
            }

            var trimmed = listed.Trim();
            if (trimmed.Length == 0)
            {
                return false;
            }

            return IsSid(trimmed) ? _sids.Contains(trimmed)
                : DistinguishedNames.IsDn(trimmed) ? _dns.Contains(DistinguishedNames.NormalizeDn(trimmed))
                : _names.Contains(trimmed);
        }

        /// <summary>Whether any of <paramref name="listed"/> names one of the groups.</summary>
        public bool NamesAny(IEnumerable<string> listed) => !IsEmpty && listed.Any(Names);
    }

    /// <summary>
    /// Groups policies or a role mapping list, indexed to tell which of many stored groups they name (<see cref="Matches"/>)
    /// without parsing each listed DN again for every stored group.
    /// </summary>
    public sealed class Listed
    {
        private readonly HashSet<string> _values;
        private readonly HashSet<string> _sids = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _dns = new(StringComparer.Ordinal);
        private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

        public Listed(IEnumerable<string> listed)
        {
            ArgumentNullException.ThrowIfNull(listed);
            _values = new HashSet<string>(listed, StringComparer.Ordinal);
            foreach (var group in _values)
            {
                var trimmed = group.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                if (IsSid(trimmed))
                {
                    _sids.Add(trimmed);
                }
                else if (DistinguishedNames.IsDn(trimmed))
                {
                    _dns.Add(DistinguishedNames.NormalizeDn(trimmed));
                }
                else
                {
                    _names.Add(trimmed);
                }
            }
        }

        /// <summary>Whether one of the listed groups names the stored group <paramref name="stored"/>.</summary>
        public bool Names(string stored)
        {
            if (_values.Contains(stored))
            {
                return true;
            }

            if (IsSid(stored))
            {
                return _sids.Contains(stored.Trim());
            }

            return DistinguishedNames.IsDn(stored)
                && (_dns.Contains(DistinguishedNames.NormalizeDn(stored))
                    || (_names.Count > 0 && DistinguishedNames.FirstRdnValue(stored) is { } name && _names.Contains(name)));
        }
    }

    /// <summary>Whether <paramref name="value"/> is a SID (<c>S-1-5-21-…</c>).</summary>
    public static bool IsSid(string value) => SidPattern().IsMatch(value.Trim());

    /// <summary>
    /// Whether <paramref name="value"/> is a <c>DOMAIN\Group</c> name: a policy can't list one (its SID is looked up at
    /// sign-in only for role mapping), but its SID or DN.
    /// </summary>
    public static bool IsAccountName(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Contains('\\', StringComparison.Ordinal) && !DistinguishedNames.IsDn(trimmed);
    }

    /// <summary>
    /// The groups a policy lists, from what was submitted: trimmed, distinct (ordinal), in the order given; or the errors.
    /// </summary>
    public static (List<string> Groups, List<string> Errors) Validate(IEnumerable<string?>? submitted)
    {
        var groups = new List<string>();
        var errors = new List<string>();
        foreach (var entry in submitted ?? [])
        {
            var group = entry?.Trim() ?? "";
            if (group.Length is 0 or > AccessPolicy.MaxGroupLength || group.Any(char.IsControl))
            {
                AddOnce(errors, $"Enter groups of 1–{AccessPolicy.MaxGroupLength} characters, without control characters.");
                continue;
            }

            if (IsAccountName(group))
            {
                errors.Add($"{group}: use the group's SID or DN (DOMAIN\\Group names aren't looked up).");
                continue;
            }

            if (!groups.Contains(group, StringComparer.Ordinal))
            {
                groups.Add(group);
            }
        }

        if (groups.Count > AccessPolicy.MaxGroups)
        {
            errors.Add($"List at most {AccessPolicy.MaxGroups} groups.");
        }

        return (groups, errors);

        static void AddOnce(List<string> errors, string error)
        {
            if (!errors.Contains(error))
            {
                errors.Add(error);
            }
        }
    }

    /// <summary>
    /// What is stored of a sign-in's <paramref name="groups"/>: each once (ordinal), empty ones and ones longer than
    /// <see cref="TellTailUser.MaxGroupLength"/> left out, and at most <see cref="TellTailUser.MaxGroups"/> of them. Over
    /// that, those <paramref name="listed"/> names (the groups policies and the role mapping list) are kept first.
    /// <paramref name="dropped"/> counts what was left out.
    /// </summary>
    public static List<string> Cap(IEnumerable<string> groups, IReadOnlyCollection<string> listed, out int dropped)
    {
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(listed);
        dropped = 0;
        var distinct = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            if (string.IsNullOrWhiteSpace(group) || group.Length > TellTailUser.MaxGroupLength)
            {
                dropped++;
            }
            else if (seen.Add(group))
            {
                distinct.Add(group);
            }
        }

        if (distinct.Count <= TellTailUser.MaxGroups)
        {
            return distinct;
        }

        var index = new Listed(listed);
        var named = distinct.Where(index.Names).ToHashSet(StringComparer.Ordinal);
        var kept = distinct.Where(named.Contains).Concat(distinct.Where(g => !named.Contains(g))).Take(TellTailUser.MaxGroups).ToHashSet(StringComparer.Ordinal);
        dropped += distinct.Count - kept.Count;

        // In the order the provider sent them.
        return [.. distinct.Where(kept.Contains)];
    }

    [GeneratedRegex(@"^S-1-\d+(-\d+)+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SidPattern();
}
