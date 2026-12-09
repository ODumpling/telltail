using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>Golden tests: TQL → ClickHouse SQL + parameters (run for real by the ClickHouse integration tests).</summary>
public sealed class ClickHouseTranslatorTests
{
    // Each step's JSON with a fraction on the whole doubles ClickHouse writes as digits it can't read back (#218).
    internal const string Repair = """if(JSONType(tql_x) = 'Null' AND match(tql_x, '^[\\[{]'), arrayStringConcat(arrayMap(tql_t -> if(match(tql_t, '^-?[0-9]{19,}$') AND """
        + """isNull(if(startsWith(tql_t, '-'), toString(toInt64OrNull(tql_t)), toString(toUInt64OrNull(tql_t)))), concat(tql_t, '.0'), tql_t), """
        + """extractAll(tql_x, '"(?:[^"\\\\]|\\\\.)*"|-?[0-9][0-9.eE+-]*|[^"0-9-]+'))), tql_x)""";
    internal const string Raw = "arrayFold((acc, k) -> arrayMap(tql_x -> " + Repair + ", [if(JSONType(acc) = 'Array', if(match(k, '^(0|[1-9][0-9]{0,9})$') AND toInt64OrZero(k) < 2147483647, "
        + "JSONExtractRaw(acc, toInt64OrZero(k) + 1), ''), JSONExtractRaw(acc, k))])[1], JSONExtract({tql0:String}, 'Array(String)'), attributes)";
    // A value read once (tql_r) from the walk.
    private const string Num = "arrayMap(tql_r -> multiIf(JSONType(tql_r) IN ('Int64', 'UInt64', 'Double'), JSONExtractFloat(tql_r), "
        + "JSONType(tql_r) = 'Null' AND match(tql_r, '^-?[0-9]+$'), toFloat64OrNull(tql_r), NULL), [" + Raw + "])[1]";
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
    private const string Str = "arrayMap(tql_r -> if(JSONType(tql_r) = 'String', JSONExtractString(tql_r), NULL), [" + Raw + "])[1]";
    private const string Bool = "arrayMap(tql_r -> if(JSONType(tql_r) = 'Bool', JSONExtractBool(tql_r) = 1, NULL), [" + Raw + "])[1]";

    // A value read once for a whole comparison (ReadEach), as v: the raw text, or tupleElement(v, 1) of an exact read.
    private static string StrOf(string v) => $"if(JSONType({v}) = 'String', JSONExtractString({v}), NULL)";
    private static string NumOf(string v) =>
        $"multiIf(JSONType({v}) IN ('Int64', 'UInt64', 'Double'), JSONExtractFloat({v}), JSONType({v}) = 'Null' AND match({v}, '^-?[0-9]+$'), toFloat64OrNull({v}), NULL)";
    private static string BoolOf(string v) => $"if(JSONType({v}) = 'Bool', JSONExtractBool({v}) = 1, NULL)";
    private static string IsNullOf(string v) => $"JSONType({v}) = 'Null' AND NOT match({v}, '^-?[0-9]+$')";
    private static string RawOf(int parameter) => Raw.Replace("{tql0:String}", $"{{tql{parameter}:String}}", StringComparison.Ordinal);

