using System.Globalization;

namespace TellTail.Query;

/// <summary>
/// The stages of a piped query, after its filter: <c>@Level = 'Error' | parse @Message 'took (\d+)ms' as ms
/// | stats avg(to_number(ms)) as avg_ms by @Service | sort avg_ms desc | limit 10</c>. Each stage reads the rows the one
/// before it gives: events (filtered by <c>where</c>, given fields by <c>eval</c>, <c>parse</c> and <c>lookup</c>) up to a
/// <c>stats</c> stage, then the rows it gives, one per group, up to the next <c>stats</c> (at most
/// <c>TqlParser.MaxStats</c>), which groups those rows in turn. The query runs as one SQL statement (see
/// <c>SqlTranslator.TranslateAggregate</c>).
/// </summary>
/// <remarks>
/// A field is a <see cref="ComputedProperty"/> with <see cref="ComputedProperty.Local"/> set, standing for its definition
/// (written out where it is used, as a computed field is); after <c>stats</c>, a column is one whose definition is a
/// <see cref="StatsColumn"/>, and fields of the events (or of the rows before it) are gone. Each <c>stats</c> starts a part
/// (<see cref="Parts"/>): its rows, which the stages up to the next <c>stats</c> filter, sort and limit; the last part's
/// are the result's.
/// </remarks>
/// <param name="Stages">The stages, in order.</param>
/// <param name="Columns">The result's columns, in order.</param>
public sealed record Pipeline(IReadOnlyList<PipeStage> Stages, IReadOnlyList<PipelineColumn> Columns, TextSpan Span) : TqlNode(Span)
{
    /// <summary>The first <c>stats</c> stage (the one that groups the events), if there is one.</summary>
    public StatsStage? Stats => Stages.OfType<StatsStage>().FirstOrDefault();

    /// <summary>The <c>stats</c> stages, in order: each after the first groups the rows of the part before it.</summary>
    public IReadOnlyList<StatsStage> StatsStages => [.. Stages.OfType<StatsStage>()];

    /// <summary>
    /// The parts of the query, one per <c>stats</c> stage: it and the stages after it, up to the next <c>stats</c>; none
    /// without one.
    /// </summary>
    public IReadOnlyList<PipelinePart> Parts
    {
        get
        {
            var parts = new List<PipelinePart>();
            List<PipeStage>? stages = null;
            foreach (var stage in Stages)
            {
                if (stage is StatsStage stats)
                {
                    stages = [];
                    parts.Add(new PipelinePart(stats, stages));
                }
                else
                {
                    stages?.Add(stage);
                }
            }

            return parts;
        }
    }

    /// <summary>The <c>where</c> conditions on events: those before <c>stats</c> (all of them without one).</summary>
    public IEnumerable<Predicate> EventConditions => Stages.TakeWhile(s => s is not StatsStage).OfType<WhereStage>().Select(w => w.Condition);

    /// <summary>The <c>where</c> conditions on the rows the last <c>stats</c> gives: those after it.</summary>
    public IEnumerable<Predicate> RowConditions => Parts.LastOrDefault()?.RowConditions ?? [];

    /// <summary>The <c>lookup</c> stages, in order (each joins its table where it is).</summary>
    public IEnumerable<LookupStage> Lookups => Stages.OfType<LookupStage>();

    /// <summary>The <c>join</c> stages, in order (each joins its query's rows where it is).</summary>
    public IEnumerable<JoinStage> Joins => Stages.OfType<JoinStage>();

    /// <summary>
    /// The result's row order: the last <c>sort</c> stage's keys (each a value of the rows it sorts), of those after the
    /// last <c>stats</c> when there is one; none without one.
    /// </summary>
    public IReadOnlyList<OrderKey> Order => Parts.Count > 0 ? Parts[^1].Order : Stages.OfType<SortStage>().LastOrDefault()?.Keys ?? [];

    /// <summary>
    /// The sort keys the query runs: those of <see cref="Order"/>, and of each earlier part with a <c>limit</c> (whose rows
    /// are its first ones before the next <c>stats</c>; a sort without one changes nothing there, so isn't run).
    /// </summary>
    public IEnumerable<OrderKey> SortsRun
    {
        get
        {
            var parts = Parts;
            return parts.Count == 0 ? Order : [.. parts.SkipLast(1).Where(p => p.Limit is not null).SelectMany(p => p.Order), .. parts[^1].Order];
        }
    }

