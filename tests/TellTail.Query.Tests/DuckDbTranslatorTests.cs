using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>Golden tests: TQL → DuckDB SQL + parameters.</summary>
public sealed class DuckDbTranslatorTests
{
    private const string Num = "CASE WHEN json_type(attributes, $tql0) IN ('BIGINT', 'UBIGINT', 'DOUBLE') THEN CAST(json_extract_string(attributes, $tql0) AS DOUBLE) END";
    private const string Str = "CASE WHEN json_type(attributes, $tql0) = 'VARCHAR' THEN json_extract_string(attributes, $tql0) END";
    private const string Rank = "CASE level WHEN 'Verbose' THEN 0 WHEN 'Debug' THEN 1 WHEN 'Information' THEN 2 WHEN 'Warning' THEN 3 WHEN 'Error' THEN 4 WHEN 'Fatal' THEN 5 END";
    private const string Bool = "CASE WHEN json_type(attributes, $tql0) = 'BOOLEAN' THEN CAST(json_extract_string(attributes, $tql0) AS BOOLEAN) END";

    public static TheoryData<string, string, object[]> Golden => new()
    {
        { "@Level = 'Error'", "(level = $tql0)", ["Error"] },
        { "@Level != 'Error'", "(level <> $tql0)", ["Error"] },
        { "@Message >= 'm'", "(message >= $tql0)", ["m"] },
        { "@Exception = 'boom'", "coalesce(exception = $tql0, false)", ["boom"] },
        { "@TraceId != 'abc'", "(NOT coalesce(trace_id = $tql0, false))", ["abc"] },
        { "@Exception = null", "(exception IS NULL)", [] },
        { "@Exception != null", "(NOT (exception IS NULL))", [] },
        { "@Level = null", "(level IS NULL)", [] },
        {
            "@Timestamp >= '2026-12-03T10:00:00Z'", "(timestamp >= $tql0)",
            [DateTimeOffset.Parse("2026-12-03T10:00:00Z")]
        },
        { "Elapsed > 500", $"coalesce({Num} > $tql1, false)", ["/Elapsed", 500.0] },
        { "500 >= Elapsed", $"coalesce({Num} <= $tql1, false)", ["/Elapsed", 500.0] },
        { "Elapsed = -1.5", $"coalesce({Num} = $tql1, false)", ["/Elapsed", -1.5] },
        {
            // An integer a double rounds: exactly against a stored integer, else as a double.
            "n > 9007199254740993",
            "coalesce(CASE WHEN json_type(attributes, $tql0) IN ('BIGINT', 'UBIGINT') THEN CAST(json_extract_string(attributes, $tql0) AS HUGEINT) END > CAST($tql2 AS HUGEINT), "
                + $"{Num} > $tql1, false)",
            ["/n", 9007199254740992.0, "9007199254740993"]
        },
        {
            "n in [1, -9223372036854775808, 2]",
            "(coalesce(CASE WHEN json_type(attributes, $tql0) IN ('BIGINT', 'UBIGINT') THEN CAST(json_extract_string(attributes, $tql0) AS HUGEINT) END = CAST($tql2 AS HUGEINT), "
                + $"{Num} = $tql1, false) OR coalesce(({Num} + 0) IN ($tql3, $tql4), false))",
            ["/n", -9223372036854775808.0, "-9223372036854775808", 1.0, 2.0]
        },
        { "n = 9007199254740992.5", $"coalesce({Num} = $tql1, false)", ["/n", 9007199254740992.0] },
        {
            // Outside the 64-bit range, but still exact against a stored integer (one in the range).
            "n = 18446744073709551616",
            "coalesce(CASE WHEN json_type(attributes, $tql0) IN ('BIGINT', 'UBIGINT') THEN CAST(json_extract_string(attributes, $tql0) AS HUGEINT) END = CAST($tql2 AS HUGEINT), "
                + $"{Num} = $tql1, false)",
            ["/n", 18446744073709551616.0, "18446744073709551616"]
        },
        { "Elapsed != 500", $"(NOT coalesce({Num} = $tql1, false))", ["/Elapsed", 500.0] },
        { "Service = 'api'", $"coalesce({Str} = $tql1, false)", ["/Service", "api"] },
        { "Service < 'm'", $"coalesce({Str} < $tql1, false)", ["/Service", "m"] },
        { "Enabled = true", $"coalesce({Bool} = $tql1, false)", ["/Enabled", true] },
        { "Enabled != false", $"(NOT coalesce({Bool} = $tql1, false))", ["/Enabled", false] },
        { "Missing = null", "(coalesce(json_type(attributes, $tql0), 'NULL') = 'NULL')", ["/Missing"] },
        { "Missing != null", "(NOT (coalesce(json_type(attributes, $tql0), 'NULL') = 'NULL'))", ["/Missing"] },
        { "Http.Request.Path = '/x'", $"coalesce({Str} = $tql1, false)", ["/Http/Request/Path", "/x"] },
        { "`http.method` = 'GET'", $"coalesce({Str} = $tql1, false)", ["/http.method", "GET"] },
        { "Customer.`a/b~c` != 1", $"(NOT coalesce({Num} = $tql1, false))", ["/Customer/a~1b~0c", 1.0] },
        { "@Resource.service.version = '1.2'", "coalesce(map_extract_value(resource, $tql0) = $tql1, false)", ["service.version", "1.2"] },
        { "@Resource.x != 'a'", "(NOT coalesce(map_extract_value(resource, $tql0) = $tql1, false))", ["x", "a"] },
        { "@Resource.x = 1", "false", [] },
        { "@Resource.x != true", "(NOT false)", [] },
        { "@Resource.x = null", "(map_extract_value(resource, $tql0) IS NULL)", ["x"] },
        { "has(@Resource.x)", "(NOT (map_extract_value(resource, $tql0) IS NULL))", ["x"] },
        { "@Resource.x like 'a%'", "coalesce(map_extract_value(resource, $tql0) LIKE $tql1 ESCAPE '\\', false)", ["x", "a%"] },
        { "@Resource.x ci_contains 'A'", "coalesce(contains(lower(map_extract_value(resource, $tql0)), lower($tql1)), false)", ["x", "A"] },
        { "'timeout'", "(contains(lower(message), lower($tql0)))", ["timeout"] },
        { "\"50%_off\"", "(contains(lower(message), lower($tql0)))", ["50%_off"] },
        { "@Message ci_contains 'x'", "(contains(lower(message), lower($tql0)))", ["x"] },
        { "@Exception ci_contains 'io'", "coalesce(contains(lower(exception), lower($tql0)), false)", ["io"] },
        { "@Message like 'GET /api/%'", "(message LIKE $tql0 ESCAPE '\\')", ["GET /api/%"] },
        { "@Service like '%-api'", "coalesce(service LIKE $tql0 ESCAPE '\\', false)", ["%-api"] },
        { "Path like '/a_b/%'", $"coalesce({Str} LIKE $tql1 ESCAPE '\\', false)", ["/Path", "/a\\_b/%"] },
        { "Path ci_contains 'Ab'", $"coalesce(contains(lower({Str}), lower($tql1)), false)", ["/Path", "Ab"] },
        { @"@Message matches '^GET /api/v\d+'", "(regexp_matches(message, $tql0))", [@"(^GET /api/v\d+)"] },
        { "Path matches '(?i)a.b'", $"coalesce(regexp_matches({Str}, $tql1), false)", ["/Path", "((?i)a.b)"] },
        // in: one IN per value type, plain comparisons for a single value and null; not in is NOT of the whole.
        { "@Level in ['Error', 'Fatal']", "(level IN ($tql0, $tql1))", ["Error", "Fatal"] },
        { "@Level in ['Error']", "(level = $tql0)", ["Error"] },
        { "@Service not in ['a', 'b']", "(NOT coalesce(service IN ($tql0, $tql1), false))", ["a", "b"] },
        { "@Service in ['a', null]", "(coalesce(service = $tql0, false) OR (service IS NULL))", ["a"] },
        // Numbers: + 0 and binding -0 as 0 make signed zeros equal, as with = (ClickHouse's IN tells them apart).
        { "StatusCode in [200, -0]", $"coalesce(({Num} + 0) IN ($tql1, $tql2), false)", ["/StatusCode", 200.0, 0.0] },
        { "@EventType in [1, -0]", "(template_hash IN ($tql0, $tql1))", [1.0, 0.0] },
        { "a in ['x', 'y', null, null]", $"(coalesce({Str} IN ($tql1, $tql2), false) OR (coalesce(json_type(attributes, $tql0), 'NULL') = 'NULL'))", ["/a", "x", "y"] },
        { "@Resource.x in ['a', null] and @Resource.x = 'b'", "((coalesce(map_extract_value(resource, $tql0) = $tql1, false) OR (map_extract_value(resource, $tql0) IS NULL)) AND coalesce(map_extract_value(resource, $tql0) = $tql2, false))", ["x", "a", "b"] },
        {
            "Code not in [1, 'x', 2, null, true]",
            "(NOT (coalesce((" + Num + " + 0) IN ($tql1, $tql2), false)"
            + " OR coalesce(" + Str + " = $tql3, false)"
            + " OR (coalesce(json_type(attributes, $tql0), 'NULL') = 'NULL') OR coalesce(" + Bool + " = $tql4, false)))",
            ["/Code", 1.0, 2.0, "x", true]
        },
        { "@Resource.x in ['a', 'b', 1, 2]", "coalesce(map_extract_value(resource, $tql0) IN ($tql1, $tql2), false)", ["x", "a", "b"] },
        { "@Resource.x not in [1, true]", "(NOT false)", [] },
        { "@Resource.x in [1, null]", "(map_extract_value(resource, $tql0) IS NULL)", ["x"] },
        { "Elapsed in [1, 'x'] or Elapsed = 3", $"((coalesce({Num} = $tql1, false) OR coalesce({Str} = $tql2, false)) OR coalesce({Num} = $tql3, false))", ["/Elapsed", 1.0, "x", 3.0] },
        {
            "@Id in ['0193a5c2-7d1e-7c3a-8f00-123456789abc', '0193a5c2-7d1e-7c3a-8f00-123456789abd']", "(id IN ($tql0, $tql1))",
            [Guid.Parse("0193a5c2-7d1e-7c3a-8f00-123456789abc"), Guid.Parse("0193a5c2-7d1e-7c3a-8f00-123456789abd")]
        },
        { "has(@Exception)", "(NOT (exception IS NULL))", [] },
        { "has(@Level)", "(NOT (level IS NULL))", [] },
        { "has(Customer.Tier)", "(NOT (coalesce(json_type(attributes, $tql0), 'NULL') = 'NULL'))", ["/Customer/Tier"] },
        { "@Level >= 'Warning'", $"coalesce({Rank} >= $tql0, false)", [3] },
        { "@Level < 'debug'", $"coalesce({Rank} < $tql0, false)", [1] },
        { "@Service = 'api'", "coalesce(service = $tql0, false)", ["api"] },
        { "@Environment != 'prod'", "(NOT coalesce(environment = $tql0, false))", ["prod"] },
        { "@SpanId = null", "(span_id IS NULL)", [] },
        { "@ErrorGroup = '0123456789abcdef'", "coalesce(error_group = $tql0, false)", ["0123456789abcdef"] },
        { "has(@ErrorGroup)", "(NOT (error_group IS NULL))", [] },
        { "@Pattern = '0123456789abcdef'", "coalesce(pattern = $tql0, false)", ["0123456789abcdef"] },
        { "@Pattern in ['0123456789abcdef', 'fedcba9876543210']", "coalesce(pattern IN ($tql0, $tql1), false)", ["0123456789abcdef", "fedcba9876543210"] },
        { "@Pattern = null", "(pattern IS NULL)", [] },
        { "@MessageTemplate = 'Hi {Name}'", "(message_template = $tql0)", ["Hi {Name}"] },
        { "@EventType = 3735928559", "(template_hash = $tql0)", [3735928559.0] },
        { "@EventType = 4.5", "(CAST(template_hash AS DOUBLE) = CAST($tql0 AS DOUBLE))", [4.5] },
        { "@EventType >= 4294967296", "(CAST(template_hash AS DOUBLE) >= CAST($tql0 AS DOUBLE))", [4294967296.0] },
        { "@EventType in [4.5, -1]", "false", [] },
        { "@EventType in [-1, 4, 4.5, 5]", "(template_hash IN ($tql0, $tql1))", [4.0, 5.0] },
        {
            "@Level = 'a' or (@Level = 'b' or @Level = 'c' and @Service = 'd' and @Service = 'e') or not (@Level = 'f' or @Level = 'g')",
            "((level = $tql0) OR (level = $tql1) OR ((level = $tql2) AND coalesce(service = $tql3, false) AND coalesce(service = $tql4, false)) OR (NOT ((level = $tql5) OR (level = $tql6))))",
            ["a", "b", "c", "d", "e", "f", "g"]
        },
        {
            "@Id = '0193a5c2-7d1e-7c3a-8f00-123456789abc'", "(id = $tql0)",
            [Guid.Parse("0193a5c2-7d1e-7c3a-8f00-123456789abc")]
        },
        {
            "@Level = 'Error' and Elapsed > 500",
            $"((level = $tql0) AND coalesce({Num.Replace("tql0", "tql1")} > $tql2, false))",
            ["Error", "/Elapsed", 500.0]
        },
        {
            "not (@Level = 'Error' or @Level = 'Fatal')",
            "(NOT ((level = $tql0) OR (level = $tql1)))",
            ["Error", "Fatal"]
        },
        {
            "a = 1 or b = 2 and not c = 3",
            "(coalesce(N0 = $tql1, false) OR (coalesce(N2 = $tql3, false) AND (NOT coalesce(N4 = $tql5, false))))"
                .Replace("N0", Num).Replace("N2", Num.Replace("tql0", "tql2")).Replace("N4", Num.Replace("tql0", "tql4")),
            ["/a", 1.0, "/b", 2.0, "/c", 3.0]
        },
    };

