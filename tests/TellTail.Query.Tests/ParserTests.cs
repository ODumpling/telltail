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
    [InlineData("Name = \"O'Brien\"", "(Name = 'O''Brien')")]
    [InlineData("Name = \"say \"\"hi\"\"\"", "(Name = 'say \"hi\"')")]
    [InlineData("'timeout'", "(@Message ci_contains 'timeout')")]
    [InlineData("\"connection refused\"", "(@Message ci_contains 'connection refused')")]
    [InlineData("'a' and not \"b\" or ('c')", "(((@Message ci_contains 'a') and (not (@Message ci_contains 'b'))) or (@Message ci_contains 'c'))")]
    [InlineData("RequestPath like '/api/%'", "(RequestPath like '/api/%')")]
    [InlineData("RequestPath LIKE '/a' and b = 1", "((RequestPath like '/a') and (b = 1))")]
    [InlineData("not @Message Like '%x%'", "(not (@Message like '%x%'))")]
    [InlineData("@Message ci_contains 'Timeout'", "(@Message ci_contains 'Timeout')")]
    [InlineData("@Exception CI_CONTAINS \"io\"", "(@Exception ci_contains 'io')")]
    [InlineData("Customer.Tier ci_contains 'GO'", "(Customer.Tier ci_contains 'GO')")]
    [InlineData("has(@Exception)", "has(@Exception)")]
    [InlineData("HAS ( Customer.Tier ) and not has(x)", "(has(Customer.Tier) and (not has(x)))")]
    [InlineData("has = 1", "(has = 1)")]
    [InlineData("has.x = 1", "(has.x = 1)")]
    [InlineData("Like = 'yes' and has(ci_contains)", "((Like = 'yes') and has(ci_contains))")]
    [InlineData("like like 'x%' or ci_contains ci_contains 'y'", "((like like 'x%') or (ci_contains ci_contains 'y'))")]
    [InlineData(@"RequestPath matches '^/api/v\d+/'", @"(RequestPath matches '^/api/v\d+/')")]
    [InlineData("@Message MATCHES '(?i)timeout' and b = 1", "((@Message matches '(?i)timeout') and (b = 1))")]
    [InlineData("matches matches 'x' or has(matches)", "((matches matches 'x') or has(matches))")]
    [InlineData("@Resource.host.name matches 'web-[0-9]+'", "(@Resource.host.name matches 'web-[0-9]+')")]
    [InlineData("@Level in ['Error', \"Fatal\"]", "(@Level in ['Error', 'Fatal'])")]
    [InlineData("a IN ['x', 3, -1.5, true, null] and b = 1", "((a in ['x', 3, -1.5, true, null]) and (b = 1))")]
    [InlineData("StatusCode NOT in [200,204]", "(StatusCode not in [200, 204])")]
    [InlineData("not a in [1]", "(not (a in [1]))")]
    [InlineData("not a not in [1] or b in ['x']", "((not (a not in [1])) or (b in ['x']))")]
    [InlineData("in in [1] or has(in) or in = 2", "(((in in [1]) or has(in)) or (in = 2))")]
    [InlineData("@Resource.host.name in ['web-1', 'web-2']", "(@Resource.host.name in ['web-1', 'web-2'])")]
    [InlineData("@Level in ['error', null]", "(@Level in ['error', null])")]
    [InlineData("@Timestamp in ['2026-12-03T10:00:00+01:00']", "(@Timestamp in ['2026-12-03T09:00:00.0000000Z'])")]
    [InlineData("@Id not in ['0193A5C2-7D1E-7C3A-8F00-123456789ABC']", "(@Id not in ['0193a5c2-7d1e-7c3a-8f00-123456789abc'])")]
    [InlineData("@Level >= 'warning'", "(@Level >= 'Warning')")]
    [InlineData("'Debug' < @Level", "(@Level > 'Debug')")]
    [InlineData("@Level = 'warning'", "(@Level = 'warning')")]
    [InlineData("@Service = 'api' and @environment = 'prod'", "((@Service = 'api') and (@Environment = 'prod'))")]
    [InlineData("@SpanId = 's' or @MessageTemplate = 'Hi {Name}'", "((@SpanId = 's') or (@MessageTemplate = 'Hi {Name}'))")]
    [InlineData("@EventType = 3735928559", "(@EventType = 3735928559)")]
    [InlineData("@Id = '0193A5C2-7D1E-7C3A-8F00-123456789ABC'", "(@Id = '0193a5c2-7d1e-7c3a-8f00-123456789abc')")]
    [InlineData("@Service != null", "(@Service != null)")]
    [InlineData("`http.method` = 'GET'", "(`http.method` = 'GET')")]
    [InlineData("Customer.`a.b` = 1", "(Customer.`a.b` = 1)")]
    [InlineData("`a.b`.`c`.d = 1", "(`a.b`.c.d = 1)")]
    [InlineData("`Elapsed` > 1", "(Elapsed > 1)")]
    [InlineData("`a``b` = 1", "(`a``b` = 1)")]
    [InlineData("`user name` = 'x' or `2fa` = true or `a-b` = 1", "(((`user name` = 'x') or (`2fa` = true)) or (`a-b` = 1))")]
    [InlineData("`not` = 1 and `OR` = 2 and x.not = 3", "(((`not` = 1) and (`OR` = 2)) and (x.not = 3))")]
    [InlineData("`😀` = 1", "(`😀` = 1)")]
    [InlineData("`it's \"q\"` = 1", "(`it's \"q\"` = 1)")]
    [InlineData("has(`http.method`) and `has` = 1", "(has(`http.method`) and (has = 1))")]
    [InlineData("`like` like 'x' and `http.url` ci_contains 'api'", "((like like 'x') and (`http.url` ci_contains 'api'))")]
    [InlineData("@Resource.service.version = '1.2'", "(@Resource.service.version = '1.2')")]
    [InlineData("@resource.`service.version` != null", "(@Resource.service.version != null)")]
    [InlineData("@Resource.`k8s-pod` like 'web-%'", "(@Resource.`k8s-pod` like 'web-%')")]
    [InlineData("@Resource.`a..b` = 'x'", "(@Resource.`a..b` = 'x')")]
    [InlineData("has(@Resource.host.name)", "has(@Resource.host.name)")]
    [InlineData("n = 9007199254740993", "(n = 9007199254740993)")]
    [InlineData("n = -9223372036854775808 or n = 18446744073709551615", "((n = -9223372036854775808) or (n = 18446744073709551615))")]
    [InlineData("n = -(9007199254740993)", "(n = -9007199254740993)")]
    [InlineData("n > 1e19 and n < 2e19", "((n > 1E+19) and (n < 2E+19))")]
    [InlineData("n = 5.0 or n = 1.50", "((n = 5) or (n = 1.5))")]
    [InlineData("n = 9007199254740993.0", "(n = 9007199254740992.0)")]
    [InlineData("n = -9.007199254740993e15", "(n = -9007199254740992.0)")]
    public void Parses_to_the_expected_tree(string tql, string expected) =>
        Assert.Equal(expected, TqlParser.Parse(tql).ToString());

    [Theory]
    [InlineData("0", "0")]
    [InlineData("000", "0")]
    [InlineData("42", "42")]
    [InlineData("9007199254740993", "9007199254740993")]
    [InlineData("18446744073709551615", "18446744073709551615")]
    [InlineData("18446744073709551616", "18446744073709551616")] // kept: exact against a stored 64-bit integer, a double against a stored double
    [InlineData("99999999999999999999", "99999999999999999999")]
    [InlineData("100000000000000000000", null)]
    [InlineData("000000000000000000001", "1")] // leading zeros don't count
    [InlineData("000009007199254740993", "9007199254740993")]
    [InlineData("0000", "0")]
    [InlineData("9.007199254740993e15", null)]
    [InlineData("9007199254740993.0", null)]
    [InlineData("5.000", null)]
    [InlineData("1e3", null)]
    [InlineData("1.5", null)]
    [InlineData(".5", null)]
    [InlineData("1.5e-9223372036854775808", null)]
    [InlineData("1e99999999999999999999", null)]
    public void Integers_written_as_digits_keep_their_exact_value(string number, string? expected) =>
        Assert.Equal(expected, NumberLiteral.ParseInteger(number)?.ToString(System.Globalization.CultureInfo.InvariantCulture));

    [Theory]
    [InlineData("n = 9007199254740993", true)]
    [InlineData("n = -9223372036854775808", true)]
    [InlineData("n = 18446744073709551615", true)]
    [InlineData("n = -(-9223372036854775809)", true)] // 2^63 + 1, in the range once negated twice
    [InlineData("n = -9223372036854775809", true)] // outside the range, but still exact against a stored integer
    [InlineData("n = 18446744073709551616", true)]
    [InlineData("n = 000009007199254740993", true)]
    [InlineData("n = 9007199254740991", false)] // a double holds it exactly
    [InlineData("n = 9007199254740993.0", false)]
    [InlineData("n = 9007199254740992.5", false)]
    [InlineData("n = 1e19", false)]
    [InlineData("n = 1.5e-9223372036854775808", false)]
    public void Only_integers_a_double_may_round_compare_exactly(string tql, bool exact)
    {
        var value = Assert.IsType<NumberLiteral>(Assert.IsType<Comparison>(TqlParser.Parse(tql)).Value);
        Assert.Equal(exact, value.IsBeyondDouble);

        // Printed and parsed again, it compares the same way.
        var reparsed = Assert.IsType<NumberLiteral>(Assert.IsType<Comparison>(TqlParser.Parse(TqlParser.Parse(tql).ToString())).Value);
        Assert.Equal((value.IsBeyondDouble, value.Value), (reparsed.IsBeyondDouble, reparsed.Value));
        Assert.Equal(value.IsBeyondDouble ? value.Integer : null, reparsed.IsBeyondDouble ? reparsed.Integer : null);
    }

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
    public void Quoted_names_are_unescaped_path_segments()
    {
        var comparison = (Comparison)TqlParser.Parse("Customer.`a.b``c`.`d e` = 1");

        Assert.Equal(["Customer", "a.b`c", "d e"], ((AttributeProperty)comparison.Property).Path);
        Assert.Equal(new TextSpan(0, 23), comparison.Property.Span);
    }

    [Theory]
    [InlineData("http.method", "`http.method`")]
    [InlineData("Elapsed", "Elapsed")]
    [InlineData("not", "`not`")]
    [InlineData("a`b", "`a``b`")]
    [InlineData("", "``")]
    public void Names_are_quoted_only_when_needed(string key, string tql) => Assert.Equal(tql, TqlNames.Quote(key));

    [Theory]
    [InlineData("http.method")]
    [InlineData("not")]
    [InlineData("a`b")]
    [InlineData("user name")]
    [InlineData("😀")]
    [InlineData("2fa")]
    public void Quoted_names_round_trip(string key)
    {
        var comparison = (Comparison)TqlParser.Parse($"{TqlNames.Quote(key)}.{TqlNames.Quote(key, first: false)} = 1");

        Assert.Equal([key, key], ((AttributeProperty)comparison.Property).Path);
        Assert.Equal(comparison.ToString(), TqlParser.Parse(comparison.ToString()).ToString());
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
    [InlineData("500", "Expected a condition", 0, 3)]
    [InlineData("'a' 'b'", "Unexpected ''b''. Join conditions with and/or.", 4, 3)]
    [InlineData("a = \"oops", "close it with \"", 4, 5)]
    [InlineData("a like 5", "quoted string after it", 0, 8)]
    [InlineData("'x' like a", "Put a property before like", 0, 10)]
    [InlineData("a ci_contains null", "Put a property before ci_contains", 0, 18)]
    [InlineData("a like (b = 1)", "Expected a property or value", 8, 5)]
    [InlineData("a like 'x' like 'y'", "can't be chained", 11, 4)]
    [InlineData("@Timestamp like '2026%'", "@Timestamp isn't text", 11, 4)]
    [InlineData("@EventType ci_contains '1'", "@EventType isn't text", 11, 11)]
    [InlineData("@Id like 'x'", "@Id isn't text", 4, 4)]
    [InlineData("@Timestamp matches '1'", "@Timestamp isn't text", 11, 7)]
    [InlineData("a matches 5", "such as Path matches", 0, 11)]
    [InlineData("a matches '(?=x)'", "Lookahead isn't supported", 11, 3)]
    [InlineData("a matches '(a'", "Missing ')'", 11, 1)]
    [InlineData("a matches 'x{1001}'", "Bad repeat count", 12, 6)]
    [InlineData("a matches 'it''s(\\1)'", "Backreferences", 17, 2)]
    [InlineData("a matches \"x\"\"*+\"", "can't follow another repeat", 15, 1)]
    [InlineData("a in []", "Empty list", 5, 2)]
    [InlineData("a in [1", "Missing ']'", 5, 1)]
    [InlineData("a in [1 2]", "Expected a comma or ']'", 8, 1)]
    [InlineData("a in [1,]", "A list holds values", 8, 1)]
    [InlineData("a in [b]", "A list holds values", 6, 1)]
    [InlineData("a in [(1)]", "A list holds values", 6, 1)]
    [InlineData("a in [1,", "expected a value", 8, 0)]
    [InlineData("a in 1", "Expected '[' after in", 5, 1)]
    [InlineData("a not in 'x'", "Expected '[' after not in", 9, 3)]
    [InlineData("'x' in ['x']", "Put a property before in", 0, 6)]
    [InlineData("1 not in [1]", "Put a property before not in", 0, 8)]
    [InlineData("a = 1 in [1]", "can't be chained", 6, 2)]
    [InlineData("a in [1] not in [2]", "can't be chained", 9, 3)]
    [InlineData("a = [1]", "A list goes after in", 4, 1)]
    [InlineData("a not like 'x'", "Expected a comparison for a", 0, 1)]
    [InlineData("@Level in [3]", "@Level is text", 11, 1)]
    [InlineData("@Id in ['nope']", "Compare @Id with a UUID", 8, 6)]
    [InlineData("@Timestamp in ['10:00']", "Compare @Timestamp", 15, 7)]
    [InlineData("@EventType not in [1, 'x']", "@EventType is a number", 22, 3)]
    [InlineData("has()", "has() takes one property", 4, 1)]
    [InlineData("has('x')", "has() takes one property", 4, 3)]
    [InlineData("has(a b)", "expected ')'", 6, 1)]
    [InlineData("has(a", "Missing ')'", 3, 1)]
    [InlineData("has(", "expected a property inside has()", 4, 0)]
    [InlineData("has(a) = 1", "can't be chained", 7, 1)]
    [InlineData("@Level > 'warn'", "@Level > compares severity", 9, 6)]
    [InlineData("@Level <= 3", "@Level <= compares severity", 10, 1)]
    [InlineData("@EventType = '1'", "@EventType is a number", 13, 3)]
    [InlineData("@Id = 'nope'", "Compare @Id with a UUID", 6, 6)]
    [InlineData("@Id = 1", "Compare @Id with a UUID", 6, 1)]
    [InlineData("@Service = 1", "@Service is text", 11, 1)]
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
    [InlineData("`` = 1", "Empty property name", 0, 2)]
    [InlineData("`abc = 1", "Unterminated quoted name", 0, 8)]
    [InlineData("a.`b", "Unterminated quoted name", 2, 2)]
    [InlineData("`a\0b` = 1", "NUL", 2, 1)]
    [InlineData("a.1 = 2", "quote names like `http.method`", 1, 1)]
    [InlineData("`a`b = 1", "Expected a comparison for a", 0, 3)]
    [InlineData("@Resource = 'x'", "Name a resource attribute", 0, 9)]
    [InlineData("@Resource. = 'x'", "Expected a property name after '.'", 9, 1)]
    [InlineData("@Level.x = 'a'", "@Level has no keys", 0, 8)]
    [InlineData("a ! b", "Use !=", 2, 1)]
    [InlineData("a = 12abc", "Invalid number '12abc'", 4, 5)]
    [InlineData("a = 1.2.3", "Invalid number '1.2.3'", 4, 5)]
    [InlineData("a = 1e999", "too large", 4, 5)]
    [InlineData("a. = 1", "Expected a property name after '.'", 1, 1)]
    [InlineData("@ = 1", "built-in property name after '@'", 0, 1)]
    [InlineData("@Nope = 1", "Unknown built-in property @Nope", 0, 5)]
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
    public void Lists_are_limited_in_length()
    {
        var values = string.Join(",", Enumerable.Repeat("1", TqlParser.MaxListLength));
        var list = Assert.IsType<InList>(TqlParser.Parse($"a in [{values}]"));
        Assert.Equal(TqlParser.MaxListLength, list.Values.Count);

        var tql = $"a in [{values},2]";
        var error = Assert.Throws<TqlException>(() => TqlParser.Parse(tql));
        Assert.Contains($"over {TqlParser.MaxListLength}", error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(tql.Length - 2, 1), error.Span);
    }

    [Fact]
    public void List_nodes_carry_their_source_spans()
    {
        var list = Assert.IsType<InList>(TqlParser.Parse("x not in [ 'a', -2 ] "));

        Assert.Equal(new TextSpan(0, 20), list.Span);
        Assert.True(list.Negated);
        Assert.Equal([new TextSpan(11, 3), new TextSpan(16, 2)], list.Values.Select(v => v.Span));
        Assert.All(list.Comparisons, c => Assert.Equal(ComparisonOperator.Equal, c.Operator));
    }

    [Fact]
    public void Long_and_chains_within_the_length_limit_parse()
    {
        var tql = string.Join(" and ", Enumerable.Repeat("a = 1", TqlParser.MaxLength / 12));

        Assert.IsType<AndPredicate>(TqlParser.Parse(tql));
    }
}
