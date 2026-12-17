using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>String and date functions, <c>typeof</c> and <c>now()</c>: parsing, errors and SQL on both dialects.</summary>
public sealed class FunctionTests
{
    [Theory]
    [InlineData("starts_with(Path, '/api')", "starts_with(Path, '/api')")]
    [InlineData("not ends_with(@Message, 'x') and a = 1", "((not ends_with(@Message, 'x')) and (a = 1))")]
    [InlineData("starts_with('/api/users', Path)", "starts_with('/api/users', Path)")]
    [InlineData("lower(@Level) = 'error'", "(lower(@Level) = 'error')")]
    [InlineData("UPPER(a) = b", "(upper(a) = b)")]
    [InlineData("length(@Message) > 10", "(length(@Message) > 10)")]
    [InlineData("10 < length(@Message)", "(10 < length(@Message))")]
    [InlineData("substring(Path, 0, 4) = '/api'", "(substring(Path, 0, 4) = '/api')")]
    [InlineData("substring(Path, 1) = 'api'", "(substring(Path, 1) = 'api')")]
    [InlineData("index_of(Path, '/') = -1", "(index_of(Path, '/') = -1)")]
    [InlineData("hour_of_day(@Timestamp) >= 9", "(hour_of_day(@Timestamp) >= 9)")]
    [InlineData("day_of_week(@Timestamp) % 6 = 0", "((day_of_week(@Timestamp) % 6) = 0)")]
    [InlineData("typeof(Elapsed) = 'number'", "(typeof(Elapsed) = 'number')")]
    [InlineData("typeof(a.b) = null", "(typeof(a.b) = null)")]
    [InlineData("length(lower(if a = 1 then b else 'x')) = 1", "(length(lower(if (a = 1) then b else 'x')) = 1)")]
    [InlineData("@Timestamp > now()", "(@Timestamp > now())")]
    [InlineData("@Timestamp > now() - 1h", "(@Timestamp > (now() - 1h))")]
    [InlineData("@Timestamp >= now() - 90m + 30s", "(@Timestamp >= (now() - 5370s))")]
    [InlineData("now() - 7d < @Timestamp", "(@Timestamp > (now() - 7d))")]
    [InlineData("@Timestamp < (now() + 24h)", "(@Timestamp < (now() + 1d))")]
    [InlineData("@Timestamp > now() - 1d + 1d", "(@Timestamp > now())")]
    [InlineData("to_number(Code) > 5", "(to_number(Code) > 5)")]
    [InlineData("To_Number(extract(@Message, '(\\d+)')) * 2 = 4", "((to_number(extract(@Message, '(\\d+)')) * 2) = 4)")]

    // Without '(' a function's name is an attribute.
    [InlineData("length = 1 and lower = 'x'", "((length = 1) and (lower = 'x'))")]
    public void Parses_functions(string tql, string expected)
    {
        Assert.Equal(expected, TqlParser.Parse(tql).ToString());
        Assert.Equal(expected, TqlParser.Parse(expected).ToString());
    }

