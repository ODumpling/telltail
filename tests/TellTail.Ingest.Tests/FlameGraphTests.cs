using TellTail.Core.Profiles;

namespace TellTail.Ingest.Tests;

public sealed class FlameGraphTests
{
    private static ProfileStacks Stacks(long total, params (string Stack, long Value)[] stacks) =>
        new([.. stacks.Select(s => new StackValue(s.Stack.Split(';'), s.Value))], total, stacks.Length);

    private static string Render(FlameGraph graph) => string.Join("; ", graph.Nodes.Select(n =>
        $"{Depth(graph, n)}{graph.Names[n.Name]} {n.Total}/{n.Self}"));

    private static string Depth(FlameGraph graph, FlameNode node)
    {
        var depth = 0;
        for (var p = node.Parent; p >= 0; p = graph.Nodes[p].Parent)
        {
            depth++;
        }

        return new string('-', depth);
    }

    [Fact]
    public void Stacks_merge_into_a_tree_by_name_with_totals_and_self()
    {
        var graph = FlameGraph.Build(Stacks(100, ("main;b;x", 30), ("main;a", 20), ("main;b", 10), ("main;a;y", 25), ("other", 15)));

        Assert.Equal(
            "total 100/0; -main 85/0; --a 45/20; ---y 25/25; --b 40/10; ---x 30/30; -other 15/15",
            Render(graph));
        Assert.False(graph.Truncated);
        Assert.Equal(100, graph.Total);
    }

    [Fact]
    public void Samples_past_the_stacks_read_count_in_the_root_and_truncate()
    {
        var graph = FlameGraph.Build(new ProfileStacks([new StackValue(["main"], 60)], 100, 3));

        Assert.Equal("total 100/40; -main 60/60", Render(graph));
        Assert.True(graph.Truncated);
    }

    [Fact]
    public void Past_the_node_limit_the_smallest_subtrees_are_left_out_but_still_counted()
    {
        var stacks = Enumerable.Range(1, 40).Select(i => ($"main;f{i:D2}", (long)i)).ToArray();

        var graph = FlameGraph.Build(Stacks(stacks.Sum(s => s.Item2), stacks), maxNodes: 1);

        // At least MinNodes: the root, main and the 14 largest functions (f27..f40).
        Assert.Equal(FlameGraph.MinNodes, graph.Nodes.Count);
        Assert.True(graph.Truncated);
        var main = graph.Nodes[1];
        Assert.Equal((stacks.Sum(s => s.Item2), 0L), (main.Total, main.Self));
        Assert.Equal(
            Enumerable.Range(27, 14).Select(i => $"f{i:D2}"),
            graph.Nodes.Skip(2).Select(n => graph.Names[n.Name]));
    }

    [Fact]
    public void Functions_count_self_at_the_leaf_and_total_once_per_stack()
    {
        var graph = FlameGraph.Build(Stacks(60, ("main;rec;rec", 30), ("main;rec;leaf", 20), ("main", 10)));

        Assert.Equal(
            [("rec", 30L, 50L), ("leaf", 20L, 20L), ("main", 10L, 60L)],
            graph.Functions.Select(f => (graph.Names[f.Name], f.Self, f.Total)));
    }
}
