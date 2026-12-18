namespace TellTail.Query.Tests;

/// <summary>
/// The .NET translation of TQL regular expressions matches what RE2 (the stores) matches. Expected values are RE2's;
/// <c>StorageConformanceTests</c> checks the same on the real backends.
/// </summary>
public sealed class TqlRegexTests
{
    [Theory]
    // Unanchored search; ^ and $ only at the ends ($ not before a final \n).
    [InlineData("ab", "xaby", true)]
    [InlineData("^ab$", "ab", true)]
    [InlineData("^ab$", "ab\n", false)]
    [InlineData(@"\Aab\z", "ab", true)]
    [InlineData("", "anything", true)]
    [InlineData("a|", "x", true)]
    // . is any code point but \n unless (?s); classes and \D match \n.
    [InlineData("a.b", "a\nb", false)]
    [InlineData("(?s)a.b", "a\nb", true)]
    [InlineData("(?s:a.)b|x", "a\nb", true)]
    [InlineData("a[^x]b", "a\nb", true)]
    [InlineData(@"a\Db", "a\nb", true)]
    [InlineData("^.$", "😀", true)]
    [InlineData("^..$", "😀", false)]
    [InlineData("^[^a]$", "😀", true)]
    [InlineData("^😀+$", "😀😀", true)]
    [InlineData(@"^[\x{1F600}-\x{1F64F}]$", "🙂", true)]
    [InlineData(@"^\x{1F600}$", "😀", true)]
    // (?m): ^ and $ at line breaks.
    [InlineData("(?m)^b$", "a\nb\nc", true)]
    [InlineData("^b$", "a\nb\nc", false)]
    // ASCII \d \w \s.
    [InlineData(@"^\d+$", "123", true)]
    [InlineData(@"\d", "٣", false)]
    [InlineData(@"\w", "é", false)]
    [InlineData(@"^\W$", "é", true)]
    [InlineData(@"\s", "\v", false)]
    [InlineData(@"\s", "\t", true)]
    [InlineData(@"[[:alpha:]]", "é", false)]
    [InlineData(@"^[[:^digit:]x]+$", "ab", true)]
    [InlineData(@"\bfoo\b", "a foo.", true)]
    [InlineData(@"\bfoo\b", "afoo", false)]
    // ASCII \b and \B: é, a combining mark and an Arabic digit aren't word characters.
    [InlineData(@"\bfoo\b", "éfooé", true)]
    [InlineData(@"\bfoo\b", "foo\u0301", true)]
    [InlineData(@"foo\B", "foo٣", false)]
    [InlineData(@"\bé", "é", false)]
    [InlineData(@"\bé", "aé", true)]
    [InlineData(@"^\Bé\B$", "é", true)]
    [InlineData(@"^\b$", "", false)]
    [InlineData(@"^\B$", "", true)]
    // Unicode general categories.
    [InlineData(@"^\p{L}+$", "Straße", true)]
    [InlineData(@"^\pL$", "𐐀", true)]
    [InlineData(@"\p{Nd}", "٣", true)]
    [InlineData(@"\PL", "abc", false)]
    // (?i): simple case folding orbits, as RE2: Kelvin sign and k, long s and s, all three sigmas; not ß/ss or Turkic i.
    [InlineData("(?i)ERROR", "error", true)]
    [InlineData("(?i)k", "K", true)]
    [InlineData("(?i)K", "K", true)]
    [InlineData("(?i)s", "ſ", true)]
    [InlineData("(?i)οδος", "ΟΔΟΣ", true)]
    [InlineData("(?i)straße", "STRASSE", false)]
    [InlineData("(?i)ß", "ẞ", true)]
    [InlineData("(?i)i", "İ", false)]
    [InlineData("(?i)I", "ı", false)]
    [InlineData("(?i)ǆ", "ǅ", true)]
    [InlineData("(?i)\U00010400", "\U00010428", true)]
    [InlineData("(?i)[a-z]", "K", true)]
    [InlineData("(?i)[^k]", "K", false)]
    [InlineData(@"(?i)\w", "K", true)]
    [InlineData(@"(?i)\W", "K", false)]
    [InlineData(@"(?i)\p{Lu}", "a", true)]
    [InlineData("a(?i)b|c", "aB", true)]
    [InlineData("a(?i)b|C", "c", true)]
    [InlineData("(?i:a)b", "AB", false)]
    [InlineData("(?i)a(?-i)b", "AB", false)]
    // Escapes, repeats, literal punctuation.
    [InlineData(@"\.\*\+\?\(\)\[\]\{\}\|\^\$\\", @".*+?()[]{}|^$\", true)]
    [InlineData(@"\x41\t", "A\t", true)]
    [InlineData("}]", "}]", true)]
    [InlineData("^a{2,3}$", "aaaa", false)]
    [InlineData("^a{2,}$", "aaaa", true)]
    [InlineData("^(?:ab){2}$", "abab", true)]
    [InlineData("^a+?$", "aaa", true)]
    [InlineData("[]a]", "]", true)]
    [InlineData("[a-]", "-", true)]
    [InlineData(@"[\d-z]", "-", true)]
    [InlineData("(a|b)*c", "ababc", true)]
    [InlineData("(?m)^$", "a\n", true)]
    // Empty groups and repeated anchors.
    [InlineData("(?:)abc", "xabcy", true)]
    [InlineData("a()b", "ab", true)]
    [InlineData(@"\A\A", "", true)]
    [InlineData(@"$\z", "a", true)]
    [InlineData("^^a", "a", true)]
    [InlineData("a^", "a", false)]
    [InlineData(@"\za", "\U000103FFa", false)]
    [InlineData("(?m)$^", "a\n", true)]
    [InlineData(@"^a (?:\Ba|\ba)+$", "a aa", true)]
    // A final \n with large classes (a .NET NonBacktracking bug the fallback works around), and end anchors around it.
    [InlineData(@"\p{L}\n", "done\n", true)]
    [InlineData(@"[^\p{L}]$", "done\n", true)]
    [InlineData(@"\PL", "a\n", true)]
    [InlineData(@"\p{L}|\n", "\n", true)]
    [InlineData(@"\pL\p{^Ll}", "a\n", true)]
    [InlineData(@"a\n\z", "a\n", true)]
    [InlineData(@"a\z", "a\n", false)]
    [InlineData("a$", "a\n", false)]
    [InlineData("(?m)a$", "a\n", true)]
    [InlineData("(?m)^$", "\n", true)]
    [InlineData(@"\n$", "a\n", true)]
    [InlineData(@"\n(?:$|x)\z", "a\n", true)]
    [InlineData("^[^\n]$", "\U0010FFFF", true)]
    [InlineData("^.$", "\U00010000", true)]
    public void Matches_like_re2(string pattern, string value, bool expected) =>
        Assert.Equal(expected, TqlRegex.Compile(pattern).IsMatch(value));

    [Theory]
    [InlineData(@"(a)\1", "Backreferences", 3, 2)]
    [InlineData("(?=a)", "Lookahead", 0, 3)]
    [InlineData("(?<!a)", "Lookbehind", 0, 4)]
    [InlineData("(?<n>a)", "Named groups", 0, 3)]
    [InlineData("(?P<n>a)", "Named groups", 0, 3)]
    [InlineData("(?>a)", "Atomic groups", 0, 3)]
    [InlineData("(?x)a", "Unsupported group", 0, 3)]
    [InlineData("(?i-)a", "Unsupported group", 0, 5)]
    [InlineData("(?)", "Unsupported group", 0, 3)]
    [InlineData("*a", "Nothing to repeat", 0, 1)]
    [InlineData("a|*", "Nothing to repeat", 2, 1)]
    [InlineData("^*", "Nothing to repeat", 1, 1)]
    [InlineData("(?i)+", "Nothing to repeat", 4, 1)]
    [InlineData("a**", "can't follow another repeat", 2, 1)]
    [InlineData("a{2}{3}", "can't follow another repeat", 4, 3)]
    [InlineData("a{1001}", "Bad repeat count", 1, 6)]
    [InlineData("a{3,2}", "Bad repeat count", 1, 5)]
    [InlineData("(a{100}){11}", "Nested repeats", 8, 4)]
    [InlineData("a{,2}", "Escape '{'", 1, 1)]
    [InlineData("a{x", "Escape '{'", 1, 1)]
    [InlineData("a{02}", "Escape '{'", 1, 1)]
    [InlineData("a{1,02}", "Escape '{'", 1, 1)]
    [InlineData("(a", "Missing ')'", 0, 1)]
    [InlineData("a)", "Unmatched ')'", 1, 1)]
    [InlineData("[a", "Missing ']'", 0, 1)]
    [InlineData("[z-a]", "Bad range", 1, 3)]
    [InlineData("[[:alfa:]]", "Unknown character class", 1, 8)]
    [InlineData(@"\p{Greek}", "Unknown or unsupported Unicode category", 0, 9)]
    [InlineData(@"\p{C}", "Unknown or unsupported Unicode category", 0, 5)]
    [InlineData(@"\Qa\E", "Unsupported escape", 0, 2)]
    [InlineData(@"\Z", "Unsupported escape", 0, 2)]
    [InlineData(@"[\b]", "can't be used inside", 1, 2)]
    [InlineData(@"\x{D800}", "Bad \\x escape", 0, 8)]
    [InlineData(@"\x4", "Bad \\x escape", 0, 3)]
    [InlineData("a\\", "Trailing backslash", 1, 1)]
    [InlineData("a\0", "NUL", 1, 1)]
    [InlineData(@"[a-\d]", "A range can't end in a class", 1, 4)]
    [InlineData("\\\uD800", "Unsupported escape", 0, 2)]
    [InlineData(@"\p{L}{200}", "too large", 0, 10)]
    public void Rejects_what_re2_or_the_translation_cannot_do_the_same(string pattern, string message, int start, int length)
    {
        var error = Assert.Throws<TqlException>(() => TqlRegex.Compile(pattern));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(start, length), error.Span);
    }

    [Theory]
    [InlineData(@"\p{L}{100}")]
    [InlineData(@"^[\p{L}\p{N}_-]+$")]
    [InlineData("(a{10}){100}")]
    [InlineData(".{1000}")]
    [InlineData(@"(?i)[\w.-]+@[\w-]+\.[a-z]{2,}")]
    public void Accepts_patterns_up_to_the_limits(string pattern) => Assert.NotNull(TqlRegex.Compile(pattern));

    // The linear-time fallback (with its \Z[a] branch) agrees with the backtracking engine.
    [Fact]
    public void Fallback_agrees_with_the_backtracking_engine()
    {
        string[] patterns =
        [
            @"\p{L}", @"\PL", @"[^\p{L}]", @"\p{Lo}", @"\p{L}+\n", @"\n", ".", "(?s).", @"\p{L}$", @"\n$", @"(?m)\p{L}$", @"\p{L}\z",
            @"\p{L}\n\z", @"[\p{L}\n]+$", @"(?i)\p{Lu}\n", @"\ba", @"a\b", @"\p{N}|\n", "^$", "(?m)^$", @"(?s)\p{L}.$",
            "(?m)$^", @"\za", "a^", "(?:)a",
        ];
        string[] values = ["", "\n", "a", "a\n", "done\n", "a\nb", "1\n", "😀\n", "\n\n", "é\n", "ab\n\n", " \n", "\U000103FFa"];
        foreach (var pattern in patterns)
        {
            var matcher = TqlRegex.Compile(pattern);
            foreach (var value in values)
            {
                Assert.True(matcher.IsMatch(value) == matcher.LinearIsMatch(value), $"{pattern} on {value.Replace("\n", "\\n", StringComparison.Ordinal)}");
            }
        }
    }

    [Fact]
    public void Rejects_deep_nesting()
    {
        Assert.NotNull(TqlRegex.Compile(new string('(', 64) + "a" + new string(')', 64)));
        var error = Assert.Throws<TqlException>(() => TqlRegex.Compile(new string('(', 65) + "a" + new string(')', 65)));
        Assert.Contains("nested too deeply", error.Message, StringComparison.Ordinal);
        Assert.NotNull(TqlRegex.Compile(string.Concat(Enumerable.Repeat("(?i)", 100)) + "a"));
    }

    [Fact]
    public void Large_classes_compile_quickly()
    {
        var pattern = "[" + string.Concat(Enumerable.Repeat(@"\p{L}", 800)) + "]";

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(TqlRegex.Compile(pattern).IsMatch("é"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"took {watch.Elapsed}");
    }

    [Fact]
    public void Size_estimate_rejects_classes_of_many_ranges_repeated_many_times()
    {
        // 384 one-character ranges, 300 times: small for .NET (one class node), large for RE2 (a range is an instruction).
        var alternate = string.Concat(Enumerable.Range(0, 384).Select(i => (char)(0x100 + (2 * i))));

        var error = Assert.Throws<TqlException>(() => TqlRegex.Compile($"[{alternate}]{{300}}"));

        Assert.Contains("too large", error.Message, StringComparison.Ordinal);
        Assert.NotNull(TqlRegex.Compile($"[{alternate}]{{200}}"));
    }

    [Fact]
    public void A_first_match_is_not_cut_short_by_the_engine_warming_up()
    {
        var matcher = TqlRegex.Compile(@"(?:\p{L}{10}){10}");
        Assert.True(matcher.LinearIsMatch(new string('é', 150)));
    }

    /// <summary>A pattern too large for the linear-time engine, on a value the backtracking one runs out of time on.</summary>
    public static readonly (string Pattern, string Value) Undecidable =
        (string.Concat(Enumerable.Repeat("[ab]{1000}[cd]", 10)), new string('a', 200_000));

    [Fact]
    public void A_value_neither_engine_can_judge_in_time_is_undecided()
    {
        var matcher = TqlRegex.Compile(Undecidable.Pattern);

        Assert.Null(matcher.Decide(Undecidable.Value));
        Assert.False(matcher.IsMatch(Undecidable.Value));
        Assert.False(matcher.TryExtract(Undecidable.Value, 1, out _));
        Assert.Null(matcher.Extract(Undecidable.Value));

        // Decided values: a match, and no match.
        Assert.True(matcher.Decide(string.Concat(Enumerable.Repeat(new string('a', 1000) + "c", 10))));
        Assert.False(matcher.Decide("abc"));
        Assert.True(matcher.TryExtract("abc", 1, out var none));
        Assert.Null(none);
    }

    [Fact]
    public void What_the_linear_engine_may_misread_is_undecided_only_for_values_that_time_out()
    {
        // Warmed up: the first match compiles the engine's code, which can take longer than a value may.
        var boundary = TqlRegex.Compile(@"^(a|aa)+\b$");
        boundary.Decide("aa");
        Assert.False(boundary.Decide(new string('a', 60) + "!"));
        Assert.Null(boundary.Decide(new string('a', 60) + "é!"));
        Assert.False(boundary.Decide("é"));
        Assert.True(boundary.Decide("aa"));

        var group = TqlRegex.Compile("^(a|aa)+b?$");
        group.TryExtract("a", 1, out _);
        Assert.True(group.TryExtract(new string('a', 60) + "!", 1, out var extracted));
        Assert.Null(extracted);
        Assert.True(group.TryExtract("aab", 1, out extracted));
        Assert.Equal("a", extracted);
        Assert.True(group.TryExtract("c", 1, out extracted));
        Assert.Null(extracted);
    }

    [Theory]
    [InlineData(@"\p{L}", true)]
    [InlineData(@"[^\PN]", true)]
    [InlineData("(?i)é", true)]
    [InlineData("(?i:[a-é])", true)]
    [InlineData("é", false)]
    [InlineData(@"(?i)^[^a-z\W]+\b[[:alpha:]]k$", false)]
    public void Says_when_a_pattern_follows_an_engines_unicode_tables(string pattern, bool expected) =>
        Assert.Equal(expected, TqlRegex.Compile(pattern).DependsOnUnicodeTables);

    [Fact]
    public void After_a_timeout_later_values_skip_the_backtracking_engine()
    {
        var regex = TqlRegex.Compile("^(a|aa)+$");
        var value = new string('a', 60) + "!";
        Assert.False(regex.IsMatch(value));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 50; i++)
        {
            Assert.False(regex.IsMatch(value));
        }

        Assert.True(regex.IsMatch("aaa"));
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(500), $"took {watch.Elapsed}");
    }

