namespace TellTail.Query;

/// <summary>Walks the nodes a filter or expression is made of.</summary>
public static class TqlTree
{
    /// <summary>
    /// How many nodes <paramref name="node"/> (a filter or an expression) is made of as it runs: each property, value,
    /// comparison, <c>and</c>, <c>or</c>, <c>not</c>, operator, function call and <c>if</c> counts one, and a computed
    /// field its definition's nodes at each use, as the SQL writes the definition out there. A store-independent measure
    /// of how much SQL the node becomes: at most a few hundred bytes per node on any store.
    /// </summary>
    public static int Size(this TqlNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var size = 0;
        var pending = new Stack<TqlNode>();
        pending.Push(node);
        while (pending.TryPop(out var next))
        {
            size++;
            foreach (var child in Children(next))
            {
                pending.Push(child);
            }
        }

        return size;
    }

    /// <summary>
    /// The nodes a filter or expression is made of, as it runs: an <c>if</c>'s condition partly on an All variable is its
    /// <see cref="AllVariablePart.Rest"/> (one of its sides, so walking both as well would visit each level twice, 2^n
    /// nodes for a run of n).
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
        ArrayMatch m => [m.Array, m.Condition],
        TextTest t => [t.Text, t.Affix],
        ElementProperty e => [e.Array],
        ComputedProperty c => [c.Value],
        Arithmetic a => [a.Left, a.Right],
        Negation n => [n.Operand],
        Conditional c => [c.Condition, c.Then, c.Else],
        FunctionCall f => f.Arguments,
        _ => [],
    };
}
