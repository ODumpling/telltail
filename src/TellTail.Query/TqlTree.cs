namespace TellTail.Query;

/// <summary>Walks the nodes a filter, expression or aggregate query is made of.</summary>
public static class TqlTree
{
    /// <summary>
    /// How many nodes <paramref name="node"/> (a filter, an expression or an aggregate query) is made of as it runs: each
    /// property, value, comparison, <c>and</c>, <c>or</c>, <c>not</c>, operator, function call, <c>if</c>, aggregate,
    /// group key and order key counts one, an attribute path one per key, a word search (<c>search</c>) as well
    /// <see cref="SearchTermSize"/> per term (each term is SQL of its own), and a computed field its definition's nodes
    /// at each use, as the SQL writes the definition out there. A store-independent measure of how much SQL the node becomes:
    /// at most a few hundred bytes per node on any store.
    /// </summary>
    public static int Size(this TqlNode node) => Size(node, recorded: false);

    // Size; recorded: a piped query's field counted from what its definition recorded (ComputedProperty.Nodes, made
    // with this), not walked again, so a field of fields (b = a + a, c = b + b, ...) takes one walk of what was written.
    internal static int Size(TqlNode node, bool recorded)
    {
        ArgumentNullException.ThrowIfNull(node);
        var size = 0;
        var pending = new Stack<TqlNode>();
        pending.Push(node);
        while (pending.TryPop(out var next))
        {
            if (recorded && next is ComputedProperty { Local: not null } field)
            {
                size += 1 + field.Nodes;
                continue;
            }

            size += next switch
            {
                // ClickHouse passes each key of a path read as an exact integer to JSONType as an argument of its own.
                AttributeProperty a => Math.Max(1, a.Path.Count),
                ElementProperty e => 1 + e.Path.Count,
                TextMatch { Operator: TextMatchOperator.Search } m => 1 + (SearchTermSize * SearchQuery.Parse(m.Pattern.Value).Count),
                _ => 1,
            };
            foreach (var child in Children(next))
            {
                pending.Push(child);
            }
        }

        return size;
    }

    /// <summary>
    /// How many times <paramref name="node"/> reads an attribute (an attribute property, or a property of an array's
    /// elements) as it runs, as <see cref="PathReads"/> counts them; recorded: a piped query's field counted from what
    /// its definition recorded (<see cref="ComputedProperty.Reads"/>, made with this), as <see cref="Size(TqlNode, bool)"/> does.
    /// </summary>
    internal static int Reads(TqlNode node, bool recorded)
    {
        ArgumentNullException.ThrowIfNull(node);
        var reads = 0;
        var pending = new Stack<TqlNode>();
        pending.Push(node);
        while (pending.TryPop(out var next))
        {
            if (recorded && next is ComputedProperty { Local: not null } field)
            {
                reads += field.Reads;
                continue;
            }

            if (next is AttributeProperty or ElementProperty)
            {
                reads++;
            }

            foreach (var child in Children(next))
            {
                pending.Push(child);
            }
        }

        return reads;
    }

    /// <summary>
    /// How many different attribute paths <paramref name="node"/> reads, as it runs: each attribute path, and each path
    /// inside an array's elements (<c>a[*].b</c>), once however often it is read (<c>a[?].b</c> is the same path).
    /// </summary>
    public static int DistinctPaths(this TqlNode node) => node.PathReads().Distinct;

    /// <summary>
    /// How many times <paramref name="node"/> reads an attribute path as it runs (<see cref="Reads"/>: each attribute
    /// property, and each property of an array's elements, inside a computed field's definition at each use), and how
    /// many different paths those are (as <see cref="DistinctPaths"/>).
    /// </summary>
    public static (int Reads, int Distinct) PathReads(this TqlNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var reads = 0;
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<TqlNode>();
        pending.Push(node);
        while (pending.TryPop(out var next))
        {
            if (next is AttributeProperty or ElementProperty)
            {
                reads++;
                paths.Add(PathKey((Property)next));
            }

            foreach (var child in Children(next))
            {
                pending.Push(child);
            }
        }

        return (reads, paths.Count);
    }

    // A path read, whichever quantifier picks the array's elements (a[*].b and a[?].b read the same path); a key may hold
    // any printable character, so keys are separated by control characters.
    private static string PathKey(Property property) => property switch
    {
        AttributeProperty a => string.Join('\0', a.Path),
        ElementProperty e => PathKey(e.Array) + "\u0001" + string.Join('\0', e.Path),
        _ => property.ToString()!,
    };

