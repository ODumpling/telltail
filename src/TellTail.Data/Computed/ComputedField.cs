using TellTail.Query;

namespace TellTail.Data.Computed;

/// <summary>
/// A named value computed from each event when a query reads it (<c>$name</c> in TQL, see
/// <see cref="TellTail.Query.ComputedFields"/>): a regular expression extraction from a text property, or a TQL
/// expression. Nothing is stored per event, so a field applies to events already stored.
/// </summary>
public sealed class ComputedField
{
    public const int MaxDescriptionLength = 500;

    public int Id { get; set; }

    /// <summary>Letters, digits and <c>_</c>, not starting with a digit (<see cref="TellTail.Query.ComputedFields.IsValidName"/>).</summary>
    public required string Name { get; set; }

    /// <summary><see cref="Name"/> upper-cased (invariant); unique, so names differ by more than case.</summary>
    public required string NormalizedName { get; set; }

    public ComputedFieldKind Kind { get; set; }

    /// <summary><see cref="ComputedFieldKind.Regex"/>: the text property (TQL) the pattern reads, such as <c>@Message</c>.</summary>
    public string? Source { get; set; }

    /// <summary>
    /// <see cref="ComputedFieldKind.Regex"/>: the pattern; the field is its first capturing group's text (or the whole
    /// match, without one), or null when it doesn't match.
    /// </summary>
    public string? Pattern { get; set; }

    /// <summary><see cref="ComputedFieldKind.Expression"/>: a property, or a number or text expression (TQL).</summary>
    public string? Expression { get; set; }

    public string? Description { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>The field's definition as TQL (see <see cref="TqlParser.ParseComputedField"/>).</summary>
    public string Definition => Kind == ComputedFieldKind.Regex
        ? TellTail.Query.ComputedFields.RegexDefinition(Source ?? "", Pattern ?? "")
        : Expression ?? "";

    /// <summary>The key <see cref="NormalizedName"/> holds for <paramref name="name"/>.</summary>
    public static string Normalize(string name) => name.ToUpperInvariant();
}

/// <summary>How a <see cref="ComputedField"/> is defined.</summary>
public enum ComputedFieldKind
{
    /// <summary>A regular expression's capture from a text property.</summary>
    Regex,

    /// <summary>A TQL expression.</summary>
    Expression,
}
