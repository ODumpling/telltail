using System.Text.RegularExpressions;

namespace TellTail.Query;

/// <summary>
/// The computed fields a query can use, as <c>$name</c>: named definitions, each a property or a number or text
/// expression of an event's properties (<c>Bytes / 1024</c>), often <c>extract(@Message, 'user=(\w+)')</c>. A reference
/// stands for its definition (<see cref="ComputedProperty"/>), which the stores run inline and live tail in memory, so a
/// field is computed when a query reads it, never stored.
/// </summary>
/// <remarks>
/// Names are matched ignoring case. A definition can't use another computed field (so there are no cycles), and is
/// parsed when a query first uses it: one that no longer parses fails the queries that use it, naming the field.
/// What a query's references add is bounded (<see cref="MaxExpansion"/>), as definitions are inlined into the SQL.
/// </remarks>
public sealed partial class ComputedFields
{
    /// <summary>Longest name (after the <c>$</c>).</summary>
    public const int MaxNameLength = 64;

    /// <summary>Longest definition, as TQL text.</summary>
    public const int MaxDefinitionLength = 1000;

    /// <summary>Most computed fields.</summary>
    public const int MaxCount = 100;

    /// <summary>
    /// The most characters of definitions one query's references may add (each reference counts its definition's
    /// length), so a query with them is at most this much longer than one written out.
    /// </summary>
    public const int MaxExpansion = TqlParser.MaxLength;

    private readonly Dictionary<string, Field> _fields;

    /// <param name="fields">Each field's name and definition (TQL text, see <see cref="TqlParser.ParseComputedField"/>).</param>
    public ComputedFields(IEnumerable<(string Name, string Definition)> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        _fields = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, definition) in fields)
        {
            _fields.TryAdd(name, new Field(name, definition));
        }
    }

    /// <summary>No computed fields: a query naming one gets an unknown-field error.</summary>
    public static ComputedFields Empty { get; } = new([]);

    /// <summary>The fields' names, as defined.</summary>
    public IReadOnlyCollection<string> Names => [.. _fields.Values.Select(f => f.Name)];

    /// <summary>Whether <paramref name="name"/> is a valid field name: letters, digits and <c>_</c>, not starting with a digit.</summary>
    public static bool IsValidName(string? name) => name is { Length: > 0 and <= MaxNameLength } && NamePattern().IsMatch(name);

    /// <summary>
    /// The definition of a regular expression field: <c>extract(source, 'pattern')</c>, the pattern quoted as a TQL
    /// string. <paramref name="source"/> is TQL (a text property, such as <c>@Message</c>).
    /// </summary>
    public static string RegexDefinition(string source, string pattern) =>
        $"extract({source}, {new StringLiteral(pattern, default)})";

    /// <summary>The field's definition as written (TQL text); null if there's no field of that name.</summary>
    public string? Text(string name) => _fields.TryGetValue(name, out var field) ? field.Text : null;

    /// <summary>The field's definition, parsed; null if there's no field of that name.</summary>
    /// <exception cref="TqlException">The stored definition no longer parses (its span is in the definition).</exception>
    public Operand? Definition(string name) => _fields.TryGetValue(name, out var field) ? field.Value : null;

    /// <summary>
    /// How many characters of definitions <paramref name="query"/>'s references to these fields add (each reference
    /// counts its definition's length; unknown names count nothing): what the query is longer by once they are written out.
    /// </summary>
    public int Expansion(string query) =>
        TqlParser.ComputedFieldReferences(query).Sum(name => _fields.TryGetValue(name, out var field) ? field.Text.Length : 0);

    /// <summary>The field <paramref name="name"/> names, for a reference at <paramref name="span"/> of a query.</summary>
    /// <exception cref="TqlException">No such field, or its definition no longer parses.</exception>
    internal (string Name, string Definition, Operand Value) Resolve(string name, TextSpan span)
    {
        if (!_fields.TryGetValue(name, out var field))
        {
            throw new TqlException(
                _fields.Count == 0
                    ? $"Unknown computed field ${name}; there are none yet (Settings › Computed fields)."
                    : $"Unknown computed field ${name}; use one of {string.Join(", ", _fields.Values.Select(f => "$" + f.Name).Order(StringComparer.OrdinalIgnoreCase).Take(20))}{(_fields.Count > 20 ? ", ..." : "")}.",
                span);
        }

        try
        {
            return (field.Name, field.Text, field.Value);
        }
        catch (TqlException ex)
        {
            throw new TqlException($"Computed field ${field.Name} has a definition that doesn't parse: {ex.Message}", span);
        }
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex NamePattern();

    // Parsed on first use, once: a TqlException (an invalid stored definition) is kept and thrown again.
    private sealed class Field(string name, string text)
    {
        private readonly Lazy<Operand> _value = new(() => TqlParser.ParseComputedField(text), LazyThreadSafetyMode.ExecutionAndPublication);

        public string Name { get; } = name;

        public string Text { get; } = text;

        public Operand Value => _value.Value;
    }
}
