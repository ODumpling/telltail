using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>An in-memory <see cref="ILdapDirectory"/>: accounts by user name (any case), each with a password, id and groups.</summary>
internal sealed class FakeLdapDirectory : ILdapDirectory
{
    private readonly ConcurrentDictionary<string, (LdapEntry Entry, string Password)> _accounts = new(StringComparer.OrdinalIgnoreCase);
    private int _calls;
    private int _binds;

    /// <summary>Every sign-in answers <see cref="LdapOutcome.Unavailable"/>.</summary>
    public bool Unavailable { get; set; }

    /// <summary>Every bind as a user is turned down without judging the password (busy, unwilling to perform, ...).</summary>
    public bool RefuseBinds { get; set; }

    /// <summary>
    /// Runs inside <c>mayBind</c>, before the server's check: say, to change the user while the directory searches, or
    /// to throw as a failing check would.
    /// </summary>
    public Func<Task>? DuringMayBind { get; set; }

    /// <summary>How many sign-ins asked the directory.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>How many sign-ins got as far as binding as the user, sending their password.</summary>
    public int Binds => Volatile.Read(ref _binds);

    /// <summary>
    /// Adds (or replaces) an account found by <paramref name="userName"/> and, if given, <paramref name="alias"/> (as a
    /// user filter matching uid or mail would). <paramref name="userNames"/>: the entry's user name attribute holds these
    /// values rather than only <paramref name="userName"/>. <paramref name="dn"/>: the entry's DN, by default under
    /// <c>ou=people,dc=example,dc=org</c>.
    /// </summary>
    public LdapEntry Add(
        string userName,
        string password,
        string[]? groups = null,
        string? id = null,
        string? alias = null,
        string? email = null,
        string[]? userNames = null,
        string? dn = null,
        string? sid = null)
    {
        // An objectSid goes through its binary form, as the directory sends it.
        var entry = new LdapEntry(dn ?? $"uid={userName},ou=people,dc=example,dc=org", id ?? $"entryUUID:{Guid.NewGuid()}", userName, email, groups ?? [])
        {
            Sid = sid is null ? null : SecurityIdentifiers.FromBinary(SecurityIdentifiers.ToBinary(sid)),
        };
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
    /// anonymous bind the directory accepts (under the found entry's DN, so it looks like a success). Like
    /// <see cref="LdapDirectory"/>, it binds only once <c>mayBind</c> allows it.
    /// </summary>
    public async Task<LdapResult> AuthenticateAsync(
        string userName, string password, Func<string, CancellationToken, Task<bool>> mayBind, CancellationToken cancellationToken)
    {
        Assert.NotEmpty(password);
        Interlocked.Increment(ref _calls);
        if (Unavailable)
        {
            return new LdapResult(LdapOutcome.Unavailable);
        }

        if (!_accounts.TryGetValue(userName, out var account))
        {
            return new LdapResult(LdapOutcome.UnknownUser);
        }

        var during = DuringMayBind;
        async Task<bool> Check(string id, CancellationToken ct)
        {
            if (during is not null)
            {
                await during();
            }

            return await mayBind(id, ct);
        }

        if (await LdapDirectory.CheckMayBindAsync(Check, account.Entry.Id, NullLogger.Instance, cancellationToken) is { } notBound)
        {
            return notBound == LdapOutcome.Unavailable ? new LdapResult(notBound) : new LdapResult(notBound, Id: account.Entry.Id);
        }

        Interlocked.Increment(ref _binds);
        if (RefuseBinds)
        {
            return new LdapResult(LdapOutcome.Refused, Id: account.Entry.Id);
        }

        var sent = password.Split('\0')[0];
        return sent.Length == 0 || account.Password == sent
            ? LdapResult.Succeeded(account.Entry)
            : new LdapResult(LdapOutcome.WrongPassword, Id: account.Entry.Id);
    }

    /// <summary>The filters each lookup was given, filled in with its values (escaped).</summary>
    public ConcurrentQueue<string> Lookups { get; } = new();

    /// <summary>
    /// Finds the account named by the first value (the account name, as the default Windows filter's
    /// <c>sAMAccountName={0}</c> would); <paramref name="filter"/>, filled in, is recorded in <see cref="Lookups"/>.
    /// </summary>
    public Task<LdapResult> FindAsync(string filter, string[] values, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        Lookups.Enqueue(LdapFilter.Format(filter, values));
        if (Unavailable)
        {
            return Task.FromResult(new LdapResult(LdapOutcome.Unavailable));
        }

        return Task.FromResult(_accounts.TryGetValue(values[0], out var account)
            ? LdapResult.Succeeded(account.Entry)
            : new LdapResult(LdapOutcome.UnknownUser));
    }
}
