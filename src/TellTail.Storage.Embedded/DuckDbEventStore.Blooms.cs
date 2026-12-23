using DuckDB.NET.Data;
using TellTail.Core.Storage;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Storage.Embedded;

// Token bloom sidecars: every event segment file written (seal, compaction, retention rewrite) gets a
// `seg-<id>.bloom` next to it holding a TokenBloom of its messages' 4-grams, named in the catalog's `bloom` column and
// retired with the segment. Searches and aggregates skip a segment whose sidecar proves no `@Message ci_contains` term
// or `@Message search` term of the filter (with a piped query's where stages before stats: AggregateQuery.EventCondition)
// can match; a condition on a field of the pipeline (eval, parse, lookup) proves nothing. A missing, unreadable or corrupt sidecar (or none: older segments, sidecars off) means the
// segment is scanned; its next rewrite writes a fresh one. Embedded only: the ClickHouse migration reads only the
// Parquet files and the catalog's other columns.
public sealed partial class DuckDbEventStore
{
    public const string BloomExtension = ".bloom";

    // Distinct grams counted exactly (to size the filter) up to this many; past it, the rest go straight into a filter
    // sized for LargeBloomGrams, whose false-positive rate grows if there are more (still never a false negative).
    private const int MaxBloomGrams = 4_000_000;
    private const int LargeBloomGrams = 16_000_000;

    // Loaded sidecars kept in memory, at most this many bytes (then the cache starts over).
    private const long BloomCacheBytes = 256L * 1024 * 1024;

    private readonly Lock _bloomGate = new();
    private readonly Dictionary<string, TokenBloom?> _blooms = new(StringComparer.Ordinal);
    private long _bloomBytes;

    /// <summary>Token bloom sidecars: written for new event segments and used by searches while enabled.</summary>
    public BloomOptions Bloom { get; set; } = new();

    /// <summary>Segments a filter's text terms rule out, since this store was opened (for tests and diagnostics).</summary>
    public long SegmentsSkippedByBloom => Interlocked.Read(ref _segmentsSkipped);

    private long _segmentsSkipped;

    private static string BloomPathFor(string segmentPath) => Path.ChangeExtension(segmentPath, BloomExtension);

    /// <summary>
    /// Writes the sidecar of the event segment file at <paramref name="relativePath"/> (already in place), returning
    /// its relative path; <c>null</c> when sidecars are off.
    /// </summary>
    private async Task<string?> WriteBloomAsync(DuckDBConnection connection, Signal signal, string relativePath, CancellationToken cancellationToken)
    {
        if (signal != EventSignal || !Bloom.Enabled)
        {
            return null;
        }

        var falsePositiveRate = Math.Clamp(Bloom.FalsePositiveRate, 1e-9, 0.5);
        var grams = new HashSet<ulong>();
        var recent = new RecentGrams();
        TokenBloom? large = null;
        await using (var command = connection.CreateCommand())
        {
            // Lower-cased by DuckDB, exactly as ci_contains lower-cases (DuckDbDialect.ContainsIgnoreCase).
            command.CommandText = $"SELECT lower(message) FROM read_parquet({Literal(FullPath(relativePath))})";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (large is not null)
                {
                    large.AddGrams(recent, reader.GetString(0));
                    continue;
                }

                TokenBloom.AddGrams(grams, recent, reader.GetString(0));
                if (grams.Count > MaxBloomGrams)
                {
                    large = TokenBloom.Create(grams, falsePositiveRate, LargeBloomGrams);
                    grams = [];
                }
            }
        }

