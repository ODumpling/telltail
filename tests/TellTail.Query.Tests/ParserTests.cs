namespace TellTail.Query.Tests;

/// <summary>Golden tests: TQL → canonical, fully parenthesized TQL of the parsed tree.</summary>
public sealed class ParserTests
{
    [Theory]
    [InlineData("@Level = 'Error'", "(@Level = 'Error')")]
    [InlineData("@level = 'Error'", "(@Level = 'Error')")]
    [InlineData("@TRACEID != 'abc'", "(@TraceId != 'abc')")]
    [InlineData("@Exception <> null", "(@Exception != null)")]
    [InlineData("Elapsed > 500", "(Elapsed > 500)")]
    [InlineData("Elapsed >= 1.5", "(Elapsed >= 1.5)")]
    [InlineData("Elapsed < -2", "(Elapsed < -2)")]
    [InlineData("Elapsed <= 1e3", "(Elapsed <= 1000)")]
    [InlineData("Elapsed <= .25", "(Elapsed <= 0.25)")]
    [InlineData("500 < Elapsed", "(Elapsed > 500)")]
    [InlineData("'Error' = @Level", "(@Level = 'Error')")]
    [InlineData("Enabled = TRUE", "(Enabled = true)")]
    [InlineData("Enabled != false", "(Enabled != false)")]
    [InlineData("Missing = Null", "(Missing = null)")]
    [InlineData("Http.Request.Path = '/orders'", "(Http.Request.Path = '/orders')")]
    [InlineData("Name = 'it''s'", "(Name = 'it''s')")]
    [InlineData("Name = ''", "(Name = '')")]
    [InlineData("Größe = 1", "(Größe = 1)")]
    [InlineData("_x1 = 1", "(_x1 = 1)")]
    [InlineData("a = 1 and b = 2 or c = 3", "(((a = 1) and (b = 2)) or (c = 3))")]
    [InlineData("a = 1 or b = 2 and c = 3", "((a = 1) or ((b = 2) and (c = 3)))")]
    [InlineData("a = 1 and b = 2 and c = 3", "(((a = 1) and (b = 2)) and (c = 3))")]
    [InlineData("a = 1 AND (b = 2 OR c = 3)", "((a = 1) and ((b = 2) or (c = 3)))")]
    [InlineData("not a = 1", "(not (a = 1))")]
    [InlineData("not a = 1 and b = 2", "((not (a = 1)) and (b = 2))")]
    [InlineData("not (a = 1 or b = 2)", "(not ((a = 1) or (b = 2)))")]
    [InlineData("not not a = 1", "(not (not (a = 1)))")]
    [InlineData("((a = 1))", "(a = 1)")]
    [InlineData("(a) = 1", "(a = 1)")]
    [InlineData("(a=1)and(b=2)", "((a = 1) and (b = 2))")]
    [InlineData("  a  =  1  ", "(a = 1)")]
    [InlineData("@Timestamp >= '2026-12-03T12:00:00+02:00'", "(@Timestamp >= '2026-12-03T10:00:00.0000000Z')")]
    [InlineData("@Timestamp < '2026-12-03'", "(@Timestamp < '2026-12-03T00:00:00.0000000Z')")]
    public void Parses_to_the_expected_tree(string tql, string expected) =>
        Assert.Equal(expected, TqlParser.Parse(tql).ToString());

    [Fact]
    public void Nodes_carry_their_source_spans()
    {
        var filter = (AndPredicate)TqlParser.Parse("@Level = 'Error' and Http.Path != 'x'");

        Assert.Equal(new TextSpan(0, 37), filter.Span);
        var right = (Comparison)filter.Right;
        Assert.Equal(new TextSpan(21, 16), right.Span);
        Assert.Equal(["Http", "Path"], ((AttributeProperty)right.Property).Path);
        Assert.Equal(new TextSpan(21, 9), right.Property.Span);
        Assert.Equal(new TextSpan(34, 3), right.Value.Span);
    }

    [Fact]
    public void Timestamp_comparisons_get_typed_literals()
    {
        var comparison = (Comparison)TqlParser.Parse("@Timestamp > '2026-12-03T10:00:00Z'");

        var literal = Assert.IsType<TimestampLiteral>(comparison.Value);
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T10:00:00Z"), literal.Value);
    }