    // Without stages (each was a where a variable set to All left out), the stage that gives the same columns. Printed to
    // parse again, with the as names its renamed columns take (see QueryText.Aliases).
    public override string ToString()
    {
        if (Stages.Count == 0)
        {
            return "fields @Timestamp, @Level, @Message";
        }

        if (!QueryText.Active || QueryText.Aliases is not null)
        {
            return string.Join(" | ", Stages);
        }

        QueryText.Aliases = PipelineAliases.Of(this);
        try
        {
            return string.Join(" | ", Stages);
        }
        finally
        {
            QueryText.Aliases = null;
        }
    }
}

/// <summary>
/// A part of a <see cref="Pipeline"/>: a <c>stats</c> stage and the stages after it, up to the next <c>stats</c> (or the
/// end), which read its rows.
/// </summary>
public sealed record PipelinePart(StatsStage Stats, IReadOnlyList<PipeStage> Stages)
{
    /// <summary>The <c>where</c> conditions on the part's rows, in order.</summary>
    public IEnumerable<Predicate> RowConditions => Stages.OfType<WhereStage>().Select(w => w.Condition);

    /// <summary>The part's row order: its last <c>sort</c> stage's keys; none without one.</summary>
    public IReadOnlyList<OrderKey> Order => Stages.OfType<SortStage>().LastOrDefault()?.Keys ?? [];

    /// <summary>The fewest rows a <c>limit</c> stage of the part keeps; null without one.</summary>
    public int? Limit => Stages.OfType<LimitStage>().Select(l => (int?)l.Count).Min();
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
    public override string ToString() => $"where {QueryText.Filter(Condition)}";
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
/// <c>join [left|inner] (query) [on column [= value], ...]</c>: gives each row the other columns of the row of a piped
/// query over the same events (<see cref="Query"/>: its own filter and stages, ending in the rows of a <c>stats</c>) whose
/// keys match the row's values, as fields named after the columns (<see cref="Fields"/>): null where no row matches (a
/// left join, the default), or the row left out (<see cref="Inner"/>). <see cref="Keys"/> name every key of the query's
/// last <c>stats</c> once, so at most one of its rows matches a row; without keys, its one row joins every row.
/// </summary>
/// <param name="Query">
/// The joined query, in a scope of its own: it reads the events of the time range, signals, filters and access policies
/// of the query it is in (see <see cref="AggregateQuery.WithEventFilter"/>).
/// </param>
/// <param name="Values">The values of the query's columns the fields hold, in the order of <see cref="Fields"/> (its rows' terms).</param>
/// <param name="Join">Which join of the query this is, from 0.</param>
public sealed record JoinStage(
    bool Inner, AggregateQuery Query, IReadOnlyList<JoinKey> Keys, IReadOnlyList<ComputedProperty> Fields, IReadOnlyList<Operand> Values, int Join,
    TextSpan Span) : PipeStage(Span)
{
    // The joined query in a scope of its own: printed to parse again, with the as names of its own renamed columns, which
    // its keys are named by in on too (QueryText.Join).
    public override string ToString() => QueryText.Active
        ? QueryText.Join(this)
        : $"join {(Inner ? "inner " : "")}({Query})" + (Keys.Count == 0 ? "" : " on " + string.Join(", ", Keys));
}

/// <summary>
/// A key a <c>join</c> stage matches on: a column of the joined query's rows (<see cref="Name"/>, a key of its last
/// <c>stats</c>; <see cref="Inner"/>, its value there) and a value of the rows it joins (<see cref="Value"/>). Both are
/// text (their <c>to_text</c>), matching when the texts are equal (null never matches), or both times, matching when
/// the instants are.
/// </summary>
/// <param name="Short">Written <c>on name</c>: the value is the rows' own of that name.</param>
public sealed record JoinKey(string Name, Operand Inner, Operand Value, bool Short, TextSpan Span) : TqlNode(Span)
{
    /// <summary>
    /// The key's column as <c>on</c> names it, read in the joined query's scope: printed to parse again, it names the column
    /// as the joined query prints it (its as name, or its text as that prints).
    /// </summary>
    public ComputedProperty? Reference { get; init; }

