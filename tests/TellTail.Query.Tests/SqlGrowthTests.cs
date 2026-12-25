using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>
/// The SQL of a filter grows linearly with its size (<see cref="TqlTree.Size"/>) on every dialect, however its parts
/// nest or repeat: each sub-expression the SQL needs more than once is bound once (#206). So the size cap on selected
/// signals bounds their SQL.
/// </summary>
public sealed class SqlGrowthTests
{
    // Far above what any shape writes per node (about 500 bytes at most), far below what doubling per level does.
    private const int MaxPerNode = 600;

    private static readonly ComputedFields Fields = new([
        ("kb", "Bytes / 1024"),
        ("ext", @"extract(@Message, 'n=(\d+)')"),
        ("pick", "if a = b then upper(a) else lower(b)"),
    ]);

    // Each shape, n levels deep or n times over.
    public static TheoryData<string> Shapes() =>
    [
        "computed number in a list",
        "computed extract in a list",
        "computed if in a list",
        "nested extract",
        "deep path compared exactly",
        "deep path in a list compared exactly",
        "nested if in a condition",
        "nested if in a branch",
        "nested if in ends_with",
        "remainder in a nested if",
        "nested remainder",
        "if compared with an if",
        "negated nested if",
        "word searches",
        "fuzzy word searches",
        "computed word searches",
    ];

