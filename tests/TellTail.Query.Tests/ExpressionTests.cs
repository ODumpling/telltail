using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>Arithmetic, comparisons of two values and <c>if</c>: parsing, errors and SQL on both dialects.</summary>
public sealed class ExpressionTests
{
    [Theory]
    [InlineData("Bytes / 1024 > 10", "((Bytes / 1024) > 10)")]
    [InlineData("a + b * c = 1", "((a + (b * c)) = 1)")]
    [InlineData("(a + b) * c = 1", "(((a + b) * c) = 1)")]
    [InlineData("a - b - c = 1", "(((a - b) - c) = 1)")]
    [InlineData("a / b % c = 1", "(((a / b) % c) = 1)")]
    [InlineData("a-1 = 0", "((a - 1) = 0)")]
    [InlineData("a = -b", "(a = (-b))")]
    [InlineData("-a * 2 > 1", "(((-a) * 2) > 1)")]
    [InlineData("- -a = 1", "((-(-a)) = 1)")]
    [InlineData("-(a + b) < 0", "((-(a + b)) < 0)")]
    [InlineData("10 < Bytes / 2", "(10 < (Bytes / 2))")]
    [InlineData("a + 1 > b + 2 and c = 1", "(((a + 1) > (b + 2)) and (c = 1))")]
    [InlineData("not a + 1 > 2", "(not ((a + 1) > 2))")]
    [InlineData("Retries > MaxRetries", "(Retries > MaxRetries)")]
    [InlineData("a = `b.c`", "(a = `b.c`)")]
    [InlineData("@Service = Service", "(@Service = Service)")]
    [InlineData("@Resource.service.name != @Service", "(@Resource.service.name != @Service)")]
    [InlineData("@EventType = Hash", "(@EventType = Hash)")]
    [InlineData("a + 1 = null", "((a + 1) = null)")]
    [InlineData("if a > 1 then 'big' else 'small' = Size", "((if (a > 1) then 'big' else 'small') = Size)")]
    [InlineData("(if @Level = 'Error' then 1 else 0) + x > 0", "(((if (@Level = 'Error') then 1 else 0) + x) > 0)")]
    [InlineData("if c = 1 then a else b + 1 > 2", "((if (c = 1) then a else (b + 1)) > 2)")]
    [InlineData("IF 'timeout' THEN 1 ELSE 2 = x", "((if (@Message ci_contains 'timeout') then 1 else 2) = x)")]
    [InlineData("if not a = 1 then 1 else 0 = b", "((if (not (a = 1)) then 1 else 0) = b)")]
    [InlineData("if (a = 1 or b = 2) then x else null > 3", "((if ((a = 1) or (b = 2)) then x else null) > 3)")]
    [InlineData("if a = 1 then if b = 2 then 1 else 2 else 3 = c", "((if (a = 1) then (if (b = 2) then 1 else 2) else 3) = c)")]
    [InlineData("if = 1", "(`if` = 1)")]
    [InlineData("if in [1]", "(`if` in [1])")]
    [InlineData("`if` - 1 = 0", "((`if` - 1) = 0)")]
    [InlineData("if -a > 1 then 1 else 0 = b", "((if ((-a) > 1) then 1 else 0) = b)")]
    [InlineData("if -1 < a then 1 else 0 = b", "((if (a > -1) then 1 else 0) = b)")]
    [InlineData("then = 1 and else = 2", "((then = 1) and (else = 2))")]
    [InlineData("if a = 1 then true else false = Flag", "((if (a = 1) then true else false) = Flag)")]
    public void Parses_expressions(string tql, string expected) => Assert.Equal(expected, TqlParser.Parse(tql).ToString());

