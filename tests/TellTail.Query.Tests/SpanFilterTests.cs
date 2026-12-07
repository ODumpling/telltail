using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>Filters parsed and translated for <see cref="TqlTarget.Spans"/>.</summary>
public sealed class SpanFilterTests
{
    public static TheoryData<string, string, object[]> Golden => new()
    {
        { "@Name = 'GET /'", "(name = $tql0)", ["GET /"] },
        { "@Status = 'error'", "(status = $tql0)", ["Error"] },
        { "@Kind != 'CLIENT'", "(kind <> $tql0)", ["Client"] },
        { "@Duration > 500", "((duration_ns / 1000000.0) > $tql0)", [500.0] },
        { "@Service = 'api'", "coalesce(service = $tql0, false)", ["api"] },
        { "@Timestamp >= '2026-12-03T10:00:00Z'", "(start >= $tql0)", [DateTimeOffset.Parse("2026-12-03T10:00:00Z")] },
        { "'orders'", "(contains(lower(name), lower($tql0)))", ["orders"] },
        { "@Name matches '^GET /api/'", "(regexp_matches(name, $tql0))", ["(^GET /api/)"] },
        { "@Status in ['error', 'OK', 'nope']", "(status IN ($tql0, $tql1, $tql2))", ["Error", "Ok", "nope"] },
        { "@Duration not in [1, 2.5]", "(NOT (((duration_ns / 1000000.0) + 0) IN ($tql0, $tql1)))", [1.0, 2.5] },
        { "@ErrorGroup = '0123456789abcdef'", "coalesce(error_group = $tql0, false)", ["0123456789abcdef"] },
        { "has(@ErrorGroup)", "(NOT (error_group IS NULL))", [] },
    };

    [Theory]
    [MemberData(nameof(Golden))]
    public void Translates_to_span_columns(string tql, string sql, object[] values)
    {
        var result = SqlTranslator.Translate(TqlParser.Parse(tql, TqlTarget.Spans), DuckDbDialect.Instance, target: TqlTarget.Spans);

        Assert.Equal(sql, result.Sql);
        Assert.Equal(values, result.Parameters.Select(p => p.Value));
    }

    [Theory]
    [InlineData("@Level = 'Error'", TqlTarget.Spans, "Unknown span property @Level; use one of @Timestamp, @TraceId, @SpanId, @Service, @Environment, @Name, @Kind, @Status, @Duration")]
    [InlineData("@Message = 'x'", TqlTarget.Spans, "Unknown span property @Message")]
    [InlineData("@Pattern = '0123456789abcdef'", TqlTarget.Spans, "Unknown span property @Pattern")]
    [InlineData("@Duration > 5", TqlTarget.Events, "Unknown built-in property @Duration")]
    [InlineData("@Status = 'Error'", TqlTarget.Events, "Unknown built-in property @Status")]
    [InlineData("@Duration > '5'", TqlTarget.Spans, "@Duration is in milliseconds")]
    [InlineData("@Duration like '5%'", TqlTarget.Spans, "@Duration isn't text")]
    [InlineData("", TqlTarget.Spans, "@Status = 'Error'")]
    public void Built_ins_are_checked_against_the_target(string tql, TqlTarget target, string message)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.Parse(tql, target));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }
}
