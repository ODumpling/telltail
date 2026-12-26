using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using TellTail.Data;
using TellTail.Data.Tenants;

namespace TellTail.Migration;

/// <summary>Rows copied into one table.</summary>
public sealed record TableCopy(string Table, int Rows);

/// <summary>The target already holds metadata beyond the seed rows its migrations insert.</summary>
public sealed class TargetNotEmptyException(IReadOnlyList<string> tables)
    : Exception($"The target database already has metadata (in {string.Join(", ", tables)}).")
{
    public IReadOnlyList<string> Tables { get; } = tables;
}

/// <summary>
/// The source holds values longer than their PostgreSQL column (SQLite doesn't enforce lengths), e.g. a user name saved
/// before user names were capped.
/// </summary>
public sealed class SourceValueTooLongException(IReadOnlyList<string> columns)
    : Exception($"The metadata has values too long for PostgreSQL: {string.Join("; ", columns)}. Shorten them (for a user, delete and add them again with a shorter name), then run the migration again.")
{
    public IReadOnlyList<string> Columns { get; } = columns;
}

/// <summary>
/// Copies the metadata store, or the tenant registry, from SQLite into PostgreSQL. Every table in the EF model is copied (enumerated from the
/// model, so new entities are included without changes here), ids preserved, in one transaction on the target.
/// </summary>
public static class MetadataMigrator
{
    private const int BatchSize = 1000;

