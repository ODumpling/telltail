using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>Array elements (<c>[?]</c>, <c>[*]</c>) and indexes (<c>[0]</c>) in attribute paths: parsing, errors and SQL.</summary>
public sealed class ArrayTests
{
    [Theory]
    [InlineData("Tags[?] = 'beta'", "(Tags[?] = 'beta')")]
    [InlineData("Items[*].Qty > 0", "(Items[*].Qty > 0)")]
    [InlineData("0 < Items[*].Qty", "(Items[*].Qty > 0)")]
    [InlineData("Items[0].Sku = 'A1'", "(Items.`0`.Sku = 'A1')")]
    [InlineData("Matrix[0][12] = 1", "(Matrix.`0`.`12` = 1)")]
    [InlineData("Orders[?].Items[*].Qty > 0", "(Orders[?].Items[*].Qty > 0)")]
    [InlineData("Matrix[?][0] = 1", "(Matrix[?].`0` = 1)")]
    [InlineData("Matrix[*][?] = 1", "(Matrix[*][?] = 1)")]
    [InlineData("a.b[?].`c.d` = 1", "(a.b[?].`c.d` = 1)")]
    [InlineData("`a.b`[?] = 1", "(`a.b`[?] = 1)")]
    [InlineData("`in`[?] = 1 and x in['a']", "((`in`[?] = 1) and (x in ['a']))")]
    [InlineData("in.x[?] = 1", "(in.x[?] = 1)")]
    [InlineData("not Tags[?] in ['a', 'b']", "(not (Tags[?] in ['a', 'b']))")]
    [InlineData("Tags[?] not in ['a']", "(Tags[?] not in ['a'])")]
    [InlineData("Tags[?] like 'a%' or Tags[*] ci_contains 'x'", "((Tags[?] like 'a%') or (Tags[*] ci_contains 'x'))")]
    [InlineData("has(Items[?].Sku)", "has(Items[?].Sku)")]
    [InlineData("starts_with(Tags[?], 'a')", "starts_with(Tags[?], 'a')")]
    [InlineData("length(Tags) > 2", "(length(Tags) > 2)")]
    [InlineData("length(Tags[?]) > 2", "(length(Tags[?]) > 2)")]
    [InlineData("typeof(Tags[*]) = 'string'", "(typeof(Tags[*]) = 'string')")]
    [InlineData("Items[?].Qty * 2 > Items[0].Max", "((Items[?].Qty * 2) > Items.`0`.Max)")]
    [InlineData("if Tags[?] = 'a' then 1 else 0 = 1", "((if (Tags[?] = 'a') then 1 else 0) = 1)")]
    public void Parses_elements_and_indexes(string tql, string expected)
    {
        Assert.Equal(expected, TqlParser.Parse(tql).ToString());
        Assert.Equal(expected, TqlParser.Parse(expected).ToString());
    }

    [Fact]
    public void A_condition_on_an_element_is_matched_for_each_element()
    {
        var match = Assert.IsType<ArrayMatch>(TqlParser.Parse("Items[*].Qty > 0"));
        Assert.Equal(Quantifier.Every, match.Quantifier);
        Assert.Equal(["Items"], Assert.IsType<AttributeProperty>(match.Array).Path);

        var comparison = Assert.IsType<Comparison>(match.Condition);
        var element = Assert.IsType<ElementProperty>(comparison.Property);
        Assert.Equal(["Qty"], element.Path);
        Assert.Equal(new TextSpan(0, 16), match.Span);
    }

    [Fact]
    public void Elements_of_elements_nest_outermost_first()
    {
        var outer = Assert.IsType<ArrayMatch>(TqlParser.Parse("Orders[?].Items[*].Qty > 0"));
        Assert.Equal(Quantifier.Any, outer.Quantifier);
        Assert.Equal(["Orders"], Assert.IsType<AttributeProperty>(outer.Array).Path);

        var inner = Assert.IsType<ArrayMatch>(outer.Condition);
        Assert.Equal(Quantifier.Every, inner.Quantifier);
        Assert.Equal(["Items"], Assert.IsType<ElementProperty>(inner.Array).Path);
        Assert.Equal(["Qty"], Assert.IsType<ElementProperty>(Assert.IsType<Comparison>(inner.Condition).Property).Path);
    }

