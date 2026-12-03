using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TellTail.Query;

/// <summary>
/// Regular expressions for <c>p matches 'regex'</c>: a subset of RE2 syntax. The stores run the pattern as is (both
/// use RE2); <see cref="Compile"/> translates it to a .NET regex that matches the same strings, for live tail.
/// </summary>
/// <remarks>
/// <para>
/// Semantics: an unanchored search over code points. Without flags <c>.</c> matches any character but <c>\n</c>,
/// <c>^</c>/<c>$</c> match only at the start/end of the value, <c>\d</c>, <c>\w</c>, <c>\s</c> and <c>\b</c> are ASCII,
/// and <c>[^a]</c>, <c>\D</c>, <c>\W</c>, <c>\S</c> match <c>\n</c>. Flags <c>(?i)</c> (case-insensitive: simple Unicode
/// case folding, as RE2), <c>(?s)</c> (<c>.</c> matches <c>\n</c>), <c>(?m)</c> (<c>^</c>/<c>$</c> at line breaks),
/// <c>(?U)</c> (ungreedy; no effect on whether a value matches), also as <c>(?i:...)</c> and <c>(?-i)</c>.
/// </para>
/// <para>
/// Rejected, because RE2 lacks them or the two engines would disagree: backreferences, lookaround, atomic and named
/// groups, <c>\Q...\E</c>, octal escapes, Unicode scripts (<c>\p{Greek}</c>; general categories such as
/// <c>\p{Lu}</c> work), a quantifier with nothing to repeat or on another quantifier, repeat counts over
/// <see cref="MaxRepeat"/> (also multiplied through nesting, as RE2 counts them), and patterns too large for either
/// engine: over <see cref="MaxSize"/> (an estimate kept under RE2's program size limit) or over the .NET
/// NonBacktracking engine's limit. A Unicode category such as <c>\p{L}</c> reaches them at about 100 repeats. Empty
/// groups and two start or end anchors in a row are rejected too: never needed, and the embedded store misreads them.
/// </para>
/// <para>
/// Known differences: live tail's <c>\b</c>/<c>\B</c> also count non-ASCII letters and digits as word characters,
/// and case folding and <c>\p{...}</c> follow each engine's Unicode tables (.NET's, and the RE2 builds of DuckDB and
/// ClickHouse, differ in version), so newer or unusual characters can fold or classify differently.
/// </para>
/// </remarks>
public static class TqlRegex
{
    /// <summary>Largest <c>{n,m}</c> count, and largest product of nested counts.</summary>
    public const int MaxRepeat = 1000;

    /// <summary>Deepest nesting of groups.</summary>
    public const int MaxDepth = 64;

    /// <summary>Largest estimated program size (about one unit per character, plus one per range of each class, times repeats).</summary>
    public const int MaxSize = 100_000;

    /// <summary>How long live tail spends on one value before treating it as not matching (the regex runs in linear time, so only huge values get near it).</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private const string TooLarge = "Regular expression is too large; use fewer or smaller repeats, or smaller classes.";

    private const RegexOptions Options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;

    /// <summary>Checks <paramref name="pattern"/> and builds the equivalent .NET matcher.</summary>
    /// <exception cref="TqlException">The pattern is invalid or unsupported; the span is an offset range in <paramref name="pattern"/>.</exception>
    /// <remarks>
    /// Building a NonBacktracking regex for a large class such as <c>\p{L}</c> takes a fraction of a second, so recent
    /// patterns are cached: the parser's check and live tail's compile of the same filter share one matcher (it is
    /// safe to use from several threads).
    /// </remarks>
    public static Matcher Compile(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (Cache.TryGetValue(pattern, out var cached))
        {
            return cached;
        }

        var translated = new Parser(pattern).Run();
        Regex regex;
        try
        {
            regex = new Regex(translated, Options, MatchTimeout);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            // Past the NonBacktracking engine's size limit (large Unicode classes repeated many times hit it first).
            throw new TqlException(TooLarge, new TextSpan(0, pattern.Length));
        }

        if (Cache.Count >= CacheSize)
        {
            Cache.Clear();
        }

        return Cache.GetOrAdd(pattern, new Matcher(regex));
    }

    private const int CacheSize = 256;

    // A lone low surrogate: no translated atom matches it, and end anchors (\z, $) accept it as the end.
    private const char End = '\uDFFF';

    private static readonly ConcurrentDictionary<string, Matcher> Cache = new(StringComparer.Ordinal);

    /// <summary>A compiled TQL regular expression.</summary>
    public sealed class Matcher
    {
        private readonly Regex _regex;

        internal Matcher(Regex regex) => _regex = regex;

