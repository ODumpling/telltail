using System.Buffers.Binary;
using System.Numerics;
using TellTail.Query;

namespace TellTail.Storage.Embedded;

/// <summary>
/// A bloom filter over the 4-grams (runs of <see cref="GramLength"/> UTF-16 code units) of a segment's lower-cased
/// messages, stored as a sidecar file next to the segment.
/// </summary>
/// <remarks>
/// <c>@Message ci_contains 'x'</c> is <c>contains(lower(message), lower('x'))</c> in DuckDB. When that holds for a row,
/// every 4-gram of <c>lower('x')</c> is a 4-gram of that row's <c>lower(message)</c> (a UTF-8 substring of valid UTF-8 is
/// a code point substring, so also a UTF-16 one). Both sides are lower-cased by DuckDB itself, so a gram the filter has
/// never seen proves no row matches: no false negatives, whatever the Unicode case rules are. A needle shorter than a
/// gram proves nothing.
/// </remarks>
internal sealed class TokenBloom
{
    public const int GramLength = 4;

    private const uint Magic = 0x31425454; // "TTB1"
    private const int Version = 1;
    private const int HeaderBytes = 4 + 4 + 4 + 4 + 8 + 8;

    private readonly ulong[] _words;
    private readonly int _hashes;

    private TokenBloom(ulong[] words, int hashes)
    {
        _words = words;
        _hashes = hashes;
    }

    /// <summary>Size in memory.</summary>
    public long Bytes => _words.Length * 8L;

    /// <summary>
    /// Adds the hashes of the 4-grams of <paramref name="lowered"/> (already lower-cased by DuckDB) to <paramref name="grams"/>,
    /// skipping those <paramref name="recent"/> has just seen. Hashed first: <see cref="ulong.GetHashCode"/> of packed
    /// grams collides badly.
    /// </summary>
    public static void AddGrams(HashSet<ulong> grams, RecentGrams recent, string lowered)
    {
        ulong gram = 0;
        for (var i = 0; i < lowered.Length; i++)
        {
            gram = (gram << 16) | lowered[i];
            if (i >= GramLength - 1 && Hash(gram) is var hash && recent.Add(hash))
            {
                grams.Add(hash);
            }
        }
    }

    /// <summary>
    /// A filter holding <paramref name="grams"/> (from <see cref="AddGrams(HashSet{ulong}, RecentGrams, string)"/>), sized for
    /// <paramref name="falsePositiveRate"/> at <paramref name="capacity"/> grams (default: just these).
    /// </summary>
    public static TokenBloom Create(IReadOnlyCollection<ulong> grams, double falsePositiveRate, long capacity = 0)
    {
        var n = Math.Max(Math.Max(grams.Count, capacity), 1);
        var bits = Math.Ceiling(-n * Math.Log(falsePositiveRate) / (Math.Log(2) * Math.Log(2)));
        var words = (long)Math.Max(1, Math.Ceiling(bits / 64));
        var hashes = (int)Math.Clamp(Math.Round(words * 64.0 / n * Math.Log(2)), 1, 30);
        var bloom = new TokenBloom(new ulong[words], hashes);
        foreach (var gram in grams)
        {
            bloom.Add(gram);
        }

        return bloom;
    }

    /// <summary>
    /// Adds the 4-grams of <paramref name="lowered"/> (already lower-cased by DuckDB) to the filter, skipping those
    /// <paramref name="recent"/> has just seen.
    /// </summary>
    public void AddGrams(RecentGrams recent, string lowered)
    {
        ulong gram = 0;
        for (var i = 0; i < lowered.Length; i++)
        {
            gram = (gram << 16) | lowered[i];
            if (i >= GramLength - 1 && Hash(gram) is var hash && recent.Add(hash))
            {
                Add(hash);
            }
        }
    }

