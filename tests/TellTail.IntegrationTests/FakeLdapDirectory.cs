using System.Collections.Concurrent;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>An in-memory <see cref="ILdapDirectory"/>: accounts by user name (any case), each with a password, id and groups.</summary>
internal sealed class FakeLdapDirectory : ILdapDirectory
{
    private readonly ConcurrentDictionary<string, (LdapEntry Entry, string Password)> _accounts = new(StringComparer.OrdinalIgnoreCase);
    private int _calls;

    /// <summary>Every sign-in answers <see cref="LdapOutcome.Unavailable"/>.</summary>
    public bool Unavailable { get; set; }

    /// <summary>How many sign-ins asked the directory.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>
    /// Adds (or replaces) an account found by <paramref name="userName"/> and, if given, <paramref name="alias"/> (as a
    /// user filter matching uid or mail would). <paramref name="userNames"/>: the entry's user name attribute holds these
    /// values rather than only <paramref name="userName"/>.
    /// </summary>
    public LdapEntry Add(
        string userName, string password, string[]? groups = null, string? id = null, string? alias = null, string? email = null, string[]? userNames = null)
    {
        var entry = new LdapEntry($"uid={userName},ou=people,dc=example,dc=org", id ?? $"entryUUID:{Guid.NewGuid()}", userName, email, groups ?? []);
        if (userNames is not null)
        {
            entry = entry with { UserNameValues = userNames };
        }

        _accounts[userName] = (entry, password);
        if (alias is not null)
        {
            _accounts[alias] = (entry, password);
        }

        return entry;
    }

    public void SetGroups(string userName, params string[] groups)
    {
        var (entry, password) = _accounts[userName];
        _accounts[userName] = (entry with { Groups = groups }, password);
    }

    /// <summary>
    /// Like a real directory behind a C client library: the password ends at its first NUL, and an empty one is an
    /// anonymous bind the directory accepts (under the found entry's DN, so it looks like a success).
    /// </summary>
    public Task<LdapResult> AuthenticateAsync(string userName, string password, CancellationToken cancellationToken)
    {
        Assert.NotEmpty(password);
        Interlocked.Increment(ref _calls);
        if (Unavailable)
        {
            return Task.FromResult(new LdapResult(LdapOutcome.Unavailable));
        }

        if (!_accounts.TryGetValue(userName, out var account))
        {
            return Task.FromResult(new LdapResult(LdapOutcome.UnknownUser));
        }

        var sent = password.Split('\0')[0];
        return Task.FromResult(
            sent.Length == 0 || account.Password == sent
                ? LdapResult.Succeeded(account.Entry)
                : new LdapResult(LdapOutcome.WrongPassword, Id: account.Entry.Id));
    }
}