    [Theory]
    [InlineData("foo(a) = 1", "Unknown function foo(); use one of has(), starts_with(), ends_with(), lower()", 0, 3)]
    [InlineData("lower(a, b) = 'x'", "lower() takes one argument, such as lower(@Message)", 0, 11)]
    [InlineData("lower() = 'x'", "lower() takes one argument", 0, 7)]
    [InlineData("starts_with(a)", "starts_with() takes two arguments", 0, 14)]
    [InlineData("substring(a) = 'x'", "substring() takes 2 or 3 arguments", 0, 12)]
    [InlineData("lower(5) = '5'", "lower() works on text; 5 is a number", 6, 1)]
    [InlineData("length(a + 1) = 1", "length() works on text; a + 1 is a number", 7, 5)]
    [InlineData("lower(null) = 'x'", "lower() on null is always null", 6, 4)]
    [InlineData("lower(a = 1) = 'x'", "lower() takes text, not a condition", 6, 5)]
    [InlineData("length(a)", "Expected a condition", 0, 9)]
    [InlineData("substring(a, -1) = 'x'", "whole numbers from 0", 13, 2)]
    [InlineData("substring(a, 1.5) = 'x'", "whole numbers from 0", 13, 3)]
    [InlineData("substring(a, b) = 'x'", "whole numbers from 0", 13, 1)]
    [InlineData("substring(a, 0, 3000000000) = 'x'", "whole numbers from 0", 16, 10)]
    [InlineData("hour_of_day(a) = 1", "hour_of_day() takes @Timestamp", 12, 1)]
    [InlineData("typeof(@Level) = 'string'", "typeof() takes an attribute", 7, 6)]
    [InlineData("lower(@Timestamp) = 'x'", "@Timestamp can only be compared", 6, 10)]
    [InlineData("lower(@Message) like 'x%'", "Put a property before like", 0, 25)]
    [InlineData("lower(a", "Missing ')'", 5, 1)]
    [InlineData("lower(a b) = 'x'", "Expected a comma or ')'", 8, 1)]
    [InlineData("lower(", "expected an argument of lower()", 6, 0)]
    [InlineData("now() = a", "now() can only be compared with @Timestamp", 0, 5)]
    [InlineData("@Level = now()", "now() can only be compared with @Timestamp", 9, 5)]
    [InlineData("length(a) = now()", "now() can only be compared with @Timestamp", 12, 5)]
    [InlineData("@Timestamp > now(1)", "now() takes no arguments", 13, 6)]
    [InlineData("@Timestamp > now() * 2", "now() takes + or - a duration", 19, 1)]
    [InlineData("@Timestamp > 2 - now()", "now() takes + or - a duration", 15, 1)]
    [InlineData("@Timestamp > 1h", "A duration such as 1h goes after now()", 13, 2)]
    [InlineData("a > 1h", "A duration such as 1h goes after now()", 4, 2)]
    [InlineData("a + 1h > 1", "A duration such as 1h goes after now()", 4, 2)]
    [InlineData("@Timestamp > now() - -1h", "A duration such as 1h goes after now()", 22, 2)]
    [InlineData("@Timestamp > now() - 36526d", "now() is offset by at most 36525d", 13, 14)]
    [InlineData("@Timestamp > now() - 99999999999999999d", "now() is offset by at most 36525d", 13, 26)]
    [InlineData("starts_with(a, 'x') = true", "starts_with() is a condition, not a value", 20, 1)]
    [InlineData("ends_with(a, 'x') in [1]", "ends_with() is a condition, not a value", 18, 2)]
    [InlineData("`lower`(a) = 'x'", "Expected a comparison for lower", 0, 7)]
    [InlineData("if a = 1 then now() else now() = b", "now() can only be compared with @Timestamp", 14, 5)]
    [InlineData("to_number(5) = 5", "to_number() works on text; 5 is a number", 10, 1)]
    [InlineData("to_number(a)", "Expected a condition", 0, 12)]
    [InlineData("to_number(a) = '5'", "to_number(a) is a number and '5' is text", 0, 18)]
    public void Reports_function_errors(string tql, string message, int start, int length)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.Parse(tql));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(start, length), error.Span);
    }

    [Fact]
    public void Function_calls_count_toward_the_nesting_limit()
    {
        var deep = string.Concat(Enumerable.Repeat("lower(", TqlParser.MaxDepth + 1)) + "a" + new string(')', TqlParser.MaxDepth + 1) + " = 'x'";

        Assert.Contains("nested too deeply", Assert.Throws<TqlException>(() => TqlParser.Parse(deep)).Message, StringComparison.Ordinal);
    }

    public static TheoryData<string, string, object[]> DuckDb => new()
    {
        {
            "starts_with(@Message, 'GET ')",
            "coalesce(starts_with(message, $tql0), false)",
            ["GET "]
        },
        {
            "ends_with(lower(@Service), 'api')",
            "coalesce(suffix(lower(service), $tql0), false)",
            ["api"]
        },
        {
            "length(@Message) > 3",
            "coalesce(CAST(length(message) AS DOUBLE) > CAST($tql0 AS DOUBLE), false)",
            [3.0]
        },
        {
            "substring(@Message, 0, 4) = upper(@Level)",
            "coalesce(substring(message, $tql0, $tql1) = upper(level), false)",
            [1L, 4L]
        },
        {
            "index_of(@Message, 'x') = 0",
            "coalesce(CAST(instr(message, $tql0) - 1 AS DOUBLE) = CAST($tql1 AS DOUBLE), false)",
            ["x", 0.0]
        },
        {
            "hour_of_day(@Timestamp) = 9",
            "coalesce(CAST((epoch_us(timestamp) % 86400000000 + 86400000000) % 86400000000 // 3600000000 AS DOUBLE) = CAST($tql0 AS DOUBLE), false)",
            [9.0]
        },
        {
            "typeof(a.b) = 'array'",
            "coalesce(CASE json_type(attributes, $tql0) WHEN 'VARCHAR' THEN 'string' WHEN 'BIGINT' THEN 'number' WHEN 'UBIGINT' THEN 'number' "
            + "WHEN 'HUGEINT' THEN 'number' WHEN 'DOUBLE' THEN 'number' WHEN 'BOOLEAN' THEN 'boolean' WHEN 'NULL' THEN 'null' "
            + "WHEN 'OBJECT' THEN 'object' WHEN 'ARRAY' THEN 'array' END = $tql1, false)",
            ["/a/b", "array"]
        },
    };

    [Theory]
    [MemberData(nameof(DuckDb))]
    public void Translates_to_duckdb(string tql, string sql, object[] values)
    {
        var result = SqlTranslator.Translate(TqlParser.Parse(tql), DuckDbDialect.Instance);

        Assert.Equal(sql, result.Sql);
        Assert.Equal(values, result.Parameters.Select(p => p.Value));
    }

    [Fact]
    public void Translates_to_clickhouse()
    {
        var result = SqlTranslator.Translate(
            TqlParser.Parse("starts_with(upper(@Message), 'GET') and substring(@Service, 1) = 'pi' and day_of_week(@Timestamp) = index_of(@Level, 'r')"),
            ClickHouseDialect.Instance);

        Assert.Equal(
            "(coalesce(startsWith(upperUTF8(message), {tql0:String}), false) AND coalesce(substringUTF8(service, {tql1:Int64}) = {tql2:String}, false) "
            + "AND coalesce(toFloat64(toDayOfWeek(timestamp) % 7) = (toFloat64(positionUTF8(level, {tql3:String})) - 1), false))",
            result.Sql);
        Assert.Equal(["GET", 2L, "pi", "r"], result.Parameters.Select(p => p.Value));
    }

    [Fact]
    public void To_number_reads_the_whole_text_as_a_number_on_both_dialects()
    {
        var query = TqlParser.Parse("to_number(@Message) > 1");
        Assert.Equal(
            "coalesce(list_filter([CASE WHEN regexp_full_match(message, '-?[0-9]+([.][0-9]+)?([eE][+-]?[0-9]+)?') THEN TRY_CAST(message AS DOUBLE) END], lambda v: isfinite(v))[1] "
            + "> CAST($tql0 AS DOUBLE), false)",
            SqlTranslator.Translate(query, DuckDbDialect.Instance).Sql);
        Assert.Equal(
            "coalesce(arrayFilter(v -> isFinite(v), [toNullable(if(match(message, '^-?[0-9]+([.][0-9]+)?([eE][+-]?[0-9]+)?$'), toFloat64OrNull(replaceRegexpOne(replaceRegexpOne(message, '^(-?)0+([0-9])', '\\\\1\\\\2'), '([eE][+-]?)0+([0-9])', '\\\\1\\\\2')), NULL))])[1] "
            + "> toFloat64({tql0:Float64}), false)",
            SqlTranslator.Translate(query, ClickHouseDialect.Instance).Sql);
    }

    [Theory]
    [InlineData("42", 42.0)]
    [InlineData("-1.5e3", -1500.0)]
    [InlineData("1E+2", 100.0)]
    [InlineData("2e-1", 0.2)]
    [InlineData("007", 7.0)]
    [InlineData("0.1", 0.1)]
    [InlineData("9007199254740993", 9007199254740992.0)]
    [InlineData(" 42", null)]
    [InlineData("42 ", null)]
    [InlineData("+1", null)]
    [InlineData(".5", null)]
    [InlineData("5.", null)]
    [InlineData("1e", null)]
    [InlineData("0x1F", null)]
    [InlineData("1_000", null)]
    [InlineData("1,5", null)]
    [InlineData("inf", null)]
    [InlineData("NaN", null)]
    [InlineData("1e999", null)]
    [InlineData("\u0661\u0662", null)]
    [InlineData("4\n", null)]
    [InlineData("", null)]
    public void To_number_in_memory(string text, double? number) => Assert.Equal(number, TqlNumber.Parse(text));

    [Fact]
    public void Now_is_bound_as_the_time_the_query_is_translated_at()
    {
        var now = DateTimeOffset.Parse("2026-12-05T12:00:00Z");

        var duck = SqlTranslator.Translate(TqlParser.Parse("@Timestamp > now() - 1h"), DuckDbDialect.Instance, now: now);
        var clickHouse = SqlTranslator.Translate(TqlParser.Parse("@Timestamp <= now()"), ClickHouseDialect.Instance, now: now);
        var spans = SqlTranslator.Translate(TqlParser.Parse("@Timestamp > now() - 1d", TqlTarget.Spans), DuckDbDialect.Instance, target: TqlTarget.Spans, now: now);

        Assert.Equal("(timestamp > $tql0)", duck.Sql);
        Assert.Equal([now.AddHours(-1)], duck.Parameters.Select(p => p.Value));
        Assert.Equal("(timestamp <= {tql0:DateTime64(9, 'UTC')})", clickHouse.Sql);
        Assert.Equal([now], clickHouse.Parameters.Select(p => p.Value));
        Assert.Equal("(start > $tql0)", spans.Sql);
        Assert.Equal([now.AddDays(-1)], spans.Parameters.Select(p => p.Value));
    }

    [Fact]
    public void ClickHouse_keeps_times_outside_its_partition_dates_out_of_pruning()
    {
        string Sql(string filter) => SqlTranslator.Translate(TqlParser.Parse(filter), ClickHouseDialect.Instance, now: DateTimeOffset.Parse("2026-12-05T12:00:00Z")).Sql;

        Assert.Equal("(timestamp > {tql0:DateTime64(9, 'UTC')})", Sql("@Timestamp > now() - 1h"));
        Assert.Equal("(timestamp > identity({tql0:DateTime64(9, 'UTC')}))", Sql("@Timestamp > now() - 36525d"));
        Assert.Equal("(timestamp < identity({tql0:DateTime64(9, 'UTC')}))", Sql("@Timestamp < '1969-12-31T23:59:59Z'"));
        Assert.Equal("(timestamp >= {tql0:DateTime64(9, 'UTC')})", Sql("@Timestamp >= '1970-01-01T00:00:00Z'"));
        Assert.Equal("(timestamp < identity({tql0:DateTime64(9, 'UTC')}))", Sql("@Timestamp < '2149-06-07T00:00:00Z'"));
        Assert.Equal("(timestamp < {tql0:DateTime64(9, 'UTC')})", Sql("@Timestamp < '2149-06-06T23:59:59Z'"));
        Assert.Equal("(timestamp > $tql0)", SqlTranslator.Translate(TqlParser.Parse("@Timestamp > '1950-01-01T00:00:00Z'"), DuckDbDialect.Instance).Sql);
    }

    [Fact]
    public void Groups_by_functions()
    {
        var result = SqlTranslator.TranslateAggregate(
            TqlParser.ParseAggregate("select count(distinct lower(@Message)) group by hour_of_day(@Timestamp), typeof(a)"),
            ClickHouseDialect.Instance, "events", [], "{limit:UInt32}");

        Assert.StartsWith(
            "SELECT (arrayFilter(v -> isFinite(v), [toNullable(toFloat64(toHour(timestamp)))])[1] + 0) AS g0, arrayMap(tql_r -> multiIf(tql_r = '', NULL, ",
            result.Sql,
            StringComparison.Ordinal);
        Assert.Contains("AS g1, count(DISTINCT lowerUTF8(replaceAll(replaceAll(message, 'İ', 'I'), 'Σ', 'σ'))) AS a0", result.Sql, StringComparison.Ordinal);
        Assert.Equal("select count(distinct lower(@Message)) group by hour_of_day(@Timestamp), typeof(a)", TqlParser.ParseAggregate("select count(distinct lower(@Message)) group by hour_of_day(@Timestamp), typeof(a)").ToString());
    }
}
