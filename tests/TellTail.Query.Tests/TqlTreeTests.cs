namespace TellTail.Query.Tests;

/// <summary><see cref="TqlTree.Size"/>: the nodes a filter is made of as it runs.</summary>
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
    public void Size_counts_every_node_and_a_computed_fields_definition_at_each_use(string filter, int size) =>
        Assert.Equal(size, TqlParser.Parse(filter, computed: Fields).Size());

    [Fact]
    public void Size_grows_with_the_filter_not_its_text()
    {
        // A long string is one value; many short comparisons are many nodes.
        Assert.Equal(3, TqlParser.Parse($"@Message = '{new string('x', 4000)}'").Size());
        Assert.Equal(300 * 4 - 1, TqlParser.Parse(string.Join(" or ", Enumerable.Range(0, 300).Select(i => $"a{i} = {i}"))).Size());
    }
}
