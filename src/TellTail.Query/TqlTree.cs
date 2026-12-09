using System.Text;

namespace TellTail.Query;

/// <summary>Walks the nodes a filter, expression or aggregate query is made of.</summary>
public static class TqlTree
{
    /// <summary>
    /// How many nodes <paramref name="node"/> (a filter, an expression or an aggregate query) is made of as it runs: each
    /// property, value, comparison, <c>and</c>, <c>or</c>, <c>not</c>, operator, function call, <c>if</c>, aggregate,
    /// group key and order key counts one, an attribute path one per key, and a computed field its definition's nodes at
    /// each use, as the SQL writes the definition out there. A store-independent measure of how much SQL the node becomes:
    /// at most a few hundred bytes per node on any store.
    /// </summary>
    public static int Size(this TqlNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var size = 0;
        var pending = new Stack<TqlNode>();
        pending.Push(node);
        while (pending.TryPop(out var next))
        {
            size += next switch
            {
                // ClickHouse passes each key of a path read as an exact integer to JSONType as an argument of its own.
                AttributeProperty a => Math.Max(1, a.Path.Count),
                ElementProperty e => 1 + e.Path.Count,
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
    /// How many bytes (UTF-8) of text <paramref name="node"/> sends with its SQL as bound parameters as it runs: each
    /// string literal (pattern, value or list item) and each attribute path key and resource key, a computed field's at
    /// each use. A store may send these apart from the SQL (ClickHouse: in the request URL, percent-encoded), where the
    /// room is smaller than for the SQL itself.
    /// </summary>
    public static int TextBytes(this TqlNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var bytes = 0;
        var pending = new Stack<TqlNode>();
        pending.Push(node);
        while (pending.TryPop(out var next))
        {
            bytes += next switch
            {
                StringLiteral s => Encoding.UTF8.GetByteCount(s.Value),
                AttributeProperty a => a.Path.Sum(Encoding.UTF8.GetByteCount),
                ElementProperty e => e.Path.Sum(Encoding.UTF8.GetByteCount),
                ResourceProperty r => Encoding.UTF8.GetByteCount(r.Key),
                _ => 0,
            };
            foreach (var child in Children(next))
            {
                pending.Push(child);
            }
        }

        return bytes;
    }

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
        ArrayMatch m => [m.Array, m.Condition],
        TextTest t => [t.Text, t.Affix],
        ElementProperty e => [e.Array],
        ComputedProperty c => [c.Value],
        Arithmetic a => [a.Left, a.Right],
        Negation n => [n.Operand],
        Conditional c => [c.Condition, c.Then, c.Else],
        FunctionCall f => f.Arguments,
        AggregateQuery q => [.. q.Aggregates, .. Optional(q.Where), .. q.GroupBy, .. Optional(q.Having), .. q.OrderBy],
        Aggregate a => Optional(a.Argument),
        AggregateValue v => [v.Aggregate],
        OrderKey k => [k.Key],
        PropertyGroup g => [g.Property],
        ExpressionGroup g => [g.Expression],
        _ => [],
    };

    private static IEnumerable<TqlNode> Optional(TqlNode? node) => node is null ? [] : [node];
}