    [Theory]
    [InlineData("^(a+)+$", "!", false)]
    [InlineData("(?:a+)+$x|zzz", "zzz", true)]
    public void Catastrophic_backtracking_patterns_finish_on_the_linear_time_engine(string pattern, string suffix, bool expected)
    {
        var regex = TqlRegex.Compile(pattern);
        var value = new string('a', 100_000) + suffix;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(expected, regex.IsMatch(value));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
    }

    // What RE2 extracts (regexp_extract / extract): the first match, its first capturing group or the whole match.
    [Theory]
    [InlineData(@"user=(\w+)", "x user=bob y user=amy", "bob")]
    [InlineData(@"\d+", "a 12 b 345", "12")]
    [InlineData(@"user=(\w+)", "nobody", null)]
    [InlineData(@"(a)|(b)", "b", "")]
    [InlineData(@"(?:x)(\d)", "x1", "1")]
    [InlineData(@"((a)b)", "ab", "ab")]
    [InlineData(@"a(b*)", "abbb", "bbb")]
    [InlineData(@"a(b*?)", "abbb", "")]
    [InlineData(@"(?U)a(b*)", "abbb", "")]
    [InlineData(@"(?U)a(b*?)", "abbb", "bbb")]
    [InlineData(@"<(.+)>", "<a><b>", "a><b")]
    [InlineData(@"<(.+?)>", "<a><b>", "a")]
    [InlineData(@"(a|ab)(c|bcd)", "abcd", "a")]
    [InlineData(@"(a+)+", "aaa", "aaa")]
    [InlineData(@"(?i)NAME=(\S+)", "name=Zoë!", "Zoë!")]
    [InlineData(@"^(.)", "😀x", "😀")]
    [InlineData(@"(\d)+", "123", "3")]
    [InlineData(@"(?s)a(.)", "a\n", "\n")]
    [InlineData(@"a(.)", "a\n", null)]
    [InlineData("", "abc", "")]
    [InlineData(@"(a*)?", "aa", "aa")]
    [InlineData(@"(a*)?", "b", "")]
    [InlineData(@"u(?:=(\w*))?", "u=", "")]
    [InlineData(@"(?:(a?)b)+", "abb", "")]
    [InlineData(@"(?:(a)|b)+", "ab", "a")]
    [InlineData(@"(?:(a)?)+", "aa", "a")]
    [InlineData(@"(a?){3}", "aaaa", "a")]
    public void Extracts_what_re2_extracts(string pattern, string value, string? expected)
    {
        var matcher = TqlRegex.Compile(pattern);

        Assert.Equal(expected, matcher.Extract(value));
        Assert.Equal(expected, matcher.LinearExtract(value));
    }