    [Fact]
    public void Conditions_on_elements_inside_an_if_are_matched_on_their_own()
    {
        // The if's condition matches any element of Tags; the comparison, every element of Items.
        var match = Assert.IsType<ArrayMatch>(TqlParser.Parse("(if Tags[?] = 'a' then Items[*].Qty else 0) > 1"));
        Assert.Equal(Quantifier.Every, match.Quantifier);
        Assert.Equal(["Items"], Assert.IsType<AttributeProperty>(match.Array).Path);

        var conditional = Assert.IsType<Conditional>(Assert.IsType<ValueComparison>(match.Condition).Left);
        var inner = Assert.IsType<ArrayMatch>(conditional.Condition);
        Assert.Equal(Quantifier.Any, inner.Quantifier);
        Assert.Equal(["Tags"], Assert.IsType<AttributeProperty>(inner.Array).Path);
        Assert.IsType<ElementProperty>(conditional.Then);
    }

    [Theory]
    [InlineData("Tags[x] = 1", "After a name, [ takes an array index, ? or *", 4, 1)]
    [InlineData("Tags[] = 1", "After a name, [ takes an array index, ? or *", 4, 1)]
    [InlineData("Tags[-1] = 1", "After a name, [ takes an array index, ? or *", 4, 1)]
    [InlineData("Tags[1 = 1", "After a name, [ takes an array index, ? or *", 4, 1)]
    [InlineData("Tags[01] = 1", "without leading zeros", 4, 4)]
    [InlineData("Tags[2147483647] = 1", "Array index is too large", 4, 12)]
    [InlineData("Tags[99999999999] = 1", "Array index is too large", 4, 13)]
    [InlineData("a[?][?][?][?][?] = 1", "Too many [?] and [*] in one path (over 4)", 13, 3)]
    [InlineData("Items[?].a > Items[?].b", "A condition can name one array element", 13, 10)]
    [InlineData("starts_with(Tags[?], Tags[*])", "A condition can name one array element", 21, 7)]
    [InlineData("Tags[?]", "Expected a comparison for Tags[?]", 0, 7)]
    [InlineData("Tags [?] = 'x'", "Write [ right after the name, with no space: Tags[0], Tags[?] or Tags[*]", 5, 1)]
    [InlineData("a = 1 and Items [0].Sku = 'x'", "Write [ right after the name", 16, 1)]
    [InlineData("(Tags [0] = 'x')", "Write [ right after the name", 6, 1)]
    [InlineData("a = Tags [0]", "Write [ right after the name", 9, 1)]
    [InlineData("Tags or ['x']", "Expected a comparison for Tags", 0, 4)]
    [InlineData("x in [1] and Tags and [1]", "Expected a comparison for Tags", 13, 4)]
    [InlineData("@Resource.x[0] = 'a'", "Expected a comparison for @Resource.x", 0, 11)]
    public void Reports_array_errors(string tql, string message, int start, int length)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.Parse(tql));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(start, length), error.Span);
    }

    [Theory]
    [InlineData("select count(*) group by Tags[?]")]
    [InlineData("select sum(Items[*].Qty)")]
    [InlineData("select count(distinct Tags[?])")]
    [InlineData("select count(*) group by length(Tags[?])")]
    public void Aggregates_and_group_keys_take_no_elements(string query) =>
        Assert.Contains("[?] and [*] test the elements of an array in a condition", Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(query)).Message, StringComparison.Ordinal);

    [Fact]
    public void Aggregates_take_indexes_and_conditions_on_elements()
    {
        var query = TqlParser.ParseAggregate("select sum(if Tags[?] = 'a' then 1 else 0), max(length(Tags)) where Items[*].Qty > 0 group by Tags[0]");

        Assert.IsType<ArrayMatch>(query.Where);
        Assert.Equal("Tags.`0`", Assert.Single(query.GroupBy).ToString());
    }

    [Fact]
    public void Translates_to_duckdb()
    {
        var result = SqlTranslator.Translate(TqlParser.Parse("Orders[?].Items[*].Qty > 0"), DuckDbDialect.Instance);

        Assert.Equal(
            "coalesce(list_bool_or(list_transform(CASE WHEN json_type(attributes, $tql0) = 'ARRAY' THEN json_extract(json_extract(attributes, $tql0), '$[*]') END, "
            + "lambda tql_e0: (coalesce(json_type(tql_e0, $tql1), '') = 'ARRAY' AND coalesce(list_bool_and(list_transform("
            + "CASE WHEN json_type(tql_e0, $tql1) = 'ARRAY' THEN json_extract(json_extract(tql_e0, $tql1), '$[*]') END, "
            + "lambda tql_e1: coalesce(CASE WHEN json_type(tql_e1, $tql2) IN ('BIGINT', 'UBIGINT', 'DOUBLE') THEN CAST(json_extract_string(tql_e1, $tql2) AS DOUBLE) END "
            + "> $tql3, false))), true)))), false)",
            result.Sql);
        Assert.Equal(["/Orders", "/Items", "/Qty", 0.0], result.Parameters.Select(p => p.Value));
    }

    [Fact]
    public void Translates_to_clickhouse()
    {
        var result = SqlTranslator.Translate(TqlParser.Parse("Tags[?] = 'beta' and Items[*] = 1"), ClickHouseDialect.Instance);

        Assert.StartsWith("(arrayExists(tql_e0 -> coalesce(arrayMap(tql_r -> if(JSONType(tql_r) = 'String' AND startsWith(tql_r, '\"'), JSONExtractString(tql_r), NULL), [arrayFold((acc, k) -> ", result.Sql, StringComparison.Ordinal);
        Assert.Contains("JSONExtractArrayRaw(arrayFold(", result.Sql, StringComparison.Ordinal);
        Assert.Contains(" AND arrayMap(tql_e0_a -> JSONType(tql_e0_a) = 'Array' AND arrayAll(tql_e0 -> ", result.Sql, StringComparison.Ordinal);
        Assert.Equal(["[\"Tags\"]", "[]", "beta", "[\"Items\"]", 1.0], result.Parameters.Select(p => p.Value));
    }

    /// <summary>
    /// Nested [*] read their arrays under names unique at each depth: ClickHouse's old analyzer binds a lambda inside
    /// one of the same name wrongly (Tags[*] = 'beta' missed matches).
    /// </summary>
    [Fact]
    public void Nested_every_element_lambdas_have_distinct_names_on_clickhouse()
    {
        var sql = SqlTranslator.Translate(TqlParser.Parse("Items[*].Tags[*] = 'x'"), ClickHouseDialect.Instance).Sql;

        Assert.StartsWith("arrayMap(tql_e0_a -> JSONType(tql_e0_a) = 'Array' AND arrayAll(tql_e0 -> arrayMap(tql_e1_a -> ", sql, StringComparison.Ordinal);
        Assert.Equal(1, sql.Split("arrayMap(tql_e0_a -> ").Length - 1);
        Assert.Equal(1, sql.Split("arrayMap(tql_e1_a -> ").Length - 1);
    }

    /// <summary>
    /// No ClickHouse lambda's body binds a lambda parameter of its own name: the old analyzer
    /// (allow_experimental_analyzer = 0) binds the inner one wrongly, and CI runs only the new one.
    /// </summary>
    [Theory]
    [InlineData("Tags[?] = 'beta' and Items[*] = 1")]
    [InlineData("Matrix[*][*] > 0")]
    [InlineData("Nest[*][?][*] = 1")]
    [InlineData("L[*].m[*][*] = 'x' or not L[?].m[*][?] = 'y'")]
    [InlineData("Items[*].Tags[*] = 'x' and Items[?].Tags[?] like 'a%'")]
    [InlineData("U[?] = 18446744073709551615 and W[*].v[?] = W[0].u")]
    [InlineData("W[?].v[?] in [18446744073709551615, 'a', null]")]
    [InlineData("Big[?][?] % 3 = 1 and Big[*] % 2 = 0")]
    [InlineData("length(Items[?]) > 2 and typeof(Items[*]) = 'number'")]
    [InlineData("if Items[?] = 1 then A[*] % 2 else 0 = 1")]
    [InlineData("Items[*].n * 2 > A.b % 7 and n = 18446744073709551615")]
    [InlineData("(if a = b then 'x' else c) = e and Items[?].x = Items[0].y and if Items[?] = Items[0] then 1 else 0 = 1")]
    [InlineData("if Items[?] in [1, 'x', null, 18446744073709551615] then length(a) else b = length(Items[?])")]
    [InlineData("Items[?][?] = Items[0] and Items[*] in [9007199254740993, 'x'] and length(Items[*]) > 1")]
    public void Clickhouse_lambdas_never_nest_inside_one_of_the_same_name(string filter)
    {
        AssertNoSameNamedNesting(SqlTranslator.Translate(TqlParser.Parse(filter), ClickHouseDialect.Instance).Sql);
        AssertNoSameNamedNesting(SqlTranslator.TranslateAggregate(
            TqlParser.ParseAggregate($"select count(Items), count(distinct Big), percentile(Big[0] % 3, 95), max(A.b % 3) where {filter} group by typeof(Big), Items[0]"),
            ClickHouseDialect.Instance, "events", [], "{limit:UInt32}").Sql);
    }

    private static void AssertNoSameNamedNesting(string sql)
    {
        // Blank out strings so their text isn't read as SQL.
        sql = System.Text.RegularExpressions.Regex.Replace(sql, @"'(?:[^'\\]|\\.)*'", m => new string('_', m.Length));
        var lambdas = new List<(string[] Params, int Start, int End)>();
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(sql, @"(?:\(([a-z_0-9]+(?:, [a-z_0-9]+)*)\)|\b([a-z_][a-z_0-9]*)) ->"))
        {
            var start = m.Index + m.Length;
            int end = start, depth = 0;
            for (; end < sql.Length; end++)
            {
                var c = sql[end];
                if (c is '(' or '[') depth++;
                else if (c is ')' or ']' && depth-- == 0) break;
                else if (c == ',' && depth == 0) break;
            }

            lambdas.Add(((m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Split(", "), start, end));
        }

        Assert.NotEmpty(lambdas);
        foreach (var outer in lambdas)
        {
            foreach (var inner in lambdas.Where(l => l.Start > outer.Start && l.End <= outer.End))
            {
                Assert.False(inner.Params.Intersect(outer.Params).Any(), $"A lambda of {string.Join(", ", inner.Params)} sits in one of {string.Join(", ", outer.Params)}: {sql}");
            }
        }
    }

    [Fact]
    public void Length_counts_an_arrays_elements_or_texts_code_points()
    {
        var result = SqlTranslator.Translate(TqlParser.Parse("length(Tags) = 2"), DuckDbDialect.Instance);

        Assert.Equal(
            "coalesce(coalesce(CAST(length(CASE WHEN json_type(attributes, $tql0) = 'VARCHAR' THEN json_extract_string(attributes, $tql0) END) AS DOUBLE), "
            + "CASE WHEN json_type(attributes, $tql0) = 'ARRAY' THEN CAST(json_array_length(attributes, $tql0) AS DOUBLE) END) = CAST($tql1 AS DOUBLE), false)",
            result.Sql);
        Assert.Equal(["/Tags", 2.0], result.Parameters.Select(p => p.Value));

        // A typed (shredded) column for the text is read first; the JSON only when it has no text.
        var shredded = SqlTranslator.Translate(TqlParser.Parse("length(Tags) = 2"), DuckDbDialect.Instance, columns: (path, type) => type == SqlType.String ? "__shred0" : null);
        Assert.StartsWith("coalesce(coalesce(CAST(length(__shred0) AS DOUBLE), ", shredded.Sql, StringComparison.Ordinal);
    }
}