        /// <summary>Whether the pattern matches somewhere in <paramref name="value"/>; false past <see cref="MatchTimeout"/>.</summary>
        public bool IsMatch(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            try
            {
                // The NonBacktracking engine misses matches that end at a final \n when the pattern has many character
                // classes (\p{L}\n on "done\n"); a sentinel after that \n avoids the case.
                return _regex.IsMatch(value.EndsWith('\n') ? value + End : value);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }
    }

    /// <summary>The .NET pattern <see cref="Compile"/> uses (for tests and diagnostics).</summary>
    /// <exception cref="TqlException">The pattern is invalid or unsupported.</exception>
    public static string Translate(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        return new Parser(pattern).Run();
    }

    /// <summary>
    /// <paramref name="pattern"/> (already checked) with each repeated non-ASCII character grouped: <c>😀?</c> becomes
    /// <c>(?:😀)?</c>. Same matches; for ClickHouse, whose required-substring prefilter drops only the last byte of a
    /// multi-byte character before <c>?</c>, <c>*</c> or <c>{</c>, and so misses values without it.
    /// </summary>
    public static string GroupRepeatedCharacters(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        var parser = new Parser(pattern);
        parser.Run();
        var grouped = new StringBuilder(pattern);
        foreach (var (start, end) in parser.WideRepeats.OrderByDescending(s => s.Start))
        {
            grouped.Insert(end, ')').Insert(start, "(?:");
        }

        return grouped.ToString();
    }

    [Flags]
    private enum Flags
    {
        None = 0,
        IgnoreCase = 1,
        DotAll = 2,
        Multiline = 4,
    }

    // A translated piece: .NET text that is one atom when Atomic, its estimated size, and the product of the repeat
    // counts nested in it.
    private readonly record struct Node(string Text, long Size, long Repeats, bool Atomic, bool CannotRepeat = false);

    private sealed class Parser(string pattern)
    {
        private int _position;

        private int _depth;

        /// <summary>Source spans of repeated non-ASCII literal characters (<c>😀?</c>), filled by <see cref="Run"/>.</summary>
        public List<(int Start, int End)> WideRepeats { get; } = [];

        public string Run()
        {
            var node = Alternation(Flags.None, out _);
            if (_position < pattern.Length)
            {
                // Only an unmatched ')' stops the top level early.
                throw Error("Unmatched ')'; escape it as \\) to match a parenthesis.", _position, 1);
            }

            if (node.Size > MaxSize)
            {
                throw Error(TooLarge, 0, pattern.Length);
            }

            return node.Text;
        }

        // branch ('|' branch)*, up to ')' or the end. Flags set by (?i) persist to the end of the group.
        private Node Alternation(Flags flags, out Flags after)
        {
            var branches = new List<Node> { Concatenation(ref flags) };
            while (Peek() == '|')
            {
                _position++;
                branches.Add(Concatenation(ref flags));
            }

            after = flags;
            return branches.Count == 1
                ? branches[0]
                : new Node(string.Join('|', branches.Select(b => b.Text)), branches.Sum(b => b.Size) + branches.Count, branches.Max(b => b.Repeats), Atomic: false);
        }

        private Node Concatenation(ref Flags flags)
        {
            var text = new StringBuilder();
            long size = 0, repeats = 1;
            var count = 0;
            Node? last = null;
            (int Start, int End)? wide = null;
            var lastAnchor = 0;
            while (_position < pattern.Length && Peek() is not ('|' or ')'))
            {
                if (TryQuantifier(out var quantifier, out var count1, out var length))
                {
                    var start = _position;
                    _position += length;
                    if (last is not { CannotRepeat: false } target)
                    {
                        throw Error($"Nothing to repeat before '{pattern.Substring(start, length)}'; escape it to match it literally.", start, length);
                    }

                    if (Peek() == '?')
                    {
                        _position++;
                    }

                    if (TryQuantifier(out _, out _, out var again))
                    {
                        throw Error("A repeat can't follow another repeat; wrap the first in (?:...).", _position, again);
                    }

                    if (wide is { } span)
                    {
                        WideRepeats.Add(span);
                    }

                    var nested = target.Repeats * Math.Max(count1, 1);
                    if (nested > MaxRepeat)
                    {
                        throw Error($"Nested repeats exceed {MaxRepeat} in total.", start, length);
                    }

                    // Replace the last atom with its repeated form.
                    text.Length -= target.Text.Length;
                    size -= target.Size;
                    var atom = target.Atomic ? target.Text : $"(?:{target.Text})";
                    text.Append(atom).Append(quantifier);
                    size += target.Size * Math.Max(count1, 1) + 1;
                    repeats = Math.Max(repeats, nested);
                    last = new Node(atom + quantifier, 0, nested, Atomic: false, CannotRepeat: true);
                    continue;
                }

                var atomStart = _position;
                // 1: ^ or \A, 2: $ or \z.
                var anchor = Peek() is '^' || (Peek() == '\\' && Peek(1) == 'A') ? 1 : Peek() is '$' || (Peek() == '\\' && Peek(1) == 'z') ? 2 : 0;
                if (anchor != 0 && anchor == lastAnchor)
                {
                    // Never needed, and the embedded store's regex optimizer reads some pairs (\A\A, $\z) as never matching.
                    throw Error("Two anchors in a row; one is enough.", atomStart, Peek() == '\\' ? 2 : 1);
                }

                lastAnchor = anchor;
                var node = Atom(ref flags);
                wide = pattern[atomStart] >= 0x80 ? (atomStart, _position) : null;
                text.Append(node.Text);
                size += node.Size;
                repeats = Math.Max(repeats, node.Repeats);
                last = node;
                count++;
                if (size > MaxSize)
                {
                    throw Error(TooLarge, 0, pattern.Length);
                }
            }

            return new Node(text.ToString(), size, repeats, Atomic: count == 1 && last is { Atomic: true });
        }

