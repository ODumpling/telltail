using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DuckDB.NET.Data;
using TellTail.Core.Storage;

namespace TellTail.Storage.Embedded;

// Tiered storage: sealed segments whose newest row is older than Storage:Archive:After move to object storage
// (ISegmentArchive, a bucket of an S3-compatible service), and queries over them read them from a bounded local cache
// (ArchiveCache). Every signal's segments (events, spans, metric data points, profile samples) archive alike.
//
// The catalog keeps every segment, archived or not: an archived one has its object key in `archive_key`, its `path`
// unchanged (it names the cache file and the key). Its sidecar (`bloom`: the event token filter, or for spans a filter of
// their trace ids written when archived) stays local, and so do its time range and, for events, its id range (`min_id`,
// `max_id`, set when archived): searches prune archived segments by time, text, event id and trace id without downloading
// them.
//
// Archiving one segment, under the maintenance lock (no retention or compaction pass runs meanwhile):
//   1. an intent row in `archive_deletes` for its key (committed);
//   2. upload, then check the object's size against the catalog's;
//   3. the swap: under the seal lock, one transaction sets `archive_key` and deletes the intent row;
//   4. the local file is retired (SegmentFileReaper): deleted once no query that may have listed it as local runs.
// Crash before 3 commits: the segment is still local and cataloged so, and the intent row makes the next pass delete
// whatever was uploaded. Crash after: the local file is no longer cataloged as such, so the next Open deletes it. A
// segment is in neither state twice, so no row is lost or read twice.
//
// Reads: a query enters (EnterQuery) before it reads the catalog; segments it lists as archived are downloaded into the
// cache and pinned until it exits. `_archived` (path → key) is how a read knows a segment is archived: a path is added
// before its swap commits (a query listing it as local but finding it archived reads the object, uploaded and checked
// already) and removed only once no query that may have listed it is still running (the reaper), so a query always finds
// either its local file or its object.
//
// Deletes (retention, a retention rewrite of an archived segment): the catalog row goes, and in the same transaction its
// key is added to `archive_deletes`; once no query can be reading it, the archive job deletes the object and the row.
// Compaction leaves archived segments alone (they are old, so already compacted); per-filter retention rewrites an
// archived segment that holds expired events into a new local segment (archived again on a later pass).
public sealed partial class DuckDbEventStore
{
    private const string ArchiveSchema =
        """
        ALTER TABLE segments ADD COLUMN IF NOT EXISTS archive_key VARCHAR;
        ALTER TABLE segments ADD COLUMN IF NOT EXISTS expiry_checked_at TIMESTAMPTZ;
        ALTER TABLE segments ADD COLUMN IF NOT EXISTS expiry_policy VARCHAR;
        ALTER TABLE segments ADD COLUMN IF NOT EXISTS min_id UUID;
        ALTER TABLE segments ADD COLUMN IF NOT EXISTS max_id UUID;
        ALTER TABLE span_segments ADD COLUMN IF NOT EXISTS archive_key VARCHAR;
        ALTER TABLE span_segments ADD COLUMN IF NOT EXISTS expiry_checked_at TIMESTAMPTZ;
        ALTER TABLE span_segments ADD COLUMN IF NOT EXISTS expiry_policy VARCHAR;
        ALTER TABLE metric_segments ADD COLUMN IF NOT EXISTS archive_key VARCHAR;
        ALTER TABLE metric_segments ADD COLUMN IF NOT EXISTS expiry_checked_at TIMESTAMPTZ;
        ALTER TABLE metric_segments ADD COLUMN IF NOT EXISTS expiry_policy VARCHAR;
        ALTER TABLE profile_segments ADD COLUMN IF NOT EXISTS archive_key VARCHAR;
        ALTER TABLE profile_segments ADD COLUMN IF NOT EXISTS expiry_checked_at TIMESTAMPTZ;
        ALTER TABLE profile_segments ADD COLUMN IF NOT EXISTS expiry_policy VARCHAR;
        CREATE TABLE IF NOT EXISTS archive_deletes (
            key   VARCHAR PRIMARY KEY,
            since TIMESTAMPTZ NOT NULL
        );
        """;

    // Archived segments downloaded at once for one query.
    private const int FetchParallelism = 4;

