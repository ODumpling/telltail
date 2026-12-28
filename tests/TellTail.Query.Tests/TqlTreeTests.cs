namespace TellTail.Query.Tests;

/// <summary><see cref="TqlTree.Size"/>: the nodes a filter or aggregate query is made of as it runs; <see cref="TqlTree.DistinctPaths"/>: the paths it reads.</summary>
public sealed class TqlTreeTests
{
    private static readonly ComputedFields Fields = new([("kb", "Bytes / 1024")]);

    [Theory]
    [InlineData("@Level = 'Error'", 3)] // the comparison, the property and the value
    [InlineData("a = 1 or b in [1, 2]", 8)]
    [InlineData("not (a = b)", 4)]
    [InlineData("a ci_contains 'x'", 3)]
    [InlineData("if a > 1 then a else 0 = 1", 8)]
    [InlineData("$kb > 10", 6)] // $kb is Bytes / 1024: three nodes, besides its own
    [InlineData("$kb > $kb", 9)] // the definition counts at each use, as the SQL writes it there
    [InlineData("a.b.c = 1", 5)] // a path one per key
    [InlineData("a[*].b.c = 1", 8)] // the match, its array, and the comparison of the element's path (and the array again)
    public void Size_counts_every_node_and_a_computed_fields_definition_at_each_use(string filter, int size) =>
        Assert.Equal(size, TqlParser.Parse(filter, computed: Fields).Size());

    [Theory]
    [InlineData("@Level = 'Error'", 0)]
    [InlineData("a = b", 2)]
    [InlineData("a = b or b = a or a = b", 2)] // each path once, however often it is read
    [InlineData("a % a % a = b", 2)]
    [InlineData("a0 > a1 or a1 > a2", 3)]
    [InlineData("a.b = 1 or `a.b` = 1", 2)] // key b of a, and the attribute a.b
    [InlineData("$kb > 10 and $kb < 20", 1)] // a computed field's paths
    public void DistinctPaths_counts_each_attribute_path_once(string filter, int paths) =>
        Assert.Equal(paths, TqlParser.Parse(filter, computed: Fields).DistinctPaths());

    [Fact]
    public void DistinctPaths_counts_the_paths_in_array_elements_once_each()
    {
        var once = TqlParser.Parse("a[*][?].b[*][?] = 1").DistinctPaths();
        Assert.Equal(once, TqlParser.Parse("a[*][?].b[*][?] = 1 or a[*][?].b[*][?] = 2").DistinctPaths());
        Assert.True(TqlParser.Parse("a[*][?].b[*][?] = 1 or a[*][?].c[*][?] = 2").DistinctPaths() > once);
    }

    [Fact]
    public void DistinctPaths_counts_a_path_once_whichever_quantifier_reads_it()
    {
        var once = TqlParser.Parse("a[?].b = 1").DistinctPaths();
        Assert.Equal(once, TqlParser.Parse("a[?].b = 1 or a[*].b = 2").DistinctPaths());
        Assert.Equal(once + 1, TqlParser.Parse("a[?].b = 1 or a.b = 2").DistinctPaths()); // key b of a itself
    }

    [Theory]
    [InlineData("@Level = 'Error'", 0, 0)]
    [InlineData("a = b or b = a or a = b", 6, 2)]
    [InlineData("a % a % a = b", 4, 2)]
    [InlineData("a0 > a1 or a1 > a2", 4, 3)]
    [InlineData("$kb > 10 and $kb < 20", 2, 1)] // the definition at each use
    public void PathReads_counts_every_read_and_the_paths_they_read(string filter, int reads, int paths) =>
        Assert.Equal((reads, paths), TqlParser.Parse(filter, computed: Fields).PathReads());

    [Theory]
    [InlineData("select count(*)", 2)]
    [InlineData("select count(*) where a = 1", 5)]
    [InlineData("select sum(Bytes), first(a.b) where a = 1 group by time(5m), @Service having count(*) > 1 order by sum(Bytes) desc", 19)]
    [InlineData("| stats count(*) as n by @Service | stats sum(n) by n % 2 as odd | sort sum(n)", 20)]
    [InlineData("| stats count(*) as n by @Service | sort n | stats sum(n) by n % 2 as odd | sort sum(n)", 20)]
    [InlineData("| stats count(*) as n by @Service | sort n | limit 3 | stats sum(n) by n % 2 as odd | sort sum(n)", 23)]
    public void Size_counts_an_aggregate_querys_select_group_by_having_and_order_by(string query, int size) =>
        Assert.Equal(size, TqlParser.ParseAggregate(query).Size());

    [Fact]
    public void Size_grows_with_the_filter_not_its_text()
    {
        // A long string is one value; many short comparisons are many nodes.
        Assert.Equal(3, TqlParser.Parse($"@Message = '{new string('x', 4000)}'").Size());
        Assert.Equal(300 * 4 - 1, TqlParser.Parse(string.Join(" or ", Enumerable.Range(0, 300).Select(i => $"a{i} = {i}"))).Size());
    }

    // Absent keys (#431) read each key as a whole attribute, and print as the per-key tests they stand for, which parse back.
    [Fact]
    public void Absent_attribute_keys_read_and_print_as_the_tests_they_stand_for()
    {
        var absent = new AttributesAbsent(["email", "user.email"], default);

        Assert.Equal(["email", "user.email"], absent.Properties().Select(r => Assert.IsType<AttributeProperty>(r.Property).Path.Single()).Order(StringComparer.Ordinal));
        Assert.Equal("(((not has(email)) and (typeof(email) = null)) and ((not has(`user.email`)) and (typeof(`user.email`) = null)))", absent.ToString());
        Assert.Equal(absent.Expanded().ToString(), TqlParser.Parse(absent.ToString(), TqlTarget.Metrics).ToString());

        // Many keys: and-ed as a balanced tree, so the text nests within the parser's depth limit (a chain of 70 doesn't).
        var many = new AttributesAbsent([.. Enumerable.Range(0, 70).Select(i => $"k{i}")], default);
        Assert.Equal(many.Expanded().ToString(), TqlParser.Parse(many.ToString(), TqlTarget.Metrics).ToString());
    }

    // Equal by its keys' content; a copy of the keys, so a change to the caller's list changes neither what runs nor what is read.
    [Fact]
    public void Absent_attribute_keys_compare_by_content_and_copy_their_keys()
    {
        string[] keys = ["email", "user.email"];
        var absent = new AttributesAbsent(keys, default);
        keys[0] = "other";

        Assert.Equal(new AttributesAbsent(["email", "user.email"], default), absent);
        Assert.Equal(new AttributesAbsent(["email", "user.email"], default).GetHashCode(), absent.GetHashCode());
        Assert.NotEqual(new AttributesAbsent(["user.email", "email"], default), absent);
        Assert.Equal(["email", "user.email"], absent.Keys);
        Assert.Equal(["email", "user.email"], absent.KeyProperties.Select(p => p.Path.Single()));
        Assert.Throws<ArgumentException>(() => new AttributesAbsent(["email", null!], default));
    }
}
