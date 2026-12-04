using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>User text only ever reaches SQL as parameter values.</summary>
public sealed class InjectionTests
{
    [Theory]
    [InlineData("Name = 'x'' OR 1=1 --'", "x' OR 1=1 --")]
    [InlineData("Name = ''';DROP TABLE events;--'", "';DROP TABLE events;--")]
    [InlineData("@Level = 'Error'') OR (''1''=''1'", "Error') OR ('1'='1")]
    [InlineData("@Message = '$tql0 \" \\ ; --'", "$tql0 \" \\ ; --")]
    public void Quoted_values_become_parameters_verbatim(string tql, string value)
    {
        var result = SqlTranslator.Translate(TqlParser.Parse(tql), DuckDbDialect.Instance);

        Assert.Contains(value, result.Parameters.Select(p => p.Value));
        AssertNoUserText(result.Sql);
    }

    [Theory]
    [InlineData("Name like 'x'' OR 1=1 --'", "x' OR 1=1 --")]
    [InlineData("Name ci_contains '''; DROP TABLE events; --'", "'; DROP TABLE events; --")]
    [InlineData("\"Error') OR ('1'='1\"", "Error') OR ('1'='1")]
    [InlineData("@Message like '%'' OR ''1''=''1'", "%' OR '1'='1")]
    [InlineData("@Message matches '''|x'' OR 1=1 --'", "('|x' OR 1=1 --)")]
    [InlineData("@Service in ['a', 'b'') OR 1=1 --']", "b') OR 1=1 --")]
    [InlineData("Name not in [1, ''') OR (''1''=''1']", "') OR ('1'='1")]
    public void Text_search_values_and_patterns_become_parameters(string tql, string value)
    {
        var result = SqlTranslator.Translate(TqlParser.Parse(tql), DuckDbDialect.Instance);

        Assert.Contains(value, result.Parameters.Select(p => p.Value));
        AssertNoUserText(result.Sql);
    }

    // TQL like: % is the only wildcard; _ and \ are literal, so they are escaped for SQL LIKE ... ESCAPE '\'.
    [Theory]
    [InlineData("%", "%")]
    [InlineData("a%b%", "a%b%")]
    [InlineData(@"100\%", @"100\\%")]
    [InlineData("a_b", @"a\_b")]
    [InlineData(@"C:\temp\%", @"C:\\temp\\%")]
    [InlineData("__%__", @"\_\_%\_\_")]
    [InlineData("it's \"q\"", "it's \"q\"")]
    [InlineData("", "")]
    public void Like_patterns_escape_everything_but_percent(string pattern, string escaped) =>
        Assert.Equal(escaped, DuckDbDialect.Instance.LikePattern(pattern));

    [Fact]
    public void Property_names_become_path_parameters()
    {
        var result = SqlTranslator.Translate(TqlParser.Parse("DROP.TABLE.events = 1 and Name_With_Unicode_é = 2"), DuckDbDialect.Instance);

        Assert.Equal(["/DROP/TABLE/events", 1.0, "/Name_With_Unicode_é", 2.0], result.Parameters.Select(p => p.Value));
        Assert.DoesNotContain("DROP", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("Name_With", result.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("`'; DROP TABLE events; --` = 1", "/'; DROP TABLE events; --")]
    [InlineData("a.`x\") OR 1=1 --` = 1", "/a/x\") OR 1=1 --")]
    [InlineData("has(`$tql0 \"`)", "/$tql0 \"")]
    [InlineData("@Resource.`') OR 1=1; DROP TABLE events --` = 'x'", "') OR 1=1; DROP TABLE events --")]
    [InlineData("@Resource.`x\"; --` like 'a'", "x\"; --")]
    public void Quoted_names_become_parameters_verbatim(string tql, string value)
    {
        var result = SqlTranslator.Translate(TqlParser.Parse(tql), DuckDbDialect.Instance);

        Assert.Contains(value, result.Parameters.Select(p => p.Value));
        AssertNoUserText(result.Sql);
    }

    [Theory]
    [InlineData("Na'me = 1")]
    [InlineData("Name\" = 1")]
    [InlineData("Name; DROP TABLE events = 1")]
    [InlineData("Name -- = 1")]
    [InlineData("Name/*x*/ = 1")]
    [InlineData("@Level' = 'x'")]
    [InlineData("a = 1; DROP TABLE events")]
    public void Sql_syntax_outside_strings_is_a_parse_error(string tql) =>
        Assert.Throws<TqlException>(() => TqlParser.Parse(tql));

    // The only words allowed in translated SQL are the translator's own.
    private static void AssertNoUserText(string sql)
    {
        foreach (var fragment in new[] { "'x", "OR 1", "DROP", "--", "Error", "\"", ";" })
        {
            Assert.DoesNotContain(fragment, sql, StringComparison.Ordinal);
        }
    }
}
