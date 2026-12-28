using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>Golden tests: TQL → ClickHouse SQL + parameters (run for real by the ClickHouse integration tests).</summary>
public sealed class ClickHouseTranslatorTests
{
    // Each step's JSON with a fraction on the whole doubles ClickHouse writes as digits it can't read back (#218).
    internal const string Repair = """if(match(tql_x, '^[\\[{]') AND match(tql_x, '[:,\\[](?:-[0-9]{19}|[0-9]{20})'), arrayStringConcat(arrayMap(tql_t -> if(match(tql_t, '^-?[0-9]{19,}$') AND """
        + """isNull(if(startsWith(tql_t, '-'), toString(toInt64OrNull(tql_t)), toString(toUInt64OrNull(tql_t)))), concat(tql_t, '.0'), tql_t), """
        + """extractAll(tql_x, '"(?:[^"\\\\]|\\\\.)*"|-?[0-9][0-9.eE+-]*|[^"0-9-]+'))), tql_x)""";
    internal const string Raw = "arrayFold((acc, k) -> arrayMap(tql_x -> " + Repair + ", [if(JSONType(acc) = 'Array', if(match(k, '^(0|[1-9][0-9]{0,9})$') AND toInt64OrZero(k) < 2147483647, "
        + "JSONExtractRaw(acc, toInt64OrZero(k) + 1), ''), JSONExtractRaw(acc, k))])[1], JSONExtract({tql0:String}, 'Array(String)'), attributes)";
    // A value read once (tql_r) from the walk.
    private const string Num = "arrayMap(tql_r -> multiIf(JSONType(tql_r) IN ('Int64', 'UInt64', 'Double'), JSONExtractFloat(tql_r), "
        + "JSONType(tql_r) NOT IN ('Int64', 'UInt64') AND match(tql_r, '^-?[0-9]+$'), toFloat64OrNull(tql_r), NULL), [" + Raw + "])[1]";
    private const string IsNull = "arrayMap(tql_r -> JSONType(tql_r) = 'Null' AND NOT match(tql_r, '^-?[0-9]+$'), [" + Raw + "])[1]";
    // The leaf's text, and its type read from the column (JSONExtractRaw writes a whole double without its decimal
    // point) with the position of each key's value in its parent, from one walk of the path.
    private const string Walk = "arrayFold((acc, k) -> (arrayMap(tql_x -> " + Repair + ", [if(JSONType(acc.1) = 'Array', if(match(k, '^(0|[1-9][0-9]{0,9})$') AND toInt64OrZero(k) < 2147483647, "
        + "JSONExtractRaw(acc.1, toInt64OrZero(k) + 1), ''), JSONExtractRaw(acc.1, k))])[1], arrayPushBack(acc.2, multiIf(JSONType(acc.1) = 'Array', "
        + "if(match(k, '^(0|[1-9][0-9]{0,9})$') AND toInt64OrZero(k) < 2147483647, toInt64OrZero(k) + 1, 0), JSONType(acc.1) = 'Object', "
        + "toInt64(indexOf(JSONExtractKeys(acc.1), k)), 0))), JSONExtract({tql0:String}, 'Array(String)'), (attributes, emptyArrayInt64()))";
    // The walk as (the leaf's text, its exact integer or NULL), for a value read exactly and as a double (ReadEach).
    private const string Exact = "arrayMap(t -> (tupleElement(t, 1), if(if(has(tupleElement(t, 2), 0), '', toString(JSONType(attributes, tupleElement(t, 2)[1]))) IN ('Int64', 'UInt64'), "
        + $"toInt128OrNull(tupleElement(t, 1)), NULL)), [{Walk}])[1]";
    private const string IndexExact = "arrayMap(t -> (tupleElement(t, 1), if(if(has(tupleElement(t, 2), 0), '', toString(JSONType(attributes, tupleElement(t, 2)[1], tupleElement(t, 2)[2]))) "
        + $"IN ('Int64', 'UInt64'), toInt128OrNull(tupleElement(t, 1)), NULL)), [{Walk}])[1]";
    private const string Str = "arrayMap(tql_r -> if(JSONType(tql_r) = 'String' AND startsWith(tql_r, '\"'), JSONExtractString(tql_r), NULL), [" + Raw + "])[1]";
    private const string Bool = "arrayMap(tql_r -> if(JSONType(tql_r) = 'Bool', JSONExtractBool(tql_r) = 1, NULL), [" + Raw + "])[1]";

