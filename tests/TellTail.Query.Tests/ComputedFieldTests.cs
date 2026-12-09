using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>Computed fields (<c>$name</c>) and <c>extract()</c>: parsing, errors, limits and SQL on both dialects.</summary>
public sealed class ComputedFieldTests
{
    private static readonly ComputedFields Fields = new(
    [
        ("user", ComputedFields.RegexDefinition("@Message", @"user=(\w+)")),
        ("kb", "Bytes / 1024"),
        ("path", "Http.Request.Path"),
        ("lvl", "@Level"),
        ("outcome", "if StatusCode >= 500 then 'error' else 'ok'"),
        ("host", "@Resource.host.name"),
        ("broken", "a +"),
    ]);

    [Theory]
    [InlineData("$user = 'bob'", "($user = 'bob')")]
    [InlineData("'bob' = $USER", "('bob' = $user)")]
    [InlineData("$kb > 10", "($kb > 10)")]
    [InlineData("$kb * 2 > $kb + 1", "(($kb * 2) > ($kb + 1))")]
    [InlineData("$path like '/api/%'", "($path like '/api/%')")]
    [InlineData("$user ci_contains 'BO' and has($kb)", "(($user ci_contains 'BO') and has($kb))")]
    [InlineData("$user in ['a', 'b', null]", "($user in ['a', 'b', null])")]
    [InlineData("$lvl >= 'warning'", "($lvl >= 'Warning')")]
    [InlineData("starts_with($host, 'web') or lower($user) = 'x'", "(starts_with($host, 'web') or (lower($user) = 'x'))")]
    [InlineData("if $kb > 1 then $user else 'none' = 'bob'", "((if ($kb > 1) then $user else 'none') = 'bob')")]
    [InlineData("$outcome != 'ok'", "($outcome != 'ok')")]
    [InlineData("$user = null", "($user = null)")]
    public void Parses_references(string tql, string expected)
    {
        Assert.Equal(expected, TqlParser.Parse(tql, computed: Fields).ToString());
        Assert.Equal(expected, TqlParser.Parse(expected, computed: Fields).ToString());
    }

    [Fact]
    public void A_reference_stands_for_its_definition()
    {
        var comparison = Assert.IsType<ValueComparison>(TqlParser.Parse("$kb > 10", computed: Fields));
        var field = Assert.IsType<ComputedProperty>(comparison.Left);

        Assert.Equal("kb", field.Name);
        Assert.Equal("(Bytes / 1024)", field.Value.ToString());
        Assert.Null(field.Alias);
        Assert.Equal(ValueTypes.Number, field.Types());

        // A field that is a property compares as it does (its literal typed for it: @Level orders by severity).
        var alias = Assert.IsType<Comparison>(TqlParser.Parse("$lvl > 'error'", computed: Fields));
        Assert.Equal("@Level", Assert.IsType<ComputedProperty>(alias.Property).Alias!.ToString());
        Assert.Equal("Error", Assert.IsType<StringLiteral>(alias.Value).Value);
    }

    [Fact]
    public void Aggregates_and_group_by_take_references()
    {
        var query = TqlParser.ParseAggregate(
            "select count(*), sum($kb), count(distinct $user), last($path) where has($user) group by $user, $outcome order by sum($kb) desc", Fields);

        Assert.Equal(["$user", "$outcome", "count(*)", "sum($kb)", "count(distinct $user)", "last($path)"], query.Columns.Select(c => c.Name));
        Assert.Equal([ColumnType.String, ColumnType.String, ColumnType.Number, ColumnType.Number, ColumnType.Number, ColumnType.Json], query.Columns.Select(c => c.Type));
        Assert.IsType<PropertyGroup>(query.GroupBy[0]);
    }