    // Archived segments by cataloged path (see above for when a path is added and removed).
    private readonly ConcurrentDictionary<string, ArchivedSegment> _archived = new(StringComparer.Ordinal);
    private readonly AsyncLocal<QueryLease?> _query = new();
    private ArchiveCache? _archiveCache;
    private string _archivePrefix = "";

    /// <summary>Segments (all signals) in object storage now, and their bytes.</summary>
    public (int Segments, long Bytes) ArchivedTotals
    {
        get
        {
            var archived = _archived.Values.ToList();
            return (archived.Count, archived.Sum(a => a.Bytes));
        }
    }

    /// <summary>The archive's local cache, once <see cref="UseArchive"/> has set one.</summary>
    public ArchiveCacheStats? ArchiveCache => _archiveCache is { } cache
        ? new ArchiveCacheStats(cache.Bytes, cache.Hits, cache.Misses, cache.Evictions, cache.DownloadedBytes, cache.Failures)
        : null;

    /// <summary>Whether <see cref="UseArchive"/> has set an archive.</summary>
    public bool HasArchive => _archiveCache is not null;

    /// <summary>
    /// Reads archived segments from <paramref name="archive"/> (keys starting with <paramref name="prefix"/>), keeping
    /// downloads in <c>&lt;data&gt;/archive-cache</c> (emptied now) up to <paramref name="cacheBytes"/>; needed for
    /// <see cref="ArchiveAsync"/>. Call once, right after <see cref="Open"/>.
    /// </summary>
    public void UseArchive(ISegmentArchive archive, string? prefix, long cacheBytes)
    {
        ArgumentNullException.ThrowIfNull(archive);
        if (_archiveCache is not null)
        {
            throw new InvalidOperationException("The store already has an archive.");
        }

        _archivePrefix = NormalizePrefix(prefix);
        _archiveCache = new ArchiveCache(Path.Combine(_dataPath, Embedded.ArchiveCache.FolderName), cacheBytes, archive);
    }

    /// <summary>An object key prefix as used: no leading slash, a trailing one unless empty.</summary>
    public static string NormalizePrefix(string? prefix)
    {
        var trimmed = (prefix ?? "").Trim().TrimStart('/');
        return trimmed.Length == 0 || trimmed.EndsWith('/') ? trimmed : trimmed + "/";
    }