    [Theory]
    [MemberData(nameof(Golden))]
    public void Translates_to_the_expected_sql(string tql, string sql, object[] values)
    {
        var result = SqlTranslator.Translate(TqlParser.Parse(tql), DuckDbDialect.Instance);

        Assert.Equal(sql, result.Sql);
        Assert.Equal(values, result.Parameters.Select(p => p.Value));
        Assert.Equal(Enumerable.Range(0, values.Length).Select(i => $"tql{i}"), result.Parameters.Select(p => p.Name));
    }

    // Absent keys (an access scope's hidden attributes, #431): one test of the object's keys, each key bound whole.
    [Fact]
    public void Absent_attribute_keys_test_the_set_of_keys_once()
    {
        var result = SqlTranslator.Translate(new AttributesAbsent(["email", "user.email", "it's"], default), DuckDbDialect.Instance, target: TqlTarget.Metrics);

        Assert.Equal("NOT coalesce(list_has_any(json_keys(attributes), [$tql0, $tql1, $tql2]), false)", result.Sql);
        Assert.Equal(["email", "user.email", "it's"], result.Parameters.Select(p => p.Value));
        Assert.Equal("true", DuckDbDialect.Instance.JsonHasNoKey("attributes", []));
        Assert.Throws<ArgumentException>(() => new AttributesAbsent([], default));
    }