        // * + ? {n} {n,} {n,m}; count is the most repetitions (or the least when unbounded), as RE2 counts nesting.
        private bool TryQuantifier(out string quantifier, out long count, out int length)
        {
            (quantifier, count, length) = ("", 1, 0);
            switch (Peek())
            {
                case '*' or '+' or '?':
                    (quantifier, length) = (pattern[_position].ToString(), 1);
                    return true;
                case '{':
                    var close = pattern.IndexOf('}', _position);
                    if (close < 0)
                    {
                        return false;
                    }

                    var body = pattern[(_position + 1)..close];
                    var comma = body.IndexOf(',', StringComparison.Ordinal);
                    var (minText, maxText) = comma < 0 ? (body, body) : (body[..comma], body[(comma + 1)..]);
                    if (!IsDigits(minText) || (comma >= 0 && maxText.Length > 0 && !IsDigits(maxText)))
                    {
                        // Not a repeat (RE2 reads a literal '{'), but we ask for an escape to avoid surprises.
                        return false;
                    }

                    length = close - _position + 1;
                    var min = ParseCount(minText);
                    var max = maxText.Length == 0 ? -1 : ParseCount(maxText);
                    if (min > MaxRepeat || max > MaxRepeat || (max >= 0 && max < min))
                    {
                        throw Error($"Bad repeat count; use {{n}}, {{n,}} or {{n,m}} with n ≤ m ≤ {MaxRepeat}.", _position, length);
                    }

                    quantifier = max < 0 ? $"{{{min},}}" : min == max ? $"{{{min}}}" : $"{{{min},{max}}}";
                    count = max < 0 ? min : max;
                    return true;
                default:
                    return false;
            }

            // RE2 reads a count with a leading zero ({02}) as literal text, not a repeat.
            static bool IsDigits(string s) => s.Length > 0 && s.All(char.IsAsciiDigit) && (s.Length == 1 || s[0] != '0');

            static long ParseCount(string s) => s.Length > 7 ? long.MaxValue : long.Parse(s, CultureInfo.InvariantCulture);
        }

        private Node Atom(ref Flags flags)
        {
            var start = _position;
            var c = pattern[_position];
            switch (c)
            {
                case '(':
                    return Group(ref flags);
                case '[':
                    return Set(Class(flags));
                case '.':
                    _position++;
                    return Set((flags & Flags.DotAll) != 0 ? CodeSet.All : CodeSet.Of('\n').Complement());
                case '^':
                    _position++;
                    return Anchor((flags & Flags.Multiline) != 0 ? "(?m:^)" : @"\A");
                case '$':
                    _position++;
                    return Anchor((flags & Flags.Multiline) != 0 ? EndOrSentinel("(?m:$)") : EndOrSentinel(@"\z"));
                case '\\':
                    if (Peek(1) is 'A' or 'z' or 'b' or 'B')
                    {
                        _position += 2;
                        return Anchor(pattern[start + 1] == 'z' ? EndOrSentinel(@"\z") : "\\" + pattern[start + 1]);
                    }

                    if (Peek(1) is 'd' or 'D' or 'w' or 'W' or 's' or 'S' or 'p' or 'P')
                    {
                        // Fold before negating, as RE2 does: (?i)\W excludes the Kelvin sign because \w folds to it.
                        var positive = Fold(PerlOrUnicode(out var negated), flags);
                        return Set(negated ? positive.Complement() : positive);
                    }

                    return Set(Fold(Escape(inClass: false), flags));
                case '{':
                    throw Error("Escape '{' as \\{ when it isn't a repeat such as {2,5}.", start, 1);
                default:
                    return Set(Fold(CodeSet.Of(ReadRune()), flags));
            }
        }

