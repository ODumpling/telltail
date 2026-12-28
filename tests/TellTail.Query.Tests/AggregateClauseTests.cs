using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary><c>having</c>, <c>order by</c>, <c>limit</c>, <c>first()</c> and <c>last()</c> in aggregate queries.</summary>
public sealed class AggregateClauseTests
{
    [Theory]
    [InlineData("select count(*) group by @Service having count(*) > 10", "select count(*) group by @Service having (count(*) > 10)")]
    [InlineData("select count(*) having COUNT(*) >= 1 AND max(Elapsed) / 2 < 100",
        "select count(*) having ((count(*) >= 1) and ((max(Elapsed) / 2) < 100))")]
    [InlineData("select count(*) group by @Service having sum(if @Level = 'Error' then 1 else 0) > 0",
        "select count(*) group by @Service having (sum(if (@Level = 'Error') then 1 else 0) > 0)")]
    [InlineData("select count(*), avg(Elapsed) group by `http.route` order by avg(Elapsed) desc limit 10",
        "select count(*), avg(Elapsed) group by `http.route` order by avg(Elapsed) desc limit 10")]
    [InlineData("select count(*) group by time(5m), @Level order by time(5m) DESC, @level ASC, count(*)",
        "select count(*) group by time(5m), @Level order by time(5m) desc, @Level, count(*)")]
    [InlineData("select count(*) group by Bytes / 1024 order by Bytes/1024", "select count(*) group by Bytes / 1024 order by Bytes / 1024")]
    [InlineData("select count(*) group by @Service order by sum(Bytes) / count(*) desc, percentile(Elapsed, 95)",
        "select count(*) group by @Service order by sum(Bytes) / count(*) desc, percentile(Elapsed, 95)")]
    [InlineData("select first(@Message), last(Elapsed), last(Http.Status), first(if a > 1 then 'x' else 'y') group by @Service order by last(Elapsed)",
        "select first(@Message), last(Elapsed), last(Http.Status), first(if (a > 1) then 'x' else 'y') group by @Service order by last(Elapsed)")]
    [InlineData("select count(*) where order = 1 group by limit having count(*) > 1 order by limit limit 5",
        "select count(*) where (order = 1) group by limit having (count(*) > 1) order by limit limit 5")]
    [InlineData("select count(*) limit 10000", "select count(*) limit 10000")]
    [InlineData("select count(*) where x = 1 order by count(*)", "select count(*) where (x = 1) order by count(*)")]
    [InlineData("select count(*) group by first", "select count(*) group by first")] // an attribute called first
    public void Parses_to_canonical_text(string tql, string canonical)
    {
        Assert.Equal(canonical, TqlParser.ParseAggregate(tql).ToString());
        Assert.Equal(canonical, TqlParser.ParseAggregate(canonical).ToString());
    }

