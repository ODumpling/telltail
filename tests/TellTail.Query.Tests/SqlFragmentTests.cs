using System.Text;
using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>A <see cref="SqlFragment"/> writes out the same text an interpolated string would, wherever it goes.</summary>
public sealed class SqlFragmentTests
{
    [Fact]
    public void A_fragment_is_the_text_of_its_parts_in_order()
    {
        SqlFragment inner = $"lower({"message"})";
        string? missing = null;
        SqlFragment? none = null;
        SqlFragment outer = $"coalesce({inner} = {"$tql0"}, {missing}{none}{1}, {(SqlFragment)""}{inner}) AND {(SqlFragment)"x"}";
        const string expected = "coalesce(lower(message) = $tql0, 1, lower(message)) AND x";

        Assert.Equal(expected, outer.ToString());
        Assert.Equal(expected.Length, outer.Length);
        var builder = new StringBuilder("WHERE ");
        outer.WriteTo(builder);
        Assert.Equal("WHERE " + expected, builder.ToString());

        // As a hole of an interpolated string (written into its buffer, also when the buffer has to grow).
        Assert.Equal($"[{expected}]", $"[{outer}]");
        Assert.Equal(new string('a', 300) + expected, $"{new string('a', 300)}{outer}");
        Assert.Equal("", new SqlFragment().ToString());

        // Added to after being made from text.
        SqlFragment text = "a";
        text.AppendLiteral("b");
        text.AppendFormatted(outer);
        Assert.Equal("ab" + expected, text.ToString());
        Assert.Equal(2 + expected.Length, text.Length);
    }

    [Fact]
    public void Join_is_string_join()
    {
        SqlFragment a = $"({"a"})";
        Assert.Equal("(a) OR b OR (a)", SqlFragment.Join(" OR ", [a, "b", a]).ToString());
        Assert.Equal("", SqlFragment.Join(" OR ", []).ToString());
    }

    [Fact]
    public void Deep_nesting_is_written_out_in_one_piece()
    {
        // Far deeper than a filter nests (the parser's depth limit), each level holding the one inside it.
        SqlFragment sql = "a";
        for (var i = 0; i < 2_000; i++)
        {
            sql = $"f({sql})";
        }

        Assert.Equal(string.Concat(Enumerable.Repeat("f(", 2_000)) + "a" + new string(')', 2_000), sql.ToString());
    }

    [Theory]
    [InlineData("attributes")]
    [InlineData("tql_l0")]
    [InlineData("$tql0")]
    [InlineData("{tql0:String}")]
    [InlineData("{tql0:DateTime64(9, 'UTC')}")]
    [InlineData("lower(a)")]
    [InlineData("a b")]
    [InlineData("")]
    public void A_fragment_is_simple_exactly_when_its_text_is(string text)
    {
        var half = text.Length / 2;
        SqlFragment split = $"{text[..half]}{(SqlFragment)text[half..]}";
        Assert.Equal(SqlText.IsSimple(text), SqlText.IsSimple(split));
    }
}