    private static string Build(string shape, int n) => shape switch
    {
        "% chain" => string.Join(" % ", Enumerable.Repeat("a", n + 1)) + " = b",
        "computed number in a list" => Ored(n, _ => "$kb in [" + string.Join(", ", Enumerable.Range(0, 100)) + "]"),
        "computed extract in a list" => Ored(n, _ => "$ext in [" + string.Join(", ", Enumerable.Range(0, 100).Select(v => $"'{v}'")) + "]"),
        "computed if in a list" => Ored(n, _ => "$pick in [" + string.Join(", ", Enumerable.Range(0, 100).Select(v => $"'{v}'")) + "]"),
        "nested extract" => string.Concat(Enumerable.Repeat("extract(", n)) + "@Message" + string.Concat(Enumerable.Repeat(", 'a(b)')", n)) + " = 'x'",
        "deep path compared exactly" => string.Join(".", Enumerable.Repeat("a", n)) + " = 9007199254740993",
        "deep path in a list compared exactly" => string.Join(".", Enumerable.Repeat("a", n)) + " in [9007199254740993, 'x']",
        "nested if in a condition" => Nested(n, "upper(a)", e => $"if {e} = b then upper(a) else lower(b)") + " = c",
        "nested if in a branch" => Nested(n, "upper(a)", e => $"if a = 1 then {e} else lower(b)") + " = c",
        "nested if in ends_with" => $"ends_with({Nested(n, "a", e => $"if ends_with({e}, 'x') then a else b")}, 'x')",
        "remainder in a nested if" => Nested(n, "a % 7", e => $"if ({e}) % 2 = 1 then a % 3 else b % 5") + " = 1",
        "nested remainder" => Nested(n, "a", e => $"({e}) % a") + " = 1",
        "if compared with an if" => Nested(n, "upper(a)", e => $"if {e} = lower(c) then upper(a) else lower(b)") is var e ? $"{e} = {e}" : "",
        "negated nested if" => Nested(n, "a", e => $"-(if {e} > 0 then a else b)") + " > 0",
        "word searches" => Ored(n, i => $"a{i} search '" + string.Join(' ', Enumerable.Range(0, SearchQuery.MaxTerms / 2).Select(t => $"w{t} \"p{t} q*\"")) + "'"),
        "fuzzy word searches" => Ored(n, i => $"a{i}.b search '" + string.Join(' ', Enumerable.Range(0, SearchQuery.MaxTerms).Select(t => $"w{t}x~2")) + "'"),
        "computed word searches" => Ored(n, _ => "$ext search '" + string.Join(' ', Enumerable.Range(0, SearchQuery.MaxTerms).Select(t => $"w{t}x~")) + "'"),
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void Sql_grows_linearly_with_the_filters_size(string shape)
    {
        // As far as the parser's length and depth limits let each shape go (4 at least).
        foreach (var n in new[] { 1, 2, 4, 8, 16, 24 })
        {
            Predicate filter;
            try
            {
                filter = TqlParser.Parse(Build(shape, n), computed: Fields);
            }
            catch (TqlException ex) when (n > 4 && ex.Message.Contains("too", StringComparison.Ordinal))
            {
                break;
            }

            foreach (var dialect in new ISqlDialect[] { ClickHouseDialect.Instance, DuckDbDialect.Instance })
            {
                var sql = SqlTranslator.Translate(filter, dialect).Sql;
                Assert.True(sql.Length <= MaxPerNode * filter.Size(), $"{dialect.GetType().Name}, n = {n}: {sql.Length:N0} characters for {filter.Size()} nodes");
            }
        }
    }

    /// <summary>
    /// Translating allocates a few times the SQL it writes however deeply the filter nests: SQL is built from fragments
    /// that hold their parts rather than copying them at each level (#322), where a <c>%</c> chain 60 deep allocated 38
    /// times its SQL and nested <c>if</c>s up to 127 times.
    /// </summary>
    [Theory]
    [MemberData(nameof(DeepShapes))]
    public void Translating_allocates_linearly_in_the_sql(string shape)
    {
        // As deep as the parser's length and depth limits let the shape go.
        var filter = new[] { 60, 48, 32, 24, 16, 8 }.Select(n =>
        {
            try
            {
                return TqlParser.Parse(Build(shape, n), computed: Fields);
            }
            catch (TqlException ex) when (ex.Message.Contains("too", StringComparison.Ordinal))
            {
                return null;
            }
        }).First(f => f is not null)!;

        var measured = new ISqlDialect[] { ClickHouseDialect.Instance, DuckDbDialect.Instance }.Select(dialect =>
        {
            SqlTranslator.Translate(filter, dialect);
            var before = GC.GetAllocatedBytesForCurrentThread();
            var sql = SqlTranslator.Translate(filter, dialect).Sql;
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            return (Dialect: dialect.GetType().Name, Allocated: allocated, sql.Length, Ratio: allocated / (2.0 * sql.Length));
        }).ToList();
        Assert.True(
            measured.All(m => m.Ratio <= MaxAllocationPerSqlByte),
            string.Join("; ", measured.Select(m => $"{m.Dialect}: {m.Allocated:N0} bytes allocated for {m.Length:N0} characters of SQL ({m.Ratio:F1} times)")));
    }

    // Bytes allocated per byte of SQL (two per character) a translation may take. These shapes take up to about 5.4 (in
    // Debug and Release): 1 is the SQL itself, most of the rest the text of each JSON read and the values each node
    // binds. Copying at each level took 35 to 127.
    private const double MaxAllocationPerSqlByte = 8;

    // The shapes that nest (the others repeat a term, or lengthen a path), and a % chain.
    public static TheoryData<string> DeepShapes() =>
    [
        "% chain",
        "nested extract",
        "nested if in a condition",
        "nested if in a branch",
        "nested if in ends_with",
        "remainder in a nested if",
        "nested remainder",
        "if compared with an if",
        "negated nested if",
        "word searches",
        "fuzzy word searches",
        "computed word searches",
    ];

    /// <summary>
    /// A run of 10,000 <c>or</c>s (the term cap; built here, past the parser's depth limit, as combined signals are),
    /// nested to the left or the right, translates as one flat list without recursing per term: the translator and
    /// <see cref="SqlFragment"/> would otherwise overflow the stack.
    /// </summary>
    [Fact]
    public void A_run_of_ten_thousand_ors_translates_flat()
    {
        var terms = Enumerable.Range(0, 10_000).Select(i => TqlParser.Parse($"a{i} = b{i}")).ToList();
        var left = terms.Aggregate((either, term) => new OrPredicate(either, term, default));
        var right = Enumerable.Reverse(terms).Aggregate((either, term) => new OrPredicate(term, either, default));
        foreach (var dialect in new ISqlDialect[] { ClickHouseDialect.Instance, DuckDbDialect.Instance })
        {
            var (fromLeft, fromRight) = (SqlTranslator.Translate(left, dialect), SqlTranslator.Translate(right, dialect));
            Assert.Equal(fromLeft.Sql, fromRight.Sql);
            Assert.Equal(20_000, fromLeft.Parameters.Count); // each term's two paths
            Assert.StartsWith("(", fromLeft.Sql, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Binding values at the term cap (#210: each value bound once, looked up by value) stays linear in the SQL and the
    /// values: 5,000 comparisons with long text (10,000 terms with their properties), all the same or each its own, translate within the allocation bound
    /// of the other shapes, counting the values' text, and within seconds (a loose bound: CI runners vary).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Binding_values_at_the_term_cap_stays_linear(bool same)
    {
        var tail = new string('x', 400);
        var terms = Enumerable.Range(0, 5_000).Select(i => TqlParser.Parse($"@Message = '{(same ? "" : i)}{tail}'")).ToList();
        var filter = terms.Aggregate((either, term) => new OrPredicate(either, term, default));
        foreach (var dialect in new ISqlDialect[] { ClickHouseDialect.Instance, DuckDbDialect.Instance })
        {
            SqlTranslator.Translate(filter, dialect);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var translated = SqlTranslator.Translate(filter, dialect);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            watch.Stop();

            Assert.Equal(same ? 1 : terms.Count, translated.Parameters.Count);
            var text = translated.Sql.Length + translated.Parameters.Sum(p => ((string)p.Value).Length);
            Assert.True(allocated / (2.0 * text) <= MaxAllocationPerSqlByte, $"{dialect.GetType().Name}: {allocated:N0} bytes allocated for {text:N0} characters");
            // Loose: CI runners vary; the allocation bound above is the exact one.
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{dialect.GetType().Name}: {watch.Elapsed}");
        }
    }

    /// <summary>
    /// A piped query's later <c>stats</c> read the rows of the one before as a subquery, written once: its SQL grows
    /// linearly with its size however many there are, with a limit before each (a top-N in the subquery) or not.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sql_of_stats_of_stats_grows_linearly_with_their_size(bool limited)
    {
        for (var stats = 1; stats <= TqlParser.MaxStats; stats++)
        {
            var text = "| stats count(*) as c0, sum(Bytes) as s0, percentile(Elapsed, 95) as p0 by @Service, time(1h) as t0"
                + string.Concat(Enumerable.Range(1, stats - 1).Select(i =>
                    (limited ? $" | sort c{i - 1} desc, s{i - 1} | limit 5" : "")
                    + $" | stats count(*) as c{i}, sum(s{i - 1}) as s{i}, percentile(p{i - 1}, 95) as p{i} by @Service, time(1d) as t{i}"));
            var query = TqlParser.ParseAggregate(text);
            foreach (var dialect in new ISqlDialect[] { ClickHouseDialect.Instance, DuckDbDialect.Instance })
            {
                var sql = SqlTranslator.TranslateAggregate(query, dialect, "events", [], "100").Sql;
                Assert.True(sql.Length <= MaxPerNode * query.Size(), $"{dialect.GetType().Name}, {stats} stats: {sql.Length:N0} characters for {query.Size()} nodes");
            }
        }
    }

    /// <summary><c>first</c> and <c>last</c> write their argument once.</summary>
    [Fact]
    public void First_and_last_write_their_argument_once()
    {
        foreach (var function in new[] { "first", "last" })
        {
            foreach (var n in new[] { 1, 4, 16 })
            {
                var query = TqlParser.ParseAggregate($"select {function}({Nested(n, "upper(a)", e => $"if {e} = b then upper(a) else lower(b)")})", Fields);
                var single = TqlParser.ParseAggregate($"select max({Nested(n, "length(a)", e => $"if {e} = b then length(a) else length(b)")})", Fields);
                foreach (var dialect in new ISqlDialect[] { ClickHouseDialect.Instance, DuckDbDialect.Instance })
                {
                    var sql = SqlTranslator.TranslateAggregate(query, dialect, "events", [], "100").Sql;
                    var max = SqlTranslator.TranslateAggregate(single, dialect, "events", [], "100").Sql;
                    Assert.True(sql.Length <= max.Length + 400, $"{dialect.GetType().Name}, {function}, n = {n}: {sql.Length:N0}, max {max.Length:N0} characters");
                }
            }
        }
    }

    private static string Ored(int n, Func<int, string> term) => string.Join(" or ", Enumerable.Range(0, n).Select(term));

    private static string Nested(int depth, string start, Func<string, string> wrap)
    {
        var expression = start;
        for (var i = 0; i < depth; i++)
        {
            expression = wrap(expression);
        }

        return expression;
    }
}