    /// <summary>
    /// <c>false</c> when no message in the segment can contain <paramref name="lowered"/> (a needle lower-cased by DuckDB);
    /// <c>true</c> when one may.
    /// </summary>
    public bool MayContain(string lowered)
    {
        ulong gram = 0;
        for (var i = 0; i < lowered.Length; i++)
        {
            gram = (gram << 16) | lowered[i];
            if (i >= GramLength - 1 && !MayContainHash(Hash(gram)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The hash a whole value (a trace id) is added under: its UTF-16 units folded (FNV-1a), then mixed.</summary>
    public static ulong KeyHash(string key)
    {
        var h = 0xcbf29ce484222325UL;
        foreach (var c in key)
        {
            h = (h ^ c) * 0x100000001b3UL;
        }

        return Hash(h);
    }

    /// <summary><c>false</c> when <paramref name="key"/> (added by its <see cref="KeyHash"/>) is not in the filter.</summary>
    public bool MayContainKey(string key) => MayContainHash(KeyHash(key));

    /// <summary><see cref="MayContainKey"/> for a key already hashed (<see cref="KeyHash"/>), to test many keys against many filters.</summary>
    public bool MayContainKeyHash(ulong keyHash) => MayContainHash(keyHash);

    /// <summary>
    /// <c>false</c> only when no event the filter matches can be in the segment, judged by its <c>@Message ci_contains</c>
    /// terms and the words of its <c>@Message search</c> terms; <paramref name="lowered"/> maps each <c>ci_contains</c>
    /// term to its DuckDB lower-case, <paramref name="words"/> each (not fuzzy) search term's text to its words as DuckDB
    /// makes them (<see cref="TellTail.Query.Sql.ISqlDialect.SearchWords"/>).
    /// </summary>
    /// <remarks>
    /// A value a search term matches has each of the term's words in its words (the last perhaps as the start of one),
    /// which are its lower-case with separators made spaces: so each word is in its lower-case too. A fuzzy term says
    /// nothing: its words may differ.
    /// </remarks>
    public bool MayMatch(Predicate filter, IReadOnlyDictionary<string, string> lowered, IReadOnlyDictionary<string, string[]> words) => filter switch
    {
        AndPredicate and => MayMatch(and.Left, lowered, words) && MayMatch(and.Right, lowered, words),
        OrPredicate or => MayMatch(or.Left, lowered, words) || MayMatch(or.Right, lowered, words),
        TextMatch m when IsMessageSearch(m) => MayContain(lowered[m.Pattern.Value]),
        TextMatch m when IsMessageWordSearch(m) => SearchQuery.Parse(m.Pattern.Value).All(t => t.Fuzzy || words[t.Text].All(MayContain)),

        // `not`, other properties (a piped query's fields too, whatever they are made of), like, comparisons: the filter
        // says nothing about the grams.
        _ => true,
    };

    /// <summary>The <c>@Message ci_contains</c> terms of <paramref name="filter"/> outside any <c>not</c>.</summary>
    public static IEnumerable<string> Terms(Predicate filter) => filter switch
    {
        AndPredicate and => Terms(and.Left).Concat(Terms(and.Right)),
        OrPredicate or => Terms(or.Left).Concat(Terms(or.Right)),
        TextMatch m when IsMessageSearch(m) => [m.Pattern.Value],
        _ => [],
    };

    /// <summary>The text of the <c>@Message search</c> terms of <paramref name="filter"/> outside any <c>not</c>, but fuzzy ones.</summary>
    public static IEnumerable<string> SearchTerms(Predicate filter) => filter switch
    {
        AndPredicate and => SearchTerms(and.Left).Concat(SearchTerms(and.Right)),
        OrPredicate or => SearchTerms(or.Left).Concat(SearchTerms(or.Right)),
        TextMatch m when IsMessageWordSearch(m) => SearchQuery.Parse(m.Pattern.Value).Where(t => !t.Fuzzy).Select(t => t.Text),
        _ => [],
    };

    public void Write(Stream stream)
    {
        var header = new byte[HeaderBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), Version);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), GramLength);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), _hashes);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(16), _words.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(24), Checksum(_words, _hashes));
        stream.Write(header);
        var buffer = new byte[8 * 1024];
        for (var i = 0; i < _words.Length;)
        {
            var count = Math.Min(buffer.Length / 8, _words.Length - i);
            for (var j = 0; j < count; j++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(j * 8), _words[i + j]);
            }

            stream.Write(buffer, 0, count * 8);
            i += count;
        }
    }

    /// <summary>The filter in <paramref name="path"/>; <c>null</c> when missing, unreadable, of another version or corrupt.</summary>
    public static TokenBloom? TryRead(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < HeaderBytes
                || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != Magic
                || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)) != Version
                || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8)) != GramLength)
            {
                return null;
            }

            var hashes = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12));
            var count = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(16));
            if (hashes is < 1 or > 30 || count < 1 || count != (bytes.Length - HeaderBytes) / 8 || (bytes.Length - HeaderBytes) % 8 != 0)
            {
                return null;
            }

            var words = new ulong[count];
            for (var i = 0; i < words.Length; i++)
            {
                words[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(HeaderBytes + (i * 8)));
            }

            return Checksum(words, hashes) == BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(24)) ? new TokenBloom(words, hashes) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsMessageSearch(TextMatch m) =>
        m is { Operator: TextMatchOperator.CiContains, Property: BuiltInProperty { Field: BuiltIn.Message } };

    private static bool IsMessageWordSearch(TextMatch m) =>
        m is { Operator: TextMatchOperator.Search, Property: BuiltInProperty { Field: BuiltIn.Message } };

    private void Add(ulong hash)
    {
        var (h1, h2, bits) = Probe(hash);
        for (var i = 0UL; i < (ulong)_hashes; i++)
        {
            var bit = (h1 + (i * h2)) % bits;
            _words[bit >> 6] |= 1UL << (int)(bit & 63);
        }
    }

    private bool MayContainHash(ulong hash)
    {
        var (h1, h2, bits) = Probe(hash);
        for (var i = 0UL; i < (ulong)_hashes; i++)
        {
            var bit = (h1 + (i * h2)) % bits;
            if ((_words[bit >> 6] & (1UL << (int)(bit & 63))) == 0)
            {
                return false;
            }
        }

        return true;
    }

    // A gram (4 UTF-16 units packed into 64 bits) mixed by the MurmurHash3 finalizer, a bijection.
    private static ulong Hash(ulong gram)
    {
        var h = gram;
        h ^= h >> 33;
        h *= 0xff51afd7ed558ccdUL;
        h ^= h >> 33;
        h *= 0xc4ceb9fe1a85ec53UL;
        h ^= h >> 33;
        return h;
    }

    // Double hashing: bit i is h1 + i * h2.
    private (ulong H1, ulong H2, ulong Bits) Probe(ulong hash) => (hash & 0xffffffffUL, (hash >> 32) | 1, (ulong)_words.Length * 64);

    private static ulong Checksum(ulong[] words, int hashes)
    {
        var sum = 0x9e3779b97f4a7c15UL ^ (ulong)hashes ^ ((ulong)words.Length << 8);
        foreach (var word in words)
        {
            sum = BitOperations.RotateLeft((sum ^ word) * 0x100000001b3UL, 29);
        }

        return sum;
    }
}

/// <summary>
/// The gram hashes added most recently, one per slot (direct-mapped): most grams of a segment's messages repeat (shared
/// words, templates), and checking a slot is far cheaper than a set or filter insert. Building a sidecar spent most of
/// its time re-inserting grams already in the set. Only skips a gram it has seen, so a filter misses nothing.
/// </summary>
internal sealed class RecentGrams
{
    private const int SlotBits = 18;

    // Hash 0 matches an empty slot, so it is never treated as seen.
    private readonly ulong[] _slots = new ulong[1 << SlotBits];

    /// <summary><c>false</c> when <paramref name="hash"/> was seen recently (no need to add it again).</summary>
    public bool Add(ulong hash)
    {
        ref var slot = ref _slots[(int)(hash >> (64 - SlotBits))];
        if (slot == hash && hash != 0)
        {
            return false;
        }

        slot = hash;
        return true;
    }
}
