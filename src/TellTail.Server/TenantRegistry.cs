using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using TellTail.Data.ApiKeys;
using TellTail.Data.Audit;
using TellTail.Data.Retention;
using TellTail.Data.Tenants;

namespace TellTail.Server;

/// <summary>What of a tenant's data is kept by a provider: events (<see cref="Tenant.StorageProvider"/>) or metadata (<see cref="Tenant.MetadataProvider"/>).</summary>
internal enum TenantData
{
    Events,
    Metadata,
}

/// <summary>How a super-admin's sign-in went.</summary>
internal enum SuperAdminSignIn
{
    Succeeded,
    Failed,
    LockedOut,
}

/// <summary>
/// The tenant registry (<see cref="TenantRegistryDbContext"/>): tenants, super-admins, their sessions and tokens, and the
/// audit log of what they did. Only <see cref="TenantSupervisor"/>, the super-admins' console and <see cref="TenantCommand"/>
/// have one; no tenant's container does.
/// </summary>
internal sealed class TenantRegistry(TenantStorage storage, TimeProvider time)
{
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(8);

    /// <summary>How long the audit log goes back, as a tenant's does unless its Admins change it.</summary>
    public static readonly TimeSpan AuditLifetime = TimeSpan.FromDays(RetentionSettings.DefaultAuditDays);

    /// <summary>Wrong passwords in a row that lock a super-admin out for <see cref="LockoutTime"/>, as for users.</summary>
    public const int MaxFailedSignIns = 5;

    public static readonly TimeSpan LockoutTime = TimeSpan.FromMinutes(5);

    /// <summary>Fewest characters a password may have, as for users.</summary>
    public const int MinPasswordLength = 12;

    private const int TokenPrefixLength = 12;

    /// <summary>Moves the registry from SQLite to Postgres (<see cref="MigrateCommand"/>).</summary>
    public const string MigrateRegistryCommand = "TellTail.Server migrate registry --to postgres";

    private static readonly PasswordHasher<SuperAdmin> Hasher = new();

