using System.Text;

namespace TellTail.Core.Events;

/// <summary>
/// Lower-cases text exactly as the embedded store's <c>lower()</c> does: one code point at a time (simple case mapping),
/// from a fixed table (<c>CaseMapping.Table.cs</c>) instead of the platform's Unicode data, which may be a newer Unicode
/// version than the store's and lower-case more characters. <c>CaseMappingTests</c> checks the table against the store
/// and regenerates it (<c>UPDATE_GOLDEN=1</c>).
/// </summary>
public static partial class CaseMapping
{
    /// <summary>The lower-case form of <paramref name="text"/>; the same instance when nothing changes.</summary>
    public static string ToLower(string text)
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

            var lower = ToLower(code);
            if (lower != code)
            {
                lowered ??= new StringBuilder(text.Length).Append(text, 0, i);
                if (lower <= char.MaxValue)
                {
                    lowered.Append((char)lower);
                }
                else
                {
                    lowered.Append(char.ConvertFromUtf32(lower));
                }
            }
            else
            {
                lowered?.Append(text, i, width);
            }

            i += width - 1;
        }

        return lowered?.ToString() ?? text;
    }

    /// <summary>The lower-case form of one code point (itself if it has none).</summary>
    public static int ToLower(int code)
    {
        if (code < 0x80)
        {
            return code is >= 'A' and <= 'Z' ? code + 32 : code;
        }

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
