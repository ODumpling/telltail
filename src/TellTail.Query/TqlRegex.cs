using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TellTail.Query;

/// <summary>
/// Regular expressions for <c>p matches 'regex'</c> and <c>extract(text, 'regex')</c>: a subset of RE2 syntax. The
/// stores run the pattern as is (both use RE2); <see cref="Compile"/> translates it to a .NET regex that matches the same
/// strings (and extracts the same text), for live tail.
/// </summary>
/// <remarks>
/// <para>
/// Semantics: an unanchored search over code points. Without flags <c>.</c> matches any character but <c>\n</c>,
/// <c>^</c>/<c>$</c> match only at the start/end of the value, <c>\d</c>, <c>\w</c>, <c>\s</c> and <c>\b</c> are ASCII,
/// and <c>[^a]</c>, <c>\D</c>, <c>\W</c>, <c>\S</c> match <c>\n</c>. Flags <c>(?i)</c> (case-insensitive: simple Unicode
/// case folding, as RE2), <c>(?s)</c> (<c>.</c> matches <c>\n</c>), <c>(?m)</c> (<c>^</c>/<c>$</c> at line breaks),
/// <c>(?U)</c> (ungreedy; no effect on whether a value matches, only on what is extracted), also as <c>(?i:...)</c> and
/// <c>(?-i)</c>.
/// </para>
/// <para>
/// Extraction (<see cref="Matcher.Extract"/>): the first (leftmost) match, as RE2 and .NET's backtracking engine both
/// choose it (alternatives in order, greedy repeats as long as they can be, lazy ones such as <c>*?</c>, or every repeat
/// under <c>(?U)</c>, as short); of that match its first capturing group <c>(...)</c>, or the whole match when the pattern
/// has none. A group that didn't take part in the match gives empty text. Groups are numbered by where they open.
/// <see cref="CompileExtract"/> refuses a capturing group that can match empty text inside a repeat that can run more
/// than once over empty text (<c>([a-z]*)+</c>): RE2 keeps the group's last non-empty text, .NET its last (empty) one.
/// </para>
/// <para>
/// Rejected, because RE2 lacks them or the two engines would disagree: backreferences, lookaround, atomic and named
/// groups, <c>\Q...\E</c>, octal escapes, Unicode scripts (<c>\p{Greek}</c>; general categories such as
/// <c>\p{Lu}</c> work), a quantifier with nothing to repeat or on another quantifier, repeat counts over
/// <see cref="MaxRepeat"/> (also multiplied through nesting, as RE2 counts them), and patterns too large for RE2
/// (over <see cref="MaxSize"/>, an estimate kept under its program size limit; a Unicode category such as
/// <c>\p{L}</c> reaches it at about 100 repeats).
/// </para>
/// <para>
/// Live tail runs .NET's backtracking engine for <see cref="BacktrackingTimeout"/>, then finishes the value with the
/// linear-time NonBacktracking engine (so a pattern like <c>(a+)+$</c> can't hang it); past <see cref="MatchTimeout"/>
/// there, or when the pattern is too large for that engine, the value doesn't match (and nothing is extracted). After one
/// such timeout the pattern goes straight to the linear-time engine, so a pattern that backtracks badly costs one
/// timeout, not one per value.
/// </para>
/// <para>
/// Known differences: once a pattern has timed out, the linear-time engine's <c>\b</c>/<c>\B</c> also count non-ASCII
/// letters and digits as word characters, and it can extract another iteration of a group inside a repeat
/// (<see cref="Matcher.Decide"/> and <see cref="Matcher.TryExtract"/> ask the backtracking engine there again, and say that
/// can't be told when it times out on the value); and case folding
/// and <c>\p{...}</c> follow each engine's Unicode tables (.NET's, and the RE2 builds of DuckDB and ClickHouse, differ in
/// version), so newer or unusual characters can fold or classify differently
/// (<see cref="Matcher.DependsOnUnicodeTables"/>).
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

    /// <summary>How long the backtracking engine gets on one value before the linear-time engine takes over.</summary>
    public static readonly TimeSpan BacktrackingTimeout = TimeSpan.FromMilliseconds(20);

    /// <summary>How long the linear-time engine gets on one value before it counts as not matching (only huge values get near it).</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private const string TooLarge = "Regular expression is too large; use fewer or smaller repeats, or smaller classes.";

    /// <summary>Checks <paramref name="pattern"/> and builds the equivalent .NET matcher.</summary>
    /// <exception cref="TqlException">The pattern is invalid or unsupported; the span is an offset range in <paramref name="pattern"/>.</exception>
    /// <remarks>
    /// Recent patterns are cached, so the parser's check and live tail's compile of the same filter share one matcher
    /// (safe to use from several threads) and its lazily built linear-time and capturing regexes.
    /// </remarks>
    public static Matcher Compile(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (Cache.TryGetValue(pattern, out var cached))
        {
            return cached;
        }

        var parser = new Parser(pattern);
        var matcher = new Matcher(pattern, parser.Run(), parser);
        if (Cache.Count >= CacheSize)
        {
            Cache.Clear();
        }

        return Cache.GetOrAdd(pattern, matcher);
    }

    /// <summary>
    /// Checks <paramref name="pattern"/> as <c>extract()</c>'s pattern (see <see cref="Matcher.ForExtract"/>) and builds
    /// the equivalent .NET matcher.
    /// </summary>
    /// <exception cref="TqlException">The pattern is invalid, unsupported, or unsupported for extraction.</exception>
    public static Matcher CompileExtract(string pattern) => Compile(pattern).ForExtract();

    private const int CacheSize = 256;

    private static readonly ConcurrentDictionary<string, Matcher> Cache = new(StringComparer.Ordinal);

    /// <summary>A compiled TQL regular expression.</summary>
    public sealed class Matcher
    {
        private readonly Regex _backtracking;

        private readonly Lazy<Regex?> _linear;

        // The capturing translation (for Extract), built on first use: both engines.
        private readonly Lazy<(Regex Backtracking, Lazy<Regex?> Linear)> _capturing;

        // Set once the backtracking engine times out: later values (for every subscriber sharing this matcher) skip it.
        private volatile bool _linearFirst;

        // The same for Extract.
        private volatile bool _linearFirstExtract;

        // A capturing group that can match empty text, repeated where the engines extract different text (see Parser).
        private readonly TextSpan? _emptyGroupInRepeat;

        // Whether the pattern has a \b or \B, which the linear-time engine reads otherwise around non-ASCII letters.
        private readonly bool _boundaries;

        // translated: the pattern for the backtracking engine, as parser (done) ran it.
        internal Matcher(string pattern, string translated, Parser parser)
        {
            Groups = parser.Groups;
            DependsOnUnicodeTables = parser.DependsOnUnicodeTables;
            _emptyGroupInRepeat = parser.EmptyGroupInRepeat;
            _boundaries = parser.Boundaries;
            _backtracking = new Regex(translated, RegexOptions.CultureInvariant, BacktrackingTimeout);
            _linear = new(() => LinearOf(_boundaries ? new Parser(pattern, linear: true).Run() : translated));
            _capturing = new(() =>
            {
                var capturing = new Parser(pattern, capture: true).Run();
                return (
                    new Regex(capturing, RegexOptions.CultureInvariant, BacktrackingTimeout),
                    new Lazy<Regex?>(() => LinearOf(_boundaries ? new Parser(pattern, capture: true, linear: true).Run() : capturing)));
            });
        }

        /// <summary>
        /// Whether what the pattern matches follows an engine's Unicode tables, whose versions differ: it has a
        /// <c>\p{...}</c>, or a character other than ASCII under <c>(?i)</c>.
        /// </summary>
        public bool DependsOnUnicodeTables { get; }

        /// <summary>The number of capturing groups <c>(...)</c> in the pattern; <see cref="Extract"/> takes the first, if any.</summary>
        public int Groups { get; }

        // The never-matching \Z[a] branch steers NonBacktracking around a bug that misses matches ending at a final \n
        // when the pattern has many classes (\p{L}\n on "done\n"), but it raises the engine's size estimate about
        // fivefold: large patterns go without it. Null when even that is past the engine's limit. The wrapper doesn't
        // capture, so group numbers stay the pattern's.
        private static Regex? LinearOf(string translated) => Linear($"(?:{translated})|\\Z[a]") ?? Linear(translated);

        private static Regex? Linear(string pattern)
        {
            try
            {
                return new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, MatchTimeout);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        /// <summary>
        /// This matcher, checked for <see cref="Extract"/>: it may not repeat (with <c>*</c>, <c>+</c>, <c>{n,}</c> or
        /// <c>{n,m}</c>, m &gt; 1) something that can match empty text around a capturing group that can too, such as
        /// <c>([a-z]*)+</c> or <c>(x?)*</c>, where RE2 and .NET extract different text.
        /// </summary>
        /// <exception cref="TqlException">It does; the span is the group's, in the pattern.</exception>
        public Matcher ForExtract() => _emptyGroupInRepeat is { } group
            ? throw new TqlException(
                "A capturing group that can match empty text can't be repeated with *, + or {n,m} in extract(), as the stores and "
                    + "live tail would extract different text; make the group match at least one character (([a-z]+)* rather than "
                    + "([a-z]*)*), move the repeat inside the group, or use (?:...) if it needn't capture.",
                group)
            : this;

        /// <summary>Whether the pattern matches somewhere in <paramref name="value"/>; false when that can't be told in time.</summary>
        public bool IsMatch(string value) => Decide(value, strict: false) ?? false;

        /// <summary>
        /// Whether the pattern matches somewhere in <paramref name="value"/>; null when that can't be told (the linear-time
        /// engine ran past <see cref="MatchTimeout"/>, the pattern is too large for it, or it would read a <c>\b</c> or
        /// <c>\B</c> of it otherwise than the stores on this value; and the backtracking one ran out of time), for a test that must not let through a value it
        /// couldn't judge (an access policy's).
        /// </summary>
        public bool? Decide(string value) => Decide(value, strict: true);

        private bool? Decide(string value, bool strict)
        {
            ArgumentNullException.ThrowIfNull(value);
            // What the linear-time engine may misread, the other still reads as the stores do, when it is done in time.
            if (_linearFirst && !(strict && MisreadsBoundaries(value)))
            {
                return LinearDecide(value, strict);
            }

            try
            {
                return _backtracking.IsMatch(value);
            }
            catch (RegexMatchTimeoutException)
            {
                _linearFirst = _linear.Value is not null;
                return LinearDecide(value, strict);
            }
        }

        // The linear-time engine alone (what IsMatch falls back to), for tests.
        internal bool LinearIsMatch(string value) => LinearDecide(value, strict: false) ?? false;

        // Whether the linear-time engine may read a \b or \B of the pattern otherwise than the stores on value.
        private bool MisreadsBoundaries(string value) => _boundaries && !Ascii.IsValid(value);

        private bool? LinearDecide(string value, bool strict)
        {
            if ((strict && MisreadsBoundaries(value)) || _linear.Value is not { } linear)
            {
                return null;
            }

            // The engine builds its automaton as it goes, so a first run can time out where a second (warm) one doesn't.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return linear.IsMatch(value);
                }
                catch (RegexMatchTimeoutException) when (attempt == 0)
                {
                }
                catch (RegexMatchTimeoutException)
                {
                    return null;
                }
            }
        }

        /// <summary>
        /// What the pattern extracts from <paramref name="value"/> (see <see cref="TqlRegex"/>): of its first match, the
        /// capturing group <paramref name="group"/> (1 for the first; empty when that group didn't take part), or the whole
        /// match when the pattern has no group; null when it doesn't match, or that can't be told (<see cref="TryExtract"/>).
        /// </summary>
        public string? Extract(string value, int group = 1) => TryExtract(value, group, strict: false, out var extracted) ? extracted : null;

        /// <summary>
        /// <see cref="Extract"/>, false when whether the pattern matches, or what a group of it holds, can't be told (as for
        /// <see cref="Decide"/>; the linear-time engine may pick another iteration of a group than the stores); true with
        /// <paramref name="extracted"/> null when it doesn't match.
        /// </summary>
        public bool TryExtract(string value, int group, out string? extracted) => TryExtract(value, group, strict: true, out extracted);

        private bool TryExtract(string value, int group, bool strict, out string? extracted)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (_linearFirstExtract)
            {
                // What the linear-time engine may read otherwise, the other still reads as the stores do, when it is done in time.
                return LinearTryExtract(value, group, strict, out extracted) || (strict && BacktrackingTryExtract(value, group, out extracted));
            }

            if (BacktrackingTryExtract(value, group, out extracted))
            {
                return true;
            }

            _linearFirstExtract = _capturing.Value.Linear.Value is not null;
            return LinearTryExtract(value, group, strict, out extracted);
        }

        // The backtracking engine alone; false when it runs out of time.
        private bool BacktrackingTryExtract(string value, int group, out string? extracted)
        {
            try
            {
                extracted = Extracted(_capturing.Value.Backtracking.Match(value), group);
                return true;
            }
            catch (RegexMatchTimeoutException)
            {
                extracted = null;
                return false;
            }
        }

        // The linear-time engine alone (what Extract falls back to), for tests.
        internal string? LinearExtract(string value, int group = 1) => LinearTryExtract(value, group, strict: false, out var extracted) ? extracted : null;

        private bool LinearTryExtract(string value, int group, bool strict, out string? extracted)
        {
            extracted = null;
            if (strict && MisreadsBoundaries(value))
            {
                return false;
            }

            if (_capturing.Value.Linear.Value is not { } linear)
            {
                return false;
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var match = linear.Match(value);
                    if (strict && match.Success && Groups > 0)
                    {
                        return false;
                    }

                    extracted = Extracted(match, group);
                    return true;
                }
                catch (RegexMatchTimeoutException) when (attempt == 0)
                {
                }
                catch (RegexMatchTimeoutException)
                {
                    return false;
                }
            }
        }

        private string? Extracted(Match match, int group) =>
            !match.Success ? null : Groups > 0 ? match.Groups[Math.Clamp(group, 1, Groups)].Value : match.Value;
    }

    /// <summary>
    /// The .NET pattern <see cref="Compile"/> uses (for tests and diagnostics); <paramref name="capture"/>: the one
    /// <see cref="Matcher.Extract"/> uses, which keeps capturing groups and lazy repeats.
    /// </summary>
    /// <exception cref="TqlException">The pattern is invalid or unsupported.</exception>
    public static string Translate(string pattern, bool capture = false)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        return new Parser(pattern, capture).Run();
    }

    [Flags]
    private enum Flags
    {
        None = 0,
        IgnoreCase = 1,
        DotAll = 2,
        Multiline = 4,

        // (?U): repeats are lazy, and a ? after one makes it greedy. Only extraction can tell.
        Ungreedy = 8,
    }

    // A translated piece: .NET text that is one atom when Atomic, its estimated size, and the product of the repeat
    // counts nested in it. Empty: it can match empty text; EmptyGroup: the first capturing group in it that can.
    private readonly record struct Node(string Text, long Size, long Repeats, bool Atomic, bool CannotRepeat = false, bool Empty = false, TextSpan? EmptyGroup = null);

    // capture: keeps capturing groups and lazy repeats (for extraction); else every group is non-capturing and every
    // repeat greedy, which matches the same values. linear: for the linear-time engine, which has no lookaround, so \b
    // and \B stay .NET's (see Boundary).
    internal sealed class Parser(string pattern, bool capture = false, bool linear = false)
    {
        private int _position;

        private int _depth;

        /// <summary>The capturing groups read (all of them, after <see cref="Run"/>).</summary>
        public int Groups { get; private set; }

        /// <summary>The first capturing group that makes the pattern unfit for extraction (see <see cref="Matcher.ForExtract"/>).</summary>
        public TextSpan? EmptyGroupInRepeat { get; private set; }

        /// <summary>Whether the pattern has a <c>\b</c> or <c>\B</c>.</summary>
        public bool Boundaries { get; private set; }

        /// <summary>See <see cref="Matcher.DependsOnUnicodeTables"/>.</summary>
        public bool DependsOnUnicodeTables { get; private set; }

        public string Run()
        {
            if (pattern.IndexOf('\0', StringComparison.Ordinal) is var nul and >= 0)
            {
                // The embedded store's driver cuts a bound string at NUL.
                throw Error("Write a NUL character as \\x00.", nul, 1);
            }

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
                : new Node(
                    string.Join('|', branches.Select(b => b.Text)), branches.Sum(b => b.Size) + branches.Count, branches.Max(b => b.Repeats), Atomic: false,
                    Empty: branches.Any(b => b.Empty), EmptyGroup: branches.Select(b => b.EmptyGroup).FirstOrDefault(g => g is not null));
        }

        private Node Concatenation(ref Flags flags)
        {
            var text = new StringBuilder();
            long size = 0, repeats = 1;
            var count = 0;
            Node? last = null;

            // Whether every piece before the last can match empty text, whether the last can (as repeated, once it is),
            // and the first capturing group in them that can.
            var emptyBefore = true;
            var lastEmpty = true;
            TextSpan? emptyGroup = null;

            while (_position < pattern.Length && Peek() is not ('|' or ')'))
            {
                if (TryQuantifier(out var quantifier, out var count1, out var length, out var min, out var many))
                {
                    var start = _position;
                    _position += length;
                    if (last is not { CannotRepeat: false } target)
                    {
                        throw Error($"Nothing to repeat before '{pattern.Substring(start, length)}'; escape it to match it literally.", start, length);
                    }

                    var lazy = (flags & Flags.Ungreedy) != 0;
                    if (Peek() == '?')
                    {
                        _position++;
                        lazy = !lazy;
                    }

                    if (capture && lazy)
                    {
                        quantifier += "?";
                    }

                    if (TryQuantifier(out _, out _, out var again, out _, out _))
                    {
                        throw Error("A repeat can't follow another repeat; wrap the first in (?:...).", _position, again);
                    }

                    var nested = target.Repeats * Math.Max(count1, 1);
                    if (nested > MaxRepeat)
                    {
                        throw Error($"Nested repeats exceed {MaxRepeat} in total.", start, length);
                    }

                    // A repeat that can run more than once over something that can match empty text, holding a group
                    // that can too: .NET's engine keeps the group's text from a last, empty run and RE2 from the last
                    // non-empty one (([a-z]*)+= on "key=v": '' against "key"). Only extraction can tell.
                    if (many && target.Empty && target.EmptyGroup is { } group)
                    {
                        EmptyGroupInRepeat ??= group;
                    }

                    lastEmpty = min == 0 || target.Empty;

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

                var node = Atom(ref flags);
                text.Append(node.Text);
                size += node.Size;
                repeats = Math.Max(repeats, node.Repeats);
                last = node;
                count++;
                (emptyBefore, lastEmpty) = (emptyBefore && lastEmpty, node.Empty);
                emptyGroup ??= node.EmptyGroup;
                if (size > MaxSize)
                {
                    throw Error(TooLarge, 0, pattern.Length);
                }
            }

            return new Node(text.ToString(), size, repeats, Atomic: count == 1 && last is { Atomic: true }, Empty: emptyBefore && lastEmpty, EmptyGroup: emptyGroup);
        }

        // * + ? {n} {n,} {n,m}; count is the most repetitions (or the least when unbounded), as RE2 counts nesting; min
        // the least; many whether it can repeat more than once.
        private bool TryQuantifier(out string quantifier, out long count, out int length, out long min, out bool many)
        {
            (quantifier, count, length, min, many) = ("", 1, 0, 0, false);
            switch (Peek())
            {
                case '*' or '+' or '?':
                    (quantifier, length) = (pattern[_position].ToString(), 1);
                    (min, many) = (pattern[_position] == '+' ? 1 : 0, pattern[_position] != '?');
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
                    min = ParseCount(minText);
                    var max = maxText.Length == 0 ? -1 : ParseCount(maxText);
                    if (min > MaxRepeat || max > MaxRepeat || (max >= 0 && max < min))
                    {
                        throw Error($"Bad repeat count; use {{n}}, {{n,}} or {{n,m}} with n ≤ m ≤ {MaxRepeat}.", _position, length);
                    }

                    quantifier = max < 0 ? $"{{{min},}}" : min == max ? $"{{{min}}}" : $"{{{min},{max}}}";
                    (count, many) = (max < 0 ? min : max, max is < 0 or > 1);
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
                    return Anchor((flags & Flags.Multiline) != 0 ? "(?m:$)" : @"\z");
                case '\\':
                    if (Peek(1) is 'A' or 'z')
                    {
                        _position += 2;
                        return Anchor("\\" + pattern[start + 1]);
                    }

                    if (Peek(1) is 'b' or 'B')
                    {
                        _position += 2;
                        Boundaries = true;
                        return Anchor(linear ? "\\" + pattern[start + 1] : Boundary(pattern[start + 1] == 'b'));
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

        // RE2's \b (word) or \B: between an ASCII word character and anything else. .NET's also counts other letters,
        // marks and digits as word characters.
        private static string Boundary(bool word)
        {
            const string Word = "[0-9A-Za-z_]";
            return word
                ? $"(?:(?<={Word})(?!{Word})|(?<!{Word})(?={Word}))"
                : $"(?:(?<={Word})(?={Word})|(?<!{Word})(?!{Word}))";
        }

        private static Node Anchor(string text) => new(text, 1, 1, Atomic: true, CannotRepeat: true, Empty: true);

        // (...), (?:...), (?flags), (?flags:...).
        private Node Group(ref Flags flags)
        {
            var start = _position++;
            if (++_depth > MaxDepth)
            {
                throw Error($"Groups are nested too deeply (over {MaxDepth} levels).", start, 1);
            }

            var inner = flags;
            var capturing = Peek() != '?';
            if (!capturing)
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
                            return new Node("", 0, 1, Atomic: false, CannotRepeat: true, Empty: true);
                        }

                        break;
                }
            }

            // Counted (and so numbered) in the order they open, as RE2 numbers them.
            if (capturing)
            {
                Groups++;
            }

            var node = Alternation(inner, out _);
            if (Peek() != ')')
            {
                throw Error("Missing ')' to close this '('.", start, 1);
            }

            _position++;
            _depth--;
            var emptyGroup = capturing && node.Empty ? new TextSpan(start, _position - start) : node.EmptyGroup;
            return new Node($"{(capture && capturing ? "(" : "(?:")}{node.Text})", node.Size + 1, node.Repeats, Atomic: true, Empty: node.Empty, EmptyGroup: emptyGroup);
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
                        var flag = c switch { 'i' => Flags.IgnoreCase, 'm' => Flags.Multiline, 's' => Flags.DotAll, _ => Flags.Ungreedy };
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

        private CodeSet Fold(CodeSet set, Flags flags)
        {
            if ((flags & Flags.IgnoreCase) == 0)
            {
                return set;
            }

            DependsOnUnicodeTables |= set.HasNonAscii;
            return set.Fold();
        }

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

            DependsOnUnicodeTables = true;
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

        public bool HasNonAscii => Ranges.Any(r => r.Hi > 127);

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
