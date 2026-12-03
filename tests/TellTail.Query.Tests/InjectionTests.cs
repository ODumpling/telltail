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

    [Fact]
    public void Property_names_become_path_parameters()
    {
        var result = SqlTranslator.Translate(TqlParser.Parse("DROP.TABLE.events = 1 and Name_With_Unicode_é = 2"), DuckDbDialect.Instance);

        Assert.Equal(["/DROP/TABLE/events", 1.0, "/Name_With_Unicode_é", 2.0], result.Parameters.Select(p => p.Value));
        Assert.DoesNotContain("DROP", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("Name_With", result.Sql, StringComparison.Ordinal);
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
