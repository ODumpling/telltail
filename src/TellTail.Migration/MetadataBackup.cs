using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Inputs;
using TellTail.Data.Retention;
using TellTail.Data.Rollups;
using TellTail.Data.Users;

namespace TellTail.Migration;

/// <summary>What a backup holds: its format, schema and where it came from, and the rows of each table.</summary>
/// <param name="Schema">The metadata schema: the name of the last migration (the same for every database provider).</param>
/// <param name="Provider">The database it was taken from (<c>Sqlite</c> or <c>Postgres</c>); restores go to either.</param>
public sealed record BackupSummary(
    int Format, string Schema, DateTimeOffset CreatedAt, string? ServerVersion, string Provider, IReadOnlyList<TableCopy> Tables)
{
    public int Rows => Tables.Sum(t => t.Rows);
}

/// <summary>A decrypted, checked backup, ready for <see cref="MetadataBackup.RestoreAsync"/>.</summary>
public sealed class BackupContents
{
    internal BackupContents(BackupSummary summary, bool olderSchema, IReadOnlyList<(IEntityType Type, List<object> Rows)> tables)
    {
        Summary = summary;
        OlderSchema = olderSchema;
        Tables = tables;
    }

    public BackupSummary Summary { get; }

    /// <summary>
    /// Taken before the last schema change (but not before <see cref="MetadataBackup.RestorableFrom"/>): tables and columns
    /// added since are left at their defaults (and seed rows).
    /// </summary>
    public bool OlderSchema { get; }

    internal IReadOnlyList<(IEntityType Type, List<object> Rows)> Tables { get; }
}

/// <summary>
/// Encrypted backups of the metadata store (<see cref="BackupCipher"/>) and restoring them, on SQLite or PostgreSQL in
/// either direction. Every table of the EF model is included (enumerated from the model, so new entities are included
/// without changes here) except <see cref="Excluded"/>. Inside the envelope is a gzip-compressed JSON document:
/// <c>{ format, createdAt, serverVersion, provider, schema, migration, tables: { "&lt;table&gt;": [ { "&lt;property&gt;": value, ... } ] } }</c>,
/// values as the model's .NET values (not a provider's column values), so it doesn't depend on the database.
/// </summary>
public static class MetadataBackup
{
    /// <summary>The JSON document's format; a newer one is refused.</summary>
    public const int Format = 1;

    public const string FileExtension = ".ttbackup";

    /// <summary>
    /// The oldest metadata schema a backup may come from (a migration name, as in <see cref="BackupSummary.Schema"/>).
    /// Restoring an older schema fills what was added since with defaults, which is only right while every migration
    /// since is additive: <b>move it to a new migration that moves, renames, splits or rewrites existing data</b> (as
    /// <c>AlertChannelDelivery</c> copied each rule's delivery state onto its channel links), or whose new columns
    /// need values other than the model's defaults. Both providers must have a migration of this name.
    /// </summary>
    public const string RestorableFrom = "AlertChannelDelivery";

    /// <summary>Largest decompressed document read or written (a forged archive can't expand without bound).</summary>
    public const long MaxDocumentBytes = 256L * 1024 * 1024;

    /// <summary>Largest archive a restore takes (and a backup may be).</summary>
    public const long MaxArchiveBytes = 256L * 1024 * 1024;

    private const int BatchSize = 1000;

    /// <summary>The name of each SQLite copy's folder in <see cref="WorkFolder"/> starts with this.</summary>
    internal const string CopyFolderPrefix = "telltail-backup-";

    /// <summary>
    /// Never backed up or replaced: the audit log (an append-only record of what happened on this server; a restore
    /// is recorded in it, never rewrites it), the sign-in cookie keys (the deployment's own, so restoring keeps
    /// sessions signed in as the restored users allow), the SAML messages already used (restoring older ones would
    /// forget newer ones, which could then be replayed until they expire), the object storage inputs' progress
    /// (restoring an older copy would read again, and store twice, every object finished since), and the hours of late
    /// events the rollups are still to build again (restoring older ones would forget those noted since, leaving their
    /// events out of the rollups).
    /// </summary>
    public static readonly IReadOnlyList<Type> Excluded =
        [typeof(AuditEntry), typeof(DataProtectionKey), typeof(UsedSamlMessage), typeof(S3InputState), typeof(S3InputObject), typeof(RollupLateHour)];

    private static readonly JsonSerializerOptions Values = new() { Converters = { new JsonStringEnumConverter() } };