        private static Node Anchor(string text) => new(text, 1, 1, Atomic: true, CannotRepeat: true);

        // The end of the value: the anchor itself, or the sentinel Matcher appends after a final \n (consumed, so a
        // following \z still holds).
        private static string EndOrSentinel(string anchor) => $"(?:\\u{(int)End:X4}|{anchor})";

        // (...), (?:...), (?flags), (?flags:...).
        private Node Group(ref Flags flags)
        {
            var start = _position++;
            if (++_depth > MaxDepth)
            {
                throw Error($"Groups are nested too deeply (over {MaxDepth} levels).", start, 1);
            }

            var inner = flags;
            if (Peek() == '?')
            {
                _position++;
                switch (Peek())
                {
                    case ':':
                        _position++;
                        break;
                    case '=' or '!':
                        throw Error("Lookahead isn't supported.", start, 3);
                    case '<' when Peek(1) is '=' or '!':
                        throw Error("Lookbehind isn't supported.", start, 4);
                    case 'P' or '<' or '\'':
                        throw Error("Named groups aren't supported; use (?:...).", start, 3);
                    case '>':
                        throw Error("Atomic groups aren't supported; use (?:...).", start, 3);
                    default:
                        if (ReadFlags(ref inner, start))
                        {
                            // (?flags): applies to the rest of the enclosing group; nothing to repeat.
                            flags = inner;
                            _depth--;
                            return new Node("", 0, 1, Atomic: false, CannotRepeat: true);
                        }

                        break;
                }
            }

            if (Peek() == ')')
            {
                // The embedded store's regex optimizer reads (?:)abc as a whole-value match.
                throw Error("Empty group; remove it.", start, _position + 1 - start);
            }

            var node = Alternation(inner, out _);
            if (Peek() != ')')
            {
                throw Error("Missing ')' to close this '('.", start, 1);
            }

            _position++;
            _depth--;
            return new Node($"(?:{node.Text})", node.Size + 1, node.Repeats, Atomic: true);
        }

        // After "(?": flags [imsU]* ['-' [imsU]+] then ')' (true) or ':' (false).
        private bool ReadFlags(ref Flags flags, int start)
        {
            var (negated, any, sawMinus) = (false, false, false);
            while (true)
            {
                var c = Peek();
                switch (c)
                {
                    case 'i' or 'm' or 's' or 'U':
                        var flag = c switch { 'i' => Flags.IgnoreCase, 'm' => Flags.Multiline, 's' => Flags.DotAll, _ => Flags.None };
                        flags = negated ? flags & ~flag : flags | flag;
                        any = true;
                        sawMinus = false;
                        _position++;
                        continue;
                    case '-' when !negated:
                        negated = sawMinus = true;
                        _position++;
                        continue;
                    case ')' or ':' when any && !sawMinus:
                        _position++;
                        return c == ')';
                }

                var end = _position < pattern.Length ? _position + 1 : _position;
                throw Error("Unsupported group; use (?:...) or flags such as (?i), (?s), (?m), (?i:...).", start, end - start);
            }
        }

        private static Node Set(CodeSet set) => set.ToNode();

        private static CodeSet Fold(CodeSet set, Flags flags) => (flags & Flags.IgnoreCase) != 0 ? set.Fold() : set;

        // [...]: RE2 syntax; ']' first is literal, '-' first or last is literal, [:alpha:] ASCII classes.
        private CodeSet Class(Flags flags)
        {
            var start = _position++;
            var negated = Peek() == '^';
            if (negated)
            {
                _position++;
            }

            var set = new CodeSet();
            var first = true;
            while (true)
            {
                if (_position >= pattern.Length)
                {
                    throw Error("Missing ']' to close this '['.", start, 1);
                }

                if (Peek() == ']' && !first)
                {
                    _position++;
                    break;
                }

                first = false;
                if (Peek() == '[' && Peek(1) == ':' && Posix() is { } posix)
                {
                    set.Add(Fold(posix.Set, flags), posix.Negated);
                    continue;
                }

                if (Peek() == '\\' && Peek(1) is 'd' or 'D' or 'w' or 'W' or 's' or 'S' or 'p' or 'P')
                {
                    set.Add(Fold(PerlOrUnicode(out var negatedItem), flags), negatedItem);
                    continue;
                }

                var loStart = _position;
                var lo = ClassChar();
                var hi = lo;
                if (Peek() == '-' && _position + 1 < pattern.Length && pattern[_position + 1] != ']')
                {
                    _position++;
                    if (Peek() == '\\' && Peek(1) is 'd' or 'D' or 'w' or 'W' or 's' or 'S' or 'p' or 'P')
                    {
                        throw Error("A range can't end in a class such as \\d; put '-' first or last to match it.", loStart, _position + 2 - loStart);
                    }

                    hi = ClassChar();
                    if (hi < lo)
                    {
                        throw Error("Bad range in [...]: the first character must not come after the second.", loStart, _position - loStart);
                    }
                }

                set.Add(Fold(CodeSet.Range(lo, hi), flags), negated: false);
            }

            return negated ? set.Complement() : set;
        }

