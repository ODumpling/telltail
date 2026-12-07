using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>
/// A hash of a random password, made once by the server's password hasher, that password sign-in checks a password
/// against when there is no hash to check it against (an unknown user name, a user without a TellTail password) or the
/// sign-in was refused before hashing (a disabled or locked-out user): so those answers take about as long as a wrong
/// password. Made at startup, in the background (<see cref="Warm"/>), so the first sign-in isn't slower.
/// </summary>
public sealed class StandInPassword
{
    private readonly Lazy<string> hash;
    private int verifications;

    public StandInPassword(IServiceScopeFactory scopes)
    {
        hash = new Lazy<string>(
            () =>
            {
                using var scope = scopes.CreateScope();
                var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<TellTailUser>>();
                return hasher.HashPassword(new TellTailUser(), Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)));
            },
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>How many passwords were checked against the stand-in hash (for tests).</summary>
    internal int Verifications => Volatile.Read(ref verifications);

    /// <summary>Makes the hash on the thread pool, if it isn't made yet.</summary>
    public void Warm() => _ = Task.Run(() => hash.Value);

    /// <summary>Checks <paramref name="password"/> against the stand-in hash: the work of a wrong password, for none.</summary>
    public void Verify(IPasswordHasher<TellTailUser> hasher, string password)
    {
        hasher.VerifyHashedPassword(new TellTailUser(), hash.Value, password);
        Interlocked.Increment(ref verifications);
    }
}