    // A value read once for a whole comparison (ReadEach), as v: the raw text, or tupleElement(v, 1) of an exact read.
    private static string StrOf(string v) => $"if(JSONType({v}) = 'String' AND startsWith({v}, '\"'), JSONExtractString({v}), NULL)";
    private static string NumOf(string v) =>
        $"multiIf(JSONType({v}) IN ('Int64', 'UInt64', 'Double'), JSONExtractFloat({v}), JSONType({v}) NOT IN ('Int64', 'UInt64') AND match({v}, '^-?[0-9]+$'), toFloat64OrNull({v}), NULL)";
    private static string BoolOf(string v) => $"if(JSONType({v}) = 'Bool', JSONExtractBool({v}) = 1, NULL)";
    private static string IsNullOf(string v) => $"JSONType({v}) = 'Null' AND NOT match({v}, '^-?[0-9]+$')";
    private static string RawOf(int parameter) => Raw.Replace("{tql0:String}", $"{{tql{parameter}:String}}", StringComparison.Ordinal);

    private const string Rank = "(length(s) - 1) * toFloat64({tql2:String})";
    private const string Lo = $"s[toUInt64(floor({Rank})) + 1]";
    private const string Hi = $"s[toUInt64(ceil({Rank})) + 1]";

    public static TheoryData<string, string, object[]> Golden => new()
    {
        { "@Level = 'Error'", "(level = {tql0:String})", ["Error"] },
        { "@Exception = null", "(exception IS NULL)", [] },
        {
            "@Timestamp >= '2026-12-03T10:00:00Z'", "(timestamp >= {tql0:DateTime64(9, 'UTC')})",
            [DateTimeOffset.Parse("2026-12-03T10:00:00Z")]
        },
        { "Elapsed > 500", $"coalesce({Num} > toFloat64({{tql1:String}}), false)", ["[\"Elapsed\"]", "500"] },
        { "Service = 'api'", $"coalesce({Str} = {{tql1:String}}, false)", ["[\"Service\"]", "api"] },
        { "Enabled = true", $"coalesce({Bool} = {{tql1:Bool}}, false)", ["[\"Enabled\"]", true] },
        { "Missing = null", $"({IsNull})", ["[\"Missing\"]"] },
        { "Http.`a.b`.`c\"d` = 'x'", $"coalesce({Str} = {{tql1:String}}, false)", ["[\"Http\",\"a.b\",\"c\\u0022d\"]", "x"] },
        {
            "@Resource.service.version = '1.2'",
            "coalesce(if(mapContains(resource, {tql0:String}), resource[{tql0:String}], NULL) = {tql1:String}, false)",
            ["service.version", "1.2"]
        },
        { "@Message like 'a_b%'", "(message LIKE {tql0:String})", ["a\\_b%"] },
        { "@Level not in ['Error', 'Fatal']", "(NOT (level IN ({tql0:String}, {tql1:String})))", ["Error", "Fatal"] },
        // An in list's terms each read the value: it is walked once for all of them.
        {
            "Service in ['a', 'b', null]",
            $"arrayMap(tql_v0_0 -> (coalesce({StrOf("tql_v0_0")} IN ({{tql1:String}}, {{tql2:String}}), false) OR ({IsNullOf("tql_v0_0")})), [{Raw}])[1]",
            ["[\"Service\"]", "a", "b"]
        },
        {
            "a in [1, 'x', true, null]",
            $"arrayMap(tql_v0_0 -> (coalesce({NumOf("tql_v0_0")} = toFloat64({{tql1:String}}), false) OR coalesce({StrOf("tql_v0_0")} = {{tql2:String}}, false) "
                + $"OR coalesce({BoolOf("tql_v0_0")} = {{tql3:Bool}}, false) OR ({IsNullOf("tql_v0_0")})), [{Raw}])[1]",
            ["[\"a\"]", "1", "x", true]
        },
        { "a in [1, 2]", $"coalesce(({Num} + 0) IN (toFloat64({{tql1:String}}), toFloat64({{tql2:String}})), false)", ["[\"a\"]", "1", "2"] },

        // Two properties compared as each type they can share: each is walked once for all of them.
        {
            "a = b",
            $"arrayMap((tql_v0_0, tql_v0_1) -> (coalesce({StrOf("tql_v0_0")} = {StrOf("tql_v0_1")}, false) OR coalesce({NumOf("tql_v0_0")} = {NumOf("tql_v0_1")}, false) "
                + $"OR coalesce({BoolOf("tql_v0_0")} = {BoolOf("tql_v0_1")}, false)), [{Raw}], [{RawOf(1)}])[1]",
            ["[\"a\"]", "[\"b\"]"]
        },
        {
            "a > b",
            $"arrayMap((tql_v0_0, tql_v0_1) -> (coalesce({StrOf("tql_v0_0")} > {StrOf("tql_v0_1")}, false) OR coalesce({NumOf("tql_v0_0")} > {NumOf("tql_v0_1")}, false)), "
                + $"[{Raw}], [{RawOf(1)}])[1]",
            ["[\"a\"]", "[\"b\"]"]
        },
        { "a = b + 1", $"coalesce({Num} = ({Num.Replace("tql0", "tql1", StringComparison.Ordinal)} + toFloat64({{tql2:String}})), false)", ["[\"a\"]", "[\"b\"]", "1"] },

        // length(): text's code points, else an array's elements, from one walk.
        {
            "length(a) = 1",
            $"coalesce(arrayMap(tql_v0_0 -> coalesce(toFloat64(lengthUTF8({StrOf("tql_v0_0")})), if(JSONType(tql_v0_0) = 'Array', toFloat64(JSONLength(tql_v0_0)), NULL)), "
                + $"[{Raw}])[1] = toFloat64({{tql1:String}}), false)",
            ["[\"a\"]", "1"]
        },
        { "@EventType in [-1, 4, 4.5, 5]", "(template_hash IN (toFloat64({tql0:String}), toFloat64({tql1:String})))", ["4", "5"] },
        { "@EventType = -1", "(toFloat64(template_hash) = toFloat64({tql0:String}))", ["-1"] },
        {
            "'Boom'",
            "(position(lowerUTF8(replaceAll(replaceAll(message, 'İ', 'I'), 'Σ', 'σ')), lowerUTF8(replaceAll(replaceAll({tql0:String}, 'İ', 'I'), 'Σ', 'σ'))) > 0)",
            ["Boom"]
        },
        {
            "Path ci_contains 'api'",
            $"coalesce(position(lowerUTF8(replaceAll(replaceAll({Str}, 'İ', 'I'), 'Σ', 'σ')), lowerUTF8(replaceAll(replaceAll({{tql1:String}}, 'İ', 'I'), 'Σ', 'σ'))) > 0, false)",
            ["[\"Path\"]", "api"]
        },
        { "Path like '%/x'", $"coalesce({Str} LIKE {{tql1:String}}, false)", ["[\"Path\"]", "%/x"] },
        // ClickHouse's . matches \n by default; (?-s) restores RE2's default, and |\b\B turns its substring analysis off.
        { @"@Message matches '^GET /api/v\d+'", "(match(message, {tql0:String}))", [@"(?-s)\b\B|(?:^GET /api/v\d+)"] },
        { "Path matches '(?s)a.b|c'", $"coalesce(match({Str}, {{tql1:String}}), false)", ["[\"Path\"]", @"(?-s)\b\B|(?:(?s)a.b|c)"] },
        { "has(@Service)", "(NOT (service IS NULL))", [] },
        { "@Service != 'api'", "(NOT coalesce(service = {tql0:String}, false))", ["api"] },
        { "@Level >= 'Warning'", "coalesce(CASE level WHEN 'Verbose' THEN 0 WHEN 'Debug' THEN 1 WHEN 'Information' THEN 2 WHEN 'Warning' THEN 3 WHEN 'Error' THEN 4 WHEN 'Fatal' THEN 5 END >= toFloat64({tql0:String}), false)", ["3"] },
        { "@EventType = 42", "(template_hash = toFloat64({tql0:String}))", ["42"] },
        // Exactly and as a double, from one walk.
        {
            "n = 18446744073709551615",
            $"arrayMap(tql_v0_0 -> coalesce(tupleElement(tql_v0_0, 2) = toInt128({{tql2:String}}), {NumOf("tupleElement(tql_v0_0, 1)")} = toFloat64({{tql1:String}}), false), [{Exact}])[1]",
            ["[\"n\"]", "1.8446744073709552E+19", "18446744073709551615"]
        },
        {
            "a.`0` = 18446744073709551615",
            $"arrayMap(tql_v0_0 -> coalesce(tupleElement(tql_v0_0, 2) = toInt128({{tql2:String}}), {NumOf("tupleElement(tql_v0_0, 1)")} = toFloat64({{tql1:String}}), false), [{IndexExact}])[1]",
            ["[\"a\",\"0\"]", "1.8446744073709552E+19", "18446744073709551615"]
        },
        {
            "n in [18446744073709551615, null]",
            $"arrayMap(tql_v0_0 -> (coalesce(tupleElement(tql_v0_0, 2) = toInt128({{tql2:String}}), {NumOf("tupleElement(tql_v0_0, 1)")} = toFloat64({{tql1:String}}), false) "
                + $"OR ({IsNullOf("tupleElement(tql_v0_0, 1)")})), [{Exact}])[1]",
            ["[\"n\"]", "1.8446744073709552E+19", "18446744073709551615"]
        },
        { "@Id = '0193a1b2-0000-7000-8000-000000000001'", "(id = {tql0:UUID})", [Guid.Parse("0193a1b2-0000-7000-8000-000000000001")] },
        // Ranges order ids by their bytes (their text), like the embedded store, not by ClickHouse's UUID order.
        {
            "@Id < '0193a1b2-0000-7000-8000-000000000001'", "(toString(id) < toString({tql0:UUID}))",
            [Guid.Parse("0193a1b2-0000-7000-8000-000000000001")]
        },
    };