    [Theory]
    [InlineData("$nope = 1", "Unknown computed field $nope; use one of $broken, $host, $kb", 0, 5)]
    [InlineData("$broken = 1", "Computed field $broken has a definition that doesn't parse", 0, 7)]
    [InlineData("$kb = 'x'", "$kb is a number and 'x' is text, so they can't be compared", 0, 9)]
    [InlineData("$kb like 'x%'", "$kb is a number, not text, so it can't be used with like", 4, 4)]
    [InlineData("$kb in [1, 'x']", "$kb is a number and 'x' is text, so they can't be compared", 11, 3)]
    [InlineData("$user > 5", "$user is text and 5 is a number", 0, 9)]
    [InlineData("$lvl > 'loud'", "@Level > compares severity", 7, 6)]
    [InlineData("$user.name = 'x'", "$user is a computed field, which has no keys or elements", 0, 6)]
    [InlineData("$user[0] = 'x'", "$user is a computed field, which has no keys or elements", 0, 6)]
    [InlineData("$ = 1", "Expected a computed field name after '$'", 0, 1)]
    [InlineData("$1 = 1", "Expected a computed field name after '$'", 0, 1)]
    [InlineData("$kb", "Expected a comparison for $kb", 0, 3)]
    public void Reports_reference_errors(string tql, string message, int start, int length)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.Parse(tql, computed: Fields));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(start, length), error.Span);
    }

    [Theory]
    [InlineData("select sum($user)", "sum() works on numbers; $user is text")]
    [InlineData("select count(*) having $kb > 1", "having tests aggregates; $kb is a property of events")]
    [InlineData("select count(*) group by $kb order by $user", "order by takes a group key or aggregates; $user is neither")]
    public void Reports_aggregate_errors(string tql, string message) =>
        Assert.Contains(message, Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(tql, Fields)).Message, StringComparison.Ordinal);

    [Fact]
    public void Where_no_fields_are_given_a_reference_is_an_error()
    {
        Assert.Contains("can't be used here", Assert.Throws<TqlException>(() => TqlParser.Parse("$user = 'x'")).Message, StringComparison.Ordinal);
        Assert.Contains("there are none yet", Assert.Throws<TqlException>(() => TqlParser.Parse("$user = 'x'", computed: ComputedFields.Empty)).Message, StringComparison.Ordinal);
        Assert.Contains("span filters can't use them", Assert.Throws<TqlException>(() => TqlParser.Parse("$user = 'x'", TqlTarget.Spans, Fields)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void References_are_bounded_by_what_their_definitions_add()
    {
        var definition = $"if a = '{new string('x', 400)}' then 1 else 2";
        var fits = ComputedFields.MaxExpansion / definition.Length;
        var big = new ComputedFields([("big", definition)]);
        var ok = string.Join(" or ", Enumerable.Repeat("$big > 1", fits));
        Assert.NotNull(TqlParser.Parse(ok, computed: big));

        var error = Assert.Throws<TqlException>(() => TqlParser.Parse(ok + " or $big > 2", computed: big));
        Assert.Contains($"over {ComputedFields.MaxExpansion} characters", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Bytes / 1024", "(Bytes / 1024)")]
    [InlineData("Http.Request.Path", "Http.Request.Path")]
    [InlineData("@Resource.host.name", "@Resource.host.name")]
    [InlineData("extract(@Message, 'user=(\\w+)')", "extract(@Message, 'user=(\\w+)')")]
    [InlineData("lower(@Service)", "lower(@Service)")]
    [InlineData("if a > 1 then 'big' else 'small'", "(if (a > 1) then 'big' else 'small')")]
    [InlineData("hour_of_day(@Timestamp)", "hour_of_day(@Timestamp)")]
    public void Parses_definitions(string definition, string expected) =>
        Assert.Equal(expected, TqlParser.ParseComputedField(definition).ToString());

    [Theory]
    [InlineData("", "Enter a definition", 0, 0)]
    [InlineData("a = 1", "holds a value, not a condition", 0, 5)]
    [InlineData("'x'", "computed from each event", 0, 3)]
    [InlineData("42", "computed from each event", 0, 2)]
    [InlineData("@Timestamp", "@Timestamp can only be compared", 0, 10)]
    [InlineData("@Id", "@Id can only be compared", 0, 3)]
    [InlineData("now()", "now() can only be compared", 0, 5)]
    [InlineData("Tags[?]", "[?] and [*] test the elements", 0, 7)]
    [InlineData("$other", "can't use another one", 0, 6)]
    [InlineData("count(*)", "is an aggregate", 0, 5)]
    [InlineData("if a = 1 then 1 else 'x'", "branches of if have different types", 14, 10)]
    [InlineData("if a = 1 then b else c", "Can't tell whether this if gives", 0, 22)]
    [InlineData("if a = 1 then true else false", "holds a number or text; this is a boolean", 0, 29)]
    [InlineData("a b", "Expected the end of the definition", 2, 1)]
    [InlineData("extract(@Message, '(?<n>a)')", "Named groups aren't supported", 19, 3)]
    [InlineData("extract(@Message, '([a-z]*)+=')", "can't be repeated with *, + or {n,m} in extract()", 19, 8)]
    public void Reports_definition_errors(string definition, string message, int start, int length)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseComputedField(definition));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(start, length), error.Span);
    }

    [Fact]
    public void Definitions_are_bounded()
    {
        Assert.NotNull(TqlParser.ParseComputedField("a" + new string('b', ComputedFields.MaxDefinitionLength - 1)));
        Assert.Contains(
            "Definition is too long (over 1000 characters)",
            Assert.Throws<TqlException>(() => TqlParser.ParseComputedField(new string('b', ComputedFields.MaxDefinitionLength + 1))).Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("user", true)]
    [InlineData("_x1", true)]
    [InlineData("User_Name2", true)]
    [InlineData("1x", false)]
    [InlineData("a-b", false)]
    [InlineData("é", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Names_are_plain(string? name, bool valid) => Assert.Equal(valid, ComputedFields.IsValidName(name));

    [Fact]
    public void Regex_definitions_quote_the_pattern()
    {
        var definition = ComputedFields.RegexDefinition("@Message", "it's (\\d+)");

        Assert.Equal("extract(@Message, 'it''s (\\d+)')", definition);
        var call = Assert.IsType<FunctionCall>(TqlParser.ParseComputedField(definition));
        Assert.Equal("it's (\\d+)", Assert.IsType<StringLiteral>(call.Arguments[1]).Value);
    }

    [Fact]
    public void Finds_references_without_parsing()
    {
        Assert.Equal(["user", "KB"], TqlParser.ComputedFieldReferences("$user = 'x' and '$no' = a and $KB > 1"));
        Assert.Equal(["a"], TqlParser.ComputedFieldReferences("$a = 1 and ! $b = 1"));
        Assert.Empty(TqlParser.ComputedFieldReferences("select count(*) group by @Service"));
    }

    [Fact]
    public void Counts_what_references_add()
    {
        // Each reference counts its definition, unknown names nothing.
        Assert.Equal("Bytes / 1024".Length * 2, Fields.Expansion("$kb > 1 and $KB < 9"));
        Assert.Equal("Bytes / 1024".Length, Fields.Expansion("$kb > 1 and $nope = 1"));
        Assert.Equal(0, Fields.Expansion("@Level = 'Error'"));
    }

    [Theory]
    [InlineData("extract(@Message, 'user=(\\w+)') = 'bob'", "(extract(@Message, 'user=(\\w+)') = 'bob')")]
    [InlineData("extract(a, '\\d+') = '1'", "(extract(a, '\\d+') = '1')")]
    public void Parses_extract(string tql, string expected) => Assert.Equal(expected, TqlParser.Parse(tql).ToString());

    [Theory]
    [InlineData("extract(@Message) = 'x'", "extract() takes two arguments", 0, 17)]
    [InlineData("extract(@Message, a) = 'x'", "takes its regular expression as a quoted string", 18, 1)]
    [InlineData("extract(5, 'a') = 'x'", "extract() works on text; 5 is a number", 8, 1)]
    [InlineData("extract(@Message, 'a(') = 'x'", "Missing ')'", 20, 1)]
    [InlineData("extract(@Message, 'k(x?)*=') = 'x'", "can't be repeated with *, + or {n,m} in extract()", 20, 4)]
    [InlineData("extract(@Message, 'a') > 1", "is text and 1 is a number", 0, 26)]
    public void Reports_extract_errors(string tql, string message, int start, int length)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.Parse(tql));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(start, length), error.Span);
    }

    public static TheoryData<string, string, object[]> DuckDb => new()
    {
        {
            "$user = 'bob'",
            "coalesce(CASE WHEN regexp_matches(message, $tql0) THEN regexp_extract(message, $tql0, 2) END = $tql1, false)",
            [@"(user=(\w+))", "bob"]
        },
        {
            "extract(@Message, 'id \\d+') = 'id 1'",
            "coalesce(CASE WHEN regexp_matches(message, $tql0) THEN regexp_extract(message, $tql0, 1) END = $tql1, false)",
            [@"(id \d+)", "id 1"]
        },
        {
            "$user like 'b%'",
            "coalesce(CASE WHEN regexp_matches(message, $tql0) THEN regexp_extract(message, $tql0, 2) END LIKE $tql1 ESCAPE '\\', false)",
            [@"(user=(\w+))", "b%"]
        },
        {
            "has($user)",
            "(NOT (CASE WHEN regexp_matches(message, $tql0) THEN regexp_extract(message, $tql0, 2) END IS NULL))",
            [@"(user=(\w+))"]
        },
    };

    // A field that is a property is that property, in SQL too.
    [Theory]
    [InlineData("$path = '/x'", "Http.Request.Path = '/x'")]
    [InlineData("$path in ['/a', 1, null]", "Http.Request.Path in ['/a', 1, null]")]
    [InlineData("$path like '/a%' or has($path)", "Http.Request.Path like '/a%' or has(Http.Request.Path)")]
    [InlineData("$lvl >= 'Warning'", "@Level >= 'Warning'")]
    [InlineData("$host != 'web'", "@Resource.host.name != 'web'")]
    [InlineData("length($path) = 2", "length(Http.Request.Path) = 2")]
    public void Translates_a_property_field_as_its_property(string tql, string written)
    {
        foreach (ISqlDialect dialect in new ISqlDialect[] { DuckDbDialect.Instance, ClickHouseDialect.Instance })
        {
            var expected = SqlTranslator.Translate(TqlParser.Parse(written), dialect);
            var actual = SqlTranslator.Translate(TqlParser.Parse(tql, computed: Fields), dialect);

            Assert.Equal(expected.Sql, actual.Sql);
            Assert.Equal(expected.Parameters, actual.Parameters);
        }
    }

    // Every reference to a field shares its parsed definition, so a comparison can hold the same property node twice
    // (read once for both sides); what it matches is checked in StorageConformanceTests.
    [Theory]
    [InlineData("$path = $path")]
    [InlineData("$path != $path")]
    [InlineData("$path = $path and ($path != $PATH or $path in [1, 'a'])")]
    [InlineData("$path = Http.Request.Path")]
    [InlineData("$outcome = $outcome or $kb != $kb")]
    [InlineData("$user = $user and lower($user) != $user")]
    public void Translates_a_field_used_twice(string tql)
    {
        foreach (ISqlDialect dialect in new ISqlDialect[] { DuckDbDialect.Instance, ClickHouseDialect.Instance })
        {
            Assert.NotEmpty(SqlTranslator.Translate(TqlParser.Parse(tql, computed: Fields), dialect).Sql);
        }
    }

    /// <summary>
    /// An in list with no values (which the parser refuses, but a filter built in code can hold) is false, on a computed
    /// field as on a property, not <c>()</c>.
    /// </summary>
    [Theory]
    [InlineData("$kb in [1, 2]")]
    [InlineData("$user in ['a']")]
    [InlineData("Bytes in [1, 2]")]
    public void An_in_list_without_values_is_false(string tql)
    {
        var list = Assert.IsType<InList>(TqlParser.Parse(tql, computed: Fields));
        foreach (ISqlDialect dialect in new ISqlDialect[] { DuckDbDialect.Instance, ClickHouseDialect.Instance })
        {
            Assert.Equal("false", SqlTranslator.Translate(list with { Values = [] }, dialect).Sql);
            Assert.Equal("(NOT false)", SqlTranslator.Translate(list with { Values = [], Negated = true }, dialect).Sql);
        }
    }

    [Theory]
    [MemberData(nameof(DuckDb))]
    public void Translates_to_duckdb(string tql, string sql, object[] values)
    {
        var result = SqlTranslator.Translate(TqlParser.Parse(tql, computed: Fields), DuckDbDialect.Instance);

        Assert.Equal(sql, result.Sql);
        Assert.Equal(values, result.Parameters.Select(p => p.Value));
    }

    public static TheoryData<string, string, object[]> ClickHouse => new()
    {
        {
            "$user = 'bob'",
            "coalesce(if(match(message, {tql0:String}), extract(message, {tql0:String}), NULL) = {tql1:String}, false)",
            [@"(?-s)\b\B|(?:user=(\w+))", "bob"]
        },
        {
            "$user in ['a', 'b']",
            // The extract written once for both values (#206).
            "arrayMap(tql_l1 -> (coalesce(tql_l1 = {tql1:String}, false) OR coalesce(tql_l1 = {tql2:String}, false)), "
            + "[if(match(message, {tql0:String}), extract(message, {tql0:String}), NULL)])[1]",
            [@"(?-s)\b\B|(?:user=(\w+))", "a", "b"]
        },
    };

    [Theory]
    [MemberData(nameof(ClickHouse))]
    public void Translates_to_clickhouse(string tql, string sql, object[] values)
    {
        var result = SqlTranslator.Translate(TqlParser.Parse(tql, computed: Fields), ClickHouseDialect.Instance);

        Assert.Equal(sql, result.Sql);
        Assert.Equal(values, result.Parameters.Select(p => p.Value));
    }

    [Fact]
    public void A_number_that_may_be_NaN_in_a_list_is_checked_once_for_all_its_values()
    {
        // a - b is NaN for inf - inf: NULL instead, checked as the value is bound, not at each comparison (#206).
        var fields = new ComputedFields([("d", "a - b")]);
        foreach (ISqlDialect dialect in new ISqlDialect[] { DuckDbDialect.Instance, ClickHouseDialect.Instance })
        {
            int Checks(string tql) => SqlTranslator.Translate(TqlParser.Parse(tql, computed: fields), dialect).Sql.ToLowerInvariant().Split("isnan(").Length - 1;
            Assert.Equal(1, Checks("$d = 1"));
            Assert.Equal(1, Checks("$d in [1, 2, 3]"));
        }
    }

    [Fact]
    public void Refuses_an_extract_pattern_in_a_filter_built_without_the_parser()
    {
        var parsed = (ValueComparison)TqlParser.Parse("extract(@Message, 'user=(\\w+)') = 'bob'");
        var call = (FunctionCall)parsed.Left;
        var tampered = parsed with { Left = call with { Arguments = [call.Arguments[0], new StringLiteral("(a?)+", call.Arguments[1].Span)] } };

        foreach (ISqlDialect dialect in new ISqlDialect[] { DuckDbDialect.Instance, ClickHouseDialect.Instance })
        {
            Assert.NotEmpty(SqlTranslator.Translate(parsed, dialect).Sql);
            var error = Assert.Throws<TqlException>(() => SqlTranslator.Translate(tampered, dialect));
            Assert.Contains("A capturing group that can match empty text can't be repeated", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Translates_aggregates_over_references()
    {
        var query = TqlParser.ParseAggregate("select sum($kb) group by $user", Fields);

        var sql = SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "100").Sql;

        Assert.Contains("CASE WHEN regexp_matches(message, $tql0) THEN regexp_extract(message, $tql0, 2) END AS g0", sql, StringComparison.Ordinal);
        Assert.Contains("sum(", sql, StringComparison.Ordinal);
        Assert.Contains("GROUP BY g0", sql, StringComparison.Ordinal);
    }
}
