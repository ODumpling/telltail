using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>Word search (<c>property search '...'</c>): its terms, its errors, and the SQL each store runs.</summary>
public sealed class SearchQueryTests
{
    [Theory]
    [InlineData("@Message search 'card declined'", "(@Message search 'card declined')")]
    [InlineData("@Exception SEARCH 'io'", "(@Exception search 'io')")]
    [InlineData("Http.Path search 'orders' and a = 1", "((Http.Path search 'orders') and (a = 1))")]
    [InlineData("search search 'x' or has(search)", "((search search 'x') or has(search))")]
    [InlineData("@Resource.host.name search 'web'", "(@Resource.host.name search 'web')")]
    [InlineData("not @Message search '\"a b\"'", "(not (@Message search '\"a b\"'))")]
    public void Parses(string tql, string expected) => Assert.Equal(expected, TqlParser.Parse(tql).ToString());

    [Fact]
    public void Splits_terms()
    {
        var terms = SearchQuery.Parse("  card \"Payment Declined\"  retr* \"card decl*\" timout~ paymnt~1 ab~ x~0 user_id 50%-off");

        Assert.Equal(
            [
                ("card", false, 0, "card"),
                ("Payment Declined", false, 0, "declined"),
                ("retr", true, 0, "retr"),
                ("card decl", true, 0, "card"),
                ("timout", false, 2, null),
                ("paymnt", false, 1, null),
                ("ab", false, 0, "ab"),
                ("x", false, 0, "x"),
                ("user_id", false, 0, "user_id"),
                ("50%-off", false, 0, "off"),
            ],
            terms.Select(t => (t.Text, t.Prefix, t.Distance, t.Piece)).ToArray());
        Assert.Equal(new TextSpan(7, 18), terms[1].Span);
    }

    [Theory]
    [InlineData("time~", 1)]
    [InlineData("timeo~", 1)]
    [InlineData("timeou~", 2)]
    [InlineData("é~", 0)]
    [InlineData("ééé~", 1)]
    public void Chooses_the_distance_by_length(string text, int distance) => Assert.Equal(distance, SearchQuery.Parse(text).Single().Distance);

    [Fact]
    public void A_term_of_letters_beyond_ascii_has_no_piece()
    {
        Assert.Null(SearchQuery.Parse("日本語").Single().Piece);
        Assert.Equal("caf", SearchQuery.Parse("Café").Single().Piece);
    }