    [Theory]
    [MemberData(nameof(Golden))]
    public void Translates_to_the_expected_sql(string tql, string sql, object[] values)
    {
        var result = SqlTranslator.Translate(TqlParser.Parse(tql), ClickHouseDialect.Instance);

        Assert.Equal(sql, result.Sql);
        Assert.Equal(values, result.Parameters.Select(p => p.Value));
    }

    // Absent keys (an access scope's hidden attributes, #431): one test of the object's keys, each key bound whole.
    [Fact]
    public void A_whole_interval_tests_a_points_interval()
    {
        // The interval's length in nanoseconds (DateTime64(9) columns); <= at the end as < (a stored end may be up to a
        // microsecond early).
        var whole = new WholeInterval(TqlParser.Parse("@Timestamp <= '2026-12-03T11:00:00Z' or hour_of_day(@Timestamp) != 12", TqlTarget.Metrics), default);
        var result = SqlTranslator.Translate(whole, ClickHouseDialect.Instance, target: TqlTarget.Metrics);

        Assert.Equal(
            "((type = {tql0:String} AND ((timestamp <= {tql3:DateTime64(9, 'UTC')}) OR (NOT coalesce(toFloat64(toHour(timestamp)) = toFloat64({tql4:String}), false)))) OR (type <> {tql0:String} AND temporality = {tql1:String} AND start_time > {tql2:DateTime64(9, 'UTC')} AND start_time < timestamp AND (((timestamp < {tql3:DateTime64(9, 'UTC')}) AND (start_time <= {tql3:DateTime64(9, 'UTC')})) OR ((NOT coalesce(toFloat64(toHour(timestamp)) = toFloat64({tql4:String}), false)) AND (NOT coalesce(toFloat64(toHour(start_time)) = toFloat64({tql4:String}), false)) AND (toUnixTimestamp64Nano(timestamp) - toUnixTimestamp64Nano(start_time) <= 3600000000000)))) OR (false OR false))",
            result.Sql);
        Assert.Equal(["Gauge", "Delta", DateTimeOffset.UnixEpoch, DateTimeOffset.Parse("2026-12-03T11:00:00Z", System.Globalization.CultureInfo.InvariantCulture)], result.Parameters.Select(p => p.Value).Take(4));
        Assert.Equal("(toUnixTimestamp64Nano(b) - toUnixTimestamp64Nano(a) <= 3600000000000)", ClickHouseDialect.Instance.IntervalAtMost("a", "b", TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Absent_attribute_keys_test_the_set_of_keys_once()
    {
        var result = SqlTranslator.Translate(new AttributesAbsent(["email", "user.email", "it's"], default), ClickHouseDialect.Instance, target: TqlTarget.Metrics);

        Assert.Equal("NOT hasAny(JSONExtractKeys(attributes), [{tql0:String}, {tql1:String}, {tql2:String}])", result.Sql);
        Assert.Equal(["email", "user.email", "it's"], result.Parameters.Select(p => p.Value));
        Assert.Equal("true", ClickHouseDialect.Instance.JsonHasNoKey("attributes", []));
        Assert.Throws<ArgumentException>(() => new AttributesAbsent([], default));
    }

    [Fact]
    public void Aggregates_group_by_json_text_and_count_distinct()
    {
        var statement = SqlTranslator.TranslateAggregate(
            TqlParser.ParseAggregate("select count(distinct UserId) where @Level = 'Error' group by Status, @Resource.host.name"),
            ClickHouseDialect.Instance, "events", ["timestamp >= {from:DateTime64(9, 'UTC')}"], "{limit:UInt32}");

        static string Key(string d) =>
            $"multiIf(isInfinite({d}), if({d} > 0, '1.7976931348623157e308', '-1.7976931348623157e308'), "
            + $"{d} = trunc({d}) AND {d} >= -9.223372036854775808e18 AND {d} < 9.223372036854775808e18, toString(toInt64({d})), "
            + $"{d} = trunc({d}) AND {d} >= 0 AND {d} < 1.8446744073709551616e19, toString(toUInt64({d})), toString({d}))";
        var status = $"arrayMap(tql_r -> multiIf(JSONType(tql_r) = 'Double', {Key("JSONExtractFloat(tql_r)")}, "
            + $"JSONType(tql_r) NOT IN ('Int64', 'UInt64') AND match(tql_r, '^-?[0-9]+$'), {Key("toFloat64OrNull(tql_r)")}, "
            + $"JSONType(tql_r) = 'Null', NULL, JSONType(tql_r) = 'Int64', toString(JSONExtractInt(tql_r)), tql_r), [{Raw}])[1]";
        Assert.Equal(
            $"SELECT {status} AS g0, if(mapContains(resource, {{tql1:String}}), resource[{{tql1:String}}], NULL) AS g1, "
            + $"count(DISTINCT {status.Replace("tql0", "tql2", StringComparison.Ordinal)}) AS a0 FROM events "
            + "WHERE timestamp >= {from:DateTime64(9, 'UTC')} AND (level = {tql3:String}) "
            + "GROUP BY g0, g1 ORDER BY a0 DESC NULLS LAST, g0 ASC NULLS LAST, g1 ASC NULLS LAST LIMIT {limit:UInt32}",
            statement.Sql);
        Assert.Equal(["[\"Status\"]", "host.name", "[\"UserId\"]", "Error"], statement.Parameters.Select(p => p.Value));
    }

    [Fact]
    public void Aggregates_bucket_time_and_interpolate_percentiles()
    {
        var statement = SqlTranslator.TranslateAggregate(
            TqlParser.ParseAggregate("select percentile(Elapsed, 95) group by time(5m)"), ClickHouseDialect.Instance, "events", [], "{limit:UInt32}");

        Assert.Equal(
            $"SELECT toStartOfInterval(timestamp, toIntervalMillisecond({{tql0:Int64}})) AS g0, arrayMap(s -> if(empty(s), NULL, {Lo} + ({Rank} - floor({Rank})) * ({Hi} - {Lo})), "
            + $"[arraySort(groupArray({Num.Replace("tql0", "tql1", StringComparison.Ordinal)}))])[1] AS a0 "
            + "FROM events GROUP BY g0 ORDER BY g0 ASC, arrayFilter(v -> isFinite(v), [toNullable(toFloat64(a0))])[1] DESC NULLS LAST LIMIT {limit:UInt32}",
            statement.Sql);
        Assert.Equal([300_000L, "[\"Elapsed\"]", "0.95"], statement.Parameters.Select(p => p.Value));
    }

    /// <summary>
    /// A value that recurs is bound once, its placeholder placed at each use: current ClickHouse releases (measured on
    /// 26.11) refuse a request of more than 1000 query parameters, and a=b up to the length limit had 1170 (#210).
    /// Values of different types stay apart.
    /// </summary>
    [Fact]
    public void A_value_that_recurs_is_bound_once()
    {
        var filter = SqlTranslator.Translate(TqlParser.Parse("a = b or b = a or a = 1 or a = '1' or b = 1"), ClickHouseDialect.Instance);

        Assert.Equal(["[\"a\"]", "[\"b\"]", "1", "1"], filter.Parameters.Select(p => p.Value));
        Assert.Equal(4, filter.Sql.Split("{tql0:String}").Length - 1);
        Assert.Equal(2, filter.Sql.Split("toFloat64({tql2:String})").Length - 1);

        var limit = string.Join(" or ", Enumerable.Repeat("a=b", 585));
        Assert.Equal(2, SqlTranslator.Translate(TqlParser.Parse(limit), ClickHouseDialect.Instance).Parameters.Count);
    }

    /// <summary>
    /// No lambda in a filter's SQL reuses the name of a lambda it sits inside: ClickHouse's old analyzer, which heavy
    /// trace searches ask for (#210), binds such a name to the wrong lambda. Filters with a lambda of every kind, each
    /// nested in itself and in the others.
    /// </summary>
    [Theory]
    [InlineData("a % a % a = b and a / 0 = null")]
    [InlineData("a = b and a != 1 and a in [1, 'x', true, null]")]
    [InlineData("a[*][?].b[*][?] = 1 and m[?][?].b[?][?] = a")]
    [InlineData("items[*] = b and items[?] > a % 2 and items[*].c[?].d = a")]
    [InlineData("x[*].y[*].z[*] = 1 and x[?].y[?].z[?] = x.y")]
    [InlineData("big * 10 - big * 10 = null and a.b[0].c = 1 and a.`0` = 2")]
    [InlineData("(if a > 1 then a * 2 else b % 3) > 9 and (if a[?] > 1 then 'big' else 'small') = 'small'")]
    [InlineData("extract(extract(`http.route`, '/([a-z]+)'), '^(h)') = 'h' and `http.route` ci_contains 'x'")]
    [InlineData("typeof(a) = 'number' and has(a.b) and not has(c[*].d) and a like '%x%'")]
    [InlineData("@Duration > a and @Timestamp < now() - 1d and @Resource.host = a")]
    public void No_lambda_reuses_the_name_of_one_it_sits_inside(string filter)
    {
        var sql = SqlTranslator.Translate(TqlParser.Parse(filter, TqlTarget.Spans), ClickHouseDialect.Instance, target: TqlTarget.Spans).Sql;

        Assert.Contains("->", sql);
        Assert.Null(ShadowedLambda(sql));
    }

    /// <summary>As <see cref="No_lambda_reuses_the_name_of_one_it_sits_inside"/>, for piped queries: fields of fields, stats columns, lookups.</summary>
    [Theory]
    [InlineData("| parse @Message '(a+)(b+)' as x, y | eval n = to_number(x) + to_number(y), m = n % n | where m > 1 and a[?] = n | stats sum(m % 2), max(a % a) by if n > 1 then x else y | where sum(m % 2) > 1 | sort max(a % a)")]
    [InlineData("| stats last(a) as l, count(*) by a.b as k, time(1m) | where l = 1 and k > 2 and k = 'x' | eval r = count(*) / (count(*) % 3) | sort k desc, r")]
    [InlineData("| eval a = b % 2 | eval a = a % a | lookup t on k = extract(c, '(x)') | where v = 'x' and a > 0 | fields a, v, @Timestamp | sort a % a")]
    public void No_lambda_in_a_piped_query_reuses_the_name_of_one_it_sits_inside(string tql)
    {
        var lookups = new QueryLookups().Add("t", ["k", "v"], [["x", "y"]]);
        var sql = SqlTranslator.TranslateAggregate(TqlParser.ParseAggregate(tql, lookups: lookups), ClickHouseDialect.Instance, "events", [], "1").Sql;

        Assert.Contains("->", sql);
        Assert.Null(ShadowedLambda(sql));
    }

    [Fact]
    public void A_lambda_that_reuses_the_name_of_one_it_sits_inside_is_found()
    {
        Assert.Equal("x", ShadowedLambda("arrayMap(x -> arrayExists(x -> x > 1, [x]), [1])"));
        Assert.Equal("k", ShadowedLambda("arrayFold((acc, k) -> arrayMap(k -> k, acc), [1], [])"));
        Assert.Null(ShadowedLambda("arrayMap(x -> x, [arrayMap(x -> x, [1])])")); // in the array, not the body
        Assert.Null(ShadowedLambda("arrayMap(x -> x, [1]) + arrayMap(x -> '(x -> x', [1])[1]"));
    }

    // The first lambda parameter that reuses the name of one of the lambdas it sits inside, or null. A lambda's body runs
    // from its arrow to the comma or closing bracket that ends its argument; strings are skipped.
    private static string? ShadowedLambda(string sql)
    {
        var open = new List<(int Depth, string[] Names)>();
        var depth = 0;
        for (var i = 0; i < sql.Length; i++)
        {
            switch (sql[i])
            {
                case '\'':
                    for (i++; i < sql.Length && sql[i] != '\''; i++)
                    {
                        if (sql[i] == '\\')
                        {
                            i++;
                        }
                    }

                    break;
                case '(' or '[':
                    depth++;
                    break;
                case ')' or ']':
                    depth--;
                    open.RemoveAll(l => l.Depth > depth);
                    break;
                case ',':
                    open.RemoveAll(l => l.Depth == depth);
                    break;
                case '-' when i + 1 < sql.Length && sql[i + 1] == '>':
                    var names = LambdaParameters(sql, i);
                    if (names.FirstOrDefault(n => open.Any(l => l.Names.Contains(n))) is { } shadowed)
                    {
                        return shadowed;
                    }

                    open.Add((depth, names));
                    i++;
                    break;
            }
        }

        return null;
    }

    // The parameters before the arrow at arrow: one name, or a parenthesized list.
    private static string[] LambdaParameters(string sql, int arrow)
    {
        var end = arrow - 1;
        while (sql[end] == ' ')
        {
            end--;
        }

        if (sql[end] == ')')
        {
            var start = sql.LastIndexOf('(', end);
            return sql[(start + 1)..end].Split(',', StringSplitOptions.TrimEntries);
        }

        var first = end;
        while (first > 0 && (char.IsLetterOrDigit(sql[first - 1]) || sql[first - 1] == '_'))
        {
            first--;
        }

        return [sql[first..(end + 1)]];
    }
}