        return WriteSidecar(large ?? TokenBloom.Create(grams, falsePositiveRate), relativePath);
    }

    /// <summary>Writes <paramref name="bloom"/> as the sidecar of the segment at <paramref name="relativePath"/>, returning its relative path.</summary>
    private string WriteSidecar(TokenBloom bloom, string relativePath)
    {
        var bloomPath = BloomPathFor(relativePath);
        var path = FullPath(bloomPath);
        var tempPath = path + TempSuffix;
        try
        {
            using (var file = new FileStream(tempPath, FileMode.Create, FileAccess.Write))
            {
                bloom.Write(file);
                file.Flush(flushToDisk: true);
            }

            File.Move(tempPath, path);
            return bloomPath;
        }
        catch
        {
            TryDelete(tempPath);
            TryDelete(path);
            throw;
        }
    }

    /// <summary>
    /// A test for segment paths (cataloged in this connection's snapshot): <c>false</c> when the segment's sidecar proves
    /// no event in it can match <paramref name="filter"/>. <c>null</c> when no sidecar can rule anything out (sidecars
    /// off, or no <c>@Message ci_contains</c> term or <c>@Message search</c> word of a gram or more). Sidecars load on first use.
    /// </summary>
    private async Task<Func<string, bool>?> BloomCheckAsync(DuckDBConnection connection, Predicate? filter, CancellationToken cancellationToken)
    {
        if (!Bloom.Enabled || filter is null)
        {
            return null;
        }

        var terms = TokenBloom.Terms(filter).Distinct().ToList();
        var searchTerms = TokenBloom.SearchTerms(filter).Distinct().ToList();
        if (terms.Count + searchTerms.Count == 0)
        {
            return null;
        }

        var lowered = new Dictionary<string, string>(StringComparer.Ordinal);
        var words = new Dictionary<string, string[]>(StringComparer.Ordinal);
        await using (var command = connection.CreateCommand())
        {
            // The terms lower-cased by DuckDB, as the query will: same function, so no false negative. Search terms made
            // words by the SQL the query makes them with, split at its spaces.
            command.CommandText = "SELECT " + string.Join(", ", [
                .. terms.Select((_, i) => $"lower($term{i})"),
                .. searchTerms.Select((_, i) => DuckDbDialect.Instance.SearchWords(FormattableString.Invariant($"$search{i}")).ToString()),
            ]);
            for (var i = 0; i < terms.Count; i++)
            {
                command.Parameters.Add(new DuckDBParameter($"term{i}", terms[i]));
            }

            for (var i = 0; i < searchTerms.Count; i++)
            {
                command.Parameters.Add(new DuckDBParameter($"search{i}", searchTerms[i]));
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            for (var i = 0; i < terms.Count; i++)
            {
                lowered[terms[i]] = reader.GetString(i);
            }

            for (var i = 0; i < searchTerms.Count; i++)
            {
                words[searchTerms[i]] = reader.GetString(terms.Count + i).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            }
        }

        if (lowered.Values.Concat(words.Values.SelectMany(w => w)).All(t => t.Length < TokenBloom.GramLength))
        {
            return null;
        }

        var sidecars = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT path, bloom FROM {EventSignal.Catalog} WHERE bloom IS NOT NULL";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                sidecars[reader.GetString(0)] = reader.GetString(1);
            }
        }

        return path =>
        {
            if (!sidecars.TryGetValue(path, out var sidecar) || LoadBloom(sidecar) is not { } bloom || bloom.MayMatch(filter, lowered, words))
            {
                return true;
            }

            Interlocked.Increment(ref _segmentsSkipped);
            return false;
        };
    }

    private TokenBloom? LoadBloom(string relativePath)
    {
        lock (_bloomGate)
        {
            if (_blooms.TryGetValue(relativePath, out var cached))
            {
                return cached;
            }
        }

        var bloom = TokenBloom.TryRead(FullPath(relativePath));
        lock (_bloomGate)
        {
            if (_blooms.TryGetValue(relativePath, out var cached))
            {
                return cached;
            }

            if (_bloomBytes + (bloom?.Bytes ?? 0) > BloomCacheBytes)
            {
                _blooms.Clear();
                _bloomBytes = 0;
            }

            _blooms[relativePath] = bloom;
            _bloomBytes += bloom?.Bytes ?? 0;
            return bloom;
        }
    }
}