    /// <summary>
    /// The nodes a filter, expression or aggregate query is made of, as it runs: an <c>if</c>'s condition partly on an All
    /// variable is its <see cref="AllVariablePart.Rest"/> (one of its sides, so walking both as well would visit each
    /// level twice, 2^n nodes for a run of n).
    /// </summary>
    internal static IEnumerable<TqlNode> Children(TqlNode node) => node switch
    {
        AndPredicate a => [a.Left, a.Right],
        OrPredicate o => [o.Left, o.Right],
        NotPredicate n => [n.Operand],
        AllVariableCondition => [],
        AllVariablePart p => [p.Rest],
        Comparison c => [c.Property, c.Value],
        TextMatch m => [m.Property, m.Pattern],
        InList l => [l.Property, .. l.Values],
        ValueComparison v => [v.Left, v.Right],
        HasPredicate h => [h.Property],
        AttributesAbsent a => a.KeyProperties,
        WholeInterval w => [w.Condition],
        MetricTemporality => [],
        ArrayMatch m => [m.Array, m.Condition],
        TextTest t => [t.Text, t.Affix],
        ElementProperty e => [e.Array],
        ComputedProperty c => [c.Value],
        Arithmetic a => [a.Left, a.Right],
        Negation n => [n.Operand],
        Conditional c => [c.Condition, c.Then, c.Else],
        FunctionCall f => f.Arguments,
        AggregateQuery q => [.. q.Aggregates, .. Optional(q.Where), .. q.GroupBy, .. Optional(q.Having), .. q.OrderBy, .. Optional(q.Pipeline)],
        MetricQuery q => [.. Optional(q.Where), .. q.GroupBy],

        // What runs: the conditions, lookups, joins (each its query and keys), later stats' aggregates and keys, the sorts
        // run (each part's last before a limit, and the result's) and the columns; the first stats' aggregates and keys are the
        // query's, and the fields are counted where they are used.
        Pipeline p =>
        [
            .. p.Stages.OfType<WhereStage>(), .. p.Lookups, .. p.Joins, .. p.StatsStages.Skip(1).SelectMany(s => s.Aggregates.Concat<TqlNode>(s.Keys)),
            .. p.SortsRun, .. p.Columns.Select(c => c.Value),
        ],
        WhereStage w => [w.Condition],
        LookupStage l => [l.Value],
        JoinStage j => [j.Query, .. j.Keys],
        JoinKey k => [k.Inner, k.Value],
        Aggregate a => Optional(a.Argument),
        AggregateValue v => [v.Aggregate],
        OrderKey k => [k.Key],
        PropertyGroup g => [g.Property],
        ExpressionGroup g => [g.Expression],
        _ => [],
    };

    /// <summary>What each term of a word search adds to <see cref="Size"/>.</summary>
    public const int SearchTermSize = 2;

    /// <summary>
    /// Every property <paramref name="node"/> names, as written or as it may run, each once: through the definitions of
    /// computed fields (<c>$name</c>, with <see cref="PropertyRead.Via"/> the field) and of a piped query's fields, every
    /// stage of a pipeline (used or not), both sides of a condition partly on an All variable, and the array of an array
    /// element. For checking what a query may read (access policies): it may list more than the query runs, never less.
    /// </summary>
    public static IReadOnlyList<PropertyRead> Properties(this TqlNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var reads = new List<PropertyRead>();
        // By reference: a field's definition is shared by its uses, and an All-variable part's rest is one of its sides.
        var seen = new HashSet<TqlNode>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<(TqlNode Node, ComputedProperty? Via)>();
        pending.Push((node, null));
        while (pending.TryPop(out var next))
        {
            if (!seen.Add(next.Node))
            {
                continue;
            }

            // Inside a computed field's definition, positions are the definition's: report the field, where it is used.
            var via = next.Node is ComputedProperty { Local: null } computed ? next.Via ?? computed : next.Via;
            if (next.Node is Property property)
            {
                reads.Add(new PropertyRead(property, next.Via));
            }

            foreach (var child in EveryChild(next.Node))
            {
                pending.Push((child, via));
            }
        }

        return reads;
    }

    /// <summary>
    /// <paramref name="node"/> and every node under it, each once, as <see cref="Properties"/> walks them: more than runs,
    /// never less.
    /// </summary>
    public static IEnumerable<TqlNode> Nodes(this TqlNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return Walk(node);

        static IEnumerable<TqlNode> Walk(TqlNode root)
        {
            var seen = new HashSet<TqlNode>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<TqlNode>();
            pending.Push(root);
            while (pending.TryPop(out var next))
            {
                if (!seen.Add(next))
                {
                    continue;
                }

                yield return next;
                foreach (var child in EveryChild(next))
                {
                    pending.Push(child);
                }
            }
        }
    }

    // Children as Properties walks them: Children, and what it leaves out because it doesn't run (the sides of an
    // All-variable part, a condition on an All variable, the stages of a pipeline whose fields aren't used).
    private static IEnumerable<TqlNode> EveryChild(TqlNode node) => node switch
    {
        AllVariableCondition c => [c.Shape],
        AllVariablePart p => [p.Left, p.Right, p.Rest],
        Pipeline p => [.. p.Stages, .. p.Columns.Select(c => c.Value)],
        EvalStage e => e.Fields,
        ParseStage p => [p.Text, .. p.Fields],
        LookupStage l => [l.Value, .. l.Fields],
        JoinStage j => [j.Query, .. j.Keys, .. j.Fields, .. j.Values],
        StatsStage s => [.. s.Aggregates, .. s.Keys],
        SortStage s => s.Keys,
        FieldsStage f => f.Fields,
        _ => Children(node),
    };

    private static IEnumerable<TqlNode> Optional(TqlNode? node) => node is null ? [] : [node];
}

/// <summary>A property a query reads (<see cref="TqlTree.Properties"/>), and the computed field it reads it through, if any.</summary>
public readonly record struct PropertyRead(Property Property, ComputedProperty? Via)
{
    /// <summary>Where the query names what reads the property: the computed field's use, else the property's own.</summary>
    public TextSpan At => Via?.Span ?? Property.Span;
}