    // A repeat that can run twice over something that can match empty text, around a group that can too: RE2 keeps the
    // group's last non-empty text, .NET its last (empty) one, so extract() refuses them; matching doesn't care.
    [Theory]
    [InlineData(@"([a-z]*)+=", 0, 8)]
    [InlineData(@"(a?)+", 0, 4)]
    [InlineData(@"(a*)+", 0, 4)]
    [InlineData(@"(a|)+", 0, 4)]
    [InlineData(@"(x?)*y", 0, 4)]
    [InlineData(@"(a*)*", 0, 4)]
    [InlineData(@"(a|b|)*", 0, 6)]
    [InlineData(@"(a*){1,}", 0, 4)]
    [InlineData(@"(a*){2,3}", 0, 4)]
    [InlineData(@"x((a)?)*", 1, 6)]
    [InlineData(@"(?:(a?)?)+", 3, 4)]
    [InlineData(@"(?:b|(\b))+", 5, 4)]
    [InlineData(@"(?:(a)|(b?))*", 7, 4)]
    public void Extraction_refuses_empty_groups_in_repeats(string pattern, int start, int length)
    {
        var error = Assert.Throws<TqlException>(() => TqlRegex.CompileExtract(pattern));

        Assert.Contains("A capturing group that can match empty text can't be repeated", error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(start, length), error.Span);
        Assert.NotNull(TqlRegex.Compile(pattern));
    }