    [Fact]
    public void Order_keys_name_a_group_key_an_aggregate_or_an_expression()
    {
        var query = TqlParser.ParseAggregate("select count(*), last(@Message) group by @Service order by @Service, last(@Message) desc, count(*) * 2");

        Assert.Same(query.GroupBy[0], query.OrderBy[0].Key);
        Assert.Same(query.Aggregates[1], query.OrderBy[1].Key);
        Assert.True(query.OrderBy[1].Descending);
        Assert.IsType<Arithmetic>(query.OrderBy[2].Key);
        Assert.Equal(new TextSpan(90, 12), query.OrderBy[2].Span);
        Assert.Equal(
            [
                new ResultColumn("@Service", ColumnType.String, ColumnKind.Group),
                new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate),
                new ResultColumn("last(@Message)", ColumnType.String, ColumnKind.Aggregate),
            ],
            query.Columns);
    }

    [Fact]
    public void First_and_last_take_their_arguments_type()
    {
        var query = TqlParser.ParseAggregate("select first(Elapsed), last(@EventType), first(@Resource.host), last(Bytes / 2), first(upper(@Level))");

        Assert.Equal([ColumnType.Json, ColumnType.Number, ColumnType.String, ColumnType.Number, ColumnType.String], query.Columns.Select(c => c.Type));
    }

    [Theory]
    [InlineData("select count(*) having", "expected a condition on aggregates after having", 22, 0)]
    [InlineData("select count(*) having Elapsed > 1", "having tests aggregates; Elapsed is a property of events", 23, 7)]
    [InlineData("select count(*) having count(*) > 1 and @Level = 'Error'", "@Level is a property of events", 40, 6)]
    [InlineData("select count(*) having 1 + 1 = 2", "having tests aggregates, such as having count(*) > 10", 23, 9)]
    [InlineData("select count(*) having count(*)", "having tests aggregates, such as having count(*) > 10", 23, 8)]
    [InlineData("select count(*) having 'x'", "A string on its own searches event messages, which having can't", 23, 3)]
    [InlineData("select count(*) having count(*) > 1 and 'x'", "A string on its own searches event messages", 40, 3)]
    [InlineData("select count(*) having first(@Message) = 'x'", "first() of text isn't a number, so having can't use it", 23, 15)]
    [InlineData("select count(*) group by @Service having count(*) > 0 and Tags[?] = 'x'", "Tags is a property of events", 58, 7)]
    [InlineData("select count(*) having count(*) > 0 and not Tags[*] like 'x%'", "Tags is a property of events", 44, 7)]
    [InlineData("select count(*) group by @Service order by if Tags[?] = 'x' then count(*) else 0", "order by takes a group key or aggregates; Tags is neither", 46, 7)]
    [InlineData("select count(*) having first(Elapsed) = 1", "first() isn't always a number, so having can't use it", 23, 14)]
    [InlineData("select count(*) having count(*) in [1, 2]", "in tests a property; having and order by compare aggregates with =", 23, 11)]
    [InlineData("select count(*) having count(*) like 'x'", "like tests a property; having and order by compare aggregates", 23, 17)]
    [InlineData("select count(*) having count(*) > 1 and true", "Expected a condition on aggregates, such as count(*) > 10", 40, 4)]
    [InlineData("select count(*) having count(*) > 1 and @Message", "having tests aggregates; @Message is a property of events", 40, 8)]
    [InlineData("select count(*) having @Message", "having tests aggregates; @Message is a property of events", 23, 8)]
    [InlineData("select count(*) having (@Message)", "having tests aggregates; @Message is a property of events", 24, 8)]
    [InlineData("select count(*) having @Message like 1", "having tests aggregates; @Message is a property of events", 23, 8)]
    [InlineData("select count(*) having @Message in 5", "having tests aggregates; @Message is a property of events", 23, 8)]
    [InlineData("select count(*) group by @Level order by length(@Level)", "order by takes a group key on its own, as written in group by", 48, 6)]
    [InlineData("select count(*) group by @Level order by if @Level in ['a'] then count(*) else 0", "order by takes a group key on its own, as written in group by", 44, 6)]
    [InlineData("select count(*) group by @Level order by if @Level like 1 then count(*) else 0", "order by takes a group key on its own, as written in group by", 44, 6)]
    [InlineData("select count(*) group by lower(@Level) order by length(lower(@Level))", "@Level is part of the group key lower(@Level). Order by lower(@Level)", 61, 6)]
    [InlineData("select count(*) group by name, a.b order by length(a)", "order by takes a group key or aggregates; a is neither", 51, 1)]
    [InlineData("select count(*) having @Message not in ['x']", "having tests aggregates; @Message is a property of events", 23, 8)]
    [InlineData("select count(*) having @Message ci_contains 1", "having tests aggregates; @Message is a property of events", 23, 8)]
    [InlineData("select count(*) having @Message matches 1", "having tests aggregates; @Message is a property of events", 23, 8)]
    [InlineData("select count(*) group by a order by if count(*) > 1 then null else null", "this one is text, true/false or null", 36, 35)]
    [InlineData("select count(*) having lower(@Service) like 'a%'", "having tests aggregates; @Service is a property of events", 29, 8)]
    [InlineData("select count(*) having lower(@Service) in ['a']", "having tests aggregates; @Service is a property of events", 29, 8)]
    [InlineData("select count(*) having first(@Service) = 'x'", "first() of text isn't a number, so having can't use it.", 23, 15)]
    [InlineData("select count(*) group by a order by first(Elapsed)", "first() isn't always a number, so order by can't use it; select it to order by it.", 36, 14)]
    [InlineData("select count(*) group by a order by if count(*) > 1 then 'a' else 'b' desc", "this one is text, true/false or null", 36, 33)]
    [InlineData("select count(*) group by a order by if count(*) > 1 then true else false", "this one is text, true/false or null", 36, 36)]
    [InlineData("select count(*) having sum(count(*)) > 1", "count() is an aggregate: it goes in select, having or order by", 27, 5)]
    [InlineData("select count(*) having count(*) > 1 b", "Expected and/or, order by, limit or the end", 36, 1)]
    [InlineData("select count(*) order", "Expected a comma, where, group by, having, order by, limit or the end", 16, 5)]
    [InlineData("select count(*) order by", "expected a group key or an aggregate to order by", 24, 0)]
    [InlineData("select count(*) order by 1", "order by takes a group key, an aggregate or a number expression", 25, 1)]
    [InlineData("select count(*) order by Elapsed", "order by takes a group key or aggregates; Elapsed is neither", 25, 7)]
    [InlineData("select count(*) group by @Service order by @Level", "@Level is neither", 43, 6)]
    [InlineData("select count(*) group by @Service order by count(*) > 1", "Unexpected '>'. Expected asc, desc, a comma, limit", 52, 1)]
    [InlineData("select count(*) order by time(5m)", "order by time(5m) needs group by time(5m)", 25, 8)]
    [InlineData("select count(*) group by time(1m) order by time(5m)", "needs group by time(5m)", 43, 8)]
    [InlineData("select count(*) order by first(a) desc", "first() isn't always a number, so order by can't use it; select it to order by it", 25, 8)]
    [InlineData("select first(a) order by first(a) + 1", "first() isn't always a number", 25, 8)]
    [InlineData("select count(*) order by count(*) up", "Expected asc, desc, a comma, limit or the end", 34, 2)]
    [InlineData("select count(*) order by count(*) desc up", "Expected a comma, limit or the end", 39, 2)]
    [InlineData("select count(*) order by count(*) limit", "expected a number of rows after limit", 39, 0)]
    [InlineData("select count(*) limit 0", "whole number of rows from 1 to 10000", 22, 1)]
    [InlineData("select count(*) limit 10001", "whole number of rows from 1 to 10000", 22, 5)]
    [InlineData("select count(*) limit 1.5", "whole number of rows", 22, 3)]
    [InlineData("select count(*) limit 'x'", "whole number of rows", 22, 3)]
    [InlineData("select count(*) limit 5 order by count(*)", "Expected the end of the query", 24, 5)]
    [InlineData("select count(*) order by count(*) having count(*) > 1", "Expected asc, desc, a comma, limit or the end", 34, 6)]
    [InlineData("select first(@Timestamp)", "first() takes a property other than @Timestamp and @Id", 13, 10)]
    [InlineData("select last(@Id)", "last() takes a property other than @Timestamp and @Id", 12, 3)]
    [InlineData("select first(a > 1)", "Expected ')' to close first(", 15, 1)]
    [InlineData("select first(Tags[?])", "[?] and [*] test the elements", 13, 7)]
    [InlineData("select first(a > now())", "Expected ')' to close first(", 15, 1)]
    public void Reports_errors_with_their_position(string tql, string message, int start, int length)
    {
        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate(tql));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(new TextSpan(start, length), error.Span);
    }

    // Between them, every kind of condition and value (AggregateValue comes from having itself; DurationLiteral only
    // stands while parsing, in now() - 1h).
    private static readonly string[] EveryNode =
    [
        "a = 1 or not b = 'x'",
        "@Message like 'x%' and c in [true, null]",
        "a > b",
        "has(a)",
        "Tags[?] = 'x'",
        "starts_with(a, 'x')",
        "@Resource.host = 'x'",
        "-a + 1 > 2",
        "if a = 1 then 1 else 2 = 1",
        "length(a) = 1",
        "@Id = '0193a5c2-7d1e-7c3a-8f00-123456789abc'",
        "@Timestamp > '2026-12-03T10:00:00Z'",
        "@Timestamp > now() - 1h",
        "$c = 1",
    ];

    // The computed field EveryNode names.
    private static readonly ComputedFields Computed = new([("c", "a + 1")]);

    /// <summary>
    /// having and order by look inside every kind of node for properties of events, which would reach SQL outside an
    /// aggregate (a database error, not a query error).
    /// </summary>
    [Fact]
    public void Having_and_order_by_check_every_kind_of_node()
    {
        // AllVariableCondition (a dashboard variable set to All) is checked by its shape, and AllVariablePart by both its
        // sides: see VariableTests.All_checks_the_comparison_it_leaves_out and A_partly_left_out_if_is_checked_in_having.
        // StatsColumn, LookupColumn and JoinColumn are only in piped queries (a stats stage's column, a lookup or join field),
        // never in a filter. AttributesAbsent, WholeInterval and MetricTemporality are never parsed (an access scope builds them, for metric points).
        var kinds = new HashSet<Type>
        {
            typeof(AggregateValue), typeof(DurationLiteral), typeof(AllVariableCondition), typeof(AllVariablePart), typeof(StatsColumn), typeof(LookupColumn),
            typeof(JoinColumn), typeof(AttributesAbsent), typeof(WholeInterval), typeof(MetricTemporality),
        };
        foreach (var filter in EveryNode)
        {
            Collect(TqlParser.Parse(filter, computed: Computed), kinds);
            var having = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate($"select count(*) having count(*) > 0 and ({filter})", Computed));
            Assert.Contains("is a property of events", having.Message, StringComparison.Ordinal);
            var order = Assert.Throws<TqlException>(
                () => TqlParser.ParseAggregate($"select count(*) group by OnlyGrouped order by if {filter} then count(*) else 0", Computed));
            Assert.Contains("order by takes a group key or aggregates", order.Message, StringComparison.Ordinal);
        }

        var nodes = typeof(TqlNode).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && (t.IsSubclassOf(typeof(Predicate)) || t.IsSubclassOf(typeof(Operand))))
            .ToHashSet();
        Assert.Empty(nodes.Except(kinds).Select(t => t.Name));

        static void Collect(object? value, HashSet<Type> kinds)
        {
            if (value is TqlNode node)
            {
                kinds.Add(node.GetType());
                foreach (var property in node.GetType().GetProperties().Where(p => p.GetIndexParameters().Length == 0))
                {
                    Collect(property.GetValue(node), kinds);
                }
            }
            else if (value is System.Collections.IEnumerable items and not string)
            {
                foreach (var item in items)
                {
                    Collect(item, kinds);
                }
            }
        }
    }

    [Fact]
    public void Limits_order_keys()
    {
        var keys = string.Join(", ", Enumerable.Range(0, TqlParser.MaxOrderKeys).Select(i => $"count(*) * {i}"));
        Assert.Equal(TqlParser.MaxOrderKeys, TqlParser.ParseAggregate($"select count(*) order by {keys}").OrderBy.Count);

        var error = Assert.Throws<TqlException>(() => TqlParser.ParseAggregate($"select count(*) order by {keys}, count(*)"));
        Assert.Contains($"Too many order by keys (over {TqlParser.MaxOrderKeys})", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Aggregates_are_values_only_in_having_and_order_by()
    {
        const string Message = "() is an aggregate: it goes in select, having or order by";
        Assert.Contains("count" + Message, Assert.Throws<TqlException>(() => TqlParser.Parse("COUNT(*) > 1")).Message, StringComparison.Ordinal);
        Assert.Contains("count" + Message, Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("select count(*) where count(a) > 1")).Message, StringComparison.Ordinal);
        Assert.Contains("sum" + Message, Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("select count(*) group by sum(a)")).Message, StringComparison.Ordinal);
        Assert.Contains("last" + Message, Assert.Throws<TqlException>(() => TqlParser.ParseAggregate("select sum(last(a))")).Message, StringComparison.Ordinal);

        // A quoted name is an attribute.
        Assert.Equal("(count = 1)", TqlParser.Parse("`count` = 1").ToString());
    }

    [Fact]
    public void Translates_to_duckdb()
    {
        var query = TqlParser.ParseAggregate(
            "select count(*), last(Elapsed) group by Route having count(*) > 1 and sum(Bytes) < 10 order by last(Elapsed) desc, count(*) / 2, Route limit 5");

        var result = SqlTranslator.TranslateAggregate(query, DuckDbDialect.Instance, "events", [], "$limit");

        // last(): by time then id, of the events where the value isn't null (arg_max skips those where it is).
        Assert.Contains(", arg_max(CASE json_type(attributes, $tql1) ", result.Sql, StringComparison.Ordinal);
        Assert.Contains(" END, (timestamp, id)) AS a1 FROM events ", result.Sql, StringComparison.Ordinal);

        // A selected aggregate from its column; one that isn't, computed.
        Assert.Contains(
            " FROM events GROUP BY g0 HAVING (coalesce(list_filter([CAST(a0 AS DOUBLE)], lambda v: isfinite(v))[1] > CAST($tql2 AS DOUBLE), false) AND "
            + "coalesce(list_filter([CAST(sum(CASE WHEN json_type(attributes, $tql3) IN ('BIGINT', 'UBIGINT', 'DOUBLE') THEN CAST(json_extract_string(attributes, $tql3) AS DOUBLE) END) AS DOUBLE)], "
            + "lambda v: isfinite(v))[1] < CAST($tql4 AS DOUBLE), false)) ",
            result.Sql,
            StringComparison.Ordinal);

        // JSON values: numbers by value, then the rest by text. Then the default order breaks ties.
        Assert.EndsWith(
            " ORDER BY TRY_CAST(a1 AS DOUBLE) DESC NULLS LAST, a1 DESC NULLS LAST, "
            + "(list_filter([CAST(a0 AS DOUBLE)], lambda v: isfinite(v))[1] / CAST($tql5 AS DOUBLE)) ASC NULLS LAST, "
            + "TRY_CAST(g0 AS DOUBLE) ASC NULLS LAST, g0 ASC NULLS LAST, a0 DESC NULLS LAST, g0 ASC NULLS LAST LIMIT $limit",
            result.Sql);
        Assert.Equal(["/Route", "/Elapsed", 1.0, "/Bytes", 10.0, 2.0], result.Parameters.Select(p => p.Value));
    }

    [Fact]
    public void Translates_first_and_last_to_clickhouse()
    {
        var query = TqlParser.ParseAggregate("select first(@Service), last(@Message)");

        var result = SqlTranslator.TranslateAggregate(query, ClickHouseDialect.Instance, "events", [], "{limit:UInt32}");

        Assert.Equal(
            "SELECT argMinIf(toNullable(service), (timestamp, toString(id)), service IS NOT NULL) AS a0, "
            + "argMaxIf(toNullable(message), (timestamp, toString(id)), message IS NOT NULL) AS a1 FROM events LIMIT {limit:UInt32}",
            result.Sql);
    }
}
