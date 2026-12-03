using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>Golden tests: TQL → ClickHouse SQL + parameters (run for real by the ClickHouse integration tests).</summary>
public sealed class ClickHouseTranslatorTests
{
    private const string Raw = "arrayFold((acc, k) -> JSONExtractRaw(acc, k), JSONExtract({tql0:String}, 'Array(String)'), attributes)";
    private const string Num = $"if(JSONType({Raw}) IN ('Int64', 'UInt64', 'Double'), JSONExtractFloat({Raw}), NULL)";
    private const string Str = $"if(JSONType({Raw}) = 'String', JSONExtractString({Raw}), NULL)";
    private const string Bool = $"if(JSONType({Raw}) = 'Bool', JSONExtractBool({Raw}) = 1, NULL)";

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
        { "Missing = null", $"(JSONType({Raw}) = 'Null')", ["[\"Missing\"]"] },
        { "Http.`a.b`.`c\"d` = 'x'", $"coalesce({Str} = {{tql1:String}}, false)", ["[\"Http\",\"a.b\",\"c\\u0022d\"]", "x"] },
        {
            "@Resource.service.version = '1.2'",
            "coalesce(if(mapContains(resource, {tql0:String}), resource[{tql0:String}], NULL) = {tql1:String}, false)",
            ["service.version", "1.2"]
        },
        { "@Message like 'a_b%'", "(message LIKE {tql0:String})", ["a\\_b%"] },
        { "'Boom'", "(positionCaseInsensitiveUTF8(message, {tql0:String}) > 0)", ["Boom"] },
        { "@Id = '0193a1b2-0000-7000-8000-000000000001'", "(id = {tql0:UUID})", [Guid.Parse("0193a1b2-0000-7000-8000-000000000001")] },
    };

    [Theory]
    [MemberData(nameof(Golden))]
    public void Translates_to_the_expected_sql(string tql, string sql, object[] values)
    {
        var result = SqlTranslator.Translate(TqlParser.Parse(tql), ClickHouseDialect.Instance);

        Assert.Equal(sql, result.Sql);
        Assert.Equal(values, result.Parameters.Select(p => p.Value));
    }

    [Fact]
    public void Aggregates_bucket_time_and_interpolate_percentiles()
    {
        var statement = SqlTranslator.TranslateAggregate(
            TqlParser.ParseAggregate("select percentile(Elapsed, 95) group by time(5m)"), ClickHouseDialect.Instance, "events", [], "{limit:UInt32}");

        Assert.Equal(
            $"SELECT toStartOfInterval(timestamp, toIntervalMillisecond({{tql0:Int64}})) AS g0, quantileExactInclusive({{tql2:Float64}})({Num.Replace("tql0", "tql1", StringComparison.Ordinal)}) AS a0 "
            + "FROM events GROUP BY g0 ORDER BY g0 ASC, a0 DESC NULLS LAST LIMIT {limit:UInt32}",
            statement.Sql);
        Assert.Equal([300_000L, "[\"Elapsed\"]", 0.95], statement.Parameters.Select(p => p.Value));
    }
}