    // What a password is checked against when there is nothing to check it against, so every answer takes as long.
    private static readonly Lazy<string> StandIn = new(() => Hasher.HashPassword(null!, Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))));

    private TenantRegistryDbContext Open() => storage.Postgres is { } postgres
        ? new PostgresTenantRegistryDbContext(PostgresTenantRegistryDbContext.OptionsFor(postgres))
        : new SqliteTenantRegistryDbContext(SqliteTenantRegistryDbContext.OptionsFor(storage.Root));

    /// <summary>Creates the registry if needed and applies pending migrations; nodes starting together take turns.</summary>
    /// <exception cref="TenantStorageException">There are tenants in the SQLite registry, and the server now uses Postgres.</exception>
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(storage.Root);
        if (storage.Postgres is not null && await CountInAsync(storage.Root, cancellationToken) is > 0 and var left)
        {
            // Its own registry, in Postgres, would be empty: every tenant and super-admin gone, with nothing to say why.
            throw new TenantStorageException(
                $"There {(left == 1 ? "is 1 tenant" : $"are {left} tenants")} in the registry in SQLite ({Path.Combine(storage.Root, SqliteTenantRegistryDbContext.FileName)}), "
                + $"and Metadata:Provider is now Postgres. Move the registry with {MigrateRegistryCommand} (with the server stopped and its new settings), "
                + "or set Metadata:Provider back to Sqlite; or, to go on without these tenants, move that file away.");
        }

        await using var db = Open();
        await using var turn = storage.Postgres is { } postgres ? await TakeTurnAsync(db, postgres, cancellationToken) : null;
        await db.Database.MigrateAsync(cancellationToken);
        _ = Task.Run(() => StandIn.Value, CancellationToken.None);
    }

    /// <summary>How many tenants the SQLite registry in <paramref name="folder"/> has, if there is one. Leaves the file closed, so the folder can be moved.</summary>
    internal static async Task<int> CountInAsync(string folder, CancellationToken cancellationToken)
    {
        if (!File.Exists(Path.Combine(folder, SqliteTenantRegistryDbContext.FileName)))
        {
            return 0;
        }

        await using var db = new SqliteTenantRegistryDbContext(SqliteTenantRegistryDbContext.OptionsFor(folder));
        try
        {
            return (await db.Database.GetAppliedMigrationsAsync(cancellationToken)).Any() ? await db.Tenants.CountAsync(cancellationToken) : 0;
        }
        finally
        {
            SqliteConnection.ClearPool((SqliteConnection)db.Database.GetDbConnection());
        }
    }

    private static async Task<NpgsqlConnection> TakeTurnAsync(TenantRegistryDbContext db, string postgres, CancellationToken cancellationToken)
    {
        try
        {
            return await Cluster.TakeStartupTurnAsync(postgres, cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InvalidCatalogName)
        {
            // TenantCommand before the server's first start: the lock is in the database, so that comes first.
            try
            {
                await db.GetService<IRelationalDatabaseCreator>().CreateAsync(cancellationToken);
            }
            catch (PostgresException exists) when (exists.SqlState is PostgresErrorCodes.DuplicateDatabase or PostgresErrorCodes.UniqueViolation)
            {
            }

            return await Cluster.TakeStartupTurnAsync(postgres, cancellationToken);
        }
    }

    // Tenants

    public async Task<IReadOnlyList<Tenant>> ListAsync(CancellationToken cancellationToken)
    {
        await using var db = Open();
        return await db.Tenants.AsNoTracking().OrderBy(t => t.Slug).ToListAsync(cancellationToken);
    }

    public async Task<Tenant?> FindAsync(string slug, CancellationToken cancellationToken)
    {
        await using var db = Open();
        return await db.Tenants.AsNoTracking().SingleOrDefaultAsync(t => t.Slug == slug, cancellationToken);
    }

    /// <summary>To the microsecond, as Postgres keeps it: a time read back is the one that was written.</summary>
    private DateTimeOffset Now()
    {
        var now = time.GetUtcNow();
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    /// <summary>A new entry, or null when the slug is taken (in any state).</summary>
    public async Task<Tenant?> AddAsync(string slug, string name, CancellationToken cancellationToken, TenantState state = TenantState.Provisioning)
    {
        var id = Guid.NewGuid();
        var now = Now();
        var tenant = new Tenant
        {
            Id = id,
            Slug = slug,
            Name = name,
            State = state,
            StorageName = Tenant.StorageNameOf(slug, id),
            StorageProvider = storage.StorageProvider,
            MetadataProvider = storage.MetadataProvider,
            CreatedAt = now,
            StateChangedAt = now,
        };
        await using var db = Open();
        db.Tenants.Add(tenant);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return tenant;
        }
        catch (DbUpdateException) when (FindTaken(slug))
        {
            return null;
        }

        bool FindTaken(string taken)
        {
            using var check = Open();
            return check.Tenants.Any(t => t.Slug == taken);
        }
    }

    /// <summary>
    /// Moves the tenant from one of the states <paramref name="from"/> to <paramref name="to"/>, and returns it as it is then;
    /// null when it isn't in one (any more), or not <paramref name="since"/> then.
    /// </summary>
    public async Task<Tenant?> SetStateAsync(Guid id, TenantState[] from, TenantState to, CancellationToken cancellationToken, DateTimeOffset? since = null)
    {
        var now = Now();
        await using var db = Open();
        var tenants = db.Tenants.Where(t => t.Id == id && from.Contains(t.State));
        if (since is { } changedAt)
        {
            tenants = tenants.Where(t => t.StateChangedAt == changedAt);
        }

        // Read first: once the state has changed, nothing is left that can fail.
        if (await tenants.AsNoTracking().SingleOrDefaultAsync(cancellationToken) is not { } tenant
            || await tenants.ExecuteUpdateAsync(s => s.SetProperty(t => t.State, to).SetProperty(t => t.StateChangedAt, now), cancellationToken) != 1)
        {
            return null;
        }

        tenant.State = to;
        tenant.StateChangedAt = now;
        return tenant;
    }

    /// <summary>
    /// Records that the tenant's events or metadata (<paramref name="data"/>) are kept by <paramref name="to"/> now, if they
    /// were kept by <paramref name="from"/> until then and the tenant is active or disabled; false when not (any more).
    /// </summary>
    public async Task<bool> SetProviderAsync(Guid id, TenantData data, string from, string to, CancellationToken cancellationToken)
    {
        await using var db = Open();
        var tenants = db.Tenants.Where(t => t.Id == id && (t.State == TenantState.Active || t.State == TenantState.Disabled));
        return await (data == TenantData.Events
            ? tenants.Where(t => t.StorageProvider == from).ExecuteUpdateAsync(s => s.SetProperty(t => t.StorageProvider, to), cancellationToken)
            : tenants.Where(t => t.MetadataProvider == from).ExecuteUpdateAsync(s => s.SetProperty(t => t.MetadataProvider, to), cancellationToken)) == 1;
    }

    public async Task<bool> RenameAsync(Guid id, string name, CancellationToken cancellationToken)
    {
        await using var db = Open();
        return await db.Tenants.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Name, name), cancellationToken) == 1;
    }

    /// <summary>Forgets the tenant; only once its stores are gone. False when it is gone already, or its state changed after <paramref name="since"/>.</summary>
    public async Task<bool> RemoveAsync(Guid id, CancellationToken cancellationToken, DateTimeOffset? since = null)
    {
        await using var db = Open();
        var tenants = db.Tenants.Where(t => t.Id == id);
        if (since is { } changedAt)
        {
            tenants = tenants.Where(t => t.StateChangedAt == changedAt);
        }

        return await tenants.ExecuteDeleteAsync(cancellationToken) == 1;
    }

    /// <summary>Puts the entry of a tenant back if it was removed; false when another tenant has its slug by now.</summary>
    public async Task<bool> KeepAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        if (await FindAsync(tenant.Slug, cancellationToken) is { } there)
        {
            return there.Id == tenant.Id;
        }

        await using var db = Open();
        db.Tenants.Add(tenant);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            // Taken just now, or done without an answer.
            if (await FindAsync(tenant.Slug, cancellationToken) is { } since)
            {
                return since.Id == tenant.Id;
            }

            throw;
        }
    }

    // Super-admins

    public async Task<IReadOnlyList<SuperAdmin>> ListSuperAdminsAsync(CancellationToken cancellationToken)
    {
        await using var db = Open();
        return await db.SuperAdmins.AsNoTracking().OrderBy(a => a.NormalizedName).ToListAsync(cancellationToken);
    }

    /// <summary>Why a super-admin can't be called <paramref name="name"/> or have <paramref name="password"/>, or null.</summary>
    public static string? CheckCredentials(string? name, string? password) =>
        string.IsNullOrWhiteSpace(name) || name.Trim().Length > SuperAdmin.MaxNameLength || name.Any(char.IsControl)
            ? $"Use a user name of 1 to {SuperAdmin.MaxNameLength} characters."
            : CheckPassword(password);

    public static string? CheckPassword(string? password) =>
        password is null || password.Length < MinPasswordLength ? $"Use a password of at least {MinPasswordLength} characters." : null;

    /// <summary>A new super-admin, or null when the name is taken.</summary>
    public async Task<SuperAdmin?> AddSuperAdminAsync(string name, string password, CancellationToken cancellationToken)
    {
        var admin = new SuperAdmin { UserName = name.Trim(), NormalizedName = SuperAdmin.Normalize(name), PasswordHash = "", CreatedAt = time.GetUtcNow() };
        admin.PasswordHash = Hasher.HashPassword(admin, password);
        await using var db = Open();
        if (await db.SuperAdmins.AnyAsync(a => a.NormalizedName == admin.NormalizedName, cancellationToken))
        {
            return null;
        }

        db.SuperAdmins.Add(admin);
        await db.SaveChangesAsync(cancellationToken);
        return admin;
    }

    /// <summary>
    /// The super-admin made by single sign-on for the identity <paramref name="subject"/> of <paramref name="issuer"/>, and
    /// whether they were made just now: on its first sign-in, called <paramref name="name"/> (or, when that is taken, with
    /// <c>-2</c>, <c>-3</c>... after it). Never one with a password, whatever their name or email.
    /// </summary>
    public async Task<(SuperAdmin Admin, bool Created)> FindOrAddExternalAsync(string issuer, string subject, string name, CancellationToken cancellationToken)
    {
        var baseName = ExternalName(name);
        for (var attempt = 0; ; attempt++)
        {
            if (await FindExternalAsync(issuer, subject, cancellationToken) is { } found)
            {
                return (found, false);
            }

            await using var db = Open();
            var userName = baseName;
            for (var suffix = 2; await TakenAsync(SuperAdmin.Normalize(userName)); suffix++)
            {
                userName = $"{baseName}-{suffix}";
            }

            var admin = new SuperAdmin
            {
                UserName = userName,
                NormalizedName = SuperAdmin.Normalize(userName),
                PasswordHash = "",
                ExternalIssuer = issuer,
                ExternalSubject = subject,
                CreatedAt = time.GetUtcNow(),
            };
            db.SuperAdmins.Add(admin);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return (admin, true);
            }
            catch (DbUpdateException) when (attempt < 5)
            {
                // The same identity's first sign-in on another node, or another one taking the name: look again.
            }

            Task<bool> TakenAsync(string normalized) => db.SuperAdmins.AnyAsync(a => a.NormalizedName == normalized, cancellationToken);
        }
    }

    /// <summary>The super-admin single sign-on made for the identity <paramref name="subject"/> of <paramref name="issuer"/>, if any.</summary>
    public async Task<SuperAdmin?> FindExternalAsync(string issuer, string subject, CancellationToken cancellationToken)
    {
        await using var db = Open();
        return await db.SuperAdmins.AsNoTracking().SingleOrDefaultAsync(a => a.ExternalIssuer == issuer && a.ExternalSubject == subject, cancellationToken);
    }

    /// <summary>A super-admin's name from what an identity provider calls them: without control characters, short enough to take a <c>-N</c> suffix.</summary>
    internal static string ExternalName(string name)
    {
        var kept = new string([.. name.Trim().Where(c => !char.IsControl(c))]);
        kept = kept[..Math.Min(kept.Length, SuperAdmin.MaxNameLength - 12)].Trim();
        return kept.Length > 0 ? kept : "super-admin";
    }

    /// <summary>Ends every session (and token) of a super-admin.</summary>
    public async Task EndSessionsAsync(int id, CancellationToken cancellationToken)
    {
        await using var db = Open();
        await db.Tokens.Where(t => t.SuperAdminId == id).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    /// Sets a super-admin's password, ends their sessions and deletes their tokens, and lifts a lockout; null when there is none
    /// with this id. <c>External</c>: they sign in with single sign-on, and nothing was changed. With
    /// <paramref name="resetTwoFactor"/>, ends their two-factor sign-in too, at once (<c>TwoFactorReset</c>: they had it).
    /// </summary>
    public async Task<(SuperAdmin? Admin, bool External, bool TwoFactorReset)> SetPasswordAsync(
        int id, string password, CancellationToken cancellationToken, bool resetTwoFactor = false)
    {
        var hash = Hasher.HashPassword(null!, password);
        await using var db = Open();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.SuperAdmins.Where(a => a.Id == id && a.ExternalSubject == null).ExecuteUpdateAsync(
            s => s.SetProperty(a => a.PasswordHash, hash).SetProperty(a => a.FailedSignIns, 0).SetProperty(a => a.LockedUntil, (DateTimeOffset?)null)
                .SetProperty(a => a.FailedCodes, 0).SetProperty(a => a.TwoFactorLockouts, 0),
            cancellationToken) != 1)
        {
            return (null, await db.SuperAdmins.AnyAsync(a => a.Id == id, cancellationToken), false);
        }

        await db.Tokens.Where(t => t.SuperAdminId == id).ExecuteDeleteAsync(cancellationToken);
        var reset = resetTwoFactor && await RemoveTwoFactorAsync(db, id, current: null, cancellationToken);
        var admin = await db.SuperAdmins.AsNoTracking().SingleAsync(a => a.Id == id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (admin, false, reset);
    }

    /// <summary>Removes a super-admin with their sessions and tokens, unless they are the last one.</summary>
    public async Task<(SuperAdmin? Removed, bool Last)> RemoveSuperAdminAsync(int id, CancellationToken cancellationToken)
    {
        await using var db = Open();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // All their rows are held first, in one order, so two removals at once can't both find the other still there, and
        // a session or token being made (IssueAsync) is waited for, not failed on. SQLite has one writer anyway.
        foreach (var each in await db.SuperAdmins.Select(a => a.Id).OrderBy(a => a).ToListAsync(cancellationToken))
        {
            await HoldAsync(db, each, cancellationToken);
        }

        if (await db.SuperAdmins.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, cancellationToken) is not { } admin)
        {
            return (null, false);
        }

        if (!await db.SuperAdmins.AnyAsync(other => other.Id != id, cancellationToken))
        {
            return (null, true);
        }

        await db.SuperAdmins.Where(a => a.Id == id).ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (admin, false);
    }

    /// <summary>Locks a super-admin's row until the transaction ends (an update that changes nothing); false when there is none.</summary>
    private static async Task<bool> HoldAsync(TenantRegistryDbContext db, int id, CancellationToken cancellationToken) =>
        await db.SuperAdmins.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.FailedSignIns, a => a.FailedSignIns), cancellationToken) == 1;

    /// <summary>
    /// Checks a password; wrong ones in a row lock the account for a while. An unknown name, or one who signs in with single
    /// sign-on (an empty hash, which no password matches), takes as long to answer as a wrong password.
    /// </summary>
    public async Task<(SuperAdminSignIn Result, SuperAdmin? Admin)> CheckPasswordAsync(string name, string password, CancellationToken cancellationToken)
    {
        var normalized = SuperAdmin.Normalize(name);
        var now = time.GetUtcNow();
        await using var db = Open();
        var admin = await db.SuperAdmins.AsNoTracking().SingleOrDefaultAsync(a => a.NormalizedName == normalized, cancellationToken);
        var locked = admin?.LockedUntil > now;
        var standIn = admin is null || locked || admin.PasswordHash.Length == 0;
        var valid = Hasher.VerifyHashedPassword(admin!, standIn ? StandIn.Value : admin!.PasswordHash, password) != PasswordVerificationResult.Failed;
        if (standIn)
        {
            return (locked ? SuperAdminSignIn.LockedOut : SuperAdminSignIn.Failed, admin);
        }

        if (valid)
        {
            // Ends the count of wrong passwords; of wrong codes (counted apart) only a right code does: else a known password
            // would let anyone try codes without end, a few at a time.
            await (ConsoleTwoFactor.AsksForCode(admin!) ? ResetFailedPasswordsAsync(admin!.Id, cancellationToken) : ResetFailedSignInsAsync(admin!.Id, cancellationToken));
            return (SuperAdminSignIn.Succeeded, admin);
        }

        await CountFailedSignInAsync(admin!.Id, cancellationToken);
        return (SuperAdminSignIn.Failed, admin);
    }

    /// <summary>
    /// Counts a wrong password of a super-admin; enough in a row lock them out for <see cref="LockoutTime"/>, always as long:
    /// anyone who knows the name can make them. Wrong codes are counted apart (<see cref="AdmitCodeAsync"/>), and a longer
    /// lock of theirs stays: a wrong password checked while one was set mustn't cut it short.
    /// </summary>
    internal async Task CountFailedSignInAsync(int id, CancellationToken cancellationToken)
    {
        // Counted in the database: attempts at once on several nodes all count.
        await using var db = Open();
        var rows = db.SuperAdmins.Where(a => a.Id == id);
        await rows.ExecuteUpdateAsync(s => s.SetProperty(a => a.FailedSignIns, a => a.FailedSignIns + 1), cancellationToken);
        DateTimeOffset? until = time.GetUtcNow() + LockoutTime;
        await rows.Where(a => a.FailedSignIns >= MaxFailedSignIns)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.FailedSignIns, 0).SetProperty(a => a.LockedUntil, a => a.LockedUntil > until ? a.LockedUntil : until), cancellationToken);
    }

    /// <summary>Longest a run of two-factor lockouts (<see cref="SuperAdmin.TwoFactorLockouts"/>) grows to.</summary>
    public static readonly TimeSpan MaxCodeLockoutTime = TimeSpan.FromDays(1);

    /// <summary>
    /// How long wrong codes lock an account after <paramref name="lockouts"/> lockouts in a row: <see cref="LockoutTime"/>,
    /// twice as long each time, up to <see cref="MaxCodeLockoutTime"/>.
    /// </summary>
    public static TimeSpan CodeLockoutTime(int lockouts) =>
        lockouts >= 16 ? MaxCodeLockoutTime : TimeSpan.FromTicks(Math.Min(LockoutTime.Ticks << lockouts, MaxCodeLockoutTime.Ticks));

    /// <summary>
    /// Lets a two-factor code of a super-admin be checked, counting it as wrong (<see cref="SuperAdmin.FailedCodes"/>, apart
    /// from wrong passwords) until <see cref="ResetFailedSignInsAsync"/> says it was right; false while they are locked out.
    /// Counted before it is checked, in one update: attempts at once, on any node, all wait their turn, and the one that
    /// makes <see cref="MaxFailedSignIns"/> locks the account for the rest, for <see cref="CodeLockoutTime"/> after the
    /// <paramref name="lockouts"/> before it (as read with the code).
    /// </summary>
    public async Task<bool> AdmitCodeAsync(int id, int lockouts, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        DateTimeOffset? until = now + CodeLockoutTime(lockouts);
        await using var db = Open();

        // Each SET reads the row as it was.
        return await db.SuperAdmins.Where(a => a.Id == id && (a.LockedUntil == null || a.LockedUntil <= now)).ExecuteUpdateAsync(
            s => s.SetProperty(a => a.LockedUntil, a => a.FailedCodes + 1 >= MaxFailedSignIns ? until : a.LockedUntil)
                .SetProperty(a => a.TwoFactorLockouts, a => a.FailedCodes + 1 >= MaxFailedSignIns ? a.TwoFactorLockouts + 1 : a.TwoFactorLockouts)
                .SetProperty(a => a.FailedCodes, a => a.FailedCodes + 1 >= MaxFailedSignIns ? 0 : a.FailedCodes + 1),
            cancellationToken) == 1;
    }

    /// <summary>Ends the counts of wrong passwords and codes, a lockout, and a run of them, after a sign-in got through.</summary>
    public async Task ResetFailedSignInsAsync(int id, CancellationToken cancellationToken)
    {
        await using var db = Open();
        await db.SuperAdmins.Where(a => a.Id == id).ExecuteUpdateAsync(
            s => s.SetProperty(a => a.FailedSignIns, 0).SetProperty(a => a.FailedCodes, 0).SetProperty(a => a.LockedUntil, (DateTimeOffset?)null)
                .SetProperty(a => a.TwoFactorLockouts, 0),
            cancellationToken);
    }

    /// <summary>Ends the count of wrong passwords (not of codes) after a right one.</summary>
    private async Task ResetFailedPasswordsAsync(int id, CancellationToken cancellationToken)
    {
        await using var db = Open();
        await db.SuperAdmins.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.FailedSignIns, 0), cancellationToken);
    }

    public async Task<SuperAdmin?> FindSuperAdminAsync(int id, CancellationToken cancellationToken)
    {
        await using var db = Open();
        return await db.SuperAdmins.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, cancellationToken);
    }

    // Two-factor sign-in (ConsoleTwoFactor)

    /// <summary>
    /// Takes a code of the time step <paramref name="step"/> of the super-admin's key <paramref name="secret"/>, while
    /// <paramref name="uses"/> second factors were taken (<see cref="SuperAdmin.TwoFactorUses"/>, as read with the code):
    /// false when a code of it, or of a later step, was taken already (on any node), another second factor was meanwhile,
    /// or the key changed.
    /// </summary>
    public async Task<bool> UseTwoFactorStepAsync(int id, string secret, long step, long uses, CancellationToken cancellationToken)
    {
        await using var db = Open();
        return await db.SuperAdmins.Where(a => a.Id == id && a.TwoFactorSecret == secret && a.TwoFactorLastStep < step && a.TwoFactorUses == uses)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.TwoFactorLastStep, step).SetProperty(a => a.TwoFactorUses, uses + 1), cancellationToken) == 1;
    }

    /// <summary>
    /// Uses up the super-admin's recovery code with this hash, while <paramref name="uses"/> second factors were taken (as
    /// <see cref="UseTwoFactorStepAsync"/>); false when they have no such code, or another second factor was taken meanwhile.
    /// </summary>
    public async Task<bool> UseRecoveryCodeAsync(int id, string hash, long uses, CancellationToken cancellationToken)
    {
        await using var db = Open();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.SuperAdmins.Where(a => a.Id == id && a.TwoFactorUses == uses)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.TwoFactorUses, uses + 1), cancellationToken) != 1
            || await db.RecoveryCodes.Where(c => c.SuperAdminId == id && c.CodeHash == hash).ExecuteDeleteAsync(cancellationToken) != 1)
        {
            return false;
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<int> RecoveryCodesLeftAsync(int id, CancellationToken cancellationToken)
    {
        await using var db = Open();
        return await db.RecoveryCodes.CountAsync(c => c.SuperAdminId == id, cancellationToken);
    }

    /// <summary>
    /// Gives a super-admin with a password the key <paramref name="secret"/> (encrypted), whose code of the time step
    /// <paramref name="step"/> confirmed it, and recovery codes with these hashes, in place of any they had; ends all their
    /// sessions. When the session <paramref name="settingUp"/> set it up, returns a new one in its place, for that browser:
    /// it held a session of the password alone, and copies of that one's cookie don't get in with the new key. Not enabled
    /// when their key isn't <paramref name="replacing"/> (null: none) any more, <paramref name="settingUp"/> has ended (a new
    /// password, say), or they are gone.
    /// </summary>
    public async Task<(bool Enabled, string? Session)> EnableTwoFactorAsync(
        int id, string? replacing, string secret, long step, IReadOnlyList<string> hashes, int? settingUp, CancellationToken cancellationToken)
    {
        var now = Now();
        await using var db = Open();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // The row is held from here: a new password at once ends the session first, or waits and ends the new one.
        if (await db.SuperAdmins.Where(a => a.Id == id && a.ExternalSubject == null && a.TwoFactorSecret == replacing).ExecuteUpdateAsync(
                s => s.SetProperty(a => a.TwoFactorSecret, secret).SetProperty(a => a.TwoFactorLastStep, step).SetProperty(a => a.TwoFactorEnabledAt, now)
                    .SetProperty(a => a.MustSetUpTwoFactor, false).SetProperty(a => a.TwoFactorUses, a => a.TwoFactorUses + 1),
                cancellationToken) != 1
            || (settingUp is { } session && !await db.Tokens.AnyAsync(
                t => t.Id == session && t.SuperAdminId == id && t.Kind == SuperAdminTokenKind.Session && t.ExpiresAt > now, cancellationToken)))
        {
            return (false, null);
        }

        // Sessions of the password alone (or of the key replaced), by whoever had it, end; access tokens are for scripts, and stay.
        await db.Tokens.Where(t => t.SuperAdminId == id && t.Kind == SuperAdminTokenKind.Session).ExecuteDeleteAsync(cancellationToken);
        await ReplaceRecoveryCodesAsync(db, id, hashes, cancellationToken);
        string? newSession = null;
        if (settingUp is not null)
        {
            db.Tokens.Add(NewSession(id, secondFactor: true, out newSession));
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return (true, newSession);
    }

    /// <summary>New recovery codes, with these hashes, for a super-admin whose key is <paramref name="secret"/>; false when it isn't any more.</summary>
    public async Task<bool> SetRecoveryCodesAsync(int id, string secret, IReadOnlyList<string> hashes, CancellationToken cancellationToken)
    {
        await using var db = Open();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.SuperAdmins.Where(a => a.Id == id && a.TwoFactorSecret == secret)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.TwoFactorSecret, a => a.TwoFactorSecret), cancellationToken) != 1)
        {
            return false;
        }

        await ReplaceRecoveryCodesAsync(db, id, hashes, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Ends a super-admin's two-factor sign-in, with their recovery codes, and a lockout wrong codes caused; they sign in
    /// with the password alone again (or set it up again, where it is required). Only while their key is <paramref name="current"/>, when that is given: a code of
    /// one app doesn't remove another, set up meanwhile. Null when there is no super-admin with this id; <c>Had</c>: whether
    /// they had it (and it was removed).
    /// </summary>
    public async Task<(SuperAdmin? Admin, bool Had)> RemoveTwoFactorAsync(int id, CancellationToken cancellationToken, string? current = null)
    {
        await using var db = Open();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var had = await RemoveTwoFactorAsync(db, id, current, cancellationToken);
        var admin = await db.SuperAdmins.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (admin, had);
    }

    private static async Task<bool> RemoveTwoFactorAsync(TenantRegistryDbContext db, int id, string? current, CancellationToken cancellationToken)
    {
        // One who must set it up again (MustSetUpTwoFactor) has it too, as far as a reset goes: no longer.
        if (await db.SuperAdmins.Where(a => a.Id == id && (a.TwoFactorSecret != null || (current == null && a.MustSetUpTwoFactor)) && (current == null || a.TwoFactorSecret == current)).ExecuteUpdateAsync(
            s => s.SetProperty(a => a.TwoFactorSecret, (string?)null).SetProperty(a => a.TwoFactorLastStep, 0).SetProperty(a => a.TwoFactorEnabledAt, (DateTimeOffset?)null)
                .SetProperty(a => a.MustSetUpTwoFactor, false)
                .SetProperty(a => a.FailedSignIns, 0).SetProperty(a => a.LockedUntil, (DateTimeOffset?)null).SetProperty(a => a.FailedCodes, 0).SetProperty(a => a.TwoFactorLockouts, 0),
            cancellationToken) != 1)
        {
            return false;
        }

        await db.RecoveryCodes.Where(c => c.SuperAdminId == id).ExecuteDeleteAsync(cancellationToken);
        return true;
    }

    private static async Task ReplaceRecoveryCodesAsync(TenantRegistryDbContext db, int id, IReadOnlyList<string> hashes, CancellationToken cancellationToken)
    {
        await db.RecoveryCodes.Where(c => c.SuperAdminId == id).ExecuteDeleteAsync(cancellationToken);
        db.RecoveryCodes.AddRange(hashes.Select(hash => new SuperAdminRecoveryCode { SuperAdminId = id, CodeHash = hash }));
        await db.SaveChangesAsync(cancellationToken);
    }

    // Sessions and tokens

    /// <summary>
    /// Adds a session or token while it holds the super-admin's row, if <paramref name="allowed"/> then. A new password ends
    /// all there are and changes that row first: so it waits and ends this one too, or was first, and this one isn't allowed.
    /// </summary>
    private static async Task<bool> IssueAsync(TenantRegistryDbContext db, SuperAdminToken token, Func<Task<bool>> allowed, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await HoldAsync(db, token.SuperAdminId, cancellationToken) || !await allowed())
        {
            return false;
        }

        db.Tokens.Add(token);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// A new browser session for <paramref name="admin"/>, as <see cref="CheckPasswordAsync"/> (or a second factor) found
    /// them; returns what its cookie holds, or null when their password or two-factor key was changed since: a password
    /// checked just before two-factor sign-in was set up, say, doesn't get in without a code after it.
    /// <paramref name="secondFactor"/>: they gave one (<see cref="SuperAdminToken.SecondFactor"/>).
    /// </summary>
    public async Task<string?> CreateSessionAsync(SuperAdmin admin, CancellationToken cancellationToken, bool secondFactor = false)
    {
        var now = time.GetUtcNow();
        await using var db = Open();
        await db.Tokens.Where(t => t.Kind == SuperAdminTokenKind.Session && t.ExpiresAt <= now).ExecuteDeleteAsync(cancellationToken);
        var session = NewSession(admin.Id, secondFactor, out var secret);
        return await IssueAsync(
            db,
            session,
            () => db.SuperAdmins.AnyAsync(a => a.Id == admin.Id && a.PasswordHash == admin.PasswordHash && a.TwoFactorSecret == admin.TwoFactorSecret, cancellationToken),
            cancellationToken) ? secret : null;
    }

    private SuperAdminToken NewSession(int adminId, bool secondFactor, out string secret)
    {
        var now = time.GetUtcNow();
        secret = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        return new SuperAdminToken
        {
            SuperAdminId = adminId,
            Kind = SuperAdminTokenKind.Session,
            Name = "",
            TokenHash = ApiKeyTokens.Hash(secret),
            TokenPrefix = "",
            CreatedAt = now,
            ExpiresAt = now + SessionLifetime,
            SecondFactor = secondFactor,
        };
    }

    /// <summary>A new access token, made in the session <paramref name="sessionId"/>; null when that has ended.</summary>
    public async Task<(SuperAdminToken Token, string Secret)?> CreateTokenAsync(
        int superAdminId, int sessionId, string name, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var secret = SuperAdminToken.Prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var token = new SuperAdminToken
        {
            SuperAdminId = superAdminId,
            Kind = SuperAdminTokenKind.Access,
            Name = name,
            TokenHash = ApiKeyTokens.Hash(secret),
            TokenPrefix = secret[..TokenPrefixLength],
            CreatedAt = now,
            ExpiresAt = now + lifetime,
        };
        await using var db = Open();
        return await IssueAsync(db, token, InSessionAsync, cancellationToken) ? (token, secret) : null;

        // As of when the row is held: waiting for it can take until after the session ran out.
        Task<bool> InSessionAsync()
        {
            var then = time.GetUtcNow();
            return db.Tokens.AnyAsync(
                t => t.Id == sessionId && t.SuperAdminId == superAdminId && t.Kind == SuperAdminTokenKind.Session && t.ExpiresAt > then, cancellationToken);
        }
    }

    /// <summary>The unexpired session or token (a <paramref name="kind"/>) with this secret, with its super-admin.</summary>
    public async Task<SuperAdminToken?> FindTokenAsync(string secret, SuperAdminTokenKind kind, CancellationToken cancellationToken)
    {
        var hash = ApiKeyTokens.Hash(secret);
        await using var db = Open();
        var token = await db.Tokens.AsNoTracking().Include(t => t.SuperAdmin).SingleOrDefaultAsync(t => t.TokenHash == hash && t.Kind == kind, cancellationToken);
        return token is not null && token.ExpiresAt > time.GetUtcNow() ? token : null;
    }

    /// <summary>The access tokens of a super-admin, newest first.</summary>
    public async Task<IReadOnlyList<SuperAdminToken>> ListTokensAsync(int superAdminId, CancellationToken cancellationToken)
    {
        await using var db = Open();
        return await db.Tokens.AsNoTracking()
            .Where(t => t.SuperAdminId == superAdminId && t.Kind == SuperAdminTokenKind.Access)
            .OrderByDescending(t => t.Id).ToListAsync(cancellationToken);
    }

    /// <summary>Deletes a session or token of the super-admin; null when they have none with this id.</summary>
    public async Task<SuperAdminToken?> DeleteTokenAsync(int superAdminId, int id, SuperAdminTokenKind kind, CancellationToken cancellationToken)
    {
        await using var db = Open();
        var token = await db.Tokens.SingleOrDefaultAsync(t => t.Id == id && t.SuperAdminId == superAdminId && t.Kind == kind, cancellationToken);
        if (token is null)
        {
            return null;
        }

        db.Tokens.Remove(token);
        await db.SaveChangesAsync(cancellationToken);
        return token;
    }

    // The console's key ring (ConsoleKeyRing): Data Protection reads and writes it synchronously.

    /// <summary>Whether every node reads this registry (Postgres), and so the console's keys: none may be tied to one machine.</summary>
    public bool Shared => storage.Postgres is not null;

    /// <summary>On Postgres, the cluster's startup turn (<see cref="Cluster.TakeStartupTurnAsync"/>), held until disposed; else null.</summary>
    public async Task<IAsyncDisposable?> TakeStartupTurnAsync(CancellationToken cancellationToken) =>
        storage.Postgres is { } postgres ? await Cluster.TakeStartupTurnAsync(postgres, cancellationToken) : null;

    public IReadOnlyList<string> ConsoleKeys()
    {
        using var db = Open();
        return [.. db.ConsoleKeys.AsNoTracking().OrderBy(k => k.Id).Select(k => k.Xml)];
    }

    public void AddConsoleKey(string? name, string xml)
    {
        using var db = Open();
        db.ConsoleKeys.Add(new ConsoleProtectionKey { FriendlyName = name, Xml = xml });
        db.SaveChanges();
    }

    // The console's SAML sign-in (ConsoleSaml)

    /// <summary>
    /// Records that the console's SAML sign-in used the message <paramref name="key"/> (<see cref="SamlReplayGuard.Key"/>),
    /// until <paramref name="expiresAt"/>, and forgets those past theirs; false when it was used already (on any node).
    /// </summary>
    public async Task<bool> UseSamlMessageAsync(string key, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var db = Open();
        await db.ConsoleSamlMessages.Where(m => m.ExpiresAt < now).ExecuteDeleteAsync(cancellationToken);
        db.ConsoleSamlMessages.Add(new ConsoleSamlMessage { Id = key, ExpiresAt = expiresAt.ToUniversalTime() });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            // Its key is taken: used before, here or on another node. Anything else the store got wrong isn't a
            // replay: it's thrown, so the sign-in fails as such (logged) instead of being audited as replayed.
            await using var check = Open();
            if (await check.ConsoleSamlMessages.AnyAsync(m => m.Id == key, cancellationToken))
            {
                return false;
            }

            throw;
        }
    }

    // Audit log

    public async Task AppendAsync(AuditEntry entry, CancellationToken cancellationToken)
    {
        await using var db = Open();
        db.AuditEntries.Add(entry.Truncated());
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Forgets entries older than <see cref="AuditLifetime"/>: failed sign-ins are recorded too, and anyone can make those.</summary>
    public async Task PruneAuditAsync(CancellationToken cancellationToken)
    {
        await using var db = Open();
        var cutoff = time.GetUtcNow() - AuditLifetime;
        await db.AuditEntries.Where(e => e.Timestamp < cutoff).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>Newest first; <paramref name="before"/> is the id of the last entry already seen.</summary>
    public async Task<IReadOnlyList<AuditEntry>> AuditAsync(long? before, int limit, CancellationToken cancellationToken)
    {
        await using var db = Open();
        return await db.AuditEntries.AsNoTracking()
            .Where(e => before == null || e.Id < before)
            .OrderByDescending(e => e.Id).Take(limit).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The newest audit entry of the action about the tenant, or null. Not one of an earlier tenant of its slug: only those after
    /// its creation's (or adoption's) entry, by id rather than time, which nodes' clocks may not agree on; with none (a tenant
    /// from before the audit log, or whose creation couldn't be recorded), all of the slug's.
    /// </summary>
    public async Task<AuditEntry?> LastAuditAsync(string action, Tenant tenant, CancellationToken cancellationToken)
    {
        await using var db = Open();
        var about = db.AuditEntries.AsNoTracking().Where(e => e.TargetType == AuditTargets.Tenant && e.TargetId == tenant.Slug);
        var made = await about
            .Where(e => (e.Action == TenantAuditActions.TenantCreate || e.Action == TenantAuditActions.TenantAdopt) && e.Outcome == AuditOutcome.Success)
            .MaxAsync(e => (long?)e.Id, cancellationToken) ?? 0;
        return await about.Where(e => e.Action == action && e.Id > made).OrderByDescending(e => e.Id).FirstOrDefaultAsync(cancellationToken);
    }
}
