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
    /// user filter matching uid or mail would).
    /// </summary>
    public LdapEntry Add(string userName, string password, string[]? groups = null, string? id = null, string? alias = null, string? email = null)
    {
        var entry = new LdapEntry($"uid={userName},ou=people,dc=example,dc=org", id ?? $"entryUUID:{Guid.NewGuid()}", userName, email, groups ?? []);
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

        return Task.FromResult(account.Password == password ? LdapResult.Succeeded(account.Entry) : new LdapResult(LdapOutcome.WrongPassword));
    }
}