    private static readonly MethodInfo CopyTableMethod =
        typeof(MetadataMigrator).GetMethod(nameof(CopyTableAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo ChangedSeedMethod =
        typeof(MetadataMigrator).GetMethod(nameof(DiffersFromSeedAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>
    /// Brings both databases to the current migration, then replaces the target's rows with the source's and moves the
    /// target's identity sequences past the copied ids. Refuses (<see cref="TargetNotEmptyException"/>) a target that
    /// holds more than its seed rows unless <paramref name="overwrite"/>.
    /// </summary>
    public static Task<IReadOnlyList<TableCopy>> CopyToPostgresAsync(
        MetadataDbContext source, PostgresMetadataDbContext target, bool overwrite, CancellationToken cancellationToken = default) =>
        CopyAsync(source, target, overwrite ? null : TablesWithDataAsync, static _ => true, cancellationToken);

    /// <summary>
    /// Copies the tenant registry (SQLite) into PostgreSQL as <see cref="CopyToPostgresAsync"/> copies metadata: tenants,
    /// super-admins, their access tokens and the audit log, but not their browser sessions (they sign in again) nor the
    /// console's single sign-on keys (<see cref="ConsoleProtectionKey"/>: maybe bound to this machine, and made again as the
    /// server starts, in turn on every node; they only protect cookies of a sign-in under way), nor the SAML messages its
    /// single sign-on used (<see cref="ConsoleSamlMessage"/>: none can be used again without a sign-in under way, which those
    /// keys protect). Without those keys, the key
    /// of each super-admin's authenticator app (encrypted with them) can't come along either; their recovery codes (hashes)
    /// do, and one of them lets them set it up again, before anything else. Refuses (<see cref="TargetNotEmptyException"/>) a target that lists tenants unless <paramref name="overwrite"/>.
    /// </summary>
    public static Task<IReadOnlyList<TableCopy>> CopyRegistryToPostgresAsync(
        SqliteTenantRegistryDbContext source, PostgresTenantRegistryDbContext target, bool overwrite, CancellationToken cancellationToken = default) =>
        CopyAsync(source, target, overwrite ? null : TenantsListedAsync, static row => row switch
        {
            SuperAdminToken { Kind: SuperAdminTokenKind.Session } or ConsoleProtectionKey or ConsoleSamlMessage => false,
            SuperAdmin admin => WithoutTwoFactor(admin),
            _ => true,
        }, cancellationToken);

    /// <summary>
    /// Copies a super-admin without the key of their app (a row read for the copy alone), but one who had it must set it up
    /// again before anything else (<see cref="SuperAdmin.MustSetUpTwoFactor"/>), after the password and one of the recovery
    /// codes they kept: neither the password alone nor whoever has it gets in where they didn't.
    /// </summary>
    private static bool WithoutTwoFactor(SuperAdmin admin)
    {
        admin.MustSetUpTwoFactor |= admin.TwoFactor;
        admin.TwoFactorSecret = null;
        admin.TwoFactorLastStep = 0;
        admin.TwoFactorEnabledAt = null;
        return true;
    }

    private static async Task<IReadOnlyList<string>> TenantsListedAsync(DbContext target, CancellationToken cancellationToken) =>
        await ((TenantRegistryDbContext)target).Tenants.AnyAsync(cancellationToken) ? ["Tenants"] : [];

    /// <param name="used">The target's tables whose rows refuse the copy; null to replace whatever they hold.</param>
    /// <param name="keep">Whether a source row is copied.</param>
    private static async Task<IReadOnlyList<TableCopy>> CopyAsync(
        DbContext source, DbContext target, Func<DbContext, CancellationToken, Task<IReadOnlyList<string>>>? used, Func<object, bool> keep,
        CancellationToken cancellationToken)
    {
        await source.Database.MigrateAsync(cancellationToken);
        await CheckLengthsAsync(source, cancellationToken);
        await target.Database.MigrateAsync(cancellationToken);

        var types = CopyOrder(DesignModel(source));
        await using var transaction = await target.Database.BeginTransactionAsync(cancellationToken);

        // Identifiers here and below come from the model, delimited by the provider. Lock first, so nothing (another
        // copy, a running server) writes between the emptiness check and the copy.
        var tables = string.Join(", ", Tables(DesignModel(target)).Select(t => Delimit(target, t.GetTableName()!, t.GetSchema())));
        var lockTables = $"LOCK TABLE {tables} IN ACCESS EXCLUSIVE MODE";
        await target.Database.ExecuteSqlRawAsync(lockTables, cancellationToken);
        if (used is not null && await used(target, cancellationToken) is { Count: > 0 } refused)
        {
            throw new TargetNotEmptyException(refused);
        }

        // Seed rows (roles, default retention) come from the source like everything else.
        var truncate = $"TRUNCATE TABLE {tables}";
        await target.Database.ExecuteSqlRawAsync(truncate, cancellationToken);

        var copied = new List<TableCopy>();
        foreach (var type in types)
        {
            var copy = (Task<int>)CopyTableMethod.MakeGenericMethod(type.ClrType).Invoke(null, [source, target, type, keep, cancellationToken])!;
            copied.Add(new TableCopy(type.GetTableName()!, await copy));
        }

        await ResetSequencesAsync(target, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return copied;
    }

    /// <summary>Root, table-mapped, non-owned entity types (owned ones travel with their owner).</summary>
    private static IEnumerable<IEntityType> Tables(IModel model) =>
        model.GetEntityTypes().Where(t => t.BaseType is null && !t.IsOwned() && t.GetTableName() is not null);

    /// <summary>Principals before dependents, so foreign keys hold as each table is filled.</summary>
    internal static IReadOnlyList<IEntityType> CopyOrder(IModel model)
    {
        var types = Tables(model).OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        foreach (var type in types)
        {
            var shadow = type.GetDerivedTypesInclusive().SelectMany(t => t.GetDeclaredProperties()).Where(p => p.IsShadowProperty()).ToList();
            if (shadow.Count > 0)
            {
                // No-tracking reads drop shadow values; map them to CLR properties (or teach this copy to read them).
                throw new NotSupportedException(
                    $"{type.DisplayName()} has shadow properties ({string.Join(", ", shadow.Select(p => p.Name))}); the metadata copy can't read them.");
            }
        }

        var ordered = new List<IEntityType>();
        while (ordered.Count < types.Count)
        {
            var next = types.FirstOrDefault(t => !ordered.Contains(t) && Principals(t).All(p => p == t || ordered.Contains(p)))
                ?? throw new NotSupportedException("The metadata model has a foreign key cycle; the copy can't order its tables.");
            ordered.Add(next);
        }

        return ordered;

        static IEnumerable<IEntityType> Principals(IEntityType type) =>
            type.GetDerivedTypesInclusive().SelectMany(t => t.GetDeclaredForeignKeys()).Select(fk => fk.PrincipalEntityType.GetRootType());
    }

    private static async Task<int> CopyTableAsync<T>(DbContext source, DbContext target, IEntityType type, Func<object, bool> keep, CancellationToken cancellationToken)
        where T : class
    {
        // Shared-type entities (e.g. many-to-many join tables) are property bags addressed by name.
        var rows = type.HasSharedClrType ? source.Set<T>(type.Name) : source.Set<T>();
        var into = type.HasSharedClrType ? target.Set<T>(type.Name) : target.Set<T>();
        var count = 0;
        await foreach (var row in rows.AsNoTracking().AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (!keep(row))
            {
                continue;
            }

            into.Add(row);
            if (++count % BatchSize == 0)
            {
                await target.SaveChangesAsync(cancellationToken);
                target.ChangeTracker.Clear();
            }
        }

        await target.SaveChangesAsync(cancellationToken);
        target.ChangeTracker.Clear();
        return count;
    }

    /// <summary>
    /// Tables with rows other than the seed data the migrations put there: more rows, or a seed row that was changed
    /// (e.g. the retention policy saved by a server that already ran on this database).
    /// </summary>
    private static async Task<IReadOnlyList<string>> TablesWithDataAsync(DbContext target, CancellationToken cancellationToken)
    {
        var used = new List<string>();
        foreach (var type in Tables(DesignModel(target)))
        {
            var table = Delimit(target, type.GetTableName()!, type.GetSchema());
            var count = $"SELECT COUNT(*) AS \"Value\" FROM {table}";
            var rows = await target.Database.SqlQueryRaw<long>(count).SingleAsync(cancellationToken);
            var seeds = type.GetDerivedTypesInclusive().SelectMany(t => t.GetSeedData()).ToList();
            if (rows > seeds.Count
                || (rows > 0 && await (Task<bool>)ChangedSeedMethod.MakeGenericMethod(type.ClrType).Invoke(null, [target, type, seeds, cancellationToken])!))
            {
                used.Add(type.GetTableName()!);
            }
        }

        return used;
    }

    /// <summary>True if a row of <paramref name="type"/> isn't one of <paramref name="seeds"/> exactly (every seeded value, by the model's comparers).</summary>
    private static async Task<bool> DiffersFromSeedAsync<T>(
        DbContext target, IEntityType type, IReadOnlyList<IDictionary<string, object?>> seeds, CancellationToken cancellationToken)
        where T : class
    {
        // Values are read through the runtime model (the design-time one has no getters).
        var properties = target.Model.FindEntityType(type.Name)!.GetProperties().ToList();
        var rows = type.HasSharedClrType ? target.Set<T>(type.Name) : target.Set<T>();
        await foreach (var row in rows.AsNoTracking().AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (!seeds.Any(seed => properties.All(p =>
                    !seed.TryGetValue(p.Name, out var value) || p.GetValueComparer().Equals(p.GetGetter().GetClrValue(row), value))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Refuses (<see cref="SourceValueTooLongException"/>) source text longer than its column's maximum length.</summary>
    private static async Task CheckLengthsAsync(DbContext source, CancellationToken cancellationToken)
    {
        var tooLong = new List<string>();
        foreach (var type in Tables(DesignModel(source)))
        {
            var table = StoreObjectIdentifier.Table(type.GetTableName()!, type.GetSchema());
            var limited = type.GetDerivedTypesInclusive().SelectMany(t => t.GetDeclaredProperties())
                .Where(p => p.ClrType == typeof(string) && p.GetMaxLength() is not null && p.GetColumnName(table) is not null);
            foreach (var property in limited)
            {
                var column = property.GetColumnName(table)!;
                var max = property.GetMaxLength()!.Value;
                var count = $"SELECT COUNT(*) AS \"Value\" FROM {Delimit(source, table.Name, table.Schema)} WHERE length({Delimit(source, column)}) > {max}";
                var rows = await source.Database.SqlQueryRaw<long>(count).SingleAsync(cancellationToken);
                if (rows > 0)
                {
                    tooLong.Add($"{rows} {table.Name}.{column} value{(rows == 1 ? "" : "s")} over {max} characters");
                }
            }
        }

        if (tooLong.Count > 0)
        {
            throw new SourceValueTooLongException(tooLong);
        }
    }

    /// <summary>Explicit ids don't advance identity sequences; move each one past the largest copied id.</summary>
    private static async Task ResetSequencesAsync(DbContext target, CancellationToken cancellationToken)
    {
        foreach (var type in Tables(DesignModel(target)))
        {
            var table = StoreObjectIdentifier.Table(type.GetTableName()!, type.GetSchema());
            var qualified = Delimit(target, table.Name, table.Schema);
            var identities = type.GetDerivedTypesInclusive().SelectMany(t => t.GetDeclaredProperties())
                .Where(p => NpgsqlPropertyExtensions.GetValueGenerationStrategy(p, table) is NpgsqlValueGenerationStrategy.IdentityByDefaultColumn
                    or NpgsqlValueGenerationStrategy.IdentityAlwaysColumn);
            foreach (var property in identities)
            {
                var column = Delimit(target, property.GetColumnName(table)!);
                var max = $"SELECT COALESCE(MAX({column}), 0) AS \"Value\" FROM {qualified}";
                var next = await target.Database.SqlQueryRaw<long>(max).SingleAsync(cancellationToken) + 1;

                // Unlike setval, this is undone if the transaction rolls back.
                var restart = $"ALTER TABLE {qualified} ALTER COLUMN {column} RESTART WITH {next}";
                await target.Database.ExecuteSqlRawAsync(restart, cancellationToken);
            }
        }
    }

    /// <summary>The full model: seed data and provider annotations aren't kept in the read-optimized runtime model.</summary>
    internal static IModel DesignModel(DbContext context) => context.GetService<IDesignTimeModel>().Model;

    private static string Delimit(DbContext context, string name, string? schema = null) =>
        context.GetService<ISqlGenerationHelper>().DelimitIdentifier(name, schema);
}
