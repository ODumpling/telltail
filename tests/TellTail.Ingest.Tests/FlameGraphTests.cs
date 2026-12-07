using TellTail.Core.Profiles;

namespace TellTail.Ingest.Tests;

public sealed class FlameGraphTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
        var graph = FlameGraph.Build(Stacks(100, ("main;b;x", 30), ("main;a", 20), ("main;b", 10), ("main;a;y", 25), ("other", 15)), cancellationToken: Ct);

        Assert.Equal(
            "total 100/0; -main 85/0; --a 45/20; ---y 25/25; --b 40/10; ---x 30/30; -other 15/15",
            Render(graph));
        Assert.False(graph.Truncated);
        Assert.Equal(100, graph.Total);
    }

    [Fact]
    public void Samples_past_the_stacks_read_count_in_the_root_and_truncate()
    {
        var graph = FlameGraph.Build(new ProfileStacks([new StackValue(["main"], 60)], 100, 3), cancellationToken: Ct);

        Assert.Equal("total 100/40; -main 60/60", Render(graph));
        Assert.True(graph.Truncated);
    }

    [Fact]
    public void Past_the_node_limit_the_smallest_subtrees_are_left_out_but_still_counted()
    {
        var stacks = Enumerable.Range(1, 40).Select(i => ($"main;f{i:D2}", (long)i)).ToArray();

        var graph = FlameGraph.Build(Stacks(stacks.Sum(s => s.Item2), stacks), maxNodes: 1, cancellationToken: Ct);

        // At least MinNodes: the root, main and the 14 largest functions (f27..f40).
        Assert.Equal(FlameGraph.MinNodes, graph.Nodes.Count);
        Assert.True(graph.Truncated);
        var main = graph.Nodes[1];
        Assert.Equal((stacks.Sum(s => s.Item2), 0L), (main.Total, main.Self));
        Assert.Equal(
            Enumerable.Range(27, 14).Select(i => $"f{i:D2}"),
            graph.Nodes.Skip(2).Select(n => graph.Names[n.Name]));
    }

    // A stack that would make a node past the call tree's limit stops at the node before: its value stays in that node's
    // total and its ancestors', not in any self, as a subtree past the node limit. One cut before its first node stays in
    // the root's total, not its self.
    [Fact]
    public void Past_the_call_tree_limit_a_stack_stops_at_its_last_node()
    {
        var graph = FlameGraph.Build(
            Stacks(110, ("main;a;x", 50), ("main;b;y", 30), ("main;a;z", 20), ("other", 5)),
            maxTreeNodes: 6,
            cancellationToken: Ct);

        // total, main, a, x, b, y: z and other would be the 7th and 8th nodes.
        Assert.Equal("total 110/5; -main 100/0; --a 70/0; ---x 50/50; --b 30/0; ---y 30/30", Render(graph));
        Assert.True(graph.Truncated);
        // Functions count the frames of the first 6 distinct names: z, not other.
        Assert.Contains(graph.Functions, f => graph.Names[f.Name] == "z" && f.Self == 20);
        Assert.DoesNotContain(graph.Functions, f => graph.Names[f.Name] == "other");
        Assert.False(FlameGraph.Build(Stacks(100, ("main;a;x", 50), ("main;b;y", 50)), maxTreeNodes: 6, cancellationToken: Ct).Truncated);
    }

    // The probe: 1985 stacks of 1024 frames of 1 to 3 character names, each with its own root (one 59 KB gzip pprof,
    // within the 64 MiB read budget), made 2.03M nodes, each an object with its own map: 519 MB for every flame graph
    // of that service. The call tree now stops at 256 Ki nodes, an array of them and one map.
    [Fact]
    public void A_flame_graph_of_many_deep_distinct_stacks_is_bounded_by_its_call_tree_limit()
    {
        var names = Enumerable.Range(0, 62 * 62).Select(i => $"{(char)('a' + (i % 26))}{i / 26}").ToArray();
        var stacks = Enumerable.Range(0, 1985)
            .Select(i => new StackValue([$"r{i}", .. Enumerable.Range(0, 1023).Select(j => names[((i * 1023) + j) % names.Length])], 2000 - i))
            .ToArray();
        var total = stacks.Sum(s => s.Value);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var graph = FlameGraph.Build(new ProfileStacks(stacks, total, stacks.Length), cancellationToken: Ct);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(graph.Truncated);
        Assert.Equal(FlameGraph.DefaultMaxNodes, graph.Nodes.Count);
        // Stacks of 1024 nodes each: 255 whole, the 256th cut before its leaf, the rest before their root. Those stay in
        // the root's total, not its self; the largest stack is whole.
        Assert.Equal((total, 0L), (graph.Nodes[0].Total, graph.Nodes[0].Self));
        Assert.Equal(("r0", 2000L), (graph.Names[graph.Nodes[1].Name], graph.Nodes[1].Total));
        Assert.True(allocated < 64L * 1024 * 1024, $"Allocated {allocated / 1024 / 1024} MB.");
    }

    // The probe: 1728 stacks of 1024 distinct 6 character names (1.77M names at 38 bytes a frame, the 64 MiB read budget)
    // counted every name and sorted them all: 317 MB and ~0.35 s for every flame graph read. The functions now count the
    // first 256 Ki names (those of the 256 largest stacks) and pick the top 200 with a bounded heap: ~75 MB (~34 MB of it
    // the full call tree), ~0.15 s.
    [Fact]
    public void A_flame_graph_of_many_distinct_names_counts_at_most_the_call_tree_limit_of_them()
    {
        var stacks = Enumerable.Range(0, 1728)
            .Select(i => new StackValue([.. Enumerable.Range(i * 1024, 1024).Select(n => n.ToString("x6"))], 2000 - i))
            .ToArray();
        var total = stacks.Sum(s => s.Value);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var graph = FlameGraph.Build(new ProfileStacks(stacks, total, stacks.Length), cancellationToken: Ct);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(graph.Truncated);
        Assert.Equal(
            Enumerable.Range(0, FlameGraph.MaxFunctions).Select(i => (((i * 1024) + 1023).ToString("x6"), 2000L - i)),
            graph.Functions.Select(f => (graph.Names[f.Name], f.Self)));
        Assert.True(allocated < 96L * 1024 * 1024, $"Allocated {allocated / 1024 / 1024} MB.");
    }

    [Fact]
    public void Building_stops_when_cancelled()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        Assert.Throws<OperationCanceledException>(() => FlameGraph.Build(Stacks(1, ("main", 1)), cancellationToken: cancel.Token));
    }

    [Fact]
    public void Functions_count_self_at_the_leaf_and_total_once_per_stack()
    {
        var graph = FlameGraph.Build(Stacks(60, ("main;rec;rec", 30), ("main;rec;leaf", 20), ("main", 10)), cancellationToken: Ct);

        Assert.Equal(
            [("rec", 30L, 50L), ("leaf", 20L, 20L), ("main", 10L, 60L)],
            graph.Functions.Select(f => (graph.Names[f.Name], f.Self, f.Total)));
    }
}