    private static readonly MethodInfo ReadMethod = typeof(MetadataBackup).GetMethod(nameof(ReadRows), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo AddMethod = typeof(MetadataBackup).GetMethod(nameof(AddRowsAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>The tables a backup holds, principals before dependents (the design-time model of <paramref name="db"/>).</summary>
    public static IReadOnlyList<IEntityType> Tables(DbContext db) =>
        [.. MetadataMigrator.CopyOrder(MetadataMigrator.DesignModel(db)).Where(t => !Excluded.Contains(t.ClrType))];

    /// <summary>The current schema: the name of <paramref name="db"/>'s last migration.</summary>
    public static string CurrentSchema(DbContext db) => SchemaName(db.Database.GetMigrations().Last());

    /// <summary>
    /// Reads every backed-up table from one snapshot (<see cref="SnapshotAsync"/>) and returns the encrypted archive.
    /// Refuses (with a <see cref="BackupException"/>, <see cref="BackupError.TooLarge"/>) a backup larger than a restore
    /// takes, and (<see cref="BackupError.Busy"/>) one whose snapshot couldn't be taken in time.
    /// <paramref name="iterations"/>: PBKDF2 iterations (tests use fewer; at least <see cref="BackupCipher.MinIterations"/>).
    /// <paramref name="busyTimeout"/>: on SQLite, how long the copy keeps trying while a writer holds the database (default:
    /// <paramref name="db"/>'s command timeout if set, else its connection's; zero: until cancelled).
    /// </summary>
    public static Task<(byte[] Archive, BackupSummary Summary)> CreateAsync(
        MetadataDbContext db,
        string passphrase,
        string? serverVersion,
        DateTimeOffset now,
        CancellationToken cancellationToken = default,
        int iterations = BackupCipher.DefaultIterations,
        TimeSpan? busyTimeout = null) =>
        CreateAsync(db, passphrase, serverVersion, now, iterations, afterSnapshot: null, cancellationToken, busyTimeout);

    /// <param name="afterSnapshot">Runs once the snapshot is taken, before it is read (tests).</param>
    internal static async Task<(byte[] Archive, BackupSummary Summary)> CreateAsync(
        MetadataDbContext db,
        string passphrase,
        string? serverVersion,
        DateTimeOffset now,
        int iterations,
        Func<Task>? afterSnapshot,
        CancellationToken cancellationToken,
        TimeSpan? busyTimeout = null)
    {
        // The compressed document's size isn't known up front: the arrays the buffer outgrows as it grows are let go
        // without being cleared (only the last one is, below).
        using var buffer = new MemoryStream();
        try
        {
            BackupSummary summary;
            await using (var snapshot = await SnapshotAsync(db, busyTimeout, cancellationToken))
            {
                if (afterSnapshot is not null)
                {
                    await afterSnapshot();
                }

                summary = await WriteDocumentAsync(snapshot.Db, buffer, serverVersion, now, cancellationToken);
            }

            CheckSize(0, buffer.Length + BackupCipher.Overhead);
            return (BackupCipher.Encrypt(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), passphrase, iterations), summary);
        }
        finally
        {
            // It holds every secret.
            CryptographicOperations.ZeroMemory(buffer.GetBuffer());
        }
    }

    /// <summary>Writes the gzip-compressed JSON document of every backed-up table of <paramref name="db"/> to <paramref name="buffer"/>.</summary>
    private static async Task<BackupSummary> WriteDocumentAsync(
        MetadataDbContext db, MemoryStream buffer, string? serverVersion, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var provider = db.Database.IsNpgsql() ? "Postgres" : "Sqlite";
        var migration = db.Database.GetMigrations().Last();
        var counts = new List<TableCopy>();
        await using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        await using (var writer = new Utf8JsonWriter(gzip))
        {
            writer.WriteStartObject();
            writer.WriteNumber("format", Format);
            writer.WriteString("createdAt", now);
            writer.WriteString("serverVersion", serverVersion);
            writer.WriteString("provider", provider);
            writer.WriteString("schema", SchemaName(migration));
            writer.WriteString("migration", migration);
            writer.WriteStartObject("tables");
            foreach (var design in Tables(db))
            {
                var type = db.Model.FindEntityType(design.Name)!;
                var members = Members(type);
                writer.WriteStartArray(design.GetTableName()!);
                var rows = 0;
                var read = (IAsyncEnumerable<object>)ReadMethod.MakeGenericMethod(type.ClrType).Invoke(null, [db, type])!;
                await foreach (var row in read.WithCancellation(cancellationToken))
                {
                    writer.WriteStartObject();
                    foreach (var member in members)
                    {
                        writer.WritePropertyName(member.Name);
                        JsonSerializer.Serialize(writer, member.GetGetter().GetClrValue(row), member.ClrType, Values);
                    }

                    writer.WriteEndObject();
                    rows++;
                    if (writer.BytesPending > 64 * 1024)
                    {
                        await writer.FlushAsync(cancellationToken);
                        CheckSize(writer.BytesCommitted, buffer.Length);
                    }
                }

                writer.WriteEndArray();
                counts.Add(new TableCopy(design.GetTableName()!, rows));
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
            await writer.FlushAsync(cancellationToken);
            CheckSize(writer.BytesCommitted, buffer.Length);
        }

        return new BackupSummary(Format, SchemaName(migration), now, serverVersion, provider, counts);
    }

    /// <summary>
    /// What a backup reads from, so it sees one point in time: the caller's transaction if one is open; on PostgreSQL a
    /// repeatable-read transaction; on SQLite a copy of the database file taken with SQLite's online backup (which holds
    /// the database's shared lock only while its pages are copied, not while the copy is read and compressed: a reader
    /// lock held longer would make a writer that reaches its commit hold back every new reader until the backup ends).
    /// The copy is in a new folder beside the database (<see cref="WorkFolder"/>: the same volume and protection) that only
    /// the server's user can read (on Unix), deleted when the backup ends.
    /// </summary>
    private static async Task<Snapshot> SnapshotAsync(MetadataDbContext db, TimeSpan? busyTimeout, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            return new Snapshot(db, null, null, null);
        }

        if (db.Database.IsNpgsql())
        {
            return new Snapshot(db, await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken), null, null);
        }

        DirectoryInfo? folder = null;
        SqliteConnection? copy = null;
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            var source = (SqliteConnection)db.Database.GetDbConnection();
            folder = CreateCopyFolder(source);
            copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder.FullName, "metadata.db"), Pooling = false }.ToString());
            await copy.OpenAsync(cancellationToken);

            // Thrown away after the backup: no journal or syncing, so the copy (and the source's lock) takes less time.
            await using (var pragmas = copy.CreateCommand())
            {
                pragmas.CommandText = "PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF;";
                await pragmas.ExecuteNonQueryAsync(cancellationToken);
            }

            var timeout = busyTimeout ?? TimeSpan.FromSeconds(db.Database.GetCommandTimeout() ?? source.DefaultTimeout);
            await CopyAsync(source, copy, timeout, cancellationToken);
            var context = new SqliteMetadataDbContext(new DbContextOptionsBuilder<SqliteMetadataDbContext>().UseSqlite(copy).Options);
            return new Snapshot(context, null, copy, folder);
        }
        catch
        {
            await Snapshot.DeleteAsync(copy, folder);
            throw;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// Where a SQLite backup's copies are made: <c>.backup-tmp</c> in the database file's folder (a relative path is
    /// resolved first); null for a database without a file path (in memory, or opened by URI).
    /// </summary>
    internal static string? WorkFolder(SqliteConnection source)
    {
        var file = source.DataSource;
        if (string.IsNullOrEmpty(file) || file == ":memory:" || file.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return Path.GetDirectoryName(Path.GetFullPath(file)) is { Length: > 0 } folder ? Path.Combine(folder, ".backup-tmp") : null;
    }

    /// <summary>
    /// A new folder for a copy in <see cref="WorkFolder"/> (both only the server's user can read, on Unix), after deleting
    /// copies a crash left there (an hour old; best effort). Without a work folder, a new private folder with a random
    /// name in the system's temporary folder (no fixed parent another user could create first, and nothing is swept).
    /// </summary>
    private static DirectoryInfo CreateCopyFolder(SqliteConnection source)
    {
        if (WorkFolder(source) is not { } parent)
        {
            return Directory.CreateTempSubdirectory(CopyFolderPrefix);
        }

        CreatePrivateDirectory(parent);
        try
        {
            var stale = DateTime.UtcNow - TimeSpan.FromHours(1);
            foreach (var left in new DirectoryInfo(parent).EnumerateDirectories(CopyFolderPrefix + "*"))
            {
                if (left.LastWriteTimeUtc < stale)
                {
                    try
                    {
                        left.Delete(recursive: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Still open, or not ours: the next backup tries again.
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder couldn't be listed: the next backup tries again.
        }

        var folder = Path.Combine(parent, CopyFolderPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)));
        CreatePrivateDirectory(folder);
        return new DirectoryInfo(folder);
    }

    private static void CreatePrivateDirectory(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// Copies <paramref name="source"/> into <paramref name="target"/> in one step, trying again while a writer holds the
    /// database for up to <paramref name="timeout"/> (zero: until cancelled).
    /// </summary>
    private static async Task CopyAsync(SqliteConnection source, SqliteConnection target, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                // Synchronous, and can't be cancelled once started: cancellation is checked between attempts.
                source.BackupDatabase(target);
                return;
            }
            catch (SqliteException ex) when (IsBusy(ex))
            {
                if (timeout > TimeSpan.Zero && waited.Elapsed >= timeout)
                {
                    throw new BackupException(BackupError.Busy, "The metadata store is busy (its lock couldn't be taken); no backup was made. Try again.", ex);
                }

                await Task.Delay(50, cancellationToken);
            }
        }
    }

    /// <summary>Refuses a backup a restore wouldn't take (<see cref="MaxDocumentBytes"/>, <see cref="MaxArchiveBytes"/>).</summary>
    private static void CheckSize(long documentBytes, long archiveBytes)
    {
        if (documentBytes > MaxDocumentBytes || archiveBytes > MaxArchiveBytes)
        {
            throw new BackupException(
                BackupError.TooLarge,
                $"The metadata is too large to back up: a restore takes at most {MaxDocumentBytes / (1024 * 1024)} MiB of uncompressed data " +
                $"in a file of at most {MaxArchiveBytes / (1024 * 1024)} MiB.");
        }
    }

    /// <summary>
    /// Decrypts and checks a backup for <paramref name="db"/>'s schema, without changing anything: refuses (with a
    /// <see cref="BackupException"/>) a wrong passphrase, a changed or damaged archive, a newer format or schema, rows
    /// that don't fit the model, and a backup without an enabled Admin.
    /// </summary>
    public static BackupContents Open(MetadataDbContext db, ReadOnlySpan<byte> archive, string passphrase) =>
        Open(db, Decompress(BackupCipher.Decrypt(archive, passphrase)));

    /// <summary>
    /// <see cref="Open(MetadataDbContext, ReadOnlySpan{byte}, string)"/> for an archive of at most
    /// <see cref="MaxArchiveBytes"/> read from <paramref name="archive"/>: the archive and the decrypted document are let
    /// go as soon as they are read, so a restore holds one of them (and the rows) at a time.
    /// </summary>
    public static BackupContents Open(MetadataDbContext db, Stream archive, string passphrase) =>
        Open(db, Decompress(Decrypt(archive, passphrase)));

    private static byte[] Decrypt(Stream stream, string passphrase)
    {
        if (stream.CanSeek)
        {
            var length = stream.Length - stream.Position;
            if (length > MaxArchiveBytes)
            {
                throw TooLarge();
            }

            var archive = new byte[length];
            stream.ReadExactly(archive);
            return BackupCipher.Decrypt(archive, passphrase);
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = stream.Read(chunk)) > 0)
        {
            if (buffer.Length + read > MaxArchiveBytes)
            {
                throw TooLarge();
            }

            buffer.Write(chunk, 0, read);
        }

        return BackupCipher.Decrypt(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), passphrase);

        static BackupException TooLarge() => new(BackupError.TooLarge, $"A backup can be at most {MaxArchiveBytes / (1024 * 1024)} MiB.");
    }

    private static BackupContents Open(MetadataDbContext db, MemoryStream document)
    {
        using var owned = document;
        try
        {
            using var json = JsonDocument.Parse(document.GetBuffer().AsMemory(0, (int)document.Length));
            return Read(db, json.RootElement);
        }
        catch (JsonException ex)
        {
            throw new BackupException(BackupError.Damaged, "The backup's contents aren't valid.", ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or FormatException)
        {
            // A JSON value of the wrong kind (GetString on a number, ...).
            throw new BackupException(BackupError.Damaged, "The backup's contents aren't valid.", ex);
        }
        finally
        {
            // It holds every secret (the rows read from it are kept for the restore).
            CryptographicOperations.ZeroMemory(document.GetBuffer());
        }
    }

    /// <summary>
    /// Replaces every backed-up table with the backup's rows (ids kept) in the caller's transaction, which must be open
    /// on <paramref name="db"/>; then moves PostgreSQL identity sequences past both the restored ids and the ids used
    /// before (an id is never handed out twice). A rollup that isn't built here now (by data key) gets a new data key:
    /// built again from the events, whatever the event store holds of it; unless its buckets were restored into the event
    /// store from a snapshot (<paramref name="restoredRollups"/>, by data key) and no definition here has had them since, which
    /// it keeps, so the buckets of events retention had deleted aren't lost (the rollup runner builds on from where the
    /// snapshot left them, or starts again if their layout differs). <paramref name="time"/> (default: the system clock)
    /// says when the restore runs.
    /// </summary>
    public static async Task RestoreAsync(
        MetadataDbContext db, BackupContents contents, TimeProvider? time = null, CancellationToken cancellationToken = default,
        IReadOnlySet<Guid>? restoredRollups = null)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Restore runs in the caller's transaction.");
        }

        try
        {
            await ReplaceAsync(db, contents, (time ?? TimeProvider.System).GetUtcNow(), restoredRollups ?? new HashSet<Guid>(), cancellationToken);
        }
        catch (Exception ex) when (IsBusy(ex))
        {
            db.ChangeTracker.Clear();
            throw new BackupException(BackupError.Busy, "The metadata store is busy (a lock couldn't be taken); nothing was restored. Try again.", ex);
        }
    }

    /// <summary>
    /// A deadlock, or a lock that couldn't be taken in time (also as an inner exception): worth trying again. In time:
    /// within PostgreSQL's <c>lock_timeout</c>, SQLite's busy timeout, or the command timeout (a provider exception
    /// around a <see cref="TimeoutException"/>, such as the restore's <c>LOCK TABLE</c> waiting behind a long reader).
    /// </summary>
    public static bool IsBusy(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.LockNotAvailable }
                or SqliteException { SqliteErrorCode: 5 or 6 }
                or TimeoutException)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task ReplaceAsync(
        MetadataDbContext db, BackupContents contents, DateTimeOffset now, IReadOnlySet<Guid> restoredRollups, CancellationToken cancellationToken)
    {
        var types = Tables(db);
        var helper = db.GetService<ISqlGenerationHelper>();
        string Table(IEntityType type) => helper.DelimitIdentifier(type.GetTableName()!, type.GetSchema());
        if (db.Database.IsNpgsql())
        {
            // Nothing else reads a half-restored store or writes in between. Unlike the user gate's wait before it, this
            // keeps the command timeout (refused as busy, see IsBusy): while it waits, it blocks every reader.
            var lockTables = $"LOCK TABLE {string.Join(", ", types.Select(Table))} IN ACCESS EXCLUSIVE MODE";
            await db.Database.ExecuteSqlRawAsync(lockTables, cancellationToken);
        }

        var before = db.Database.IsNpgsql() ? await SequencesAsync(db, types, cancellationToken) : [];

        // How far retention may have deleted this store's events (the backup's limits replace these, as a save does).
        var retention = await db.RetentionSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        // The rollups built here, by data key: their buckets are up to date. And those restored from a snapshot that no
        // definition has had since: their buckets are those of the events restored with them (a snapshot exports both at
        // once), and nothing here has built them past those events.
        var built = (await db.Rollups.AsNoTracking().Select(r => r.DataKey).ToListAsync(cancellationToken)).Concat(restoredRollups).ToList();
        foreach (var type in types.Reverse())
        {
            var delete = $"DELETE FROM {Table(type)}";
            await db.Database.ExecuteSqlRawAsync(delete, cancellationToken);
        }

        db.ChangeTracker.Clear();
        var rows = contents.Tables.ToDictionary(t => t.Type.Name, t => t.Rows, StringComparer.Ordinal);
        try
        {
            foreach (var type in types)
            {
                var runtime = db.Model.FindEntityType(type.Name)!;
                if (rows.TryGetValue(type.Name, out var tableRows) && tableRows.Count > 0)
                {
                    await (Task)AddMethod.MakeGenericMethod(runtime.ClrType).Invoke(null, [db, runtime, tableRows, cancellationToken])!;
                }
            }
        }
        catch (DbUpdateException ex) when (!IsBusy(ex))
        {
            db.ChangeTracker.Clear();
            throw new BackupException(BackupError.Invalid, $"The backup's rows don't fit this server's metadata store: {(ex.InnerException ?? ex).Message}", ex);
        }

        if (retention is not null)
        {
            // Kept, with the backup's: they are about the events stored here, which the restore doesn't touch, so rollups
            // never build late events again before them (RetentionSettings.DeletedBefore).
            var restored = await db.RetentionSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            var kept = RetentionSettings.Merge(RetentionSettings.DeletedBeforeAfter(retention, now).Concat(restored?.DeletedBefore ?? []));
            await db.RetentionSettings.ExecuteUpdateAsync(set => set.SetProperty(r => r.DeletedBefore, kept), cancellationToken);
        }

        // A restored rollup nothing here builds any more (deleted, or changed, since the backup) may have missed late events
        // meanwhile (noted only for rollups there are): built again from the events, under a new data key. Whatever the
        // event store holds of it: buckets it lists none of now may still have been written since.
        var stale = await db.Rollups.AsNoTracking().Where(r => !built.Contains(r.DataKey)).Select(r => new { r.Id }).ToListAsync(cancellationToken);
        foreach (var rollup in stale)
        {
            var (key, at) = (Guid.NewGuid(), now);
            await db.Rollups.Where(r => r.Id == rollup.Id).ExecuteUpdateAsync(
                set => set.SetProperty(r => r.DataKey, key).SetProperty(r => r.DataKeyAt, at).SetProperty(r => r.BuildError, (string?)null), cancellationToken);
        }

        if (db.Database.IsNpgsql())
        {
            foreach (var (table, column, used) in before)
            {
                var max = $"SELECT COALESCE(MAX({column}), 0) AS \"Value\" FROM {table}";
                var next = Math.Max(used, await db.Database.SqlQueryRaw<long>(max).SingleAsync(cancellationToken)) + 1;

                // Unlike setval, this is undone if the transaction rolls back.
                var restart = $"ALTER TABLE {table} ALTER COLUMN {column} RESTART WITH {next}";
                await db.Database.ExecuteSqlRawAsync(restart, cancellationToken);
            }
        }
    }

    /// <summary>Each PostgreSQL identity column of <paramref name="types"/> (delimited) and the last id its sequence handed out (0: none yet).</summary>
    private static async Task<List<(string Table, string Column, long Used)>> SequencesAsync(
        DbContext db, IReadOnlyList<IEntityType> types, CancellationToken cancellationToken)
    {
        var helper = db.GetService<ISqlGenerationHelper>();
        var sequences = new List<(string, string, long)>();
        foreach (var type in types)
        {
            var table = StoreObjectIdentifier.Table(type.GetTableName()!, type.GetSchema());
            var qualified = helper.DelimitIdentifier(table.Name, table.Schema);
            var identities = type.GetDerivedTypesInclusive().SelectMany(t => t.GetDeclaredProperties())
                .Where(p => NpgsqlPropertyExtensions.GetValueGenerationStrategy(p, table) is NpgsqlValueGenerationStrategy.IdentityByDefaultColumn
                    or NpgsqlValueGenerationStrategy.IdentityAlwaysColumn);
            foreach (var property in identities)
            {
                var column = property.GetColumnName(table)!;

                // pg_get_serial_sequence takes the table as SQL text (delimited) and the column as a plain name.
                var last = $"SELECT COALESCE(pg_sequence_last_value(pg_get_serial_sequence('{qualified.Replace("'", "''", StringComparison.Ordinal)}', '{column.Replace("'", "''", StringComparison.Ordinal)}')::regclass), 0) AS \"Value\"";
                sequences.Add((qualified, helper.DelimitIdentifier(column), await db.Database.SqlQueryRaw<long>(last).SingleAsync(cancellationToken)));
            }
        }

        return sequences;
    }

    private static BackupContents Read(MetadataDbContext db, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var formatElement) || formatElement.ValueKind != JsonValueKind.Number)
        {
            throw new BackupException(BackupError.Damaged, "The backup's contents aren't valid.");
        }

        if (!formatElement.TryGetInt32(out var format) || format < 1)
        {
            throw new BackupException(BackupError.Damaged, "The backup's contents aren't valid.");
        }

        if (format > Format)
        {
            throw new BackupException(BackupError.NewerFormat, $"The backup's format ({format}) is newer than this server reads; restore it with a newer TellTail.");
        }

        var migration = root.GetProperty("migration").GetString() ?? "";
        var schema = SchemaName(migration);
        var current = CurrentSchema(db);
        var olderSchema = schema != current;
        if (olderSchema && !KnownSchemas.Contains(schema))
        {
            throw new BackupException(
                BackupError.NewerSchema,
                $"The backup is from a newer TellTail (metadata schema {schema}; this server has {current}). Upgrade this server first, then restore.");
        }

        if (olderSchema && !Restorable(db, schema))
        {
            throw new BackupException(
                BackupError.OlderSchema,
                $"The backup is from a TellTail too old to restore here (metadata schema {schema}; this server restores {RestorableFrom} and later). " +
                "Restore it into the TellTail version it was taken with, upgrade that server, then back it up again.");
        }

        var tables = root.GetProperty("tables");
        var tableNames = tables.EnumerateObject().Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var result = new List<(IEntityType, List<object>)>();
        var counts = new List<TableCopy>();
        foreach (var design in Tables(db))
        {
            var type = db.Model.FindEntityType(design.Name)!;
            var name = design.GetTableName()!;
            var rows = new List<object>();
            if (tables.TryGetProperty(name, out var array))
            {
                tableNames.Remove(name);
                if (array.ValueKind != JsonValueKind.Array)
                {
                    throw new BackupException(BackupError.Damaged, $"The backup's {name} table isn't valid.");
                }

                var members = Members(type);
                var key = type.FindPrimaryKey()!.Properties;
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var element in array.EnumerateArray())
                {
                    var row = Materialize(type, members, element, name, olderSchema);
                    if (!keys.Add(KeyOf(row, key)))
                    {
                        throw new BackupException(BackupError.Invalid, $"The backup's {name} table has two rows with the same key.");
                    }

                    rows.Add(row);
                }

                counts.Add(new TableCopy(name, rows.Count));
            }
            else if (olderSchema)
            {
                // Added since the backup was taken: what a new database starts with.
                foreach (var seed in design.GetSeedData())
                {
                    var row = New(type);
                    foreach (var (member, value) in seed)
                    {
                        Set(row, type.FindProperty(member)!, value);
                    }

                    rows.Add(row);
                }
            }
            else
            {
                throw new BackupException(BackupError.Damaged, $"The backup has no {name} table.");
            }

            result.Add((type, rows));
        }

        // Also from an older schema: every migration it may come from on is additive, so a table this model doesn't have
        // would be lost.
        if (tableNames.Count > 0)
        {
            throw new BackupException(BackupError.Damaged, $"The backup has tables this schema doesn't: {string.Join(", ", tableNames.Order(StringComparer.Ordinal))}.");
        }

        var users = result.SelectMany(t => t.Item2).OfType<TellTailUser>().Where(u => !u.Disabled).Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
        if (!result.SelectMany(t => t.Item2).OfType<IdentityUserRole<string>>().Any(r => r.RoleId == Role.Id(Role.Admin) && users.Contains(r.UserId)))
        {
            throw new BackupException(BackupError.NoAdmin, "The backup has no enabled Admin, so no one could manage the server after restoring it.");
        }

        var createdAt = root.TryGetProperty("createdAt", out var created) && created.ValueKind == JsonValueKind.String ? created.GetDateTimeOffset() : default;
        var summary = new BackupSummary(
            format,
            schema,
            createdAt,
            root.TryGetProperty("serverVersion", out var version) && version.ValueKind == JsonValueKind.String ? version.GetString() : null,
            root.TryGetProperty("provider", out var provider) && provider.ValueKind == JsonValueKind.String ? provider.GetString()! : "",
            counts);
        return new BackupContents(summary, olderSchema, result);
    }

    private static object Materialize(IEntityType type, IReadOnlyList<IPropertyBase> members, JsonElement element, string table, bool olderSchema)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new BackupException(BackupError.Damaged, $"A row of the backup's {table} table isn't valid.");
        }

        var row = New(type);
        foreach (var member in members)
        {
            if (!element.TryGetProperty(member.Name, out var value))
            {
                // Added to the model since the backup was taken: its default.
                if (!olderSchema)
                {
                    throw new BackupException(BackupError.Damaged, $"A row of the backup's {table} table has no {member.Name}.");
                }

                continue;
            }

            try
            {
                Set(row, member, value.Deserialize(member.ClrType, Values));
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
            {
                throw new BackupException(BackupError.Invalid, $"A {table}.{member.Name} value in the backup isn't valid.", ex);
            }
        }

        // Also from an older schema (see the tables).
        if (element.EnumerateObject().Select(p => p.Name).Except(members.Select(m => m.Name)).FirstOrDefault() is { } unknown)
        {
            throw new BackupException(BackupError.Damaged, $"A row of the backup's {table} table has {unknown}, which this schema doesn't.");
        }

        return row;
    }

    /// <summary>A row's primary key as text (JSON: unambiguous for composite keys).</summary>
    private static string KeyOf(object row, IReadOnlyList<IProperty> key) =>
        JsonSerializer.Serialize(key.Select(p => row is Dictionary<string, object> bag ? bag.GetValueOrDefault(p.Name) : p.GetGetter().GetClrValue(row)), Values);

    /// <summary>
    /// Whether a backup of the older <paramref name="schema"/> may be restored: it's one of this provider's migrations from
    /// <see cref="RestorableFrom"/> on (both providers share every migration name since).
    /// </summary>
    private static bool Restorable(DbContext db, string schema)
    {
        var migrations = db.Database.GetMigrations().Select(SchemaName).ToList();
        var floor = migrations.IndexOf(RestorableFrom);
        if (floor < 0)
        {
            throw new InvalidOperationException($"MetadataBackup.RestorableFrom ({RestorableFrom}) isn't a migration of this provider.");
        }

        return migrations.IndexOf(schema) >= floor;
    }

    /// <summary>The values a row is made of: its properties and the owned values stored with it (dashboard panels, ...).</summary>
    private static List<IPropertyBase> Members(IEntityType type)
    {
        // A table shared by several types would need a discriminator and per-type members.
        if (type.BaseType is not null || type.GetDirectlyDerivedTypes().Any())
        {
            throw new NotSupportedException($"{type.DisplayName()} is part of an inheritance hierarchy; the metadata backup can't copy it.");
        }

        return [.. type.GetProperties(), .. type.GetNavigations().Where(n => n.ForeignKey.IsOwnership && !n.IsOnDependent)];
    }

    private static object New(IEntityType type) =>
        type.HasSharedClrType ? new Dictionary<string, object>(StringComparer.Ordinal) : Activator.CreateInstance(type.ClrType, nonPublic: true)!;

    private static void Set(object row, IPropertyBase member, object? value)
    {
        if (row is Dictionary<string, object> bag)
        {
            bag[member.Name] = value!;
        }
        else if (member.FieldInfo is { } field)
        {
            field.SetValue(row, value);
        }
        else if (member.PropertyInfo is { SetMethod: not null } property)
        {
            property.SetValue(row, value);
        }
        else
        {
            throw new NotSupportedException($"{member.DeclaringType.DisplayName()}.{member.Name} can't be set; the metadata backup can't restore it.");
        }
    }

    private static IAsyncEnumerable<T> ReadRows<T>(DbContext db, IEntityType type)
        where T : class =>
        (type.HasSharedClrType ? db.Set<T>(type.Name) : db.Set<T>()).AsNoTracking().AsAsyncEnumerable();

    private static async Task AddRowsAsync<T>(DbContext db, IEntityType type, List<object> rows, CancellationToken cancellationToken)
        where T : class
    {
        var set = type.HasSharedClrType ? db.Set<T>(type.Name) : db.Set<T>();
        for (var i = 0; i < rows.Count; i++)
        {
            set.Add((T)rows[i]);
            if ((i + 1) % BatchSize == 0)
            {
                await db.SaveChangesAsync(cancellationToken);
                db.ChangeTracker.Clear();
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
    }

    /// <summary>The document, read from <paramref name="compressed"/> (which is cleared: it holds every secret).</summary>
    private static MemoryStream Decompress(byte[] compressed)
    {
        // Sized up front from gzip's trailer (the size mod 4 GiB, far above the limit), so the buffer doesn't grow: the
        // arrays a growing buffer outgrows are let go without being cleared. The archive is authenticated, so only a
        // passphrase holder's forged trailer could make it grow.
        var expected = compressed.Length >= 18 ? BinaryPrimitives.ReadUInt32LittleEndian(compressed.AsSpan(^4)) : 0;
        var output = new MemoryStream((int)Math.Min(expected, MaxDocumentBytes));
        var chunk = new byte[81920];
        try
        {
            using var gzip = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress);
            int read;
            while ((read = ReadChunk(gzip, chunk)) > 0)
            {
                if (output.Length + read > MaxDocumentBytes)
                {
                    throw new BackupException(
                        BackupError.TooLarge, $"The backup is larger than a restore takes: at most {MaxDocumentBytes / (1024 * 1024)} MiB of uncompressed data.");
                }

                output.Write(chunk, 0, read);
            }

            return output;
        }
        catch
        {
            // What was read so far holds secrets too.
            CryptographicOperations.ZeroMemory(output.GetBuffer());
            output.Dispose();
            throw;
        }
        finally
        {
            Array.Clear(compressed);
            Array.Clear(chunk);
        }

        static int ReadChunk(GZipStream gzip, byte[] chunk)
        {
            try
            {
                return gzip.Read(chunk);
            }
            catch (InvalidDataException ex)
            {
                throw new BackupException(BackupError.Damaged, "The backup's contents aren't valid.", ex);
            }
        }
    }

    /// <summary>A backup's snapshot (<see cref="SnapshotAsync"/>): ends its transaction, or deletes the SQLite copy.</summary>
    private sealed class Snapshot(MetadataDbContext db, IDbContextTransaction? transaction, SqliteConnection? copy, DirectoryInfo? folder)
        : IAsyncDisposable
    {
        public MetadataDbContext Db => db;

        public async ValueTask DisposeAsync()
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }

            if (copy is not null)
            {
                await db.DisposeAsync();
            }

            await DeleteAsync(copy, folder);
        }

        public static async Task DeleteAsync(SqliteConnection? copy, DirectoryInfo? folder)
        {
            if (copy is not null)
            {
                await copy.DisposeAsync();
            }

            try
            {
                folder?.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The next backup deletes it once it's an hour old.
            }
        }
    }

    /// <summary><c>20261206142435_AlertGroups</c> → <c>AlertGroups</c>: the same on every provider (their timestamps differ).</summary>
    private static string SchemaName(string migrationId) => migrationId[(migrationId.IndexOf('_', StringComparison.Ordinal) + 1)..];

    /// <summary>Every schema this build knows (both providers' migrations): one not among them is newer.</summary>
    private static readonly HashSet<string> KnownSchemas = typeof(MetadataDbContext).Assembly.GetTypes()
        .Select(t => t.GetCustomAttribute<MigrationAttribute>()?.Id)
        .OfType<string>()
        .Select(SchemaName)
        .ToHashSet(StringComparer.Ordinal);
}