        // [:name:] or [:^name:]; null when the text isn't one (the '[' is then a literal).
        private (CodeSet Set, bool Negated)? Posix()
        {
            var end = pattern.IndexOf(":]", _position + 2, StringComparison.Ordinal);
            if (end < 0)
            {
                return null;
            }

            var name = pattern[(_position + 2)..end];
            var negated = name.StartsWith('^');
            var set = (negated ? name[1..] : name) switch
            {
                "alnum" => CodeSet.Ascii("0-9A-Za-z"),
                "alpha" => CodeSet.Ascii("A-Za-z"),
                "ascii" => CodeSet.Range(0, 0x7F),
                "blank" => CodeSet.Ascii("\t "),
                "cntrl" => CodeSet.Range(0, 0x1F).Union(CodeSet.Of(0x7F)),
                "digit" => CodeSet.Ascii("0-9"),
                "graph" => CodeSet.Range('!', '~'),
                "lower" => CodeSet.Ascii("a-z"),
                "print" => CodeSet.Range(' ', '~'),
                "punct" => CodeSet.Ascii("!-/:-@[-`{-~"),
                "space" => CodeSet.Ascii("\t\n\v\f\r "),
                "upper" => CodeSet.Ascii("A-Z"),
                "word" => CodeSet.Ascii("0-9A-Za-z_"),
                "xdigit" => CodeSet.Ascii("0-9A-Fa-f"),
                _ => throw Error($"Unknown character class [:{name}:].", _position, end + 2 - _position),
            };
            _position = end + 2;
            return (set, negated);
        }

        // One character inside [...]: literal or a character escape.
        private int ClassChar()
        {
            if (Peek() != '\\')
            {
                return ReadRune();
            }

            var set = Escape(inClass: true);
            return set.Single;
        }

        // \d \D \w \W \s \S \pX \p{Name} \PX \P{Name}: the positive set and whether it is negated.
        private CodeSet PerlOrUnicode(out bool negated)
        {
            var start = _position;
            var c = pattern[_position + 1];
            _position += 2;
            negated = char.IsUpper(c);
            switch (char.ToLowerInvariant(c))
            {
                case 'd':
                    return CodeSet.Ascii("0-9");
                case 'w':
                    return CodeSet.Ascii("0-9A-Za-z_");
                case 's':
                    return CodeSet.Ascii("\t\n\f\r ");
            }

            string name;
            if (Peek() == '{')
            {
                var close = pattern.IndexOf('}', _position);
                if (close < 0)
                {
                    throw Error("Missing '}' after \\p{.", start, _position - start + 1);
                }

                name = pattern[(_position + 1)..close];
                _position = close + 1;
            }
            else if (_position < pattern.Length)
            {
                name = pattern[_position++].ToString();
            }
            else
            {
                throw Error("Expected a Unicode category after \\p, such as \\p{L}.", start, 2);
            }

            if (name.StartsWith('^'))
            {
                (name, negated) = (name[1..], !negated);
            }

            return CodeSet.Category(name)
                ?? throw Error($"Unknown or unsupported Unicode category '{name}'; use a general category such as L, Lu, N, Nd, P or Zs.", start, _position - start);
        }

        // A character escape: \t, \x41, \. and the like.
        private CodeSet Escape(bool inClass)
        {
            var start = _position;
            if (_position + 1 >= pattern.Length)
            {
                throw Error("Trailing backslash; write \\\\ to match a backslash.", start, 1);
            }

            var c = pattern[_position + 1];
            _position += 2;
            switch (c)
            {
                case 'a': return CodeSet.Of(7);
                case 'f': return CodeSet.Of('\f');
                case 't': return CodeSet.Of('\t');
                case 'n': return CodeSet.Of('\n');
                case 'r': return CodeSet.Of('\r');
                case 'v': return CodeSet.Of('\v');
                case 'x':
                    return CodeSet.Of(HexEscape(start));
                case >= '0' and <= '9':
                    throw Error("Backreferences and octal escapes aren't supported; write a character code as \\x41 or \\x{1F600}.", start, 2);
                case < (char)0x80 when !char.IsAsciiLetterOrDigit(c):
                    return CodeSet.Of(c);
                default:
                    throw Error(
                        inClass && c is 'b' or 'B' or 'A' or 'z'
                            ? $"\\{c} can't be used inside [...]."
                            : $"Unsupported escape \\{c}; escape only punctuation, or use \\d \\w \\s \\b \\p{{L}} \\t \\n \\x41.",
                        start, char.IsHighSurrogate(c) && char.IsLowSurrogate(Peek()) ? 3 : 2);
            }
        }