    // A metric filter's time condition (#433): a gauge at its time, a delta of known start at both ends of its interval (an
    // hourly atom on an interval of at most an hour), any point where it holds whatever the time. Events never have one.
    [Fact]
    public void A_whole_interval_tests_a_points_interval()
    {
        var whole = new WholeInterval(TqlParser.Parse("tenant = 'a' and not (hour_of_day(@Timestamp) = 12)", TqlTarget.Metrics), default);
        var result = SqlTranslator.Translate(whole, DuckDbDialect.Instance, target: TqlTarget.Metrics);

        Assert.Equal(
            "((type = $tql0 AND (coalesce(CASE WHEN json_type(attributes, $tql3) = 'VARCHAR' THEN json_extract_string(attributes, $tql3) END = $tql4, false) AND (NOT coalesce(CAST((epoch_us(timestamp) % 86400000000 + 86400000000) % 86400000000 // 3600000000 AS DOUBLE) = CAST($tql5 AS DOUBLE), false)))) OR (type <> $tql0 AND temporality = $tql1 AND start_time > $tql2 AND start_time < timestamp AND (coalesce(CASE WHEN json_type(attributes, $tql3) = 'VARCHAR' THEN json_extract_string(attributes, $tql3) END = $tql4, false) AND ((NOT coalesce(CAST((epoch_us(timestamp) % 86400000000 + 86400000000) % 86400000000 // 3600000000 AS DOUBLE) = CAST($tql5 AS DOUBLE), false)) AND (NOT coalesce(CAST((epoch_us(start_time) % 86400000000 + 86400000000) % 86400000000 // 3600000000 AS DOUBLE) = CAST($tql5 AS DOUBLE), false)) AND (epoch_us(timestamp) - epoch_us(start_time) <= 3600000000)))) OR (coalesce(CASE WHEN json_type(attributes, $tql3) = 'VARCHAR' THEN json_extract_string(attributes, $tql3) END = $tql4, false) AND false))",
            result.Sql);
        Assert.Equal(["Gauge", "Delta", DateTimeOffset.UnixEpoch, "/tenant", "a", 12d], result.Parameters.Select(p => p.Value));
        Assert.Throws<NotSupportedException>(() => SqlTranslator.Translate(whole, DuckDbDialect.Instance, target: TqlTarget.Events));
        Assert.Equal("(epoch_us(b) - epoch_us(a) <= 3600000000)", DuckDbDialect.Instance.IntervalAtMost("a", "b", TimeSpan.FromHours(1)));

        // The cumulative 403 check's: a sum or histogram that isn't a delta (council r2).
        var cumulative = SqlTranslator.Translate(new CumulativePoint(default), DuckDbDialect.Instance, target: TqlTarget.Metrics);
        Assert.Equal("(type <> $tql0 AND temporality <> $tql1)", cumulative.Sql);
        Assert.Equal(["Gauge", "Delta"], cumulative.Parameters.Select(p => p.Value));
        Assert.Throws<NotSupportedException>(() => SqlTranslator.Translate(new CumulativePoint(default), DuckDbDialect.Instance, target: TqlTarget.Events));
    }

