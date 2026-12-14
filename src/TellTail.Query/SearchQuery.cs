using System.Globalization;
using System.Text;

namespace TellTail.Query;

/// <summary>
/// One term of a word search (<c>property search 'text'</c>): a word, a phrase (<c>"card declined"</c>), a prefix
/// (<c>retr*</c>) or a fuzzy word (<c>timout~</c>). <see cref="Text"/> is the term as written, without its quotes and
/// its <c>*</c> or <c>~</c> suffix: the store lower-cases it and splits it into words itself (<see cref="SearchQuery"/>).
/// </summary>
/// <param name="Text">The words, as written.</param>
/// <param name="Prefix">The last word only has to start a word of the value.</param>
/// <param name="Distance">The most single-character edits a fuzzy word may differ by (0: exact).</param>
/// <param name="Piece">
/// Lower-case ASCII text every value the term matches contains after <c>ci_contains</c>' lower-casing (a run of ASCII
/// letters, digits and <c>_</c> of the term): a cheap test to rule a value out before splitting it into words. Null for
/// a fuzzy term, or when the term has none.
/// </param>
/// <param name="Span">Where the term is in the search text.</param>
public sealed record SearchTerm(string Text, bool Prefix, int Distance, string? Piece, TextSpan Span)
{
    /// <summary>Whether the term is a fuzzy word (<c>timout~</c>), matched by edit distance rather than exactly.</summary>
    public bool Fuzzy => Distance > 0;
}

/// <summary>
/// The text of a word search, <c>property search 'text'</c>: terms separated by spaces, all of which must match. A term
/// is a word (<c>timeout</c>), a phrase in double quotes (<c>"card declined"</c>: its words in that order), either one
/// ending in <c>*</c> (its last word a prefix: <c>retr*</c>, <c>"card decl*"</c>), or a word ending in <c>~</c>,
/// <c>~1</c> or <c>~2</c> (fuzzy: a word that many edits away matches; <c>~</c> alone allows 0 for words of up to 2
/// characters, 1 up to 5 and 2 beyond).
/// </summary>
/// <remarks>
/// <para>
/// Words: the value and the term are lower-cased as <c>ci_contains</c> lower-cases them, then every run of characters
/// that aren't letters, marks, digits or <c>_</c> (Unicode general categories L, M and N) separates two words. A term
/// matches where its words are consecutive words of the value: a word must equal a whole word, a prefix start one. So
/// <c>card-declined</c>, <c>"card declined"</c> and <c>card.declined</c> are the same term, and match
/// <c>Card declined</c> and <c>card--declined</c> but not <c>card declinedx</c>.
/// </para>
/// <para>
/// Each store and live tail split words with their own Unicode tables (as for <c>\p{L}</c> in a regular expression), so
/// they can disagree on characters that only a newer Unicode version classifies.
/// </para>
/// <para>
/// Fuzzy words are compared by Levenshtein distance in characters (code points): each inserted, deleted or substituted
/// character is one edit.
/// </para>
/// </remarks>
public static class SearchQuery
{
    /// <summary>Most terms one search takes.</summary>
    public const int MaxTerms = 16;

    /// <summary>Most characters (code points) a fuzzy word has.</summary>
    public const int MaxFuzzyLength = 32;

    /// <summary>Most edits a fuzzy word allows.</summary>
    public const int MaxDistance = 2;

    /// <summary>
    /// The RE2 character class of what separates words (<see cref="SearchQuery"/>), as both stores write it in SQL
    /// (each escapes it for its own string literals).
    /// </summary>
    public const string Separators = @"[^\p{L}\p{M}\p{N}_]+";

