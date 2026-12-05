using System.Collections.Frozen;
using System.Text;

namespace TellTail.Core.Events;

/// <summary>
/// Lower-cases text exactly as a store does for <c>ci_contains</c>: one code point at a time (simple case mapping), from
/// the store's own data instead of the platform's Unicode data, which may be a different Unicode version and
/// lower-case other characters. <see cref="Embedded"/> is the embedded store's <c>lower()</c>, from a fixed table
/// (<c>CaseMapping.Table.cs</c>; <c>CaseMappingTests</c> checks it against the store and regenerates it with
/// <c>UPDATE_GOLDEN=1</c>); a store whose mapping comes with its server (ClickHouse) reads it from the server when
/// first needed (<see cref="IEventQuery.CaseMappingAsync"/>, <see cref="FromCodePoints"/>).
/// </summary>
public sealed partial class CaseMapping
{
    // The lower-case form of every code point (U+0080 and up) it changes; null for the embedded table.
    private readonly FrozenDictionary<int, string>? _lower;

    private CaseMapping(FrozenDictionary<int, string>? lower) => _lower = lower;

    /// <summary>The embedded store's <c>lower()</c>: the default.</summary>
    public static CaseMapping Embedded { get; } = new(null);

    /// <summary>
    /// A mapping from the lower-case form of each code point (U+0080 and up) a store changes; ASCII letters always
    /// lower-case to <c>a</c>-<c>z</c>, and every other code point is left alone.
    /// </summary>
    public static CaseMapping FromCodePoints(IEnumerable<KeyValuePair<int, string>> lower) =>
        new(lower.Where(p => p.Key >= 0x80).ToFrozenDictionary());

    /// <summary>The lower-case form of <paramref name="text"/>; the same instance when nothing changes.</summary>
    public string ToLower(string text)
    {
        StringBuilder? lowered = null;
        for (var i = 0; i < text.Length; i++)
        {
            var width = 1;
            int code = text[i];
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                code = char.ConvertToUtf32(text[i], text[i + 1]);
                width = 2;
            }

            // One code point (ASCII, the embedded table) or text (a store's mapping), without allocating for the former.
            var lower = code;
            string? mapped = null;
            if (code < 0x80)
            {
                lower = code is >= 'A' and <= 'Z' ? code + 32 : code;
            }
            else if (_lower is null)
            {
                lower = TableLower(code);
            }
            else
            {
                mapped = _lower.GetValueOrDefault(code);
            }

            if (lower == code && mapped is null)
            {
                lowered?.Append(text, i, width);
            }
            else
            {
                lowered ??= new StringBuilder(text.Length).Append(text, 0, i);
                if (mapped is not null)
                {
                    lowered.Append(mapped);
                }
                else if (lower <= char.MaxValue)
                {
                    lowered.Append((char)lower);
                }
                else
                {
                    lowered.Append(char.ConvertFromUtf32(lower));
                }
            }

            i += width - 1;
        }

        return lowered?.ToString() ?? text;
    }

    // The embedded table's lower-case form of one code point (U+0080 and up; itself if it has none).
    private static int TableLower(int code)
    {
        // The last run starting at or before code.
        var runs = Runs;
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
