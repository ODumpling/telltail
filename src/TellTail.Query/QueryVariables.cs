using System.Diagnostics.CodeAnalysis;

namespace TellTail.Query;

/// <summary>
/// The values of a dashboard's variables, for the queries that reference them as <c>{{name}}</c>. A variable stands
/// for one or more text values after a comparison operator or <c>in</c>: <c>@Service = {{service}}</c>,
/// <c>@Service in {{service}}</c>, <c>@Message ci_contains {{text}}</c>. The parser turns each value into a literal of the
/// syntax tree, so values are bound parameters like any other literal and can never change the query's syntax.
/// </summary>
/// <remarks>
/// <para>
/// A value that reads as a TQL number (<c>500</c>, <c>-1.5</c>) also compares as that number where the other side can
/// hold one (an attribute, a number built-in, arithmetic): <c>StatusCode = {{status}}</c> with <c>500</c> matches the
/// number 500 or the text '500'. Ordering (<c>&lt;</c>, <c>&gt;=</c>, ...) uses the number where it reads as one.
/// </para>
/// <para>
/// Several values: <c>=</c> and <c>in</c> match any of them, <c>!=</c> and <c>not in</c> none of them, <c>like</c>,
/// <c>ci_contains</c> and <c>matches</c> any of them; an ordering takes one value only.
/// </para>
/// <para>
/// <b>All</b> (a variable with no value: null, or an empty list): every comparison on it is left out of the query, as
/// if it weren't written, so <c>@Service = {{service}} and @Level = 'Error'</c> is <c>@Level = 'Error'</c>, and so is
/// <c>@Service = {{service}} or @Level = 'Error'</c>. All is no filter whatever the operator, under <c>not</c> too:
/// <c>not (@Service = {{service}})</c> and <c>@Service != {{service}}</c> are both left out (so <c>not (a or b)</c> and
/// <c>not a and not b</c> stay the same). A <c>where</c> or <c>having</c> left with nothing has none. An
/// <c>if ... then ... else</c> whose condition is left with nothing is its then value, read as the <c>if</c>'s type
/// (<c>if @Service = {{service}} then Elapsed else 0</c> is <c>Elapsed + 0</c>, a number); where that is a value TQL
/// doesn't take on its own (<c>sum(1)</c>, <c>group by 'a'</c>, <c>null</c>) the <c>if</c> stays, its condition always
/// true (<c>true</c> in SQL; it prints as written, with the variable: <see cref="AllVariableCondition"/>), and the
/// query printed back doesn't parse (so it isn't offered to open elsewhere). An <c>if</c> whose condition is only partly
/// such comparisons is the rest of it, named as written too (<see cref="AllVariablePart"/>), so two that differ only in
/// their variables are two columns. A comparison is left out only once some value makes it one TQL takes (as checked with a few values
/// standing for any), so a query that fails with every value fails with All too.
/// </para>
/// <para>
/// Size: variables add at most <see cref="MaxBoundValues"/> values and <see cref="MaxBoundLength"/> characters to one
/// query, counting each value every time the query uses its variable (and, where a value repeats the other side, as
/// with <c>like</c>, <c>ci_contains</c> and <c>matches</c>, that side again for each value).
/// </para>
/// Variables are only for dashboard panel queries (and the queries that list a variable's values): elsewhere (searches,
/// alerts, signals, live tail) a <c>{{name}}</c> is an error, so they never reach <c>EventPredicate</c>.
/// </remarks>
public sealed class QueryVariables
{
    /// <summary>Longest variable name.</summary>
    public const int MaxNameLength = 64;

    /// <summary>Most values one variable holds when a query runs (twice this many literals at most, for number-like values).</summary>
    public const int MaxValues = 100;

    /// <summary>
    /// Longest value a query is given (as run; a dashboard's saved options and defaults are shorter, at most
    /// <c>DashboardVariable.MaxValueLength</c>, while a text box takes this many).
    /// </summary>
    public const int MaxValueLength = 1000;

    /// <summary>
    /// Most values (literals) variables add to one query: each value each time the query uses its variable, a value that
    /// also compares as a number or boolean twice. Four times the longest <c>in</c> list.
    /// </summary>
    public const int MaxBoundValues = TqlParser.MaxListLength * 4;