    /// <summary>The terms of <paramref name="text"/>, in order.</summary>
    /// <exception cref="TqlException">The text isn't a valid search; the span is within <paramref name="text"/>.</exception>
    public static IReadOnlyList<SearchTerm> Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var terms = new List<SearchTerm>();
        var i = 0;
        while (true)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i == text.Length)
            {
                break;
            }

            var start = i;
            if (text[i] == '"')
            {
                var close = text.IndexOf('"', i + 1);
                if (close < 0)
                {
                    throw new TqlException("This phrase has no closing \": put one after its last word.", new TextSpan(start, text.Length - start));
                }

                i = close + 1;
                if (i < text.Length && text[i] == '~')
                {
                    throw new TqlException("~ makes one word fuzzy, not a phrase: give each word its own ~, outside quotes.", new TextSpan(start, i + 1 - start));
                }

                if (i < text.Length && !char.IsWhiteSpace(text[i]))
                {
                    throw new TqlException("Put a space after the closing \" of a phrase.", new TextSpan(i, 1));
                }

                terms.Add(Term(text[(start + 1)..close], phrase: true, new TextSpan(start, i - start)));
            }
            else
            {
                while (i < text.Length && !char.IsWhiteSpace(text[i]))
                {
                    if (text[i] == '"')
                    {
                        throw new TqlException("A \" starts a phrase: put a space before it.", new TextSpan(i, 1));
                    }

                    i++;
                }

                terms.Add(Term(text[start..i], phrase: false, new TextSpan(start, i - start)));
            }

            if (terms.Count > MaxTerms)
            {
                throw new TqlException($"A search takes at most {MaxTerms} terms (words, phrases, prefixes and fuzzy words).", terms[^1].Span);
            }
        }

        return terms.Count == 0
            ? throw new TqlException("Enter words to search for, such as 'card declined'.", new TextSpan(0, text.Length))
            : terms;
    }

    private static SearchTerm Term(string raw, bool phrase, TextSpan span)
    {
        var what = phrase ? "This phrase" : $"'{raw}'";
        var tilde = phrase ? -1 : raw.LastIndexOf('~');
        if (tilde >= 0 && raw.AsSpan(tilde + 1) is var digits && (digits.IsEmpty || char.IsAsciiDigit(digits[0])) && !digits.ContainsAnyExceptInRange('0', '9'))
        {
            var word = raw[..tilde];
            if (word.EndsWith('*'))
            {
                throw new TqlException("A word is either a prefix (*) or fuzzy (~), not both.", span);
            }

            if (word.Length == 0 || !IsOneWord(word))
            {
                throw new TqlException($"~ makes one word fuzzy: '{word}' isn't one word (letters, digits and _ only).", span);
            }

            var length = word.EnumerateRunes().Count();
            if (length > MaxFuzzyLength)
            {
                throw new TqlException($"A fuzzy word has at most {MaxFuzzyLength} characters.", span);
            }

            int distance;
            if (digits.IsEmpty)
            {
                distance = length <= 2 ? 0 : length <= 5 ? 1 : 2;
            }
            else if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out distance) || distance > MaxDistance)
            {
                throw new TqlException($"A fuzzy word allows at most {MaxDistance} edits: write ~1 or ~2 (or ~ to choose by its length).", span);
            }
            else if (distance > 0 && distance >= length)
            {
                throw new TqlException(
                    $"'{raw}' would match any word of up to {distance} characters: allow fewer edits than the word has characters.", span);
            }

            return new SearchTerm(word, Prefix: false, distance, distance == 0 ? Piece(word) : null, span);
        }

        var prefix = raw.EndsWith('*');
        var words = prefix ? raw[..^1] : raw;
        if (!words.EnumerateRunes().Any(IsWordCharacter))
        {
            throw new TqlException($"{what} has no letters or digits to search for.", span);
        }

        return new SearchTerm(words, prefix, 0, Piece(words), span);
    }

    /// <summary>
    /// Whether <paramref name="rune"/> is part of a word: a letter, mark or digit (Unicode general categories L, M and N),
    /// or <c>_</c>.
    /// </summary>
    public static bool IsWordCharacter(Rune rune) => rune.Value == '_' || Rune.GetUnicodeCategory(rune) switch
    {
        UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter => true,
        UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark => true,
        UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber => true,
        _ => false,
    };

    /// <summary>
    /// <paramref name="lowered"/> (already lower-cased) with every run of characters that aren't
    /// <see cref="IsWordCharacter"/> replaced by one space, as the stores write it (<see cref="Separators"/>): its words
    /// separated by single spaces, with a space first and last when it starts or ends with a separator.
    /// </summary>
    public static string Words(string lowered)
    {
        ArgumentNullException.ThrowIfNull(lowered);
        var words = new StringBuilder(lowered.Length);
        var separated = false;
        foreach (var rune in lowered.EnumerateRunes())
        {
            if (IsWordCharacter(rune))
            {
                words.Append(rune.ToString());
                separated = false;
            }
            else if (!separated)
            {
                words.Append(' ');
                separated = true;
            }
        }

        return words.ToString();
    }

    /// <summary>
    /// The Levenshtein distance between <paramref name="a"/> and <paramref name="b"/> in code points, or any number above
    /// <paramref name="max"/> once it is sure to be more.
    /// </summary>
    public static int EditDistance(string a, string b, int max)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        var x = CodePoints(a);
        var y = CodePoints(b);
        if (Math.Abs(x.Length - y.Length) > max)
        {
            return max + 1;
        }

        var previous = new int[y.Length + 1];
        var current = new int[y.Length + 1];
        for (var j = 0; j <= y.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= x.Length; i++)
        {
            current[0] = i;
            var best = current[0];
            for (var j = 1; j <= y.Length; j++)
            {
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + (x[i - 1] == y[j - 1] ? 0 : 1));
                best = Math.Min(best, current[j]);
            }

            if (best > max)
            {
                return max + 1;
            }

            (previous, current) = (current, previous);
        }

        return previous[y.Length];
    }

    private static int[] CodePoints(string text) => [.. text.EnumerateRunes().Select(r => r.Value)];

    private static bool IsOneWord(string text) => text.EnumerateRunes().All(IsWordCharacter);

    // The longest run of ASCII letters, digits and _ in the term, lower-cased: every engine lower-cases them alike and
    // counts them as word characters, so a value the term matches has the run in its ci_contains lower-case.
    private static string? Piece(string words)
    {
        var (best, bestLength, start) = (0, 0, -1);
        for (var i = 0; i <= words.Length; i++)
        {
            if (i < words.Length && (char.IsAsciiLetterOrDigit(words[i]) || words[i] == '_'))
            {
                start = start < 0 ? i : start;
                continue;
            }

            if (start >= 0 && i - start > bestLength)
            {
                (best, bestLength) = (start, i - start);
            }

            start = -1;
        }

        return bestLength == 0 ? null : words.Substring(best, bestLength).ToLowerInvariant();
    }
}
