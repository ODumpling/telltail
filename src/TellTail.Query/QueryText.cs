using System.Text.RegularExpressions;

namespace TellTail.Query;

/// <summary>
/// Printing a node to parse again (<see cref="OperandExtensions.ToQueryText(TqlNode)"/>): with only the parentheses the
/// parser's precedence and associativity need, so the text nests no deeper than the query it was parsed from (and
/// parses again within <see cref="TqlParser.MaxDepth"/>), but for a dashboard variable's values (a balanced run of or,
/// which what names a column prints as it is: a level more for each doubling of them). A node prints in a slot its
/// parent gives it (<see cref="In"/>): the loosest binding that can stand there without parentheses. A node given none
/// (printed by a parent that doesn't give its children slots) takes parentheses wherever it would need them anywhere.
/// </summary>
/// <remarks>
/// A filter (a <c>where</c>, <see cref="Filter"/>) prints each run of <c>and</c> (or of <c>or</c>) flat, one level however
/// it associates: its text names nothing. Everything else prints as the parser reads it (<see cref="Exact"/>), so it
/// parses back to the same tree; in particular what a result column is named by (a <c>select</c> query's aggregates and
/// keys, and its <c>having</c> and <c>order by</c>, which name them; a piped query's <c>stats</c> and <c>fields</c>
/// columns, and its uses of them, even within a filter: <see cref="Exactly"/>), so it is the same name.
/// </remarks>
internal static partial class QueryText
{
    // Binding strengths, loosest first, as the parser's precedences. A node stands in a slot without parentheses where
    // its strength is at least the slot's. An if (Conditional) stands anywhere but before arithmetic (its else takes the
    // arithmetic after it: _followed, Trails).
    internal const int Anywhere = 0;
    internal const int Or = 1;
    internal const int And = 2;
    internal const int Not = 3;
    internal const int Comparison = 4;
    internal const int Additive = 5;
    internal const int Multiplicative = 6;
    internal const int Prefix = 7;

    // A slot no composite node stands in without parentheses.
    private const int Atom = 8;

    // Set while printing to parse again.
    [ThreadStatic]
    internal static bool Active;

    // Set while printing anything but a filter: runs as the parser reads them (a and b and c down the left side, a right
    // side of the same operator in parentheses), not flat (where a and (b and c) and (a and b) and c would print, and so
    // name a column, the same).
    [ThreadStatic]
    internal static bool Exact;

    // The node being printed in a slot, and the slot.
    [ThreadStatic]
    private static TqlNode? _node;

    [ThreadStatic]
    private static int _slot;

    // Whether arithmetic follows the node being printed (in its slot) in the text.
    [ThreadStatic]
    private static bool _followed;

    // While printing a piped query: the columns it names with as, because printed they would be named otherwise.
    [ThreadStatic]
    internal static PipelineAliases? Aliases;

    /// <summary>
    /// The node printed where nodes binding at least as tightly as <paramref name="slot"/> need no parentheses;
    /// <paramref name="followed"/>: with arithmetic after it.
    /// </summary>
    internal static string In(TqlNode node, int slot, bool followed = false)
    {
        var outer = (_node, _slot, _followed);
        (_node, _slot, _followed) = (node, slot, followed);
        try
        {
            return node.ToString()!;
        }
        finally
        {
            (_node, _slot, _followed) = outer;
        }
    }

    /// <summary>Whether a node of this strength takes parentheses in its slot.</summary>
    internal static bool Wraps(TqlNode node, int strength) => strength < (ReferenceEquals(_node, node) ? _slot : Atom);

    /// <summary>The text of a node of this strength, in parentheses where its slot needs them.</summary>
    internal static string Wrap(TqlNode node, int strength, string text) => Wraps(node, strength) ? "(" + text + ")" : text;

    /// <summary>
    /// Whether arithmetic follows the end of a node of this strength (and so its last part, an if's else, would take it):
    /// arithmetic follows the node, which isn't in parentheses.
    /// </summary>
    internal static bool Trails(TqlNode node, int strength) => !Wraps(node, strength) && ReferenceEquals(_node, node) && _followed;

    /// <summary>A node printed in the slot its parent gave this one (a node that prints as another, which takes its place).</summary>
    internal static string AsItself(TqlNode node, TqlNode inner) =>
        ReferenceEquals(_node, node) ? In(inner, _slot, _followed) : In(inner, Atom, followed: true);

    /// <summary>
    /// An if: in parentheses only before arithmetic (which its else would take) or given no slot; its condition with a
    /// first word the parser would read as other than one (if then = 1, if not in = 1: an attribute named if) quoted.
    /// </summary>
    internal static string If(Conditional node)
    {
        var condition = In(node.Condition, Anywhere);
        if (Ambiguous().Match(condition) is { Success: true } match && (match.Groups[1].Length == 0 || match.Groups["word"].Value.Equals("in", StringComparison.OrdinalIgnoreCase)))
        {
            condition = match.Groups[1].Value + "`" + match.Groups["word"].Value + "`" + condition[match.Length..];
        }

        var text = $"if {condition} then {In(node.Then, Anywhere)} else {In(node.Else, Anywhere)}";
        return ReferenceEquals(_node, node) && !_followed ? text : "(" + text + ")";
    }

