using System.Globalization;

namespace TellTail.Query;

/// <summary>
/// The stages of a piped query, after its filter: <c>@Level = 'Error' | parse @Message 'took (\d+)ms' as ms
/// | stats avg(to_number(ms)) as avg_ms by @Service | sort avg_ms desc | limit 10</c>. Each stage reads the rows the one
/// before it gives: events (filtered by <c>where</c>, given fields by <c>eval</c>, <c>parse</c> and <c>lookup</c>) up to a
/// <c>stats</c> stage, then the rows it gives, one per group. The query runs as one SQL statement (see
/// <c>SqlTranslator.TranslateAggregate</c>).
/// </summary>
/// <remarks>
/// A field is a <see cref="ComputedProperty"/> with <see cref="ComputedProperty.Local"/> set, standing for its definition
/// (written out where it is used, as a computed field is); after <c>stats</c>, a column is one whose definition is a
/// <see cref="StatsColumn"/>, and fields of the events are gone.
/// </remarks>
/// <param name="Stages">The stages, in order.</param>
/// <param name="Columns">The result's columns, in order.</param>
public sealed record Pipeline(IReadOnlyList<PipeStage> Stages, IReadOnlyList<PipelineColumn> Columns, TextSpan Span) : TqlNode(Span)
{
    /// <summary>The <c>stats</c> stage, if there is one.</summary>
    public StatsStage? Stats => Stages.OfType<StatsStage>().FirstOrDefault();

    /// <summary>The <c>where</c> conditions on events: those before <c>stats</c> (all of them without one).</summary>
    public IEnumerable<Predicate> EventConditions => Stages.TakeWhile(s => s is not StatsStage).OfType<WhereStage>().Select(w => w.Condition);

    /// <summary>The <c>where</c> conditions on the rows <c>stats</c> gives: those after it.</summary>
    public IEnumerable<Predicate> RowConditions => Stages.SkipWhile(s => s is not StatsStage).OfType<WhereStage>().Select(w => w.Condition);

    /// <summary>The <c>lookup</c> stages, in order (each joins its table where it is).</summary>
    public IEnumerable<LookupStage> Lookups => Stages.OfType<LookupStage>();

    /// <summary>The row order: the last <c>sort</c> stage's keys (each a value of the rows it sorts); none without one.</summary>
    public IReadOnlyList<OrderKey> Order => Stages.OfType<SortStage>().LastOrDefault()?.Keys ?? [];

    // Without stages (each was a where a variable set to All left out), the stage that gives the same columns.
    public override string ToString() => Stages.Count == 0 ? "fields @Timestamp, @Level, @Message" : string.Join(" | ", Stages);
}

/// <summary>
/// A result column of a piped query: its name and the value it holds (of the rows the last stage gives); <see cref="Of"/>,
/// for a column of a stats stage's key or aggregate named otherwise, that key's or aggregate's TQL text.
/// </summary>
public sealed record PipelineColumn(string Name, Operand Value, ColumnType Type, ColumnKind Kind, string? Of = null);

/// <summary>A stage of a <see cref="Pipeline"/>. <see cref="object.ToString"/> is the stage as TQL.</summary>
public abstract record PipeStage(TextSpan Span) : TqlNode(Span);

/// <summary><c>where condition</c>: keeps the rows the condition holds for.</summary>
public sealed record WhereStage(Predicate Condition, TextSpan Span) : PipeStage(Span)
{
    public override string ToString() => $"where {Condition}";
}

/// <summary><c>eval name = value, ...</c>: gives each row the fields (a number or text, or a property), in order.</summary>
public sealed record EvalStage(IReadOnlyList<ComputedProperty> Fields, TextSpan Span) : PipeStage(Span)
{
    public override string ToString() => "eval " + string.Join(", ", Fields.Select(f => $"{f} = {f.Value.ToColumnText()}"));
}

/// <summary>
/// <c>parse text 'regex' as name, ...</c>: gives each event a text field per capturing group of the regular expression
/// (one for the whole match when it has none), what <c>extract()</c> takes of it; null when it doesn't match.
/// </summary>
public sealed record ParseStage(Operand Text, StringLiteral Pattern, IReadOnlyList<ComputedProperty> Fields, TextSpan Span) : PipeStage(Span)
{
    public override string ToString() => $"parse {Text.ToColumnText()} {Pattern} as {string.Join(", ", Fields)}";
}