        // After "\x": two hex digits or {hex digits}.
        private int HexEscape(int start)
        {
            string digits;
            if (Peek() == '{')
            {
                var close = pattern.IndexOf('}', _position);
                digits = close < 0 ? "" : pattern[(_position + 1)..close];
                _position = close < 0 ? pattern.Length : close + 1;
            }
            else
            {
                digits = _position + 2 <= pattern.Length ? pattern.Substring(_position, 2) : "";
                _position = Math.Min(_position + 2, pattern.Length);
            }

            if (digits.Length is 0 or > 6 || !int.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)
                || code > 0x10FFFF || code is >= 0xD800 and <= 0xDFFF)
            {
                throw Error("Bad \\x escape; write two hex digits (\\x41) or a code point in braces (\\x{1F600}).", start, _position - start);
            }

            return code;
        }

        private int ReadRune()
        {
            if (Rune.DecodeFromUtf16(pattern.AsSpan(_position), out var rune, out var consumed) != System.Buffers.OperationStatus.Done)
            {
                throw Error("Invalid character (an unpaired surrogate).", _position, 1);
            }

            _position += consumed;
            return rune.Value;
        }

        private char Peek(int offset = 0) => _position + offset < pattern.Length ? pattern[_position + offset] : '\0';

        private static TqlException Error(string message, int start, int length) => new(message, new TextSpan(start, Math.Max(length, 1)));
    }

    /// <summary>A set of Unicode scalar values (surrogate code points excluded) as sorted, disjoint, non-adjacent ranges.</summary>
    private sealed class CodeSet
    {
        private const int MaxCode = 0x10FFFF;

        private static readonly ConcurrentDictionary<string, CodeSet> Categories = new();

        private static readonly Lazy<(int[] Codes, int[][] Orbits)> FoldOrbits = new(BuildOrbits);

        private List<(int Lo, int Hi)> _ranges = [];

        private bool _sorted = true;

        // Sorted, disjoint, non-adjacent.
        private List<(int Lo, int Hi)> Ranges
        {
            get
            {
                if (!_sorted)
                {
                    _ranges.Sort();
                    var merged = new List<(int Lo, int Hi)>(_ranges.Count);
                    foreach (var (lo, hi) in _ranges)
                    {
                        if (merged.Count > 0 && lo <= merged[^1].Hi + 1)
                        {
                            merged[^1] = (merged[^1].Lo, Math.Max(merged[^1].Hi, hi));
                        }
                        else
                        {
                            merged.Add((lo, hi));
                        }
                    }

                    (_ranges, _sorted) = (merged, true);
                }

                return _ranges;
            }
        }

        public static CodeSet All => Range(0, MaxCode);

        public int Single => Ranges is [var (lo, hi)] && lo == hi ? lo : throw new InvalidOperationException("Not a single character.");

        public static CodeSet Of(int code) => Range(code, code);

        public static CodeSet Range(int lo, int hi)
        {
            var set = new CodeSet();
            set.AddRange(lo, hi);
            return set;
        }

        // "a-z0-9_": ASCII ranges and single characters.
        public static CodeSet Ascii(string spec)
        {
            var set = new CodeSet();
            for (var i = 0; i < spec.Length; i++)
            {
                if (i + 2 < spec.Length && spec[i + 1] == '-')
                {
                    set.AddRange(spec[i], spec[i + 2]);
                    i += 2;
                }
                else
                {
                    set.AddRange(spec[i], spec[i]);
                }
            }

            return set;
        }

        /// <summary>A general category (<c>L</c>, <c>Lu</c>, ...) or <c>Any</c>; null for anything else (scripts included).</summary>
        public static CodeSet? Category(string name) => name == "Any" ? All
            : CategoryNames.Contains(name) ? Categories.GetOrAdd(name, Scan)
            : null;

        // RE2 has no Cn (unassigned) and no Cs (surrogates aren't characters in UTF-8), so neither C nor those.
        private static readonly HashSet<string> CategoryNames =
        [
            .. Enum.GetValues<UnicodeCategory>().Select(Abbreviation).OfType<string>().Where(a => a is not ("Cn" or "Cs")),
            "L", "M", "N", "P", "S", "Z",
        ];