    /// <summary>
    /// Deletes the objects of archived segments that are no longer cataloged once no query can be reading them (and
    /// anything a pass that stopped part-way uploaded), then archives every segment whose newest row is older than
    /// <paramref name="before"/>, oldest first, one at a time. An event segment holding events <paramref name="policy"/>'s
    /// per-filter rules have expired as of <paramref name="now"/> stays local (the next retention pass rewrites it).
    /// Stops early (<see cref="ArchiveResult.Paused"/>) while rewrites aren't allowed or retention is paused (a migration
    /// copies segments).
    /// </summary>
    public async Task<ArchiveResult> ArchiveAsync(DateTimeOffset before, RetentionPolicy policy, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var cache = _archiveCache ?? throw new InvalidOperationException("The store has no archive (UseArchive).");
        var result = ArchiveResult.None with { ObjectsDeleted = await DeleteArchivedObjectsAsync(cancellationToken) };
        foreach (var signal in Signals)
        {
            List<SegmentInfo> candidates;
            await using (var connection = await OpenConnectionAsync(cancellationToken))
            {
                candidates = [.. (await ReadSegmentsAsync(connection, signal, id: null, cancellationToken))
                    .Where(s => s.ArchiveKey is null && s.MaxTimestamp < before)
                    .OrderBy(s => s.MaxTimestamp)
                    .ThenBy(s => s.Id)];
            }

            foreach (var segment in candidates)
            {
                switch (await ArchiveSegmentAsync(cache.Archive, signal, segment, policy, now, cancellationToken))
                {
                    case null:
                        return result with { Paused = true };
                    case true:
                        result = result with { SegmentsArchived = result.SegmentsArchived + 1, BytesArchived = result.BytesArchived + segment.Bytes };
                        break;
                    default:
                        result = result with { SegmentsSkipped = result.SegmentsSkipped + 1 };
                        break;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Deletes the objects in <c>archive_deletes</c> that no running query can be reading (their segments' paths are no
    /// longer in <see cref="_archived"/>), and their rows.
    /// </summary>
    /// <returns>The number of objects deleted.</returns>
    private async Task<int> DeleteArchivedObjectsAsync(CancellationToken cancellationToken)
    {
        var archive = _archiveCache!.Archive;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var keys = new List<string>();
        await using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT key FROM archive_deletes ORDER BY since, key";
            await using var reader = await list.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                keys.Add(reader.GetString(0));
            }
        }

        var live = _archived.Values.Select(a => a.Key).ToHashSet(StringComparer.Ordinal);
        var deleted = 0;
        foreach (var key in keys.Where(k => !live.Contains(k)))
        {
            await archive.DeleteAsync(key, cancellationToken);
            await using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM archive_deletes WHERE key = $key";
            delete.Parameters.Add(new DuckDBParameter("key", key));
            await delete.ExecuteNonQueryAsync(cancellationToken);
            deleted++;
        }

        return deleted;
    }

    /// <summary>Adds <paramref name="keys"/> to <c>archive_deletes</c> (in the connection's transaction, if any).</summary>
    private static async Task RecordArchiveDeletesAsync(DuckDBConnection connection, IEnumerable<string> keys, DateTimeOffset since, CancellationToken cancellationToken)
    {
        foreach (var key in keys)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO archive_deletes (key, since) VALUES ($key, $since) ON CONFLICT DO NOTHING";
            command.Parameters.Add(new DuckDBParameter("key", key));
            command.Parameters.Add(new DuckDBParameter("since", since));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>Objects waiting in <c>archive_deletes</c> (for tests and diagnostics).</summary>
    internal async Task<IReadOnlyList<string>> ListPendingArchiveDeletesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key FROM archive_deletes ORDER BY key";
        var keys = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            keys.Add(reader.GetString(0));
        }

        return keys;
    }

    /// <summary>
    /// For tests: called with each step's name as <see cref="ArchiveSegmentAsync"/> reaches it (<c>uploading</c>,
    /// <c>uploaded</c>, <c>swapped</c>); throwing stops the pass there, as a crash would.
    /// </summary>
    internal Action<string>? ArchiveStep { get; set; }

    /// <summary>Archives one segment (see the file comment); <c>null</c> when paused, <c>false</c> when skipped.</summary>
    private async Task<bool?> ArchiveSegmentAsync(
        ISegmentArchive archive, Signal signal, SegmentInfo segment, RetentionPolicy policy, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await _maintenanceLock.WaitAsync(cancellationToken);
        string? sidecar = null;
        string? added = null;
        var committed = false;
        try
        {
            if (!RewritesAllowed() || Volatile.Read(ref _retentionPauses) > 0)
            {
                return null;
            }

            await using var connection = await OpenConnectionAsync(cancellationToken);

            // Still cataloged and local: a retention pass or compaction may have replaced it since it was listed.
            if ((await ReadSegmentsAsync(connection, signal, segment.Id, cancellationToken)).SingleOrDefault() is not { ArchiveKey: null } current)
            {
                return false;
            }

            var file = FullPath(current.Path);
            var length = new FileInfo(file).Length;
            if (length != current.Bytes)
            {
                throw new SegmentArchiveException($"The segment {current.Path} has {length} bytes; the catalog says {current.Bytes}.");
            }

            // Events per-filter retention has expired: the next retention pass rewrites the segment (archived later), so a
            // segment is only archived once no rule has anything to remove from it as of now.
            string? expiryPolicy = null;
            if (signal == EventSignal && policy.EventRules.Count > 0)
            {
                var expiry = Expiry.For(signal, policy, now)!;
                if (await HoldsExpiredAsync(connection, signal, file, current.Format, expiry, cancellationToken))
                {
                    return false;
                }

                expiryPolicy = ExpiryFingerprint(policy);
            }

            // Kept local so lookups by event id or trace id skip the segment without downloading it.
            Guid? minId = null, maxId = null;
            if (signal == EventSignal)
            {
                (minId, maxId) = await IdRangeAsync(connection, file, cancellationToken);
            }
            else if (signal == SpanSignal && current.Bloom is null)
            {
                sidecar = await WriteTraceBloomAsync(connection, current.Path, cancellationToken);
            }

            var key = _archivePrefix + current.Path;
            await RecordArchiveDeletesAsync(connection, [key], now, cancellationToken);

            ArchiveStep?.Invoke("uploading");
            await archive.UploadAsync(key, file, cancellationToken);
            var size = await archive.GetSizeAsync(key, cancellationToken);
            if (size != current.Bytes)
            {
                throw new SegmentArchiveException(
                    $"The segment {current.Path} was uploaded as {key}, but the archive has {(size is { } s ? $"{s} bytes" : "no such object")}; expected {current.Bytes} bytes.");
            }

            ArchiveStep?.Invoke("uploaded");

            // Before the swap commits: a query that listed it as local and finds it here reads the object (in place, checked).
            _archived[current.Path] = new ArchivedSegment(key, current.Bytes);
            added = current.Path;
            await _sealLock.WaitAsync(cancellationToken);
            try
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await using (var swap = connection.CreateCommand())
                {
                    swap.CommandText =
                        $"UPDATE {signal.Catalog} SET archive_key = $key, bloom = coalesce(bloom, $bloom), expiry_checked_at = $checked_at, expiry_policy = $policy"
                        + (signal == EventSignal ? ", min_id = $min_id, max_id = $max_id" : "")
                        + " WHERE id = $id AND archive_key IS NULL RETURNING id";
                    swap.Parameters.Add(new DuckDBParameter("key", key));
                    swap.Parameters.Add(new DuckDBParameter("bloom", (object?)sidecar ?? DBNull.Value));
                    swap.Parameters.Add(new DuckDBParameter("checked_at", expiryPolicy is null ? DBNull.Value : now));
                    swap.Parameters.Add(new DuckDBParameter("policy", (object?)expiryPolicy ?? DBNull.Value));
                    swap.Parameters.Add(new DuckDBParameter("id", current.Id));
                    if (signal == EventSignal)
                    {
                        swap.Parameters.Add(new DuckDBParameter("min_id", minId is { } min ? min : DBNull.Value));
                        swap.Parameters.Add(new DuckDBParameter("max_id", maxId is { } max ? max : DBNull.Value));
                    }

                    await using var reader = await swap.ExecuteReaderAsync(cancellationToken);
                    if (!await reader.ReadAsync(cancellationToken))
                    {
                        // Gone meanwhile; the intent row stays, so the next pass deletes the object.
                        return false;
                    }
                }

                await using (var done = connection.CreateCommand())
                {
                    done.CommandText = "DELETE FROM archive_deletes WHERE key = $key";
                    done.Parameters.Add(new DuckDBParameter("key", key));
                    await done.ExecuteNonQueryAsync(cancellationToken);
                }

                // Past this point the outcome is DuckDB's: the path stays in _archived either way (harmless if it rolled back).
                committed = true;
                await transaction.CommitAsync(CancellationToken.None);
            }
            finally
            {
                _sealLock.Release();
            }

            ArchiveStep?.Invoke("swapped");
            _reaper.Retire([current.Path]);
            return true;
        }
        finally
        {
            if (!committed)
            {
                if (added is not null && _archived.TryRemove(added, out var removed))
                {
                    _archiveCache?.Drop(removed.Key);
                }

                if (sidecar is not null)
                {
                    TryDelete(FullPath(sidecar));
                }
            }

            _maintenanceLock.Release();
        }
    }

    /// <summary>Whether the segment file holds a row <paramref name="expiry"/> matches.</summary>
    private async Task<bool> HoldsExpiredAsync(
        DuckDBConnection connection, Signal signal, string file, int format, Expiry expiry, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT EXISTS (SELECT 1 FROM {SegmentRows(signal, [(file, format)])} AS s WHERE {expiry.Sql})";
        foreach (var parameter in expiry.Parameters)
        {
            command.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
        }

        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<(Guid? Min, Guid? Max)> IdRangeAsync(DuckDBConnection connection, string file, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT min(id), max(id) FROM read_parquet({Literal(file)})";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1));
    }

    /// <summary>Writes the trace id filter of the span segment at <paramref name="relativePath"/> (its sidecar), returning its path.</summary>
    private async Task<string> WriteTraceBloomAsync(DuckDBConnection connection, string relativePath, CancellationToken cancellationToken)
    {
        var hashes = new HashSet<ulong>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT DISTINCT trace_id FROM read_parquet({Literal(FullPath(relativePath))})";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                hashes.Add(TokenBloom.KeyHash(reader.GetString(0)));
            }
        }

        return WriteSidecar(TokenBloom.Create(hashes, Math.Clamp(Bloom.FalsePositiveRate, 1e-9, 0.5)), relativePath);
    }

