using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TellTail.Core.Events;

/// <summary>
/// Lower- and upper-cases text exactly as a store does for <c>ci_contains</c>, <c>lower()</c> and <c>upper()</c>: one code
/// point at a time, from the store's own data instead of the platform's Unicode data, which may be a different Unicode
/// version and change other characters. <see cref="Embedded"/> is the embedded store's <c>lower()</c> and
/// <c>upper()</c> (simple case mapping), from fixed tables (<c>CaseMapping.Table.cs</c>; <c>CaseMappingTests</c> checks
/// them against the store and regenerates them with <c>UPDATE_GOLDEN=1</c>); a store whose mapping comes with its
/// server (ClickHouse) reads it from the server when first needed (<see cref="IEventQuery.CaseMappingAsync"/>,
/// <see cref="FromCodePoints"/>). <see cref="Key"/> tells one store's way from another's.
/// </summary>
public sealed partial class CaseMapping
{
    // The lower- and upper-case form of every code point (U+0080 and up) it changes; null for the embedded tables.
    private readonly FrozenDictionary<int, string>? _lower;
    private readonly FrozenDictionary<int, string>? _upper;

    private CaseMapping(string key, FrozenDictionary<int, string>? lower, FrozenDictionary<int, string>? upper) =>
        (Key, _lower, _upper) = (key, lower, upper);

    /// <summary>The embedded store's <c>lower()</c> and <c>upper()</c>: the default.</summary>
    public static CaseMapping Embedded { get; } = new(EmbeddedKey(), null, null);

    /// <summary>
    /// What tells how a store evaluates filters that change case from how another does (#432): the store's kind and a
    /// hash of its mapping and of the code points <c>search</c> reads as part of a word (<see cref="WordsKey"/>), which
    /// its Unicode data decides too (<c>embedded:…</c>, <c>clickhouse:…</c>). The same on every node of one store and
    /// after a restart; another only for another kind of store, or one whose Unicode data changes what it lower- or
    /// upper-cases or reads as words, never for an upgrade that changes none of that.
    /// </summary>
    public string Key { get; }

    /// <summary>
    /// A mapping from the lower- and upper-case forms of each code point (U+0080 and up) a store changes; ASCII letters
    /// always change to <c>a</c>-<c>z</c> and <c>A</c>-<c>Z</c>, and every other code point is left alone.
    /// <paramref name="store"/>: the kind of store it is (<c>clickhouse</c>), which <see cref="Key"/> starts with;
    /// <paramref name="words"/>: <see cref="WordsKey"/> of the code points its <c>search</c> reads as part of a word, for the key
    /// (empty when not known).
    /// </summary>
    public static CaseMapping FromCodePoints(
        string store, IEnumerable<KeyValuePair<int, string>> lower, IEnumerable<KeyValuePair<int, string>> upper, string words = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(store);
        ArgumentNullException.ThrowIfNull(lower);
        ArgumentNullException.ThrowIfNull(upper);
        ArgumentNullException.ThrowIfNull(words);
        var (lowered, uppered) = (lower.Where(p => p.Key >= 0x80).ToFrozenDictionary(), upper.Where(p => p.Key >= 0x80).ToFrozenDictionary());
        return new(KeyOf(store, lowered, uppered, words), lowered, uppered);
    }

    /// <summary>
    /// The code points (U+0080 and up) a store's <c>search</c> reads as part of a word (those its regular expressions
    /// don't take for <see cref="TellTail.Query.SearchQuery.Separators"/>), in code point order, each in decimal and followed
    /// by a comma, hashed: 32 hex digits. (A server store can hash them as it reads them.)
    /// </summary>
    public static string WordsKey(IEnumerable<int> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        var text = new StringBuilder();
        foreach (var code in words.Where(c => c >= 0x80).Distinct().Order())
        {
            text.Append(code.ToString(CultureInfo.InvariantCulture)).Append(',');
        }

        return Hash(text.ToString());
    }