    [Fact]
    public void Parameter_prefix_is_configurable()
    {
        var result = SqlTranslator.Translate(TqlParser.Parse("@Level = 'Error'"), DuckDbDialect.Instance, "f");

        Assert.Equal("(level = $f0)", result.Sql);
        Assert.Equal("f0", Assert.Single(result.Parameters).Name);
    }

    [Fact]
    public void Typed_attribute_columns_replace_the_json_value_of_attribute_paths_as_their_type()
    {
        static string? Columns(IReadOnlyList<string> path, SqlType type) => (path, type) switch
        {
            (["Path"], SqlType.String) => "p_str",
            (["Elapsed"], SqlType.Number) => "e_num",
            (["Client", "Ip"], SqlType.String) => "ip_str",
            _ => null,
        };

        // The nested path Client -> Ip reads its column; the top-level key "Client.Ip" and Client itself never do.
        var nested = SqlTranslator.Translate(
            TqlParser.Parse("Client.Ip = 'a' and `Client.Ip` = 'b' and Client = 'c'"), DuckDbDialect.Instance, columns: Columns);
        Assert.Equal(
            "(coalesce(ip_str = $tql0, false) AND " +
            $"coalesce({Str.Replace("$tql0", "$tql1", StringComparison.Ordinal)} = $tql2, false) AND " +
            $"coalesce({Str.Replace("$tql0", "$tql3", StringComparison.Ordinal)} = $tql4, false))",
            nested.Sql);
        Assert.Equal(["a", "/Client.Ip", "b", "/Client", "c"], nested.Parameters.Select(p => p.Value));

        var filter = SqlTranslator.Translate(
            TqlParser.Parse("Path like '/a%' and Elapsed > 5 and Path = 1 and has(Path) and Http.Path = 'x'"), DuckDbDialect.Instance, columns: Columns);
        var aggregate = SqlTranslator.TranslateAggregate(
            TqlParser.ParseAggregate("select percentile(Elapsed, 95), count(Path)"), DuckDbDialect.Instance, "events", [], "10", columns: Columns);

        Assert.Equal(
            "(coalesce(p_str LIKE $tql0 ESCAPE '\\', false) AND coalesce(e_num > $tql1, false) AND " +
            $"coalesce({Num.Replace("$tql0", "$tql2", StringComparison.Ordinal)} = $tql3, false) AND " +
            "(NOT (coalesce(json_type(attributes, $tql2), 'NULL') = 'NULL')) AND " +
            $"coalesce({Str.Replace("$tql0", "$tql4", StringComparison.Ordinal)} = $tql5, false))",
            filter.Sql);
        Assert.Equal(
            $"SELECT quantile_cont(e_num, $tql0) AS a0, count({AggregateTests.JsonText("$tql1")}) AS a1 FROM events LIMIT 10",
            aggregate.Sql);
    }

    [Theory]
    [InlineData("a/b", "/a~1b")]
    [InlineData("a~b", "/a~0b")]
    [InlineData("~/", "/~0~1")]
    [InlineData("it's", "/it's")]
    public void Json_paths_are_escaped_json_pointers(string key, string pointer) =>
        Assert.Equal(pointer, DuckDbDialect.Instance.JsonPath([key]));
}
