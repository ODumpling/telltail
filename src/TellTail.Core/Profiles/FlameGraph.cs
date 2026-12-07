namespace TellTail.Core.Profiles;

/// <summary>
/// Stacks merged into a call tree, flattened in pre-order (children by name) so any depth serializes: node 0 is the
/// root (named <c>total</c>, every sample), and each other node names its parent. A node's <see cref="FlameNode.Total"/>
/// counts its whole subtree, kept or not; <see cref="FlameNode.Self"/> only the samples whose leaf it is. Sums are
/// clamped to ±<see cref="ProfileSample.MaxValue"/>, as the stores clamp theirs.
/// </summary>
/// <param name="Names">Function names the nodes and functions index into.</param>
/// <param name="Truncated">
/// Nodes, stacks or names were left out: the smallest subtrees past the node limit or the call tree's
/// (<see cref="MaxTreeNodes"/>; their value stays in their parent's total, not its self: the total less the self and the
/// kept children's totals), stacks past the stack or size limit (their samples count in the root's self), or function
/// names first read past the call tree's limit (not counted in <paramref name="Functions"/>).
/// </param>
/// <param name="Functions">
/// The functions with the most self value (then total), each counted once per stack it is in, from the first
/// <see cref="MaxTreeNodes"/> distinct names read.
/// </param>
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
    /// half a gigabyte for each flame graph read. It also bounds the distinct names the functions count.
    /// </summary>
    public const int MaxTreeNodes = 256 * 1024;

    /// <summary>Functions listed.</summary>
    public const int MaxFunctions = 200;

    /// <summary>
    /// Merges <paramref name="stacks"/> into a tree of at most <paramref name="maxNodes"/> nodes (clamped to
    /// [<see cref="MinNodes"/>, <see cref="MaxNodes"/>]), keeping the largest subtrees: a node is kept only with its parent.
    /// The tree is merged from at most <paramref name="maxTreeNodes"/> nodes (<see cref="MaxTreeNodes"/>), and the functions
    /// count the frames of at most that many distinct names: a name first seen past it is not counted (stacks come largest
    /// first, so what is left out is the smallest), and the graph is truncated.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static FlameGraph Build(
        ProfileStacks stacks, int maxNodes = DefaultMaxNodes, int maxTreeNodes = MaxTreeNodes, CancellationToken cancellationToken = default)
    {
        maxNodes = Math.Clamp(maxNodes, MinNodes, MaxNodes);
        maxTreeNodes = Math.Max(1, maxTreeNodes);
        var functions = new NameTable(maxTreeNodes);
        var tree = new Tree(maxTreeNodes);
        var cut = false;
        long rootCut = 0; // stacks cut before their first node: in the root's total, not its self
        var stackNumber = 0;
        foreach (var (stack, value) in stacks.Stacks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            stackNumber++;
            var node = Tree.Root;
            var whole = true;
            var leaf = -1;
            foreach (var frame in stack)
            {
                // -1 past the name limit: not counted, and never in the tree, which is full by then (every name seen
                // before it fills is a node's).
                var name = functions.Id(frame);
                leaf = name;
                if (name < 0)
                {
                    cut = true;
                }

                if (whole)
                {
                    var child = name >= 0 ? tree.Child(node, name) : -1;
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

                if (name >= 0)
                {
                    ref var count = ref functions.Counts[name];
                    if (count.Stack != stackNumber)
                    {
                        count.Stack = stackNumber;
                        count.Total = Add(count.Total, value);
                    }
                }
            }

            if (whole)
            {
                tree.Nodes[node].Self = Add(tree.Nodes[node].Self, value);
            }

            if (leaf >= 0)
            {
                ref var count = ref functions.Counts[leaf];
                count.Self = Add(count.Self, value);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var names = functions.Names;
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
        var frontier = new PriorityQueue<int, (long, int)>(Comparer<(long Total, int Name)>.Create(
            (a, b) => b.Total.CompareTo(a.Total) is var c && c != 0 ? c : string.CompareOrdinal(names[a.Name], names[b.Name])));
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

        var graphNames = new List<string>();
        var graphIndex = new Dictionary<int, int>();
        int Name(int name)
        {
            if (!graphIndex.TryGetValue(name, out var index))
            {
                index = graphNames.Count;
                graphIndex[name] = index;
                graphNames.Add(names[name]);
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
            children.Sort((a, b) => string.CompareOrdinal(names[nodes[b].Name], names[nodes[a].Name]));
            foreach (var child in children)
            {
                pending.Push((child, index));
            }
        }

        var top = functions.Top(MaxFunctions)
            .Select(f => new FunctionValue(Name(f), functions.Counts[f].Self, functions.Counts[f].Total))
            .ToList();
        var truncated = cut || frontier.Count > 0 || stacks.StackCount > stacks.Stacks.Count;
        return new FlameGraph(graphNames, result, stacks.Total, truncated, top);
    }

    // Both within ±2^53 (the stores clamp every sum): no overflow before the clamp.
    private static long Add(long a, long b) => Math.Clamp(Math.Clamp(a, -ProfileSample.MaxValue, ProfileSample.MaxValue) + Math.Clamp(b, -ProfileSample.MaxValue, ProfileSample.MaxValue), -ProfileSample.MaxValue, ProfileSample.MaxValue);

    /// <summary>
    /// The call tree: one array of nodes, each linked to its first child and next sibling, and one map from a parent and a
    /// name id to the child, rather than an object and a map for every node.
    /// </summary>
    private sealed class Tree(int maxNodes)
    {
        public const int Root = 0;

        private readonly Dictionary<(int Parent, int Name), int> _children = [];
        private int _count = 1;

        /// <summary>The nodes made, then unused ones.</summary>
        public TreeNode[] Nodes { get; private set; } = [new TreeNode(NameTable.Root), .. new TreeNode[15]];

        /// <summary><paramref name="parent"/>'s child named <paramref name="name"/>, made if new: -1 when that would pass the limit.</summary>
        public int Child(int parent, int name)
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

    private struct TreeNode(int name)
    {
        public readonly int Name = name;
        public int FirstChild = -1;
        public int NextSibling = -1;
        public long Total;
        public long Self;
    }

    /// <summary>
    /// The frame names seen, each given an id once (<see cref="Root"/>: the root's name), with its function's counts: at
    /// most <c>maxNames</c> besides the root's. Without the limit, the 2 Mi distinct names <see cref="MaxStackSize"/> allows
    /// were each counted and then sorted, over 300 MB for one flame graph read.
    /// </summary>
    private sealed class NameTable(int maxNames)
    {
        public const int Root = 0;

        private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal) { [RootName] = Root };

        /// <summary>Each id's name.</summary>
        public List<string> Names { get; } = [RootName];

        /// <summary>Each id's function counts, then unused ones.</summary>
        public FunctionCount[] Counts { get; private set; } = new FunctionCount[16];

        /// <summary><paramref name="name"/>'s id, given one if new: -1 when that would pass the limit.</summary>
        public int Id(string name)
        {
            if (_ids.TryGetValue(name, out var id))
            {
                return id;
            }

            if (Names.Count > maxNames)
            {
                return -1;
            }

            id = Names.Count;
            _ids[name] = id;
            Names.Add(name);
            if (id == Counts.Length)
            {
                var grown = Counts;
                Array.Resize(ref grown, (int)Math.Min(maxNames + 1L, Counts.Length * 2L));
                Counts = grown;
            }

            return id;
        }

        /// <summary>
        /// The ids of the <paramref name="max"/> functions seen with the most self value, then total, then by name: a
        /// bounded heap rather than a sort of every name.
        /// </summary>
        public int[] Top(int max)
        {
            if (max <= 0)
            {
                return [];
            }

            // A min-heap by rank: the lowest kept is replaced by a higher one.
            var heap = new PriorityQueue<int, int>(max + 1, Comparer<int>.Create(Rank));
            for (var id = 0; id < Names.Count; id++)
            {
                if (Counts[id].Stack == 0)
                {
                    continue; // never in a stack (the root's name)
                }

                if (heap.Count < max)
                {
                    heap.Enqueue(id, id);
                }
                else if (Rank(id, heap.Peek()) > 0)
                {
                    heap.DequeueEnqueue(id, id);
                }
            }

            var top = new int[heap.Count];
            for (var i = top.Length - 1; i >= 0; i--)
            {
                top[i] = heap.Dequeue();
            }

            return top;
        }

        // Lower first: less self, then less total, then the later name.
        private int Rank(int a, int b) =>
            Counts[a].Self.CompareTo(Counts[b].Self) is var self and not 0 ? self
            : Counts[a].Total.CompareTo(Counts[b].Total) is var total and not 0 ? total
            : string.CompareOrdinal(Names[b], Names[a]);
    }

    /// <summary>A function's counts; <see cref="Stack"/> is the last stack (numbered from 1) that counted its total.</summary>
    private struct FunctionCount
    {
        public long Self;
        public long Total;
        public int Stack;
    }
}

/// <summary>A flame graph node: indexes into <see cref="FlameGraph.Names"/> and <see cref="FlameGraph.Nodes"/> (-1: the root's parent).</summary>
public sealed record FlameNode(int Name, int Parent, long Total, long Self);

/// <summary>A function's value: <paramref name="Self"/> where it is the leaf, <paramref name="Total"/> in every stack holding it (once per stack).</summary>
public sealed record FunctionValue(int Name, long Self, long Total);