    // A first word after if that doesn't start its condition (TqlParser.StartsCondition): a bare name of one segment that
    // is then, else, in or a text operator, or in after not. (A path is one token, then.x or then[?], but for in: in[ is
    // the operator and a list.)
    [GeneratedRegex(@"^(not )?(?:(?<word>in)(?![\w.`])|(?<word>then|else|like|ci_contains|matches|search)(?![\w.`[]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Ambiguous();

    /// <summary>
    /// The node printed to parse again in the slot given, as <see cref="OperandExtensions.ToQueryText(TqlNode)"/> does: a
    /// condition as a filter.
    /// </summary>
    internal static string Print(TqlNode node, int slot)
    {
        var outer = (Active, Exact, Aliases);
        (Active, Exact, Aliases) = (true, node is not Predicate, null);
        try
        {
            return In(node, slot);
        }
        finally
        {
            (Active, Exact, Aliases) = outer;
        }
    }

    /// <summary>
    /// A filter (a <c>where</c>): its runs flat, one level however they associate (or however ad-hoc filters and signals
    /// were joined to it), as its text names nothing. Not printing to parse again: as <see cref="object.ToString"/>.
    /// </summary>
    internal static string Filter(Predicate condition)
    {
        if (!Active)
        {
            return condition.ToString()!;
        }

        var outer = Exact;
        Exact = false;
        try
        {
            return In(condition, Anywhere);
        }
        finally
        {
            Exact = outer;
        }
    }

    /// <summary>
    /// What names a result column (and the clauses that name it, see the remarks), printed so it parses back to the same
    /// tree: its runs as the parser reads them. Not printing to parse again: as <see cref="object.ToString"/>.
    /// </summary>
    internal static string Exactly(TqlNode node, int slot = Anywhere)
    {
        if (!Active)
        {
            return node.ToString()!;
        }

        var outer = Exact;
        Exact = true;
        try
        {
            return In(node, slot);
        }
        finally
        {
            Exact = outer;
        }
    }

    /// <summary>
    /// A <c>join</c> stage: its query printed as a query of its own, its columns renamed with as names of its own (its stats
    /// columns are numbered from 0 too), and each key in <c>on</c> named as that query prints its column, matched with the
    /// value as written (the parser reads it as text again). A key written by its name alone (<c>on @Service</c>) stays so
    /// while that name prints as the value does (it names both); else it is written out (<c>on column_1 = Bytes</c>), the
    /// same match. Where the joined query renames a column with as and leaves out columns the join doesn't take (a key's
    /// other name, which renamed could read as a name a field can have), it ends with <c>fields</c> of just those it takes.
    /// </summary>
    internal static string Join(JoinStage stage)
    {
        var outer = Aliases;
        string query;
        List<string> names;
        var renames = false;
        Aliases = stage.Query.Pipeline is { } pipeline ? PipelineAliases.Of(pipeline) : null;
        try
        {
            query = stage.Query.ToString();
            names = stage.Keys.Select(k => k.Reference is { } reference ? Exactly(reference) : k.Name).ToList();
            renames = Aliases is { } aliases && (aliases.Columns.Count > 0 || aliases.Fields.Count > 0);
        }
        finally
        {
            Aliases = outer;
        }

        var keys = stage.Keys.Select((k, i) => (k, i, Value: (k.Written ?? k.Value).ToColumnText()))
            .Select(key => key.k.Short && names[key.i] == key.Value ? key.Value : $"{names[key.i]} = {key.Value}")
            .ToList();

        // The columns the join takes: its keys and the fields it gives (each of a plain name, so never renamed).
        var taken = stage.Fields.Select(f => f.Value is JoinColumn column ? column.Name : f.Name).Concat(stage.Keys.Select(k => k.Name)).ToHashSet(StringComparer.Ordinal);
        if (renames && stage.Query.Pipeline!.Columns.Any(c => !taken.Contains(c.Name)))
        {
            query += " | fields " + string.Join(", ", names.Concat(stage.Fields.Select(f => TqlNames.Name(f.Name))));
        }

        return $"join {(stage.Inner ? "inner " : "")}({query})" + (stage.Keys.Count == 0 ? "" : " on " + string.Join(", ", keys));
    }

    /// <summary>
    /// A run of <c>and</c> (or of <c>or</c>) from this node: flat, or, <see cref="Exact"/>, flat only down its left side
    /// (each right side a term, in parentheses if a run of the same operator itself). Walked without recursion along the
    /// run, which can be as long as the query. An <see cref="AllVariablePart"/> is the side that runs, which joins the run
    /// when it is one of the same operator.
    /// </summary>
    internal static string Run(Predicate predicate, bool and)
    {
        var strength = and ? And : Or;
        var terms = new List<(Predicate Term, int Slot)>();
        if (Exact)
        {
            var node = predicate;
            while (true)
            {
                if (node is AndPredicate a && and)
                {
                    terms.Add((a.Right, strength + 1));
                    node = a.Left;
                }
                else if (node is OrPredicate o && !and)
                {
                    terms.Add((o.Right, strength + 1));
                    node = o.Left;
                }
                else if (node is AllVariablePart part)
                {
                    node = part.Rest;
                }
                else
                {
                    break;
                }
            }

            terms.Add((node, strength));
            terms.Reverse();
        }
        else
        {
            var pending = new Stack<Predicate>([predicate]);
            while (pending.TryPop(out var next))
            {
                switch (next)
                {
                    case AndPredicate a when and:
                        pending.Push(a.Right);
                        pending.Push(a.Left);
                        break;
                    case OrPredicate o when !and:
                        pending.Push(o.Right);
                        pending.Push(o.Left);
                        break;
                    case AllVariablePart part:
                        pending.Push(part.Rest);
                        break;
                    default:
                        terms.Add((next, strength + 1));
                        break;
                }
            }
        }

        return Wrap(predicate, strength, string.Join(and ? " and " : " or ", terms.Select(t => In(t.Term, t.Slot))));
    }
}

/// <summary>
/// A piped query's columns named by their text whose text, printed to parse again, would name them otherwise (an
/// <c>if</c> condition partly on a dashboard variable set to All prints as the side that runs, so two such columns can
/// print the same, or as another column's name): each printed with a unique <c>as</c> name, and each use of a stats column
/// by that name.
/// </summary>
internal sealed class PipelineAliases
{
    /// <summary>By <see cref="StatsColumn.Index"/>.</summary>
    public Dictionary<int, string> Columns { get; } = [];

    /// <summary>A <c>fields</c> column's field.</summary>
    public Dictionary<ComputedProperty, string> Fields { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The names to give the pipeline's renamed columns (none when none is renamed).</summary>
    public static PipelineAliases Of(Pipeline pipeline)
    {
        var aliases = new PipelineAliases();
        string? text = null;
        var next = 0;
        string Alias()
        {
            // A name nothing in the query is (not a field, a column, an attribute or a lookup's column): none of its
            // names reads as the new one.
            text ??= Canonical(pipeline);
            var lookups = pipeline.Lookups.SelectMany(l => l.Fields).Select(f => f.Name).ToList();
            string name;
            do
            {
                name = "column_" + (++next).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            while (text.Contains(name, StringComparison.OrdinalIgnoreCase) || lookups.Contains(name, StringComparer.OrdinalIgnoreCase));

            return name;
        }

        foreach (var stage in pipeline.Stages)
        {
            switch (stage)
            {
                case StatsStage stats:
                    TqlNode[] nodes = [.. stats.Keys, .. stats.Aggregates];
                    string?[] names = [.. stats.KeyNames, .. stats.AggregateNames];
                    for (var i = 0; i < nodes.Length; i++)
                    {
                        if (names[i] is null && aliases.Renames(nodes[i]))
                        {
                            aliases.Columns[stats.Index + i] = Alias();
                        }
                    }

                    break;
                case FieldsStage fields:
                    for (var i = 0; i < fields.Fields.Count; i++)
                    {
                        if (!fields.Named[i] && aliases.Renames(fields.Fields[i].Value))
                        {
                            aliases.Fields[fields.Fields[i]] = Alias();
                        }
                    }

                    break;
            }
        }

        return aliases;
    }

    // Whether the node prints to parse again as text that reads as another: with an All-variable part (printed as the
    // side that runs) or now() written as an instant. A use of a column named with as here prints as that name, unique,
    // so what holds it (max(column_1), a key that keeps it) reads as itself.
    private bool Renames(TqlNode root)
    {
        var pending = new Stack<TqlNode>([root]);
        while (pending.TryPop(out var node))
        {
            switch (node)
            {
                case AllVariablePart:
                    return true;
                case NowLiteral when NowLiteral.PrintingAt is not null:
                    return true;
                case ComputedProperty { Value: StatsColumn column } when Columns.ContainsKey(column.Index):
                    break;
                case ComputedProperty c:
                    // A field (or column) prints as its name, or a column named by its text as that text.
                    if (c.Written is { } written)
                    {
                        pending.Push(written);
                    }

                    break;
                case Aggregate a:
                    if (a.Argument is { } argument)
                    {
                        pending.Push(argument);
                    }

                    break;
                case PropertyGroup p:
                    pending.Push(p.Property);
                    break;
                case ExpressionGroup e:
                    pending.Push(e.Expression);
                    break;
                default:
                    foreach (var child in TqlTree.Children(node))
                    {
                        pending.Push(child);
                    }

                    break;
            }
        }

        return false;
    }

    // The query's names as written (every field, column, attribute and as name it names).
    private static string Canonical(Pipeline pipeline)
    {
        var outer = (QueryText.Active, QueryText.Exact, QueryText.Aliases);
        (QueryText.Active, QueryText.Exact, QueryText.Aliases) = (false, false, null);
        try
        {
            return pipeline.ToString();
        }
        finally
        {
            (QueryText.Active, QueryText.Exact, QueryText.Aliases) = outer;
        }
    }
}