    /// <summary>
    /// Most characters variables add to one query: each value's, each time the query uses its variable, and the other
    /// side's again for each value where a value repeats it (<c>like</c>, <c>ci_contains</c>, <c>matches</c>). Eight times
    /// the longest query: the parameters and SQL stay well within what a store takes (a ClickHouse request's URL and
    /// <c>max_query_size</c>).
    /// </summary>
    public const int MaxBoundLength = TqlParser.MaxLength * 8;

    /// <summary>Most variables one query is given.</summary>
    public const int MaxVariables = 20;

    private readonly Dictionary<string, IReadOnlyList<string>?> _values;

    private QueryVariables(Dictionary<string, IReadOnlyList<string>?> values) => _values = values;

    /// <summary>The names (as given).</summary>
    public IReadOnlyCollection<string> Names => _values.Keys;

    /// <summary>
    /// Variables with these values: a list of values (empty: All), or null for All. Names compare ignoring case.
    /// </summary>
    /// <exception cref="ArgumentException">A name or value isn't valid (see <see cref="Problem"/>).</exception>
    public static QueryVariables Of(IReadOnlyDictionary<string, IReadOnlyList<string>?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (Problem(values) is { } problem)
        {
            throw new ArgumentException(problem, nameof(values));
        }

        return new(values.ToDictionary(v => v.Key, v => v.Value is { Count: > 0 } list ? (IReadOnlyList<string>?)[.. list] : null, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Variables with these names, every one All: to check a saved query, whose values are only known when it runs.
    /// A query that parses with them uses only these variables, each where a variable can stand.
    /// </summary>
    public static QueryVariables Named(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var values = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            values.TryAdd(name, null);
        }

        return new(values);
    }

    /// <summary>These variables, with <paramref name="name"/>'s values (null or empty: All) in place of its own.</summary>
    /// <exception cref="ArgumentException">The name or a value isn't valid (see <see cref="Problem"/>).</exception>
    public QueryVariables With(string name, IReadOnlyList<string>? values)
    {
        var copy = new Dictionary<string, IReadOnlyList<string>?>(_values, StringComparer.OrdinalIgnoreCase) { [name] = values };
        return Of(copy);
    }

    /// <summary>
    /// What is wrong with these variables' names and values, or null: at most <see cref="MaxVariables"/>, each name valid
    /// (<see cref="IsValidName"/>) and different (ignoring case), at most <see cref="MaxValues"/> values of at most
    /// <see cref="MaxValueLength"/> characters, none holding a NUL character.
    /// </summary>
    public static string? Problem(IReadOnlyDictionary<string, IReadOnlyList<string>?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count > MaxVariables)
        {
            return $"Give at most {MaxVariables} variables.";
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, list) in values)
        {
            if (!IsValidName(name))
            {
                return $"'{name}' isn't a variable name: use letters, digits and _ (not starting with a digit), at most {MaxNameLength} characters.";
            }

            if (!names.Add(name))
            {
                return $"{{{{{name}}}}} is given twice.";
            }

            if (list is null)
            {
                continue;
            }

            if (list.Count > MaxValues)
            {
                return $"{{{{{name}}}}} has over {MaxValues} values.";
            }

            if (list.Any(v => v is null || v.Length > MaxValueLength || v.Contains('\0')))
            {
                return $"{{{{{name}}}}} has a value that is missing, over {MaxValueLength} characters or holds a NUL character.";
            }
        }

        return null;
    }

    /// <summary>
    /// A variable name: ASCII letters, digits and <c>_</c>, not starting with a digit, 1 to <see cref="MaxNameLength"/>
    /// characters.
    /// </summary>
    public static bool IsValidName([NotNullWhen(true)] string? name) =>
        name is { Length: > 0 and <= MaxNameLength } && (name[0] == '_' || char.IsAsciiLetter(name[0])) && name.All(c => c == '_' || char.IsAsciiLetterOrDigit(c));

    /// <summary>
    /// The variable's name as given (<paramref name="canonical"/>, whatever case <paramref name="name"/> is written in) and
    /// its values (null: All), or false if there is no such variable. A query prints a variable by this name, so
    /// <c>{{Env}}</c> and <c>{{env}}</c> print alike.
    /// </summary>
    internal bool TryGet(string name, out string canonical, out IReadOnlyList<string>? values)
    {
        foreach (var (key, value) in _values)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                (canonical, values) = (key, value);
                return true;
            }
        }

        (canonical, values) = (name, null);
        return false;
    }
}