    [Theory]
    [InlineData("", "Enter a condition", 0, 0)]
    [InlineData("   ", "Enter a condition", 3, 0)]
    [InlineData("Elapsed", "Expected a comparison for Elapsed", 0, 7)]
    [InlineData("'Error'", "Expected a condition", 0, 7)]
    [InlineData("Elapsed >", "ends too early", 9, 0)]
    [InlineData("Elapsed > > 1", "Unexpected '>'", 10, 1)]
    [InlineData("a = 1 and", "ends too early", 9, 0)]
    [InlineData("a = 1 b = 2", "Unexpected 'b'. Join conditions with and/or.", 6, 1)]
    [InlineData("a = 1 and b", "Expected a comparison for b", 10, 1)]
    [InlineData("a = 1 = 2", "can't be chained", 6, 1)]
    [InlineData("(a = 1", "Missing ')'", 0, 1)]
    [InlineData("(a = 1 b", "Expected ')'", 7, 1)]
    [InlineData("a = 1)", "Unmatched ')'", 5, 1)]
    [InlineData("()", "Empty parentheses", 0, 2)]
    [InlineData("a = 'oops", "Unterminated string", 4, 5)]
    [InlineData("a = \"x\"", "Unexpected character '\"'", 4, 1)]
    [InlineData("a ! b", "Use !=", 2, 1)]
    [InlineData("a = 12abc", "Invalid number '12abc'", 4, 5)]
    [InlineData("a = 1.2.3", "Invalid number '1.2.3'", 4, 5)]
    [InlineData("a = 1e999", "too large", 4, 5)]
    [InlineData("a = -b", "Unexpected '-'", 4, 1)]
    [InlineData("a. = 1", "Expected a property name after '.'", 1, 1)]
    [InlineData("@ = 1", "built-in property name after '@'", 0, 1)]
    [InlineData("@Nope = 1", "Unknown built-in property @Nope", 0, 5)]
    [InlineData("a = b", "not with another property", 0, 5)]
    [InlineData("1 = 1", "Compare a property with a value", 0, 5)]
    [InlineData("a = (b = 1)", "Expected a property or value", 5, 5)]
    [InlineData("(a = 1) = 1", "can't be chained", 8, 1)]
    [InlineData("a > null", "null can only be compared with = or !=", 2, 1)]
    [InlineData("a <= true", "true can only be compared with = or !=", 2, 2)]
    [InlineData("@Level = 3", "@Level is text", 9, 1)]
    [InlineData("@Message = true", "@Message is text", 11, 4)]
    [InlineData("@Timestamp > 5", "Compare @Timestamp with a date/time string", 13, 1)]
    [InlineData("@Timestamp > 'yesterday'", "Compare @Timestamp with a date/time string", 13, 11)]
    [InlineData("a = 1 and not", "ends too early", 13, 0)]
    [InlineData("a = 1 & b = 2", "Unexpected character '&'", 6, 1)]
    [InlineData("a = 'x\0y'", "NUL", 6, 1)]
    [InlineData("@Timestamp > '12:00'", "Compare @Timestamp with a date/time string", 13, 7)]
    public void Reports_errors_with_their_position(string tql, string message, int start, int length)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.Parse(tql));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(start, length), error.Span);
    }

    [Fact]
    public void Rejects_overly_long_queries()
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.Parse("a = '" + new string('x', TqlParser.MaxLength) + "'"));

        Assert.Equal(TqlParser.MaxLength, error.Span.Start);
    }

    [Theory]
    [InlineData("(", ")")]
    [InlineData("not ", "")]
    public void Rejects_deep_nesting_instead_of_overflowing_the_stack(string open, string close)
    {
        var depth = TqlParser.MaxDepth + 1;
        var tql = string.Concat(Enumerable.Repeat(open, depth)) + "a = 1" + string.Concat(Enumerable.Repeat(close, depth));

        Assert.Contains("nested too deeply", Assert.Throws<TqlException>(() => TqlParser.Parse(tql)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Accepts_nesting_up_to_the_limit()
    {
        var depth = TqlParser.MaxDepth;
        var tql = new string('(', depth) + "a = 1" + new string(')', depth);

        Assert.Equal("(a = 1)", TqlParser.Parse(tql).ToString());
    }

    [Fact]
    public void Long_and_chains_within_the_length_limit_parse()
    {
        var tql = string.Join(" and ", Enumerable.Repeat("a = 1", TqlParser.MaxLength / 12));

        Assert.IsType<AndPredicate>(TqlParser.Parse(tql));
    }
}
