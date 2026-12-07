using TellTail.Core.Traces;

namespace TellTail.IntegrationTests;

/// <summary><see cref="ServiceMap.Create"/>: the limit, and the nodes added for the ends of kept edges.</summary>
public sealed class ServiceMapTests
{
    private static readonly ServiceMapStats Calls = new(1, 0, 1, 1, 1);

    [Fact]
    public void Ends_of_kept_edges_past_the_node_limit_keep_their_numbers_when_known()
    {
        // The stores return one node past the limit (c), not knowing which others there are.
        var nodes = new[] { Node("a", 5), Node("b", 3), Node("c", 2) };
        var edges = new[] { Edge("d", "a"), Edge("c", "e"), Edge("a", "f") };

        var map = ServiceMap.Create(nodes, edges, limit: 2);

        Assert.True(map.Truncated);
        Assert.Equal([("d", "a"), ("c", "e")], map.Edges.Select(e => (e.Source, e.Target)));
        Assert.Equal(
            [("a", 5L, false), ("b", 3L, false), ("d", (long?)null, true), ("c", 2L, false), ("e", null, true)],
            map.Nodes.Select(n => (n.Name, n.Stats?.Requests, n.Truncated)));
    }

    [Fact]
    public void Ends_of_kept_edges_within_the_node_limit_only_call_others()
    {
        var map = ServiceMap.Create([Node("a", 5)], [Edge("d", "a")], limit: 2);

        Assert.False(map.Truncated);
        Assert.Equal([("a", 5L, false), ("d", (long?)null, false)], map.Nodes.Select(n => (n.Name, n.Stats?.Requests, n.Truncated)));
    }

    private static ServiceMapNode Node(string name, long requests) =>
        new(name, ServiceMapNodeKinds.Service, Calls with { Requests = requests });

    private static ServiceMapEdge Edge(string source, string target) => new(source, target, ServiceMapNodeKinds.Service, Calls);
}