    /// <summary>The value of the rows as written, before it is read as text (<see cref="Value"/>): printed to parse again.</summary>
    public Operand? Written { get; init; }

    public override string ToString() => Short ? Name : $"{Name} = {Value.ToColumnText()}";
}

/// <summary>
/// <c>stats aggregate [as name], ... [by key [as name], ...]</c>: one row per group of events (or, after another
/// <c>stats</c>, of its rows), with a column per key then per aggregate, named by its <c>as</c> name or its text.
/// </summary>
public sealed record StatsStage(
    IReadOnlyList<Aggregate> Aggregates, IReadOnlyList<string?> AggregateNames, IReadOnlyList<GroupKey> Keys, IReadOnlyList<string?> KeyNames,
    TextSpan Span) : PipeStage(Span)
{
    /// <summary>
    /// The <see cref="StatsColumn.Index"/> of its first column (its keys', then its aggregates', in order): 0 for the first
    /// <c>stats</c>, after the columns of those before it for a later one.
    /// </summary>
    public int Index { get; init; }

    // A column named by its text prints so it parses back to the same tree, and so the same name (see QueryText.Exactly), as
    // its names do; or, printed to parse again as another name, with an as name (QueryText.Aliases).
    public override string ToString() =>
        "stats " + string.Join(", ", Aggregates.Select((a, i) => Named(QueryText.Exactly(a), AggregateNames[i] ?? Alias(Index + Keys.Count + i))))
        + (Keys.Count == 0 ? "" : " by " + string.Join(", ", Keys.Select((k, i) => Named(KeyText(k), KeyNames[i] ?? Alias(Index + i)))));

    private static string? Alias(int column) => QueryText.Aliases?.Columns.GetValueOrDefault(column);

    // A key of the time column before keeps its parentheses: by time(1h) buckets that column again.
    private static string KeyText(GroupKey key)
    {
        var text = QueryText.Exactly(key);
        return key is PropertyGroup && text.StartsWith("time(", StringComparison.Ordinal) ? $"({text})" : text;
    }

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
    // A column named by its text prints so it parses back to the same tree, and so the same name (see QueryText.Exactly);
    // or, printed to parse again as another name, with an as name (QueryText.Aliases).
    public override string ToString() => "fields " + string.Join(", ", Fields.Select((f, i) =>
        Named[i] ? $"{Text(f.Value)} as {f}"
        : QueryText.Aliases?.Fields.GetValueOrDefault(f) is { } alias ? $"{Text(f.Value)} as {TqlNames.Name(alias)}"
        : Text(f.Value)));

    private static string Text(Operand value) => QueryText.Active ? QueryText.Exactly(value) : value.ToColumnText();
}

/// <summary>
/// A column of the rows a piped query's <c>stats</c> stage gives: a group key's (in order, from the stage's
/// <see cref="StatsStage.Index"/>) or an aggregate's (after the keys), <see cref="Index"/> unique in the query. Its value
/// is the column's, of the type the key or aggregate gives.
/// </summary>
public sealed record StatsColumn(int Index, ColumnType Type, string Name, TextSpan Span) : TableColumn(Type, Name, Span);

/// <summary>
/// A column a <c>join</c> stage gives each row (<see cref="Column"/> of the stage's <see cref="JoinStage.Fields"/>, from
/// 0): the matched row's value of a column of the joined query, of its type; null where no row matches.
/// </summary>
public sealed record JoinColumn(int Join, int Column, ColumnType Type, string Name, TextSpan Span) : TableColumn(Type, Name, Span)
{
    /// <summary>Of a time column: the width of the joined query's buckets it holds (a key of a later stats keeps it).</summary>
    public TimeSpan? Width { get; init; }
}

/// <summary>
/// A column of rows a piped query reads by name: a <c>stats</c> stage's (<see cref="StatsColumn"/>) or a joined query's
/// (<see cref="JoinColumn"/>), its value of <see cref="Type"/>.
/// </summary>
public abstract record TableColumn(ColumnType Type, string Name, TextSpan Span) : Operand(Span)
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