    [Theory]
    [InlineData("@Message search ''", "Enter words to search for", 17, 1)]
    [InlineData("@Message search '   '", "Enter words to search for", 17, 3)]
    [InlineData("@Message search '--'", "has no letters or digits", 17, 2)]
    [InlineData("@Message search '\"a b'", "no closing \"", 17, 4)]
    [InlineData("@Message search 'a\"b\"'", "starts a phrase", 18, 1)]
    [InlineData("@Message search '\"a b\"x'", "Put a space after", 22, 1)]
    [InlineData("@Message search '\"a b\"~'", "not a phrase", 17, 6)]
    [InlineData("@Message search 'abc*~'", "not both", 17, 5)]
    [InlineData("@Message search 'a-b~'", "isn't one word", 17, 4)]
    [InlineData("@Message search 'abcd~3'", "at most 2 edits", 17, 6)]
    [InlineData("@Message search 'ab~2'", "fewer edits than the word has characters", 17, 4)]
    [InlineData("@Message search 5", "such as Path search 'card declined'", 0, 17)]
    [InlineData("@Timestamp search 'x'", "@Timestamp isn't text", 11, 6)]
    public void Refuses(string tql, string message, int position, int length)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.Parse(tql));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(position, length), error.Span);
    }

    [Fact]
    public void Refuses_more_than_16_terms_and_overlong_fuzzy_words()
    {
        Assert.Equal(SearchQuery.MaxTerms, SearchQuery.Parse(string.Join(' ', Enumerable.Repeat("a", SearchQuery.MaxTerms))).Count);
        Assert.Contains("at most 16 terms", Assert.Throws<TqlException>(() => SearchQuery.Parse(string.Join(' ', Enumerable.Repeat("a", 17)))).Message, StringComparison.Ordinal);
        _ = SearchQuery.Parse(new string('a', 32) + "~");
        Assert.Contains("at most 32 characters", Assert.Throws<TqlException>(() => SearchQuery.Parse(new string('a', 33) + "~")).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Card declined, order 42!", "card declined order 42 ")]
    [InlineData("(user_id=7)", " user_id 7 ")]
    [InlineData("user_id=7", "user_id 7")]
    [InlineData("Ünïcödé\t—\nx", "ünïcödé x")]
    [InlineData("", "")]
    public void Words_are_runs_of_letters_marks_digits_and_underscores(string value, string words) =>
        Assert.Equal(words, SearchQuery.Words(value.ToLowerInvariant()));

    [Theory]
    [InlineData("timeout", "timout", 1)]
    [InlineData("kitten", "sitting", 3)]
    [InlineData("café", "cafe", 1)]
    [InlineData("😀a", "a", 1)]
    [InlineData("", "abc", 3)]
    public void Edit_distance_counts_code_points(string a, string b, int distance)
    {
        Assert.Equal(distance, SearchQuery.EditDistance(a, b, 5));
        Assert.True(SearchQuery.EditDistance(a, b, distance - 1) > distance - 1);
    }

    [Fact]
    public void DuckDb_tests_each_piece_then_the_words_made_once()
    {
        var sql = SqlTranslator.Translate(TqlParser.Parse("@Message search 'card \"Decl*\" timout~'"), DuckDbDialect.Instance);

        const string Separators = @"'[^\p{L}\p{M}\p{N}_]+'";
        Assert.Equal(
            "coalesce(CASE WHEN (contains(lower(message), lower($tql0)) AND contains(lower(message), lower($tql3))) THEN "
            + $"list_transform([regexp_replace(lower(message), {Separators}, ' ', 'g')], lambda tql_l1: ("
            + $"contains(' ' || tql_l1 || ' ', ' ' || nullif(trim(regexp_replace(lower($tql0), {Separators}, ' ', 'g')), '') || ' ') AND "
            + $"contains(' ' || tql_l1 || ' ', ' ' || nullif(trim(regexp_replace(lower($tql1), {Separators}, ' ', 'g')), '')) AND "
            + $"list_transform([nullif(trim(regexp_replace(lower($tql2), {Separators}, ' ', 'g')), '')], lambda tql_l2t: "
            + "coalesce(list_bool_or(list_transform(list_filter(string_split(tql_l1, ' '), lambda tql_l2w: tql_l2w <> '' AND abs(length(tql_l2w) - length(tql_l2t)) <= 2), "
            + "lambda tql_l2w: levenshtein("
            + "array_to_string(list_transform(string_split(tql_l2w, ''), lambda tql_l2c: chr(64 + coalesce(list_position(string_split(tql_l2t, ''), tql_l2c), 0))), ''), "
            + "array_to_string(list_transform(string_split(tql_l2t, ''), lambda tql_l2d: chr(64 + coalesce(list_position(string_split(tql_l2t, ''), tql_l2d), 0))), '')) <= 2)), false))[1]"
            + "))[1] ELSE false END, false)",
            sql.Sql);
        Assert.Equal(["card", "Decl", "timout", "decl"], sql.Parameters.Select(p => p.Value));
    }

    [Fact]
    public void A_search_of_an_attribute_reads_it_once()
    {
        var sql = SqlTranslator.Translate(TqlParser.Parse("Path search 'a b'"), DuckDbDialect.Instance).Sql;

        Assert.Equal(1, Occurrences(sql, "json_extract_string(attributes"));
        Assert.StartsWith("coalesce(list_transform([CASE WHEN json_type(attributes, $tql0) = 'VARCHAR'", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void ClickHouse_escapes_the_separators_for_its_literals_and_takes_no_nulls_into_its_arrays()
    {
        var sql = SqlTranslator.Translate(TqlParser.Parse("@Message search 'a timout~1'"), ClickHouseDialect.Instance).Sql;

        Assert.Contains(@"replaceRegexpAll(lowerUTF8(replaceAll(replaceAll(message, 'İ', 'I'), 'Σ', 'σ')), '[^\\p{L}\\p{M}\\p{N}_]+', ' ')", sql, StringComparison.Ordinal);
        Assert.Contains("splitByChar(' ', ifNull(tql_l1, ''))", sql, StringComparison.Ordinal);
        Assert.Contains("editDistance(", sql, StringComparison.Ordinal);
        Assert.StartsWith("coalesce(CASE WHEN position(", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Each_term_counts_toward_the_size_and_the_url_bound()
    {
        var one = TqlParser.Parse("@Message search 'a'");
        var three = TqlParser.Parse("@Message search 'a b c'");

        Assert.Equal(2 * TqlTree.SearchTermSize, three.Size() - one.Size());
        foreach (var filter in new[] { one, three, TqlParser.Parse("@Message search '" + string.Join(' ', Enumerable.Repeat("a~0", 16)) + "'") })
        {
            Assert.True(ClickHouseDialect.UrlLengthBound(filter) >= ClickHouseDialect.UrlLength(SqlTranslator.Translate(filter, ClickHouseDialect.Instance).Parameters));
        }
    }

    private static int Occurrences(string text, string part) => (text.Length - text.Replace(part, "", StringComparison.Ordinal).Length) / part.Length;
}
