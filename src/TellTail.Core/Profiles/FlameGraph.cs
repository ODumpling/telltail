namespace TellTail.Core.Profiles;

/// <summary>
/// Stacks merged into a call tree, flattened in pre-order (children by name) so any depth serializes: node 0 is the
/// root (named <c>total</c>, every sample), and each other node names its parent. A node's <see cref="FlameNode.Total"/>
/// counts its whole subtree, kept or not; <see cref="FlameNode.Self"/> only the samples whose leaf it is. Sums are
/// clamped to ±<see cref="ProfileSample.MaxValue"/>, as the stores clamp theirs.
/// </summary>
/// <param name="Names">Function names the nodes and functions index into.</param>
/// <param name="Truncated">
/// Nodes or stacks were left out: the smallest subtrees past the node limit or the call tree's
/// (<see cref="MaxTreeNodes"/>; their value stays in their parent's total, not its self: the total less the self and the
/// kept children's totals), or stacks past the stack or size limit (their samples count in the root's self).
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
    /// What a frame costs a read on top of its name's UTF-8 bytes (its reference in the stack read): see
    /// <see cref="ProfileSample.SizeOf"/>. The call tree built from the frames is bounded on its own
    /// (<see cref="MaxTreeNodes"/>).
    /// </summary>
    public const int FrameOverhead = 32;

    /// <summary>
    /// Most <see cref="ProfileSample.StackSize"/> read for one flame graph, over all its stacks: 64 MiB, so at most 2 Mi
    /// frames or 64 MiB of names. The largest stacks are read until the next would pass it; the stores pick them from the
    /// stored sizes before reading any frames, and the rest count in the root's self.
    /// </summary>
    public const long MaxStackSize = 64L * 1024 * 1024;

    /// <summary>
    /// Most call tree nodes <see cref="Build"/> makes, however many frames it is given: 256 Ki (under 40 MB). A stack
    /// that would make one more stops at the node before it, as a subtree past the node limit is left out: its value stays
    /// in that node's total (and its ancestors'), not in any self. Stacks come largest first, so what is cut is the tails
    /// of the smallest. Without it, the 2 Mi frames of distinct stacks <see cref="MaxStackSize"/> allows made 2 Mi nodes,
    /// half a gigabyte for each flame graph read.
    /// </summary>
    public const int MaxTreeNodes = 256 * 1024;

    /// <summary>Functions listed.</summary>
    public const int MaxFunctions = 200;

    /// <summary>
    /// Merges <paramref name="stacks"/> into a tree of at most <paramref name="maxNodes"/> nodes (clamped to
    /// [<see cref="MinNodes"/>, <see cref="MaxNodes"/>]), keeping the largest subtrees: a node is kept only with its parent.
    /// The tree is merged from at most <paramref name="maxTreeNodes"/> nodes (<see cref="MaxTreeNodes"/>); the functions
    /// count every frame given.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static FlameGraph Build(
        ProfileStacks stacks, int maxNodes = DefaultMaxNodes, int maxTreeNodes = MaxTreeNodes, CancellationToken cancellationToken = default)
    {
        maxNodes = Math.Clamp(maxNodes, MinNodes, MaxNodes);
        var tree = new Tree(Math.Max(1, maxTreeNodes));
        var functions = new Dictionary<string, (long Self, long Total)>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cut = false;
        long rootCut = 0; // stacks cut before their first node: in the root's total, not its self
        foreach (var (stack, value) in stacks.Stacks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = Tree.Root;
            var whole = true;
            seen.Clear();
            foreach (var frame in stack)
            {
                if (whole)
                {
                    var child = tree.Child(node, frame);
                    if (child >= 0)
                    {
                        node = child;
                        tree.Nodes[node].Total = Add(tree.Nodes[node].Total, value);
                    }
                    else
                    {
                        whole = false;
                        cut = true;
                        if (node == Tree.Root)
                        {
                            rootCut = Add(rootCut, value);
                        }
                    }
                }

                if (seen.Add(frame))
                {
                    var f = functions.GetValueOrDefault(frame);
                    functions[frame] = (f.Self, Add(f.Total, value));
                }
            }

            if (whole)
            {
                tree.Nodes[node].Self = Add(tree.Nodes[node].Self, value);
            }

            if (stack.Count > 0)
            {
                var leaf = functions[stack[^1]];
                functions[stack[^1]] = (Add(leaf.Self, value), leaf.Total);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var nodes = tree.Nodes;
        var childTotals = rootCut;
        for (var child = nodes[Tree.Root].FirstChild; child >= 0; child = nodes[child].NextSibling)
        {
            childTotals = Add(childTotals, nodes[child].Total);
        }

        nodes[Tree.Root].Total = stacks.Total;
        nodes[Tree.Root].Self = Math.Max(0, stacks.Total - childTotals);

        // Keep the largest nodes whose parent is kept: a max-heap over the kept nodes' children.
        var kept = new HashSet<int> { Tree.Root };
        var frontier = new PriorityQueue<int, (long, string)>(Comparer<(long Total, string Name)>.Create(
            (a, b) => b.Total.CompareTo(a.Total) is var c && c != 0 ? c : string.CompareOrdinal(a.Name, b.Name)));
        void Enqueue(int parent)
        {
            for (var child = nodes[parent].FirstChild; child >= 0; child = nodes[child].NextSibling)
            {
                frontier.Enqueue(child, (nodes[child].Total, nodes[child].Name));
            }
        }

        Enqueue(Tree.Root);
        while (kept.Count < maxNodes && frontier.TryDequeue(out var next, out _))
        {
            kept.Add(next);
            Enqueue(next);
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

        var result = new List<FlameNode>(kept.Count);
        var pending = new Stack<(int Node, int Parent)>();
        var children = new List<int>();
        pending.Push((Tree.Root, -1));
        while (pending.TryPop(out var item))
        {
            var index = result.Count;
            var node = nodes[item.Node];
            result.Add(new FlameNode(Name(node.Name), item.Parent, node.Total, node.Self));
            children.Clear();
            for (var child = node.FirstChild; child >= 0; child = nodes[child].NextSibling)
            {
                if (kept.Contains(child))
                {
                    children.Add(child);
                }
            }

            // Pushed in reverse so they pop (and are numbered) by name.
            children.Sort((a, b) => string.CompareOrdinal(nodes[b].Name, nodes[a].Name));
            foreach (var child in children)
            {
                pending.Push((child, index));
            }
        }

        var top = functions
            .OrderByDescending(f => f.Value.Self).ThenByDescending(f => f.Value.Total).ThenBy(f => f.Key, StringComparer.Ordinal)
            .Take(MaxFunctions)
            .Select(f => new FunctionValue(Name(f.Key), f.Value.Self, f.Value.Total))
            .ToList();
        var truncated = cut || frontier.Count > 0 || stacks.StackCount > stacks.Stacks.Count;
        return new FlameGraph(names, result, stacks.Total, truncated, top);
    }

    // Both within ±2^53 (the stores clamp every sum): no overflow before the clamp.
    private static long Add(long a, long b) => Math.Clamp(Math.Clamp(a, -ProfileSample.MaxValue, ProfileSample.MaxValue) + Math.Clamp(b, -ProfileSample.MaxValue, ProfileSample.MaxValue), -ProfileSample.MaxValue, ProfileSample.MaxValue);

    /// <summary>
    /// The call tree: one array of nodes, each linked to its first child and next sibling, and one map from a parent and a
    /// name to the child, rather than an object and a map for every node.
    /// </summary>
    private sealed class Tree(int maxNodes)
    {
        public const int Root = 0;

        private readonly Dictionary<(int Parent, string Name), int> _children = [];
        private int _count = 1;

        /// <summary>The nodes made, then unused ones.</summary>
        public TreeNode[] Nodes { get; private set; } = [new TreeNode(RootName), .. new TreeNode[15]];

        /// <summary><paramref name="parent"/>'s child named <paramref name="name"/>, made if new: -1 when that would pass the limit.</summary>
        public int Child(int parent, string name)
        {
            if (_children.TryGetValue((parent, name), out var child))
            {
                return child;
            }

            if (_count >= maxNodes)
            {
                return -1;
            }

            if (_count == Nodes.Length)
            {
                var grown = Nodes;
                Array.Resize(ref grown, (int)Math.Min(maxNodes, Nodes.Length * 2L));
                Nodes = grown;
            }

            child = _count++;
            Nodes[child] = new TreeNode(name) { NextSibling = Nodes[parent].FirstChild };
            Nodes[parent].FirstChild = child;
            _children[(parent, name)] = child;
            return child;
        }
    }

    private struct TreeNode(string name)
    {
        public readonly string Name = name;
        public int FirstChild = -1;
        public int NextSibling = -1;
        public long Total;
        public long Self;
    }
}

/// <summary>A flame graph node: indexes into <see cref="FlameGraph.Names"/> and <see cref="FlameGraph.Nodes"/> (-1: the root's parent).</summary>
public sealed record FlameNode(int Name, int Parent, long Total, long Self);

/// <summary>A function's value: <paramref name="Self"/> where it is the leaf, <paramref name="Total"/> in every stack holding it (once per stack).</summary>
public sealed record FunctionValue(int Name, long Self, long Total);