        private static CodeSet Scan(string name)
        {
            var categories = Enum.GetValues<UnicodeCategory>()
                .Where(c => Abbreviation(c) is { } a && a is not ("Cn" or "Cs") && (a == name || (name.Length == 1 && a[0] == name[0])))
                .ToHashSet();

            // Codes ascend, so extend the last range or start one; already sorted, so safe to share across threads.
            var ranges = new List<(int Lo, int Hi)>();
            for (var code = 0; code <= MaxCode; code++)
            {
                if (code is >= 0xD800 and <= 0xDFFF)
                {
                    code = 0xDFFF;
                    continue;
                }

                if (categories.Contains(CharUnicodeInfo.GetUnicodeCategory(code)))
                {
                    if (ranges.Count > 0 && ranges[^1].Hi == code - 1)
                    {
                        ranges[^1] = (ranges[^1].Lo, code);
                    }
                    else
                    {
                        ranges.Add((code, code));
                    }
                }
            }

            return new CodeSet { _ranges = ranges };
        }

        public CodeSet Union(CodeSet other)
        {
            var set = Copy();
            set.Add(other, negated: false);
            return set;
        }

        public void Add(CodeSet other, bool negated)
        {
            foreach (var (lo, hi) in negated ? other.Complement().Ranges : other.Ranges)
            {
                AddRange(lo, hi);
            }
        }

        public CodeSet Complement()
        {
            var set = new CodeSet();
            var next = 0;
            foreach (var (lo, hi) in Ranges)
            {
                if (lo > next)
                {
                    set.AddRange(next, lo - 1);
                }

                next = hi + 1;
            }

            if (next <= MaxCode)
            {
                set.AddRange(next, MaxCode);
            }

            return set;
        }

        /// <summary>Adds every character's simple case folding orbit (RE2's <c>(?i)</c>).</summary>
        public CodeSet Fold()
        {
            var (codes, orbits) = FoldOrbits.Value;
            var set = Copy();
            foreach (var (lo, hi) in Ranges)
            {
                var i = Array.BinarySearch(codes, lo);
                for (i = i < 0 ? ~i : i; i < codes.Length && codes[i] <= hi; i++)
                {
                    foreach (var code in orbits[i])
                    {
                        set.AddRange(code, code);
                    }
                }
            }

            return set;
        }

        /// <summary>As one .NET atom over UTF-16: a BMP class plus surrogate pairs for the rest.</summary>
        public Node ToNode()
        {
            var bmp = new StringBuilder();
            var segments = new List<(int HighLo, int HighHi, int LowLo, int LowHi)>();
            foreach (var (lo, hi) in Ranges)
            {
                if (lo <= 0xFFFF)
                {
                    var top = Math.Min(hi, 0xFFFF);
                    bmp.Append(Escape(lo));
                    if (top > lo)
                    {
                        bmp.Append(top > lo + 1 ? "-" : "").Append(Escape(top));
                    }
                }

                if (hi > 0xFFFF)
                {
                    Pairs(Math.Max(lo, 0x10000), hi, segments);
                }
            }

            // One alternative per high surrogate (its low ranges in one class), plus one per run of whole ones.
            var pairs = new List<string>();
            foreach (var group in segments.GroupBy(s => (s.HighLo, s.HighHi)))
            {
                var lows = group.Select(s => s.LowLo == s.LowHi ? Escape(s.LowLo) : $"{Escape(s.LowLo)}-{Escape(s.LowHi)}").ToList();
                var high = group.Key.HighLo == group.Key.HighHi ? Escape(group.Key.HighLo) : $"[{Escape(group.Key.HighLo)}-{Escape(group.Key.HighHi)}]";
                pairs.Add(high + (lows is [var one] && !one.Contains('-', StringComparison.Ordinal) ? one : $"[{string.Concat(lows)}]"));
            }

            var parts = new List<string>();
            if (bmp.Length > 0)
            {
                parts.Add(Ranges is [var (l, h)] && l == h && l <= 0xFFFF ? Escape(l) : $"[{bmp}]");
            }

            parts.AddRange(pairs);
            var text = parts.Count switch
            {
                0 => "[^\\u0000-\\uFFFF]",
                1 when bmp.Length > 0 => parts[0],
                _ => $"(?:{string.Join('|', parts)})",
            };
            return new Node(text, Ranges.Count + 1, 1, Atomic: true);
        }

        private CodeSet Copy() => new() { _ranges = [.. Ranges] };

        private void AddRange(int lo, int hi)
        {
            // Surrogate code points aren't characters.
            if (lo <= 0xDFFF && hi >= 0xD800)
            {
                if (lo < 0xD800)
                {
                    AddRange(lo, 0xD7FF);
                }

                if (hi > 0xDFFF)
                {
                    AddRange(0xE000, hi);
                }

                return;
            }

            // Appended unsorted; Ranges sorts and merges once, so building a set is O(n log n).
            _ranges.Add((lo, hi));
            _sorted = false;
        }