    /// <summary>
    /// Identifies the per-filter retention rules (and the events age): a segment checked under the same fingerprint only
    /// needs checking again where rows have aged past a cutoff since (<see cref="MayHoldNewlyExpired"/>).
    /// </summary>
    private static string ExpiryFingerprint(RetentionPolicy policy)
    {
        // Cutoffs from a fixed time stand for the ages.
        var expiry = Expiry.For(EventSignal, policy, new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var text = new StringBuilder(expiry?.Sql ?? "none");
        foreach (var parameter in expiry?.Parameters ?? [])
        {
            text.Append('\n').Append(parameter.Name).Append('=').Append(JsonSerializer.Serialize(parameter.Value));
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>
    /// Whether an archived event segment may hold events that expired since it was last checked: checked under other
    /// rules (or never), or a rule's (or the events age's) cutoff has passed some of its rows since.
    /// </summary>
    private static bool MayHoldNewlyExpired(SegmentInfo segment, string fingerprint, IEnumerable<TimeSpan> ages, DateTimeOffset now) =>
        segment.ExpiryPolicy != fingerprint
        || segment.ExpiryCheckedAt is not { } checkedAt
        || ages.Any(age => segment.MinTimestamp < now - age && segment.MaxTimestamp >= checkedAt - age);

    /// <summary>Records that the archived segments hold no expired events as of <paramref name="now"/> under <paramref name="fingerprint"/>.</summary>
    private async Task MarkExpiryCheckedAsync(
        DuckDBConnection connection, IEnumerable<SegmentInfo> segments, string fingerprint, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var ids = segments.Select(s => s.Id).ToList();
        if (ids.Count == 0)
        {
            return;
        }

        await _sealLock.WaitAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"UPDATE {EventSignal.Catalog} SET expiry_checked_at = $now, expiry_policy = $policy WHERE id IN ({string.Join(", ", ids.Select(id => Literal(id.ToString())))}) AND archive_key IS NOT NULL";
            command.Parameters.Add(new DuckDBParameter("now", now));
            command.Parameters.Add(new DuckDBParameter("policy", fingerprint));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _sealLock.Release();
        }
    }

    /// <summary>The sidecars of the archived segments of <paramref name="signal"/> (in this connection's snapshot), by segment path.</summary>
    private static async Task<Dictionary<string, string>> ArchivedSidecarsAsync(DuckDBConnection connection, Signal signal, CancellationToken cancellationToken)
    {
        var sidecars = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT path, bloom FROM {signal.Catalog} WHERE archive_key IS NOT NULL AND bloom IS NOT NULL";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            sidecars[reader.GetString(0)] = reader.GetString(1);
        }

        return sidecars;
    }

    /// <summary>Loads the archived segments of every catalog into <see cref="_archived"/> (on open).</summary>
    private void LoadArchived()
    {
        using var command = _keepAlive.CreateCommand();
        foreach (var signal in Signals)
        {
            command.CommandText = $"SELECT path, archive_key, bytes FROM {signal.Catalog} WHERE archive_key IS NOT NULL";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                _archived[reader.GetString(0)] = new ArchivedSegment(reader.GetString(1), reader.GetInt64(2));
            }
        }
    }

