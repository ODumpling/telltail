namespace TellTail.Query.Tests;

/// <summary><see cref="TqlTree.Size"/>: the nodes a filter or aggregate query is made of as it runs; <see cref="TqlTree.TextBytes"/>: the text it binds.</summary>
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
    [InlineData("select count(*)", 2)]
    [InlineData("select count(*) where a = 1", 5)]
    [InlineData("select sum(Bytes), first(a.b) where a = 1 group by time(5m), @Service having count(*) > 1 order by sum(Bytes) desc", 19)]
    public void Size_counts_an_aggregate_querys_select_group_by_having_and_order_by(string query, int size) =>
        Assert.Equal(size, TqlParser.ParseAggregate(query).Size());

    [Theory]
    [InlineData("@Level = 'Error'", 5)] // the value only: built-in fields are columns
    [InlineData("@Message like '界'", 3)] // UTF-8
    [InlineData("a.bb.c = 'x' or `é`[*].f in ['ab', 1]", 12)] // each path key and string; the array's with the match and the element (as Size counts it)
    [InlineData("@Resource.host.name = 1", 9)] // a resource key, as one
    [InlineData("$name = $name", 8)] // a computed field's text at each use
    public void TextBytes_counts_the_text_bound_as_parameters(string filter, int bytes) =>
        Assert.Equal(bytes, TqlParser.Parse(filter, computed: new ComputedFields([("name", "lower(Name)")])).TextBytes());

    [Fact]
    public void Size_grows_with_the_filter_not_its_text()
    {
        // A long string is one value; many short comparisons are many nodes.
        Assert.Equal(3, TqlParser.Parse($"@Message = '{new string('x', 4000)}'").Size());
        Assert.Equal(300 * 4 - 1, TqlParser.Parse(string.Join(" or ", Enumerable.Range(0, 300).Select(i => $"a{i} = {i}"))).Size());
    }
}