        // Code points lo..hi (all ≥ U+10000) as UTF-16 surrogate pairs: (high range, low range) segments.
        private static void Pairs(int lo, int hi, List<(int HighLo, int HighHi, int LowLo, int LowHi)> segments)
        {
            var (loHigh, loLow) = Split(lo);
            var (hiHigh, hiLow) = Split(hi);
            if (loHigh == hiHigh)
            {
                segments.Add((loHigh, loHigh, loLow, hiLow));
                return;
            }

            // A partial first and last high surrogate, and one segment for every whole one between.
            var (first, last) = (loLow == 0xDC00 ? loHigh : loHigh + 1, hiLow == 0xDFFF ? hiHigh : hiHigh - 1);
            if (loLow != 0xDC00)
            {
                segments.Add((loHigh, loHigh, loLow, 0xDFFF));
            }

            if (first <= last)
            {
                segments.Add((first, last, 0xDC00, 0xDFFF));
            }

            if (hiLow != 0xDFFF)
            {
                segments.Add((hiHigh, hiHigh, 0xDC00, hiLow));
            }

            static (int High, int Low) Split(int code) => (0xD800 + ((code - 0x10000) >> 10), 0xDC00 + ((code - 0x10000) & 0x3FF));
        }

        private static string Escape(int code) => code < 0x80 && char.IsAsciiLetterOrDigit((char)code) ? ((char)code).ToString() : $"\\u{code:X4}";

        private static string? Abbreviation(UnicodeCategory category) => category switch
        {
            UnicodeCategory.UppercaseLetter => "Lu",
            UnicodeCategory.LowercaseLetter => "Ll",
            UnicodeCategory.TitlecaseLetter => "Lt",
            UnicodeCategory.ModifierLetter => "Lm",
            UnicodeCategory.OtherLetter => "Lo",
            UnicodeCategory.NonSpacingMark => "Mn",
            UnicodeCategory.SpacingCombiningMark => "Mc",
            UnicodeCategory.EnclosingMark => "Me",
            UnicodeCategory.DecimalDigitNumber => "Nd",
            UnicodeCategory.LetterNumber => "Nl",
            UnicodeCategory.OtherNumber => "No",
            UnicodeCategory.SpaceSeparator => "Zs",
            UnicodeCategory.LineSeparator => "Zl",
            UnicodeCategory.ParagraphSeparator => "Zp",
            UnicodeCategory.Control => "Cc",
            UnicodeCategory.Format => "Cf",
            UnicodeCategory.Surrogate => "Cs",
            UnicodeCategory.PrivateUse => "Co",
            UnicodeCategory.ConnectorPunctuation => "Pc",
            UnicodeCategory.DashPunctuation => "Pd",
            UnicodeCategory.OpenPunctuation => "Ps",
            UnicodeCategory.ClosePunctuation => "Pe",
            UnicodeCategory.InitialQuotePunctuation => "Pi",
            UnicodeCategory.FinalQuotePunctuation => "Pf",
            UnicodeCategory.OtherPunctuation => "Po",
            UnicodeCategory.MathSymbol => "Sm",
            UnicodeCategory.CurrencySymbol => "Sc",
            UnicodeCategory.ModifierSymbol => "Sk",
            UnicodeCategory.OtherSymbol => "So",
            UnicodeCategory.OtherNotAssigned => "Cn",
            _ => null,
        };

        // Orbits of the simple upper/lower case mappings, closed transitively: what RE2 folds together (its
        // CaseFolding C+S orbits). U+0130 and U+0131 only fold under Turkic rules, which RE2 doesn't use.
        private static (int[] Codes, int[][] Orbits) BuildOrbits()
        {
            var parent = new Dictionary<int, int>();
            for (var code = 0; code <= MaxCode; code++)
            {
                if (code is >= 0xD800 and <= 0xDFFF || code is 0x130 or 0x131)
                {
                    continue;
                }

                var rune = new Rune(code);
                foreach (var other in new[] { Rune.ToLowerInvariant(rune).Value, Rune.ToUpperInvariant(rune).Value })
                {
                    if (other != code && other is not (0x130 or 0x131))
                    {
                        Union(code, other);
                    }
                }
            }

            var orbits = parent.Keys.GroupBy(Find).Select(g => g.Order().ToArray()).ToList();
            var byCode = orbits.SelectMany(o => o.Select(code => (code, orbit: o))).OrderBy(x => x.code).ToArray();
            return (byCode.Select(x => x.code).ToArray(), byCode.Select(x => x.orbit).ToArray());

            int Find(int x)
            {
                while (parent.TryGetValue(x, out var p) && p != x)
                {
                    x = p;
                }

                return x;
            }

            void Union(int a, int b)
            {
                parent.TryAdd(a, a);
                parent.TryAdd(b, b);
                var (ra, rb) = (Find(a), Find(b));
                if (ra != rb)
                {
                    parent[Math.Max(ra, rb)] = Math.Min(ra, rb);
                }
            }
        }
    }
}