    /// <summary>Called by the reaper once no query can be reading the archived segment at <paramref name="path"/>.</summary>
    private void ArchivedDue(string path)
    {
        if (_archived.TryRemove(path, out var archived))
        {
            _archiveCache?.Drop(archived.Key);
        }
    }

    /// <summary>
    /// Registers a query (see <see cref="SegmentFileReaper"/>): segment files it lists stay until it is disposed, and so
    /// do archived segments it downloads (<see cref="ReadPathsAsync"/>). Dispose it in the method that entered it.
    /// </summary>
    private QueryLease EnterQuery() => new(this);

    /// <summary><paramref name="segments"/> with each path made the full path of a file to read (archived ones downloaded).</summary>
    private async Task<List<SegmentFile>> FetchAsync(IReadOnlyList<SegmentFile> segments, CancellationToken cancellationToken)
    {
        var paths = await ReadPathsAsync([.. segments.Select(s => s.Path)], cancellationToken);
        return [.. segments.Select((s, i) => s with { Path = paths[i] })];
    }

    /// <summary>
    /// The full path of a file to read for each segment path (relative, as cataloged): local segments' own files, archived
    /// ones' downloads, pinned until the current query (<see cref="EnterQuery"/>) exits. Fetches run a few at a time and
    /// stop on <paramref name="cancellationToken"/>.
    /// </summary>
    private async Task<string[]> ReadPathsAsync(IReadOnlyList<string> relativePaths, CancellationToken cancellationToken)
    {
        var paths = relativePaths.Select(FullPath).ToArray();
        var archived = relativePaths
            .Select((path, i) => (Path: path, Index: i, Archived: _archived.GetValueOrDefault(path)))
            .Where(p => p.Archived is not null)
            .ToList();
        if (archived.Count == 0)
        {
            return paths;
        }

        var lease = _query.Value ?? throw new InvalidOperationException("Archived segments are read inside a query (EnterQuery).");
        var cache = _archiveCache ?? throw new SegmentArchiveException(
            $"The segment {archived[0].Path} is archived in object storage, but no archive is configured (Storage:Archive:Bucket).");
        await Parallel.ForEachAsync(
            archived,
            new ParallelOptions { MaxDegreeOfParallelism = FetchParallelism, CancellationToken = cancellationToken },
            async (segment, token) =>
            {
                var pin = await cache.AcquireAsync(segment.Archived!.Key, segment.Path, segment.Archived.Bytes, token);
                lease.Add(pin);
                paths[segment.Index] = pin.Path;
            });
        return paths;
    }