    private const string Rank = "(length(s) - 1) * {tql2:Float64}";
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
        { "Elapsed > 500", $"coalesce({Num} > {{tql1:Float64}}, false)", ["[\"Elapsed\"]", 500.0] },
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
            $"arrayMap(tql_v0_0 -> (coalesce({NumOf("tql_v0_0")} = {{tql1:Float64}}, false) OR coalesce({StrOf("tql_v0_0")} = {{tql2:String}}, false) "
                + $"OR coalesce({BoolOf("tql_v0_0")} = {{tql3:Bool}}, false) OR ({IsNullOf("tql_v0_0")})), [{Raw}])[1]",
            ["[\"a\"]", 1.0, "x", true]
        },
        { "a in [1, 2]", $"coalesce(({Num} + 0) IN ({{tql1:Float64}}, {{tql2:Float64}}), false)", ["[\"a\"]", 1.0, 2.0] },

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
        { "a = b + 1", $"coalesce({Num} = ({Num.Replace("tql0", "tql1", StringComparison.Ordinal)} + toFloat64({{tql2:Float64}})), false)", ["[\"a\"]", "[\"b\"]", 1.0] },

        // length(): text's code points, else an array's elements, from one walk.
        {
            "length(a) = 1",
            $"coalesce(arrayMap(tql_v0_0 -> coalesce(toFloat64(lengthUTF8({StrOf("tql_v0_0")})), if(JSONType(tql_v0_0) = 'Array', toFloat64(JSONLength(tql_v0_0)), NULL)), "
                + $"[{Raw}])[1] = toFloat64({{tql1:Float64}}), false)",
            ["[\"a\"]", 1.0]
        },
        { "@EventType in [-1, 4, 4.5, 5]", "(template_hash IN ({tql0:Float64}, {tql1:Float64}))", [4.0, 5.0] },
        { "@EventType = -1", "(toFloat64(template_hash) = toFloat64({tql0:Float64}))", [-1.0] },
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
        { "@Level >= 'Warning'", "coalesce(CASE level WHEN 'Verbose' THEN 0 WHEN 'Debug' THEN 1 WHEN 'Information' THEN 2 WHEN 'Warning' THEN 3 WHEN 'Error' THEN 4 WHEN 'Fatal' THEN 5 END >= {tql0:Float64}, false)", [3] },
        { "@EventType = 42", "(template_hash = {tql0:Float64})", [42.0] },
        // Exactly and as a double, from one walk.
        {
            "n = 18446744073709551615",
            $"arrayMap(tql_v0_0 -> coalesce(tupleElement(tql_v0_0, 2) = toInt128({{tql2:String}}), {NumOf("tupleElement(tql_v0_0, 1)")} = {{tql1:Float64}}, false), [{Exact}])[1]",
            ["[\"n\"]", 18446744073709551615.0, "18446744073709551615"]
        },
        {
            "a.`0` = 18446744073709551615",
            $"arrayMap(tql_v0_0 -> coalesce(tupleElement(tql_v0_0, 2) = toInt128({{tql2:String}}), {NumOf("tupleElement(tql_v0_0, 1)")} = {{tql1:Float64}}, false), [{IndexExact}])[1]",
            ["[\"a\",\"0\"]", 18446744073709551615.0, "18446744073709551615"]
        },
        {
            "n in [18446744073709551615, null]",
            $"arrayMap(tql_v0_0 -> (coalesce(tupleElement(tql_v0_0, 2) = toInt128({{tql2:String}}), {NumOf("tupleElement(tql_v0_0, 1)")} = {{tql1:Float64}}, false) "
                + $"OR ({IsNullOf("tupleElement(tql_v0_0, 1)")})), [{Exact}])[1]",
            ["[\"n\"]", 18446744073709551615.0, "18446744073709551615"]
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

    /// <summary>
    /// With bindReads (trace search, #210), a path the filter reads more than once is walked once, into a column, and so
    /// is its value as each type it is read as; a path read once is read where it is used, as without.
    /// </summary>
    [Fact]
    public void A_path_read_more_than_once_is_read_from_columns()
    {
        static SqlFilter Bound(string tql) => SqlTranslator.Translate(TqlParser.Parse(tql), ClickHouseDialect.Instance, bindReads: true);

        var or = Bound("a = 1 or a = 'x' or b = 2");
        Assert.Equal(
            [("tql_c_0", Raw), ("tql_c_0_n", NumOf("tql_c_0")), ("tql_c_0_s", StrOf("tql_c_0"))],
            or.Bindings.Select(b => (b.Name, b.Expression)));
        Assert.Equal(
            "(coalesce(tql_c_0_n = {tql1:Float64}, false) OR coalesce(tql_c_0_s = {tql2:String}, false) "
            + $"OR coalesce({Num.Replace("tql0", "tql3", StringComparison.Ordinal)} = {{tql4:Float64}}, false))",
            or.Sql);
        Assert.Equal(["[\"a\"]", 1.0, "x", "[\"b\"]", 2.0], or.Parameters.Select(p => p.Value));

        // The other reads of the column: arithmetic, null, and in an array match's condition.
        var reads = Bound("a % a = 1 or a = null or items[?] = a");
        Assert.Equal("tql_c_0", reads.Bindings[0].Name);
        Assert.Contains("[toNullable(tql_c_0_n)], [toNullable(tql_c_0_n)]", reads.Sql, StringComparison.Ordinal);
        Assert.Contains($"({IsNullOf("tql_c_0")})", reads.Sql, StringComparison.Ordinal);
        Assert.Contains("= tql_c_0_s, false)", reads.Sql, StringComparison.Ordinal);

        // Read exactly too when the filter compares an integer a double may round.
        var exact = Bound("n = 18446744073709551615 or n = 1");
        Assert.Equal([("tql_c_0", Exact), ("tql_c_0_n", NumOf("tupleElement(tql_c_0, 1)"))], exact.Bindings.Select(b => (b.Name, b.Expression)));
        Assert.Equal(
            "(coalesce(tupleElement(tql_c_0, 2) = toInt128({tql2:String}), tql_c_0_n = {tql1:Float64}, false) OR coalesce(tql_c_0_n = {tql3:Float64}, false))",
            exact.Sql);

        // Nothing read twice: nothing bound, the SQL as without.
        Assert.Empty(Bound("a = 1 or b = 2").Bindings);
        Assert.Equal(SqlTranslator.Translate(TqlParser.Parse("a = 1 or b = 2"), ClickHouseDialect.Instance).Sql, Bound("a = 1 or b = 2").Sql);

        // DuckDB reads a value where it is used.
        var duck = SqlTranslator.Translate(TqlParser.Parse("a = 1 or a = 2"), DuckDbDialect.Instance, bindReads: true);
        Assert.Empty(duck.Bindings);
        Assert.Equal(SqlTranslator.Translate(TqlParser.Parse("a = 1 or a = 2"), DuckDbDialect.Instance).Sql, duck.Sql);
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
            + $"JSONType(tql_r) = 'Null' AND match(tql_r, '^-?[0-9]+$'), {Key("toFloat64OrNull(tql_r)")}, "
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
        Assert.Equal([300_000L, "[\"Elapsed\"]", 0.95], statement.Parameters.Select(p => p.Value));
    }
}
