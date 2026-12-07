namespace TellTail.Core.Profiles;

/// <summary>
/// Stacks merged into a call tree, flattened in pre-order (children by name) so any depth serializes: node 0 is the
/// root (named <c>total</c>, every sample), and each other node names its parent. A node's <see cref="FlameNode.Total"/>
/// counts its whole subtree, kept or not; <see cref="FlameNode.Self"/> only the samples whose leaf it is. Sums are
/// clamped to ±<see cref="ProfileSample.MaxValue"/>, as the stores clamp theirs.
/// </summary>
/// <param name="Names">Function names the nodes and functions index into.</param>
/// <param name="Truncated">
/// Nodes or stacks were left out: the smallest subtrees past the node limit (their value stays in their parent's total,
/// not its self: the total less the self and the kept children's totals), or stacks past the stack or size limit (their
/// samples count in the root's self).
/// </param>
/// <param name="Functions">The functions with the most self value (then total), each counted once per stack it is in.</param>
public sealed record FlameGraph(IReadOnlyList<string> Names, IReadOnlyList<FlameNode> Nodes, long Total, bool Truncated, IReadOnlyList<FunctionValue> Functions)
{
    public const string RootName = "total";
    public const int DefaultMaxNodes = 2048;
    public const int MaxNodes = 20_000;
    public const int MinNodes = 16;

    /// <summary>Most distinct stacks read for one flame graph (<c>Query:MaxRows</c> may lower it); smaller ones beyond count in the root only.</summary>
    public const int MaxStacks = 50_000;

    /// <summary>
    /// What a frame costs a read on top of its name's UTF-8 bytes (its reference and call tree node): see
    /// <see cref="ProfileSample.SizeOf"/>.
    /// </summary>
    public const int FrameOverhead = 32;

    /// <summary>
    /// Most <see cref="ProfileSample.StackSize"/> read for one flame graph, over all its stacks: 64 MiB, so at most 2 Mi
    /// frames or 64 MiB of names. The largest stacks are read until the next would pass it; the stores pick them from the
    /// stored sizes before reading any frames, and the rest count in the root's self.
    /// </summary>
    public const long MaxStackSize = 64L * 1024 * 1024;

    /// <summary>Functions listed.</summary>
    public const int MaxFunctions = 200;

    /// <summary>
    /// Merges <paramref name="stacks"/> into a tree of at most <paramref name="maxNodes"/> nodes (clamped to
    /// [<see cref="MinNodes"/>, <see cref="MaxNodes"/>]), keeping the largest subtrees: a node is kept only with its parent.
    /// </summary>
    public static FlameGraph Build(ProfileStacks stacks, int maxNodes = DefaultMaxNodes)
    {
        maxNodes = Math.Clamp(maxNodes, MinNodes, MaxNodes);
        var root = new Node(RootName);
        var functions = new Dictionary<string, (long Self, long Total)>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (stack, value) in stacks.Stacks)
        {
            var node = root;
            seen.Clear();
            foreach (var frame in stack)
            {
                node = node.Child(frame);
                node.Total = Add(node.Total, value);
                if (seen.Add(frame))
                {
                    var f = functions.GetValueOrDefault(frame);
                    functions[frame] = (f.Self, Add(f.Total, value));
                }
            }

            node.Self = Add(node.Self, value);
            if (stack.Count > 0)
            {
                var leaf = functions[stack[^1]];
                functions[stack[^1]] = (Add(leaf.Self, value), leaf.Total);
            }
        }

        root.Total = stacks.Total;
        root.Self = Math.Max(0, stacks.Total - root.Children.Aggregate(0L, (sum, c) => Add(sum, c.Total)));

        // Keep the largest nodes whose parent is kept: a max-heap over the kept nodes' children.
        var kept = new HashSet<Node> { root };
        var frontier = new PriorityQueue<Node, (long, string)>(Comparer<(long Total, string Name)>.Create(
            (a, b) => b.Total.CompareTo(a.Total) is var c && c != 0 ? c : string.CompareOrdinal(a.Name, b.Name)));
        foreach (var child in root.Children)
        {
            frontier.Enqueue(child, (child.Total, child.Name));
        }

        while (kept.Count < maxNodes && frontier.TryDequeue(out var next, out _))
        {
            kept.Add(next);
            foreach (var child in next.Children)
            {
                frontier.Enqueue(child, (child.Total, child.Name));
            }
        }

        var names = new List<string>();
        var nameIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        int Name(string name)
        {
            if (!nameIndex.TryGetValue(name, out var index))
            {
                index = names.Count;
                nameIndex[name] = index;
                names.Add(name);
            }

            return index;
        }

        var nodes = new List<FlameNode>(kept.Count);
        var pending = new Stack<(Node Node, int Parent)>();
        pending.Push((root, -1));
        while (pending.TryPop(out var item))
        {
            var index = nodes.Count;
            nodes.Add(new FlameNode(Name(item.Node.Name), item.Parent, item.Node.Total, item.Node.Self));
            // Pushed in reverse so they pop (and are numbered) by name.
            foreach (var child in item.Node.Children.Where(kept.Contains).OrderByDescending(c => c.Name, StringComparer.Ordinal))
            {
                pending.Push((child, index));
            }
        }

        var top = functions
            .OrderByDescending(f => f.Value.Self).ThenByDescending(f => f.Value.Total).ThenBy(f => f.Key, StringComparer.Ordinal)
            .Take(MaxFunctions)
            .Select(f => new FunctionValue(Name(f.Key), f.Value.Self, f.Value.Total))
            .ToList();
        var truncated = frontier.Count > 0 || stacks.StackCount > stacks.Stacks.Count;
        return new FlameGraph(names, nodes, stacks.Total, truncated, top);
    }

    // Both within ±2^53 (the stores clamp every sum): no overflow before the clamp.
    private static long Add(long a, long b) => Math.Clamp(Math.Clamp(a, -ProfileSample.MaxValue, ProfileSample.MaxValue) + Math.Clamp(b, -ProfileSample.MaxValue, ProfileSample.MaxValue), -ProfileSample.MaxValue, ProfileSample.MaxValue);

    private sealed class Node(string name)
    {
        private static readonly Dictionary<string, Node> None = [];

        // Made on the first child: most nodes of a deep tree are leaves.
        private Dictionary<string, Node>? _children;

        public string Name { get; } = name;

        public long Total { get; set; }

        public long Self { get; set; }

        public IReadOnlyCollection<Node> Children => (_children ?? None).Values;

        public Node Child(string name)
        {
            _children ??= new(StringComparer.Ordinal);
            if (!_children.TryGetValue(name, out var child))
            {
                child = new Node(name);
                _children[name] = child;
            }

            return child;
        }
    }
}

/// <summary>A flame graph node: indexes into <see cref="FlameGraph.Names"/> and <see cref="FlameGraph.Nodes"/> (-1: the root's parent).</summary>
public sealed record FlameNode(int Name, int Parent, long Total, long Self);

/// <summary>A function's value: <paramref name="Self"/> where it is the leaf, <paramref name="Total"/> in every stack holding it (once per stack).</summary>
public sealed record FunctionValue(int Name, long Self, long Total);