    [Theory]
    [InlineData("a + 'x' = 1", "+ works on numbers; 'x' is text", 4, 3)]
    [InlineData("@Service * 2 > 1", "* works on numbers; @Service is text", 0, 8)]
    [InlineData("@Resource.x + 1 > 1", "+ works on numbers; @Resource.x is text", 0, 11)]
    [InlineData("-@Service = 1", "- works on numbers", 1, 8)]
    [InlineData("a + null = 1", "+ on null is always null", 4, 4)]
    [InlineData("a + true = 1", "true is a boolean", 4, 4)]
    [InlineData("@Timestamp + 1 > 0", "@Timestamp can only be compared with a date/time string", 0, 10)]
    [InlineData("@Id = Other", "@Id can only be compared with a UUID string", 0, 3)]
    [InlineData("a + 1", "Expected a condition", 0, 5)]
    [InlineData("a + (b = 1) > 0", "+ works on numbers, not conditions", 5, 5)]
    [InlineData("a + 1 > 'x'", "a + 1 is a number and 'x' is text, so they can't be compared", 0, 11)]
    [InlineData("a + 1 = true", "Booleans can only be compared", 0, 12)]
    [InlineData("@Service > 1 + 1", "@Service is text and 1 + 1 is a number", 0, 16)]
    [InlineData("@Level > Other", "@Level > compares severity", 7, 1)]
    [InlineData("if a = 1 then @Level else 'x' > b", "@Level > compares severity", 30, 1)]
    [InlineData("a + 1 > null", "null can only be compared with = or !=", 6, 1)]
    [InlineData("1 + 1 = 2", "", -1, 0)] // constants are allowed
    [InlineData("if a = 1 then 'x' else 2 = b", "different types (text and a number)", 14, 10)]
    [InlineData("if a = 1 then x else y = z", "Can't tell whether this if gives", 0, 22)]
    [InlineData("if a = 1 then x else y = null", "Can't tell whether this if gives", 0, 22)]
    [InlineData("if a then 1 else 0 = b", "Expected a comparison for a", 3, 1)]
    [InlineData("if a = 1 1 else 0 = b", "Expected and/or or then", 9, 1)]
    [InlineData("if a = 1 then 1 = b", "Expected else", 16, 1)]
    [InlineData("if a = 1 then", "expected a value", 13, 0)]
    [InlineData("if a = 1 then (b = 1) else 0 = c", "Expected a value here, not a condition", 15, 5)]
    [InlineData("if a = 1 then 1 else 0", "Expected a condition", 0, 22)]
    [InlineData("a + 1 like 'x'", "Put a property before like", 0, 14)]
    [InlineData("a * 2 in [1]", "Put a property before in", 0, 8)]
    [InlineData("a = -", "expected a value after '-'", 5, 0)]
    [InlineData("a + 1 > 2 > 3", "can't be chained", 10, 1)]
    public void Reports_expression_errors(string tql, string message, int start, int length)
    {
        if (start < 0)
        {
            TqlParser.Parse(tql);
            return;
        }

        var error = Assert.Throws<TqlException>(() => TqlParser.Parse(tql));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(start, length), error.Span);
    }

    [Theory]
    [InlineData("select sum(Bytes / 1024)", "select sum(Bytes / 1024)")]
    [InlineData("select sum(if @Level = 'Error' then 1 else 0), count(*)", "select sum(if (@Level = 'Error') then 1 else 0), count(*)")]
    [InlineData("select avg(a+b), max(-a), percentile(a * 2, 50)", "select avg(a + b), max(-a), percentile(a * 2, 50)")]
    [InlineData("select sum(if a > 0 then a else b)", "select sum(if (a > 0) then a else b)")]
    [InlineData("select count(a + 1), count(distinct if a > 1 then 'x' else 'y')", "select count(a + 1), count(distinct if (a > 1) then 'x' else 'y')")]
    [InlineData("select count(*) group by Bytes / 1024, if Code >= 500 then 'error' else 'ok'", "select count(*) group by Bytes / 1024, if (Code >= 500) then 'error' else 'ok'")]
    [InlineData("select count(*) where a + 1 > b group by (a)", "select count(*) where ((a + 1) > b) group by a")]
    [InlineData("select sum((a))", "select sum(a)")]
    [InlineData("select count(`distinct` + 1), count(distinct `distinct` * 2)", "select count(`distinct` + 1), count(distinct distinct * 2)")]
    [InlineData("select count((distinct + 1) * 2)", "select count((distinct + 1) * 2)")]
    public void Parses_expressions_in_aggregates_and_group_by(string tql, string canonical)
    {
        Assert.Equal(canonical, TqlParser.ParseAggregate(tql).ToString());
        Assert.Equal(canonical, TqlParser.ParseAggregate(canonical).ToString());
    }

    [Fact]
    public void Expression_columns_are_typed_and_named_by_their_text()
    {
        var query = TqlParser.ParseAggregate("select sum(Bytes / 1024) group by Bytes % 2, if a = 1 then 'x' else @Service");

        Assert.Equal(
            [
                new ResultColumn("Bytes % 2", ColumnType.Number, ColumnKind.Group),
                new ResultColumn("if (a = 1) then 'x' else @Service", ColumnType.String, ColumnKind.Group),
                new ResultColumn("sum(Bytes / 1024)", ColumnType.Number, ColumnKind.Aggregate),
            ],
            query.Columns);
    }

    [Theory]
    [InlineData("select sum(1)", "sum() takes a property or an expression such as Bytes / 1024, not a value", 11, 1)]
    [InlineData("select sum((a > 1))", "not a condition", 12, 5)]
    [InlineData("select sum(a > 1)", "Expected ')' to close sum(; to aggregate a condition, use if ... then 1 else 0.", 13, 1)]
    [InlineData("select sum(if a = 1 then 'x' else 'y')", "sum() works on numbers", 11, 26)]
    [InlineData("select sum(@EventType + 1)", "", -1, 0)]
    [InlineData("select count(if a = 1 then x else y)", "Can't tell whether this if gives", 13, 22)]
    [InlineData("select count(if a = 1 then true else false)", "count() takes a number or text expression; this one is a boolean", 13, 29)]
    [InlineData("select count(*) group by if a = 1 then x else y", "Can't tell whether this if gives", 25, 22)]
    [InlineData("select count(*) group by 1 + 1", "", -1, 0)]
    [InlineData("select count(*) group by (a > 1)", "Group by time(...) or a property or expression", 26, 5)]
    [InlineData("select sum(a + b), sum(a+b)", "sum(a + b) is listed twice", 19, 8)]
    public void Reports_aggregate_expression_errors(string tql, string message, int start, int length)
    {
        if (start < 0)
        {
            TqlParser.ParseAggregate(tql);
            return;
        }

        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(tql));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(start, length), error.Span);
    }

    [Fact]
    public void Expression_depth_is_limited()
    {
        var chain = string.Join(" + ", Enumerable.Repeat("a", TqlParser.MaxDepth + 1)) + " > 0";
        Assert.IsType<ValueComparison>(TqlParser.Parse(chain));
        var conditions = "a";
        for (var i = 0; i < TqlParser.MaxDepth; i++)
        {
            conditions = $"if {conditions} > 0 then a else 0";
        }

        Assert.IsType<ValueComparison>(TqlParser.Parse(conditions + " = 1"));

        foreach (var tql in new[]
        {
            string.Join(" + ", Enumerable.Repeat("a", TqlParser.MaxDepth + 2)) + " > 0",
            $"if {conditions} > 0 then 1 else 0 = 1",
            string.Concat(Enumerable.Repeat("-", TqlParser.MaxDepth + 1)) + "a = 1",
            string.Concat(Enumerable.Repeat("1 / (", TqlParser.MaxDepth + 1)) + "a" + new string(')', TqlParser.MaxDepth + 1) + " = 1",
        })
        {
            Assert.Contains("nested too deeply", Assert.Throws<TqlException>(() => TqlParser.Parse(tql)).Message, StringComparison.Ordinal);
        }
    }

    private const string Num = "CASE WHEN json_type(attributes, $tqlP) IN ('BIGINT', 'UBIGINT', 'DOUBLE') THEN CAST(json_extract_string(attributes, $tqlP) AS DOUBLE) END";
    private const string Str = "CASE WHEN json_type(attributes, $tqlP) = 'VARCHAR' THEN json_extract_string(attributes, $tqlP) END";
    private const string Bool = "CASE WHEN json_type(attributes, $tqlP) = 'BOOLEAN' THEN CAST(json_extract_string(attributes, $tqlP) AS BOOLEAN) END";

    private static string N(int p) => Num.Replace("tqlP", $"tql{p}");

    private static string S(int p) => Str.Replace("tqlP", $"tql{p}");

    private static string B(int p) => Bool.Replace("tqlP", $"tql{p}");

    private static string D(int p) => $"CAST($tql{p} AS DOUBLE)";

    private static string NaN(string x) => $"list_filter([{x}], lambda v: NOT isnan(v))[1]";

    private static string Rem(string l, string r) => $"list_transform([[{l}, {r}]], lambda p: p[1] - p[2] * trunc(p[1] / p[2]))[1]";

    private static string Fin(string x) => $"list_filter([{x}], lambda v: isfinite(v))[1]";

    private static string NonZero(string x) => $"list_filter([{x}], lambda v: v <> 0)[1]";

    public static TheoryData<string, string, object[]> DuckDb => new()
    {
        { "Bytes / 1024 > 10", $"coalesce(({N(0)} / {D(1)}) > {D(2)}, false)", ["/Bytes", 1024.0, 10.0] },
        { "a / b = 1", $"coalesce({NaN($"({N(0)} / {NonZero(N(1))})")} = {D(2)}, false)", ["/a", "/b", 1.0] },
        { "a % 0 = 1", $"coalesce({NaN(Rem(N(0), D(1)))} = {D(2)}, false)", ["/a", 0.0, 1.0] },
        { "@EventType % 2 = 1", $"coalesce({Rem("CAST(template_hash AS DOUBLE)", D(0))} = {D(1)}, false)", [2.0, 1.0] },
        { "a * 2 > 1", $"coalesce(({N(0)} * {D(1)}) > {D(2)}, false)", ["/a", 2.0, 1.0] },
        { "a * 0 > 1", $"coalesce({NaN($"({N(0)} * {D(1)})")} > {D(2)}, false)", ["/a", 0.0, 1.0] },
        { "a - b > 1", $"coalesce({NaN($"({N(0)} - {N(1)})")} > {D(2)}, false)", ["/a", "/b", 1.0] },
        { "-a > 1", $"coalesce((- {N(0)}) > {D(1)}, false)", ["/a", 1.0] },
        { "a = -b", $"coalesce({N(0)} = (- {N(1)}), false)", ["/a", "/b"] },
        { "@EventType + 1 = 2", $"coalesce((CAST(template_hash AS DOUBLE) + {D(0)}) = {D(1)}, false)", [1.0, 2.0] },
        {
            "Retries > MaxRetries",
            $"(coalesce({S(0)} > {S(1)}, false) OR coalesce({N(2)} > {N(3)}, false))",
            ["/Retries", "/MaxRetries", "/Retries", "/MaxRetries"]
        },
        {
            "a = b",
            $"(coalesce({S(0)} = {S(1)}, false) OR coalesce({N(2)} = {N(3)}, false) OR coalesce({B(4)} = {B(5)}, false))",
            ["/a", "/b", "/a", "/b", "/a", "/b"]
        },
        { "a != b + 1", $"(NOT coalesce({N(0)} = ({N(1)} + {D(2)}), false))", ["/a", "/b", 1.0] },
        { "@Service = Service", $"coalesce(service = {S(0)}, false)", ["/Service"] },
        { "@Resource.x = @Service", "coalesce(map_extract_value(resource, $tql0) = service, false)", ["x"] },
        { "a + 1 = null", $"(({N(0)} + {D(1)}) IS NULL)", ["/a", 1.0] },
        {
            "if @Level = 'Error' then 'bad' else 'ok' = Status",
            $"coalesce(CASE WHEN (level = $tql0) THEN $tql1 ELSE $tql2 END = {S(3)}, false)",
            ["Error", "bad", "ok", "/Status"]
        },
        {
            "if a > 0 then a else null > 1",
            $"coalesce(CASE WHEN coalesce({N(0)} > $tql1, false) THEN {N(2)} ELSE NULL END > {D(3)}, false)",
            ["/a", 0.0, "/a", 1.0]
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

    private const string ChRaw = "arrayFold((acc, k) -> if(JSONType(acc) = 'Array', if(match(k, '^(0|[1-9][0-9]{0,9})$') AND toInt64OrZero(k) < 2147483647, JSONExtractRaw(acc, toInt64OrZero(k) + 1), ''), JSONExtractRaw(acc, k)), JSONExtract({tql0:String}, 'Array(String)'), attributes)";

    [Fact]
    public void Translates_to_clickhouse()
    {
        var number = $"multiIf(JSONType({ChRaw}) IN ('Int64', 'UInt64', 'Double'), JSONExtractFloat({ChRaw}), JSONType({ChRaw}) = 'Null' AND match({ChRaw}, '^-?[0-9]+$'), toFloat64OrNull({ChRaw}), NULL)";

        var result = SqlTranslator.Translate(TqlParser.Parse("a / b % 2 > 1"), ClickHouseDialect.Instance);

        Assert.Equal(
            $"coalesce(arrayFilter(v -> NOT isNaN(v), [toNullable(arrayMap((a, b) -> a - b * trunc(a / b), [toNullable(({number} / nullIf({number.Replace("tql0", "tql1")}, 0)))], [toNullable(toFloat64({{tql2:Float64}}))])[1])])[1] > toFloat64({{tql3:Float64}}), false)",
            result.Sql);
        Assert.Equal(["[\"a\"]", "[\"b\"]", 2.0, 1.0], result.Parameters.Select(p => p.Value));
    }

    [Fact]
    public void Aggregates_and_group_keys_translate_expressions()
    {
        var result = SqlTranslator.TranslateAggregate(
            TqlParser.ParseAggregate("select sum(if @Level = 'Error' then 1 else 0), count(distinct a * 2) group by Bytes / 1024"),
            DuckDbDialect.Instance, "events", [], "$limit");

        Assert.Equal(
            $"SELECT ({Fin($"({N(0)} / {D(1)})")} + 0) AS g0, sum(CASE WHEN (level = $tql2) THEN {D(3)} ELSE {D(4)} END) AS a0, "
            + $"count(DISTINCT ({Fin($"({N(5)} * {D(6)})")} + 0)) AS a1 FROM events GROUP BY g0 ORDER BY list_filter([CAST(a0 AS DOUBLE)], lambda v: isfinite(v))[1] DESC NULLS LAST, g0 ASC NULLS LAST LIMIT $limit",
            result.Sql);
        Assert.Equal(["/Bytes", 1024.0, "Error", 1.0, 0.0, "/a", 2.0], result.Parameters.Select(p => p.Value));
    }

    [Theory]
    [InlineData("a + 1 > 2")]
    [InlineData("a = b")]
    [InlineData("if a > 1 then 'x' else 'y' = b")]
    [InlineData("a / b != c % d")]
    [InlineData("`if` - 1 > 0")]
    [InlineData("-(5) = a")]
    [InlineData("- -a = -(-(5))")]
    [InlineData("if -a > 0 then -a else a > 1")]
    public void Expressions_print_back_to_the_same_tree(string tql)
    {
        var parsed = TqlParser.Parse(tql);

        Assert.Equal(parsed.ToString(), TqlParser.Parse(parsed.ToString()!).ToString());
    }
}