    // The embedded tables' key: what they map, as a store's mapping is hashed (not how the runs encode it), and the
    // embedded store's words (EmbeddedWords), so tables regenerated from a DuckDB that changes case or words otherwise get
    // another key, and only those.
    private static string EmbeddedKey() => KeyOf("embedded", Expand(LowerRuns.ToArray()), Expand(UpperRuns.ToArray()), EmbeddedWords);

    // Every code point a table's runs change, and what to.
    private static IEnumerable<KeyValuePair<int, string>> Expand(int[] runs)
    {
        for (var i = 0; i < runs.Length; i += 4)
        {
            var (start, end, delta, stride) = (runs[i], runs[i + 1], runs[i + 2], runs[i + 3]);
            for (var code = start; code <= end; code += stride)
            {
                yield return KeyValuePair.Create(code, char.ConvertFromUtf32(code + delta));
            }
        }
    }

    // The store's kind, its mapping (code points from U+0080, each once) in code point order and its words, hashed.
    private static string KeyOf(string store, IEnumerable<KeyValuePair<int, string>> lower, IEnumerable<KeyValuePair<int, string>> upper, string words)
    {
        var text = new StringBuilder();
        foreach (var mapping in new[] { lower, upper })
        {
            foreach (var (code, mapped) in mapping.OrderBy(p => p.Key))
            {
                text.Append(code.ToString("X", CultureInfo.InvariantCulture)).Append('\u001f').Append(mapped).Append('\u001e');
            }

            text.Append('\u001d');
        }

        return store + ":" + Hash(text.Append(words).ToString());
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];

    /// <summary>The lower-case form of <paramref name="text"/>; the same instance when nothing changes.</summary>
    public string ToLower(string text) => Map(text, _lower, LowerRuns, upper: false);

    /// <summary>The upper-case form of <paramref name="text"/>; the same instance when nothing changes.</summary>
    public string ToUpper(string text) => Map(text, _upper, UpperRuns, upper: true);

    // store: the store's mapping (null: the embedded table, runs).
    private static string Map(string text, FrozenDictionary<int, string>? store, ReadOnlySpan<int> runs, bool upper)
    {
        StringBuilder? result = null;
        for (var i = 0; i < text.Length; i++)
        {
            var width = 1;
            int code = text[i];
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                code = char.ConvertToUtf32(text[i], text[i + 1]);
                width = 2;
            }

            // One code point (ASCII, the embedded tables) or text (a store's mapping), without allocating for the former.
            var single = code;
            string? mapped = null;
            if (code < 0x80)
            {
                single = upper ? (code is >= 'a' and <= 'z' ? code - 32 : code) : (code is >= 'A' and <= 'Z' ? code + 32 : code);
            }
            else if (store is null)
            {
                single = TableMap(runs, code);
            }
            else
            {
                mapped = store.GetValueOrDefault(code);
            }

            if (single == code && mapped is null)
            {
                result?.Append(text, i, width);
            }
            else
            {
                result ??= new StringBuilder(text.Length).Append(text, 0, i);
                if (mapped is not null)
                {
                    result.Append(mapped);
                }
                else if (single <= char.MaxValue)
                {
                    result.Append((char)single);
                }
                else
                {
                    result.Append(char.ConvertFromUtf32(single));
                }
            }

            i += width - 1;
        }

        return result?.ToString() ?? text;
    }

    // An embedded table's form of one code point (U+0080 and up; itself if it has none).
    private static int TableMap(ReadOnlySpan<int> runs, int code)
    {
        // The last run starting at or before code.
        int low = 0, high = runs.Length / 4 - 1, found = -1;
        while (low <= high)
        {
            var mid = (low + high) / 2;
            if (runs[mid * 4] <= code)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (found < 0)
        {
            return code;
        }

        var (start, end, delta, stride) = (runs[found * 4], runs[found * 4 + 1], runs[found * 4 + 2], runs[found * 4 + 3]);
        return code <= end && (code - start) % stride == 0 ? code + delta : code;
    }
}