    // Repeats that run at most once, groups that can't match empty, repeats of what can't, and repeats of non-capturing
    // groups extract the same text in both engines.
    [Theory]
    [InlineData(@"(a*)?")]
    [InlineData(@"(a*){0,1}")]
    [InlineData(@"(a*){1}")]
    [InlineData(@"(a+)+")]
    [InlineData(@"(?:(a)|)+")]
    [InlineData(@"(?:(a?)b)+")]
    [InlineData(@"((?:[a-z]*)+)=")]
    [InlineData(@"(?:a*)+(b*)")]
    public void Extraction_takes_other_groups_and_repeats(string pattern) => Assert.NotNull(TqlRegex.CompileExtract(pattern));

    [Theory]
    [InlineData(@"user=(\w+)", 1)]
    [InlineData(@"(?:a)(?i:b)", 0)]
    [InlineData(@"((a)(b))", 3)]
    public void Counts_capturing_groups(string pattern, int groups) => Assert.Equal(groups, TqlRegex.Compile(pattern).Groups);

    [Fact]
    public void Extraction_keeps_groups_and_lazy_repeats_matching_does_not()
    {
        Assert.Equal("(?:a)b*", TqlRegex.Translate("(a)b*?"));
        Assert.Equal("(a)b*?", TqlRegex.Translate("(a)b*?", capture: true));
        Assert.Equal("a*?b*", TqlRegex.Translate("(?U)a*b*?", capture: true));
    }

    [Fact]
    public void Extraction_falls_back_to_the_linear_engine()
    {
        // Catastrophic backtracking: the backtracking engine times out, the linear one finishes.
        var matcher = TqlRegex.Compile("(a+)+b");
        var value = new string('a', 5000) + "b";

        Assert.Equal(new string('a', 5000), matcher.Extract(value));
        Assert.Null(matcher.Extract(new string('a', 40)));
    }
}