    /// <summary>An archived segment: its object key and size.</summary>
    private sealed record ArchivedSegment(string Key, long Bytes);

    /// <summary>A query's hold on segment files (<see cref="SegmentFileReaper"/>) and on archived segments it downloaded.</summary>
    private sealed class QueryLease : IDisposable
    {
        private readonly DuckDbEventStore _store;
        private readonly SegmentFileReaper.Reader _reader;
        private readonly QueryLease? _previous;
        private readonly List<ArchiveCache.Pin> _pins = [];
        private bool _disposed;

        public QueryLease(DuckDbEventStore store)
        {
            _store = store;
            _reader = store._reaper.Enter();
            _previous = store._query.Value;
            store._query.Value = this;
        }

        public void Add(ArchiveCache.Pin pin)
        {
            lock (_pins)
            {
                if (_disposed)
                {
                    pin.Dispose();
                    return;
                }

                _pins.Add(pin);
            }
        }

        public void Dispose()
        {
            List<ArchiveCache.Pin> pins;
            lock (_pins)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                pins = [.. _pins];
            }

            _store._query.Value = _previous;
            foreach (var pin in pins)
            {
                pin.Dispose();
            }

            _reader.Dispose();
        }
    }
}

/// <summary>What an archive pass did.</summary>
/// <param name="SegmentsSkipped">Left local this pass: replaced meanwhile, or holding events per-filter retention has expired.</param>
/// <param name="ObjectsDeleted">Objects of segments no longer cataloged (retention, rewrites, an interrupted pass) deleted.</param>
/// <param name="Paused">Stopped early: a migration is copying segments.</param>
public sealed record ArchiveResult(int SegmentsArchived, long BytesArchived, int SegmentsSkipped, int ObjectsDeleted, bool Paused = false)
{
    public static readonly ArchiveResult None = new(0, 0, 0, 0);
}

/// <summary>The archive cache: bytes held now, and since startup lookups found (hits) or downloaded (misses), evictions, bytes downloaded and failed downloads.</summary>
public sealed record ArchiveCacheStats(long Bytes, long Hits, long Misses, long Evictions, long DownloadedBytes, long Failures);