/// <summary>
/// <c>lookup table on column = value [ci]</c>: gives each event the other columns of the lookup table's row whose
/// <paramref name="KeyColumn"/> holds the value's text (exactly, or ignoring case with <see cref="IgnoreCase"/>; the first
/// such row), as text fields named after the columns: null where no row matches, or the cell is empty.
/// </summary>
/// <param name="Value">The text looked up: a value that isn't text is parsed as its <c>to_text</c> (see <see cref="TqlFunction.ToText"/>).</param>
/// <param name="Rows">The table's rows, bound into the query; null where the query was parsed without its tables (checked only).</param>
/// <param name="Join">Which lookup of the query this is, from 0.</param>
public sealed record LookupStage(
    string Table, string KeyColumn, Operand Value, IReadOnlyList<ComputedProperty> Fields, LookupRows? Rows, int Join, TextSpan Span)
    : PipeStage(Span)
{
    /// <summary>
    /// <c>ci</c>: the key and the value compared lower-cased by the store (one code point at a time, as <c>ci_contains</c>
    /// does); of rows whose keys differ only by case, the first in the table's order.
    /// </summary>
    public bool IgnoreCase { get; init; }

    public override string ToString() =>
        $"lookup {TqlNames.Name(Table)} on {TqlNames.Name(KeyColumn)} = {Value.ToColumnText()}{(IgnoreCase ? " ci" : "")}";
}

/// <summary>
/// <c>stats aggregate [as name], ... [by key [as name], ...]</c>: one row per group of events, with a column per key then
/// per aggregate, named by its <c>as</c> name or its text.
/// </summary>
public sealed record StatsStage(
    IReadOnlyList<Aggregate> Aggregates, IReadOnlyList<string?> AggregateNames, IReadOnlyList<GroupKey> Keys, IReadOnlyList<string?> KeyNames,
    TextSpan Span) : PipeStage(Span)
{
    public override string ToString() =>
        "stats " + string.Join(", ", Aggregates.Select((a, i) => Named(a.ToString(), AggregateNames[i])))
        + (Keys.Count == 0 ? "" : " by " + string.Join(", ", Keys.Select((k, i) => Named(k.ToString()!, KeyNames[i]))));

    internal static string Named(string text, string? name) => name is null ? text : $"{text} as {TqlNames.Name(name)}";
}

/// <summary><c>sort value [asc|desc], ...</c>: orders the rows (nulls last either way); a later <c>sort</c> replaces it.</summary>
public sealed record SortStage(IReadOnlyList<OrderKey> Keys, TextSpan Span) : PipeStage(Span)
{
    public override string ToString() => "sort " + string.Join(", ", Keys);
}

/// <summary><c>limit n</c>: the first n rows.</summary>
public sealed record LimitStage(int Count, TextSpan Span) : PipeStage(Span)
{
    public override string ToString() => "limit " + Count.ToString(CultureInfo.InvariantCulture);
}

/// <summary><c>fields value [as name], ...</c>: the result's columns, in order.</summary>
public sealed record FieldsStage(IReadOnlyList<ComputedProperty> Fields, IReadOnlyList<bool> Named, TextSpan Span) : PipeStage(Span)
{
    public override string ToString() => "fields " + string.Join(", ", Fields.Select((f, i) =>
        Named[i] ? $"{f.Value.ToColumnText()} as {f}" : f.Value.ToColumnText()));
}

/// <summary>
/// A column of the rows a piped query's <c>stats</c> stage gives: a group key's (<see cref="Index"/> from 0, in order)
/// or an aggregate's (after the keys). Its value is the column's, of the type the key or aggregate gives.
/// </summary>
public sealed record StatsColumn(int Index, ColumnType Type, string Name, TextSpan Span) : Operand(Span)
{
    /// <summary>
    /// Whether the column is <c>@Level</c> (a key of it, or its <c>first</c> or <c>last</c>): it orders (<c>&gt;=</c>, ...) by
    /// severity, as <c>@Level</c> does.
    /// </summary>
    public bool Level { get; init; }

    /// <summary>
    /// Whether the column may hold a level without being <c>@Level</c> (of an <c>if</c> that can give it): ordering it is
    /// refused, as ordering such an <c>if</c> is before stats.
    /// </summary>
    public bool MayBeLevel { get; init; }

    /// <summary>
    /// The key's or aggregate's TQL text when an <c>as</c> name gives the column another (<c>count(*)</c> for
    /// <c>count(*) as n</c>), so charts still read it as what it is (a count, a time bucket); else null.
    /// </summary>
    public string? Of { get; init; }

    public override string ToString() => Name;
}

/// <summary>A text column of a <c>lookup</c> stage's table (<see cref="Column"/> of the stage's other columns, from 0): the matched row's cell.</summary>
public sealed record LookupColumn(int Join, int Column, string Name, TextSpan Span) : Operand(Span)
{
    public override string ToString() => TqlNames.Name(Name);
}

/// <summary>
/// A lookup table's rows as a query binds them: each the key cell then the other columns' (null when empty), keys
/// unique (the first row of a key; rows with an empty key left out), as JSON arrays of rows in chunks of at most
/// <see cref="QueryLookups.MaxChunkLength"/> characters as sent.
/// </summary>
/// <param name="Length">The characters the chunks take as sent to ClickHouse (<c>ClickHouseDialect.UrlLength</c>).</param>
public sealed record LookupRows(IReadOnlyList<string> Columns, int Count, IReadOnlyList<string> Chunks, long Length);
