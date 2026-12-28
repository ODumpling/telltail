using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;

namespace TellTail.Query;

/// <summary>
/// Parses TQL filters into a typed <see cref="Predicate"/> tree (Pratt parser). Precedence, loosest first:
/// <c>or</c>, <c>and</c>, prefix <c>not</c>, comparisons (<c>= != &lt;&gt; &lt; &lt;= &gt; &gt;= like ci_contains
/// matches in</c> and <c>not in</c>, not chainable), <c>+ -</c>, <c>* / %</c>, prefix <c>-</c>. Values are properties,
/// literals, arithmetic and <c>if condition then a else b</c> (whose branches extend over arithmetic, not comparisons).
/// Strings are single- or double-quoted. A string standing alone as a condition is a
/// message search (<c>@Message ci_contains</c>); <c>has(property)</c> tests that a property is present and not null.
/// <see cref="ParseAggregate"/> parses <c>select aggregate, ... [where filter] [group by key, ...] [having condition]
/// [order by key [asc|desc], ...] [limit n]</c>. <c>$name</c> is a computed field (see <see cref="ComputedFields"/>), where
/// the caller passes the fields a query can use.
/// </summary>
public static partial class TqlParser
{
    public const int MaxLength = 4096;

    /// <summary>
    /// Deepest nesting of parentheses, <c>not</c>, <c>if</c> and prefix <c>-</c> accepted; also the deepest arithmetic and
    /// <c>if</c> may nest inside each other (<c>a + b + c</c> is two levels): stores only take expressions so deep.
    /// </summary>
    public const int MaxDepth = 64;

    /// <summary>Most aggregates in one <c>select</c>.</summary>
    public const int MaxAggregates = 16;

    /// <summary>Most values in one <c>in [...]</c> list.</summary>
    public const int MaxListLength = 256;

    /// <summary>Most <c>group by</c> keys.</summary>
    public const int MaxGroupKeys = 8;

    /// <summary>Most <c>order by</c> keys.</summary>
    public const int MaxOrderKeys = 8;

    /// <summary>Largest <c>limit</c>.</summary>
    public const int MaxLimit = 10_000;

    /// <summary>The most <c>[?]</c> and <c>[*]</c> one property path can have (each nests its condition in another loop over elements).</summary>
    public const int MaxElementSteps = 4;

    /// <summary>Narrowest and widest <c>time(...)</c> bucket.</summary>
    public static readonly TimeSpan MinBucket = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaxBucket = TimeSpan.FromDays(366);

    /// <summary>
    /// Parses a filter: a condition on events, or on spans when <paramref name="target"/> is
    /// <see cref="TqlTarget.Spans"/> (span built-ins; a string on its own then searches <c>@Name</c>).
    /// </summary>
    /// <param name="computed">
    /// The computed fields the filter can name (<c>$name</c>); null where none can be used (a <c>$name</c> is then an
    /// error). Spans have none.
    /// </param>
    /// <exception cref="TqlException">The query is invalid; the exception says what and where.</exception>
    public static Predicate Parse(string text, TqlTarget target = TqlTarget.Events, ComputedFields? computed = null) =>
        new Parser(CheckLength(text), target, computed).ParseFilter();

    /// <summary>
    /// Parses an aggregate query: <c>select ... [where ...] [group by ...] [having ...] [order by ...] [limit n]</c>, or a
    /// piped query (<c>[filter] | stage | ...</c>, see <see cref="Pipeline"/> and <see cref="IsPipeline"/>).
    /// </summary>
    /// <param name="computed">The computed fields the query can name (<c>$name</c>); null where none can be used.</param>
    /// <param name="variables">
    /// The dashboard variables the query can name (<c>{{name}}</c>), bound to their values here; null where none can be
    /// used (a <c>{{name}}</c> is then an error).
    /// </param>
    /// <param name="lookups">
    /// The lookup tables a piped query's <c>lookup</c> stages can name, with their rows; null to check the query without
    /// them (each <c>lookup</c> stage then adds no fields, and the query can't run), or
    /// <see cref="QueryLookups.ForChecking"/> to check it with their columns.
    /// </param>
    /// <exception cref="TqlException">The query is invalid; the exception says what and where.</exception>
    public static AggregateQuery ParseAggregate(
        string text, ComputedFields? computed = null, QueryVariables? variables = null, QueryLookups? lookups = null)
    {
        CheckLength(text);
        var piped = IsPipeline(text);
        Parser? last = null;
        try
        {
            return Folding(
                fold => last = new Parser(text, TqlTarget.Events, computed, variables: variables, fold: fold, lookups: lookups),
                parser => piped ? parser.ParsePipeline() : parser.ParseSelect());
        }
        catch (TqlException error) when (last is { KeptBuiltIns: true })
        {
            // A field of a built-in kept past a lookup of a table not known yet, which may give it a column of its name
            // (text): checked again with it forgotten too, so the query passes if it would either way the table turns out.
            try
            {
                return Folding(
                    fold => new Parser(text, TqlTarget.Events, computed, variables: variables, fold: fold, lookups: lookups, forgetsBuiltIns: true),
                    parser => parser.ParsePipeline());
            }
            catch (TqlException)
            {
                ExceptionDispatchInfo.Throw(error);
                throw;
            }
        }
    }

    /// <summary>
    /// Parses a metric query: <c>metric function(name[, percentile]) [where ...] [group by ...]</c>, its <c>where</c> a
    /// filter on <see cref="TqlTarget.Metrics"/> (no computed fields).
    /// </summary>
    /// <param name="variables">The dashboard variables the query can name (<c>{{name}}</c>); null where none can be used.</param>
    /// <exception cref="TqlException">The query is invalid; the exception says what and where.</exception>
    public static MetricQuery ParseMetric(string text, QueryVariables? variables = null)
    {
        CheckLength(text);
        return Folding(fold => new Parser(text, TqlTarget.Metrics, null, variables: variables, fold: fold), parser => parser.ParseMetric());
    }

    // Parses with each if whose condition is only comparisons on a variable set to All folded into its then value, where
    // TQL reads that value the same (if @Service = {{v}} then Elapsed else 0 as Elapsed + 0), so the query prints back
    // as TQL. When anything was folded, the query must also parse unfolded (each such if kept, its condition always
    // true), as it would with a value: else that is the error. Where folding left what TQL doesn't take on its own
    // (sum(if @Service = {{v}} then 1 else 0) as sum(1)), the unfolded query is the one run (it prints with the variable,
    // so it isn't offered to open elsewhere).
    private static T Folding<T>(Func<bool, Parser> parser, Func<Parser, T> parse)
    {
        var folding = parser(true);
        T result;
        try
        {
            result = parse(folding);
        }
        catch (TqlException) when (folding.Folded)
        {
            return parse(parser(false));
        }

        if (folding.Folded)
        {
            _ = parse(parser(false));
        }

        return result;
    }

    /// <summary>The operators of an ad-hoc filter (<see cref="ParseFilterCondition"/>), as TQL writes them.</summary>
    public static readonly IReadOnlyList<string> FilterOperators = ["=", "!=", "<", "<=", ">", ">=", "like", "ci_contains", "matches", "search"];

    /// <summary>
    /// A dashboard's ad-hoc filter as a condition: <paramref name="property"/> (one property, as TQL writes it:
    /// <c>@Service</c>, <c>Http.Route</c>, <c>`http.method`</c>, <c>$route</c>), one of <see cref="FilterOperators"/>, and a
    /// value bound as a dashboard variable's single value is (<see cref="QueryVariables"/>: a value that reads as a number
    /// also compares as one where the property can hold a number). The value is never parsed as TQL.
    /// </summary>
    /// <exception cref="TqlException">The property or operator is invalid, or the value doesn't suit the property.</exception>
    public static Predicate ParseFilterCondition(
        string property, string op, string value, TqlTarget target = TqlTarget.Events, ComputedFields? computed = null)
    {
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(op);
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > QueryVariables.MaxValueLength || value.Contains('\0'))
        {
            throw new TqlException($"Use a value of at most {QueryVariables.MaxValueLength} characters, with no NUL character.", default);
        }

        return new Parser(CheckLength(property, 1000, "Property"), target, computed).ParseFilterCondition(op, value);
    }

    /// <summary>
    /// The variables <paramref name="text"/> names (<c>{{name}}</c>, the name as written), in order, without parsing it:
    /// all of them for a query that parses, those before the first unreadable token for one that doesn't.
    /// </summary>
    public static IReadOnlyList<string> VariableReferences(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var names = new List<string>();
        var lexer = new TqlLexer(text);
        try
        {
            for (var token = lexer.Next(); token.Kind != TokenKind.End; token = lexer.Next())
            {
                if (token.Kind == TokenKind.Variable)
                {
                    names.Add(token.Text);
                }
            }
        }
        catch (TqlException)
        {
        }

        return names;
    }

    /// <summary>
    /// Whether the text is a metric query rather than a filter or a <c>select</c>: it starts with <c>metric</c>, a name and
    /// <c>(</c> (so <c>metric = 1</c> is still a filter on an attribute called metric), the name not
    /// <c>like</c>/<c>ci_contains</c>/<c>matches</c>/<c>search</c>/<c>in</c> (so <c>metric like ('x')</c> is one too).
    /// </summary>
    public static bool IsMetric(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        try
        {
            var lexer = new TqlLexer(text);
            return IsWord(lexer.Next(), "metric") && lexer.Next() is { Kind: TokenKind.Identifier } function && !IsOperatorWord(function)
                && lexer.Next().Kind == TokenKind.LeftParen;
        }
        catch (TqlException)
        {
            return false;
        }
    }

    /// <summary>
    /// Parses a computed field's definition: a property (<c>Http.Request.Path</c>, <c>@Resource.host.name</c>), or a
    /// number or text expression of an event's properties (<c>Bytes / 1024</c>, <c>extract(@Message, 'user=(\w+)')</c>,
    /// <c>if StatusCode >= 500 then 'error' else 'ok'</c>), at most <see cref="ComputedFields.MaxDefinitionLength"/>
    /// characters. Not a condition, a value written in it, a boolean, <c>@Timestamp</c>, <c>@Id</c>, an array element
    /// (<c>[?]</c>, <c>[*]</c>), an aggregate or another computed field.
    /// </summary>
    /// <exception cref="TqlException">The definition is invalid; the exception says what and where.</exception>
    public static Operand ParseComputedField(string text) =>
        new Parser(CheckLength(text, ComputedFields.MaxDefinitionLength, "Definition"), TqlTarget.Events, null, definition: true).ParseDefinition();

    /// <summary>
    /// The computed fields <paramref name="text"/> names (<c>$name</c>, as written), in order, without parsing it: all of
    /// them for a query that parses, those before the first unreadable token for one that doesn't.
    /// </summary>
    public static IReadOnlyList<string> ComputedFieldReferences(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var names = new List<string>();
        var lexer = new TqlLexer(text);
        try
        {
            for (var token = lexer.Next(); token.Kind != TokenKind.End; token = lexer.Next())
            {
                if (token.Kind == TokenKind.Computed)
                {
                    names.Add(token.Text);
                }
            }
        }
        catch (TqlException)
        {
        }

        return names;
    }

    /// <summary>
    /// Whether the text is an aggregate query rather than a filter: a piped query (<see cref="IsPipeline"/>), or one
    /// that starts with <c>select</c> followed by a name other than <c>like</c>/<c>ci_contains</c>/<c>matches</c>/<c>search</c>/<c>in</c>
    /// (so <c>select = 1</c> is still a filter on an attribute called select). Either parses with <see cref="ParseAggregate"/>.
    /// </summary>
    public static bool IsAggregate(string text) => IsSelectQuery(text) || IsPipeline(text);

    /// <summary>
    /// Whether the text is a piped query (<c>[filter] | stage | ...</c>): it has a <c>|</c> outside strings and quoted
    /// names (a quote that isn't closed runs to the end, as the lexer reads it), whatever else it has, so a query with a
    /// character the lexer can't read is a pipeline whose error says where that is.
    /// </summary>
    public static bool IsPipeline(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return BarAt(text) >= 0;
    }

    // Where the first | outside strings and quoted names is; -1 for none.
    private static int BarAt(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '|')
            {
                return i;
            }

            if (c is '\'' or '"' or '`')
            {
                // To the closing quote: a doubled one is inside.
                i++;
                while (i < text.Length && !(text[i] == c && (i + 1 == text.Length || text[i + 1] != c)))
                {
                    i += text[i] == c ? 2 : 1;
                }
            }
        }

        return -1;
    }

    private static TqlException DoubleBar(TextSpan span) => new("|| isn't an operator: join conditions with or. A single | starts a stage of a piped query.", span);

    /// <summary>
    /// The lookup tables <paramref name="text"/>'s <c>lookup</c> stages name, in order, without parsing it (those before
    /// the first unreadable token for a query that doesn't parse; none for one longer than <see cref="MaxLength"/>, which
    /// parsing refuses before it reads a table).
    /// </summary>
    public static IReadOnlyList<string> LookupReferences(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxLength)
        {
            return [];
        }

        var names = new List<string>();
        var lexer = new TqlLexer(text);
        try
        {
            Token beforePrevious = default, previous = default;
            for (var token = lexer.Next(); token.Kind != TokenKind.End; token = lexer.Next())
            {
                if (beforePrevious.Kind == TokenKind.Pipe && IsWord(previous, "lookup") && previous.Text[0] != '`' && TableName(token) is { } name)
                {
                    names.Add(name);
                }

                (beforePrevious, previous) = (previous, token);
            }
        }
        catch (TqlException)
        {
        }

        return names;
    }

    // A lookup table's name as a lookup stage writes it: a name (quoted or not) or a string.
    private static string? TableName(Token token) => token switch
    {
        { Kind: TokenKind.String, Text.Length: > 0 } => token.Text,
        { Kind: TokenKind.Identifier, Elements: null, Path: [var name] } => name,
        _ => null,
    };

    // select followed by a name (not an operator): see IsAggregate.
    private static bool IsSelectQuery(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        try
        {
            var lexer = new TqlLexer(text);
            // select like 'x' / select ci_contains 'x' / select matches 'x' / select search 'x' / select in [...] are filters on an attribute called select.
            return IsSelect(lexer.Next()) && lexer.Next() is { Kind: TokenKind.Identifier or TokenKind.BuiltIn } next && !IsOperatorWord(next);
        }
        catch (TqlException)
        {
            return false;
        }
    }

    private static bool IsSelect(Token token) => IsWord(token, "select");

    // Operators written as words: a name before one is a property in a filter, not the start of a query.
    private static bool IsOperatorWord(Token token) =>
        IsWord(token, "like") || IsWord(token, "ci_contains") || IsWord(token, "matches") || IsWord(token, "search") || IsWord(token, "in");

    private static bool IsWord(Token token, string word) =>
        token.Kind == TokenKind.Identifier && token.Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    private static string CheckLength(string text, int max = MaxLength, string what = "Query")
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Length > max
            ? throw new TqlException($"{what} is too long (over {max} characters).", new TextSpan(max, text.Length - max))
            : text;
    }

    [GeneratedRegex(@"^\s*\d{4}-\d{2}-\d{2}")]
    private static partial Regex IsoDate();

    // A time's fraction digits past the seven (100 ns) a DateTimeOffset holds, however its fields are written (one-digit
    // hours too): a date is written with dashes, so a run of digits after a point or comma is the fraction.
    [GeneratedRegex(@"[.,]\d{7}(\d+)")]
    private static partial Regex PastTicks();

    // The text (a node as printed) with each variable it names as {{}}: read by the lexer, so {{name}} in quoted text
    // (a string, a quoted name) stays as written.
    private static string WithoutVariableNames(string text)
    {
        var unnamed = new System.Text.StringBuilder(text.Length);
        var lexer = new TqlLexer(text);
        var copied = 0;
        try
        {
            for (var token = lexer.Next(); token.Kind != TokenKind.End; token = lexer.Next())
            {
                if (token.Kind == TokenKind.Variable)
                {
                    unnamed.Append(text, copied, token.Span.Start - copied).Append("{{}}");
                    copied = token.Span.End;
                }
            }
        }
        catch (TqlException)
        {
            // Not readable (a printed node always is): compared as written.
            return text;
        }

        return unnamed.Append(text, copied, text.Length - copied).ToString();
    }

    // computed: the fields $name can name (null: none can be used here); definition: parsing a computed field's own
    // definition, which can't name one; variables: the dashboard variables {{name}} can name (null: none can be used here).
    // fold: an if whose condition is left out (on a variable set to All) becomes its then value where it can (else it
    // stays, its condition always true); see Folding.
    private sealed partial class Parser(
        string text, TqlTarget target, ComputedFields? computed, bool definition = false, QueryVariables? variables = null, bool fold = true,
        QueryLookups? lookups = null, bool forgetsBuiltIns = false)
    {
        /// <summary>
        /// Whether a lookup of a table not known kept a field of a built-in (see ParseLookupStage): the query is then
        /// checked again with <c>forgetsBuiltIns</c>, which forgets those too.
        /// </summary>
        public bool KeptBuiltIns { get; private set; }

        // Comparisons on a variable set to All are AllVariableConditions (Leave), with the comparison as it is with a value
        // (Shape): the and and or that hold one are built without it, an if whose condition is one is its then value
        // (Unconditional), and a where or having that is nothing else has none (Kept).

        /// <summary>Whether an if was folded into its then value (see Folding).</summary>
        public bool Folded { get; private set; }

        // What variables have added to the query: values (literals) and characters (QueryVariables.MaxBoundValues and
        // MaxBoundLength). Not while probing (Shape): a probe value adds nothing to the query.
        private int _boundValues;
        private int _boundLength;
        private int _probing;

        // While an order by key is parsed: the shapes of the comparisons left out of it, checked (as of aggregates) only
        // when it isn't a group key (which a property may be part of).
        private List<Predicate>? _orderShapes;

        // While an if's condition is parsed (nested ifs count each): an and or or with a comparison left out is an
        // AllVariablePart.
        private int _condition;

        private const int OrPrecedence = 1;
        private const int AndPrecedence = 2;
        private const int NotPrecedence = 3;
        private const int ComparisonPrecedence = 4;
        private const int AdditivePrecedence = 5;
        private const int MultiplicativePrecedence = 6;
        private const int PrefixPrecedence = 7;

        private readonly TqlLexer _lexer = new(text);
        private Token _current;
        private Token _previous;
        private int _depth;

        // In having and order by (the clause): aggregate calls are values (AggregateValue).
        private string? _clause;

        // While an order by key is parsed: the group keys' text, for errors about a property that's (in) one.
        private IReadOnlyList<string> _groupKeys = [];

        // The length of the definitions the computed field references so far add (see ComputedFields.MaxExpansion).
        private int _expansion;

        public Operand ParseDefinition()
        {
            Advance();
            if (_current.Kind == TokenKind.End)
            {
                throw new TqlException("Enter a definition, such as extract(@Message, 'user=(\\w+)') or Bytes / 1024.", _current.Span);
            }

            var node = ParseExpression(0);
            if (_current.Kind != TokenKind.End)
            {
                throw _current.Kind == TokenKind.RightParen ? new TqlException("Unmatched ')'.", _current.Span) : Unexpected("Expected the end of the definition.");
            }

            if (node is not Operand operand)
            {
                throw new TqlException("A computed field holds a value, not a condition; to give one value or another, use if ... then ... else ...", node.Span);
            }

            if (operand is Literal and not (NowLiteral or DurationLiteral))
            {
                throw new TqlException("A computed field is computed from each event; use a property or an expression of one.", operand.Span);
            }

            RequireValueOperand(operand);
            RequireNoElement(operand);
            return operand switch
            {
                Property => operand,
                _ when operand.Types() is ValueTypes.Number or ValueTypes.String => operand,
                _ when operand.Types() == ValueTypes.Any => throw UnknownType(operand),
                _ => throw new TqlException($"A computed field holds a number or text; this is {Describe(operand.Types())}.", operand.Span),
            };
        }

        // $name: the field it names.
        private ComputedProperty Computed(Token token)
        {
            if (definition)
            {
                throw new TqlException("A computed field can't use another one; write out what it computes instead.", token.Span);
            }

            if (target != TqlTarget.Events)
            {
                throw new TqlException($"Computed fields are computed from events; {(target == TqlTarget.Spans ? "span filters" : "metric queries")} can't use them.", token.Span);
            }

            if (computed is null)
            {
                throw new TqlException($"Computed fields such as ${token.Text} can't be used here; use the property or expression itself.", token.Span);
            }

            var (name, text, value) = computed.Resolve(token.Text, token.Span);
            _expansion += text.Length;
            if (_expansion > ComputedFields.MaxExpansion)
            {
                throw new TqlException(
                    $"Too many computed field references: their definitions add up to over {ComputedFields.MaxExpansion} characters. Use fewer, or shorter definitions.",
                    token.Span);
            }

            return new ComputedProperty(name, value, token.Span);
        }

        public Predicate ParseFilter()
        {
            Advance();
            if (_current.Kind == TokenKind.End)
            {
                throw new TqlException(
                    target == TqlTarget.Spans ? "Enter a condition, such as @Status = 'Error'." : target == TqlTarget.Metrics ? "Enter a condition, such as http.route = '/api'." : "Enter a condition, such as @Level = 'Error'.",
                    _current.Span);
            }

            var rows = target == TqlTarget.Spans ? "spans" : target == TqlTarget.Metrics ? "data points" : "events";
            if (BarAt(text) is var bar and >= 0)
            {
                throw bar + 1 < text.Length && text[bar + 1] == '|'
                    ? DoubleBar(new TextSpan(bar, 2))
                    : new TqlException($"Piped queries return a table, not {rows}; run them as a query, not a filter.", _current.Span);
            }

            if (IsSelectQuery(text))
            {
                throw new TqlException($"select queries return aggregates, not {rows}; run them as a query, not a filter.", _current.Span);
            }

            var filter = RequirePredicate(ParseExpression(0));
            if (_current.Kind != TokenKind.End)
            {
                throw _current.Kind == TokenKind.RightParen
                    ? new TqlException("Unmatched ')'.", _current.Span)
                    : Unexpected("Join conditions with and/or.");
            }

            return filter;
        }

        public AggregateQuery ParseSelect()
        {
            Advance();
            var select = Advance();
            if (!IsSelect(select))
            {
                throw select.Kind == TokenKind.End
                    ? new TqlException("Enter a query, such as select count(*) group by time(5m).", select.Span)
                    : Unexpected("Aggregate queries start with select, such as select count(*) group by time(5m), or pipe a filter into stages, such as @Level = 'Error' | stats count(*).", select);
            }

            var aggregates = new List<Aggregate>();
            do
            {
                if (aggregates.Count == MaxAggregates)
                {
                    throw new TqlException($"Too many aggregates (over {MaxAggregates}).", _current.Span);
                }

                aggregates.Add(ParseAggregateCall());
            }
            while (TrySkip(TokenKind.Comma));

            Predicate? where = null;
            if (IsWord(_current, "where"))
            {
                Advance();
                if (_current.Kind == TokenKind.End)
                {
                    throw new TqlException("Query ends too early; expected a condition after where.", _current.Span);
                }

                where = Kept(RequirePredicate(ParseExpression(0)));
            }

            var groupBy = new List<GroupKey>();
            if (IsWord(_current, "group"))
            {
                Advance();
                if (!IsWord(_current, "by"))
                {
                    throw Unexpected("Expected by after group.");
                }

                Advance();
                do
                {
                    if (groupBy.Count == MaxGroupKeys)
                    {
                        throw new TqlException($"Too many group by keys (over {MaxGroupKeys}).", _current.Span);
                    }

                    var key = ParseGroupKey();
                    if (key is TimeBucket && groupBy.OfType<TimeBucket>().Any())
                    {
                        throw new TqlException("Group by one time(...) only.", key.Span);
                    }

                    groupBy.Add(key);
                }
                while (TrySkip(TokenKind.Comma));
            }

            // What may come next, for the error when something else does: the clause just read, then the clauses after it.
            string[] next = groupBy.Count > 0 ? ["a comma"] : where is not null ? ["and/or", "group by"] : ["a comma", "where", "group by"];

            // Column names must be unique: dashboards and alerts address result columns by name (and order by names them).
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var column in groupBy.Cast<TqlNode>().Concat(aggregates))
            {
                if (!names.Add(column.ToString()!))
                {
                    throw new TqlException($"{column} is listed twice.", column.Span);
                }
            }

            Predicate? having = null;
            if (IsWord(_current, "having"))
            {
                Advance();
                if (_current.Kind == TokenKind.End)
                {
                    throw new TqlException("Query ends too early; expected a condition on aggregates after having, such as having count(*) > 10.", _current.Span);
                }

                var condition = WithAggregates("having", () => ParseExpression(0));
                if (condition is Property)
                {
                    // A property on its own is one of events (this throws).
                    RequireAggregates(condition, "having");
                }

                having = condition is Predicate or StringLiteral ? RequirePredicate(condition) : throw new TqlException(HavingHint, condition.Span);
                RequireAggregates(having, "having");
                having = Kept(having);
                next = ["and/or"];
            }

            var orderBy = new List<OrderKey>();
            if (IsWord(_current, "order") && IsWord(_lexer.Peek(), "by"))
            {
                Advance();
                Advance();
                do
                {
                    if (orderBy.Count == MaxOrderKeys)
                    {
                        throw new TqlException($"Too many order by keys (over {MaxOrderKeys}).", _current.Span);
                    }

                    orderBy.Add(ParseOrderKey(groupBy, aggregates));
                }
                while (TrySkip(TokenKind.Comma));
                next = IsWord(_previous, "asc") || IsWord(_previous, "desc") ? ["a comma"] : ["asc", "desc", "a comma"];
            }

            int? limit = null;
            TextSpan? limitSpan = null;
            if (IsWord(_current, "limit"))
            {
                var keyword = Advance();
                var count = Advance();
                if (count.Kind != TokenKind.Number || count.Number is < 1 or > MaxLimit || count.Number != Math.Floor(count.Number))
                {
                    throw count.Kind == TokenKind.End
                        ? new TqlException($"Query ends too early; expected a number of rows after limit, such as limit 10.", count.Span)
                        : new TqlException($"limit takes a whole number of rows from 1 to {MaxLimit}, such as limit 10.", count.Span);
                }

                limit = (int)count.Number;
                limitSpan = TextSpan.Between(keyword.Span, count.Span);
                next = [];
            }

            if (_current.Kind != TokenKind.End)
            {
                string[] clauses = [.. next, .. Later(having is not null, orderBy.Count > 0, limit is not null)];
                throw _current.Kind == TokenKind.RightParen
                    ? new TqlException("Unmatched ')'.", _current.Span)
                    : Unexpected(clauses.Length == 0
                        ? "Expected the end of the query."
                        : $"Expected {string.Join(", ", clauses)} or the end of the query.");
            }

            return new AggregateQuery(aggregates, where, groupBy, TextSpan.Between(select.Span, _current.Span))
            {
                Having = having,
                OrderBy = orderBy,
                Limit = limit,
                LimitSpan = limitSpan,
            };
        }

        public MetricQuery ParseMetric()
        {
            Advance();
            var keyword = Advance();
            if (!IsWord(keyword, "metric"))
            {
                throw keyword.Kind == TokenKind.End
                    ? new TqlException("Enter a metric query, such as metric rate(http.server.requests) group by time(1m).", keyword.Span)
                    : Unexpected("Metric queries start with metric, such as metric avg(system.cpu.utilization).", keyword);
            }

            const string Functions = "avg, min, max, sum, count, last, rate, increase or percentile";
            var name = Advance();
            MetricFunction? function = name.Kind == TokenKind.Identifier && name.Path is [_] && name.Text[0] != '`'
                && Enum.TryParse<MetricFunction>(name.Text, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
                ? parsed
                : null;
            if (function is null)
            {
                throw name.Kind == TokenKind.End
                    ? new TqlException("Query ends too early; expected a metric function, such as rate(http.server.requests).", name.Span)
                    : Unexpected($"Expected a metric function: {Functions}, such as rate(http.server.requests).", name);
            }

            var open = Expect(TokenKind.LeftParen, $"Expected '(' after {name.Text}.");
            var metricToken = Advance();
            var metric = metricToken switch
            {
                { Kind: TokenKind.String, Text.Length: > 0 } => metricToken.Text,
                { Kind: TokenKind.Identifier, Elements: null, Path.Count: > 0 } => string.Join('.', metricToken.Path),
                _ => throw new TqlException(
                    "Name the metric, such as rate(http.server.requests), or quote it: rate('my-metric').", metricToken.Span),
            };

            double? percentile = null;
            if (function == MetricFunction.Percentile)
            {
                Expect(TokenKind.Comma, "percentile() takes a metric and a percentile, such as percentile(http.server.request.duration, 95).");
                var number = Advance();
                if (number.Kind != TokenKind.Number || number.Number is < 0 or > 100)
                {
                    throw new TqlException(
                        "The percentile is a number from 0 to 100, such as percentile(http.server.request.duration, 95).", number.Span);
                }

                percentile = number.Number;
            }

            if (_current.Kind != TokenKind.RightParen)
            {
                throw _current.Kind == TokenKind.End
                    ? new TqlException("Missing ')' to close this '('.", open.Span)
                    : Unexpected(_current.Kind == TokenKind.Comma
                        ? $"{name.Text}() takes one metric; to combine metrics, run a query for each."
                        : $"Expected ')' to close {name.Text}(.");
            }

            Advance();
            Predicate? where = null;
            if (IsWord(_current, "where"))
            {
                Advance();
                if (_current.Kind == TokenKind.End)
                {
                    throw new TqlException("Query ends too early; expected a condition after where.", _current.Span);
                }

                where = Kept(RequirePredicate(ParseExpression(0)));
            }

            var groupBy = new List<GroupKey>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (IsWord(_current, "group"))
            {
                Advance();
                if (!IsWord(_current, "by"))
                {
                    throw Unexpected("Expected by after group.");
                }

                Advance();
                do
                {
                    if (groupBy.Count == MaxGroupKeys)
                    {
                        throw new TqlException($"Too many group by keys (over {MaxGroupKeys}).", _current.Span);
                    }

                    var key = ParseGroupKey();
                    if (key is TimeBucket && groupBy.OfType<TimeBucket>().Any())
                    {
                        throw new TqlException("Group by one time(...) only.", key.Span);
                    }

                    if (!names.Add(key.ToString()!))
                    {
                        throw new TqlException($"{key} is listed twice.", key.Span);
                    }

                    groupBy.Add(key);
                }
                while (TrySkip(TokenKind.Comma));
            }

            if (_current.Kind != TokenKind.End)
            {
                throw _current.Kind == TokenKind.RightParen
                    ? new TqlException("Unmatched ')'.", _current.Span)
                    : IsWord(_current, "having") || IsWord(_current, "order") || IsWord(_current, "limit")
                        ? new TqlException("Metric queries end after group by; having, order by and limit aren't supported.", _current.Span)
                        : Unexpected(groupBy.Count > 0 ? "Expected a comma or the end of the query."
                            : where is not null ? "Expected and/or, group by or the end of the query."
                            : "Expected where, group by or the end of the query.");
            }

            return new MetricQuery(function.Value, metric, percentile, where, groupBy, TextSpan.Between(keyword.Span, _current.Span));
        }

        // The clauses that may still follow.
        private static IEnumerable<string> Later(bool having, bool orderBy, bool limit)
        {
            if (limit)
            {
                yield break;
            }

            if (!having && !orderBy)
            {
                yield return "having";
            }

            if (!orderBy)
            {
                yield return "order by";
            }

            yield return "limit";
        }

        private T WithAggregates<T>(string clause, Func<T> parse)
        {
            var outer = _clause;
            _clause = clause;
            try
            {
                return parse();
            }
            finally
            {
                _clause = outer;
            }
        }

        // A group key (by its text: order by @Service), a selected aggregate (any type: order by last(@Message)) or a
        // number expression of aggregates (order by sum(Bytes) / count(*) desc), then asc or desc.
        private OrderKey ParseOrderKey(List<GroupKey> groupBy, List<Aggregate> aggregates)
        {
            var start = _current;
            TqlNode key;
            if (IsWord(_current, "time") && _lexer.Peek().Kind == TokenKind.LeftParen)
            {
                var bucket = ParseGroupKey();
                key = groupBy.FirstOrDefault(g => g.ToString() == bucket.ToString())
                    ?? throw new TqlException($"order by {bucket} needs group by {bucket}.", bucket.Span);
            }
            else
            {
                if (!StartsValue(_current))
                {
                    throw _current.Kind == TokenKind.End
                        ? new TqlException("Query ends too early; expected a group key or an aggregate to order by.", _current.Span)
                        : Unexpected(OrderByHint);
                }

                _groupKeys = [.. groupBy.Select(g => g.ToString()!)];
                _orderShapes = [];
                try
                {
                    var node = WithAggregates("order by", () => ParseExpression(ComparisonPrecedence));
                    if (node is not Operand operand || node is Literal)
                    {
                        throw new TqlException(OrderByHint, node.Span);
                    }

                    var text = operand.ToColumnText();
                    var found = groupBy.FirstOrDefault(g => g.ToString() == text)
                        ?? (TqlNode?)aggregates.FirstOrDefault(a => a.ToString() == text);

                    // Under All, a group key but for the variables it names: refused (with values it is a group key only
                    // when they hold the same ones), saying so rather than naming a property in it.
                    if (found is null && _orderShapes.Count > 0
                        && WithoutVariableNames(text) is var unnamed
                        && groupBy.FirstOrDefault(g => WithoutVariableNames(g.ToString()!) == unnamed) is { } similar)
                    {
                        throw new TqlException(
                            $"order by {text} names other variables than the group key {similar}; order by the group key as written in group by, with the same variables.",
                            operand.Span);
                    }

                    key = found ?? RequireAggregates(operand, "order by");

                    // Not a group key: the comparisons left out of it (on a variable set to All) are of aggregates too, as
                    // they would be with a value.
                    if (ReferenceEquals(key, operand))
                    {
                        foreach (var shape in _orderShapes)
                        {
                            RequireAggregates(shape, "order by", requireAggregate: false);
                        }
                    }
                }
                finally
                {
                    _groupKeys = [];
                    _orderShapes = null;
                }

                // A number expression of aggregates: text, true/false or null would sort as nothing (null).
                if (key is Operand expression && expression.Types() != ValueTypes.Number)
                {
                    throw new TqlException(
                        "order by sorts by a group key, a selected aggregate or a number expression of aggregates; this one is text, true/false or null.",
                        expression.Span);
                }
            }

            var descending = false;
            if (IsWord(_current, "desc") || IsWord(_current, "asc"))
            {
                descending = IsWord(Advance(), "desc");
            }

            return new OrderKey(key, descending, TextSpan.Between(start.Span, _previous.Span));
        }

        // in, like, ... in having or order by, where they could only test aggregates: a property of events in left is
        // the error to report first (RequireAggregates throws it).
        private string AggregateOperatorHint(TqlNode left, string name, string clause)
        {
            RequireAggregates(left, clause, requireAggregate: false);
            return $"{name} tests a property; having and order by compare aggregates with =, !=, <, <=, > or >=, such as count(*) > 10.";
        }

        private const string HavingHint = "having tests aggregates, such as having count(*) > 10.";

        private const string OrderByHint = "order by takes a group key, an aggregate or a number expression of aggregates, such as order by count(*) desc.";

        // having and order by read aggregates (and order by group keys, which the caller has matched): no properties
        // outside an aggregate, at least one aggregate (when requireAggregate), and first() or last() only of a number.
        private T RequireAggregates<T>(T node, string clause, bool requireAggregate = true)
            where T : TqlNode
        {
            var found = false;
            Check(node);
            return found || !requireAggregate
                ? node
                : throw new TqlException(
                    clause == "having" ? HavingHint : OrderByHint,
                    node.Span);

            // The property's text in a group key's, whole (not part of a longer name or path).
            static bool Mentions(string key, string property) => System.Text.RegularExpressions.Regex.IsMatch(
                key, $@"(?<![\p{{L}}\p{{N}}_.@`])(?:{System.Text.RegularExpressions.Regex.Escape(property)})(?![\p{{L}}\p{{N}}_.`])");

            void Check(TqlNode n)
            {
                switch (n)
                {
                    // A comparison on a variable set to All: as it is with a value.
                    case AllVariableCondition omitted:
                        Check(omitted.Shape);
                        break;
                    case AllVariablePart part:
                        Check(part.Left);
                        Check(part.Right);
                        break;
                    case AggregateValue { Aggregate.Function: AggregateFunction.First or AggregateFunction.Last } value
                        when value.Types() != ValueTypes.Number:
                        var function = value.Aggregate.Function.ToString().ToLowerInvariant();
                        throw new TqlException(
                            (value.Types() == ValueTypes.String ? $"{function}() of text isn't a number" : $"{function}() isn't always a number")
                                + $", so {clause} can't use it{(clause == "order by" ? (ReferenceEquals(value, node) ? "; select it to order by it" : " in an expression; select it and order by it on its own") : "")}.",
                            value.Span);
                    case AggregateValue:
                        found = true;
                        break;
                    case TextMatch m when m.Property.Span == m.Pattern.Span:
                        // A string on its own: a message search.
                        throw new TqlException(
                            clause == "having"
                                ? $"A string on its own searches event messages, which having can't: {HavingHint} Filter events with where."
                                : OrderByHint,
                            m.Span);
                    case Property p:
                        throw new TqlException(
                            clause == "having"
                                ? $"having tests aggregates; {p} is a property of events. Filter events with where, or test an aggregate of {p}."
                                : _groupKeys.Contains(p.ToColumnText())
                                    ? $"order by takes a group key on its own, as written in group by, or aggregates; to order by an expression of {p}, group by that expression."
                                    : _groupKeys.FirstOrDefault(g => Mentions(g, p.ToColumnText())) is { } outer
                                        ? $"order by takes a group key on its own, as written in group by, or aggregates; {p} is part of the group key {outer}. Order by {outer}, or group by the expression to order by."
                                        : $"order by takes a group key or aggregates; {p} is neither. Group by {p}, or order by an aggregate of it.",
                            p.Span);
                    case Comparison c:
                        Check(c.Property);
                        break;
                    case TextMatch m:
                        Check(m.Property);
                        break;
                    case InList l:
                        Check(l.Property);
                        break;
                    case HasPredicate h:
                        Check(h.Property);
                        break;
                    case ArrayMatch array:
                        Check(array.Array);
                        break;
                    case ValueComparison v:
                        Check(v.Left);
                        Check(v.Right);
                        break;
                    case TextTest t:
                        Check(t.Text);
                        Check(t.Affix);
                        break;
                    case AndPredicate a:
                        Check(a.Left);
                        Check(a.Right);
                        break;
                    case OrPredicate o:
                        Check(o.Left);
                        Check(o.Right);
                        break;
                    case NotPredicate not:
                        Check(not.Operand);
                        break;
                    case Arithmetic x:
                        Check(x.Left);
                        Check(x.Right);
                        break;
                    case Negation neg:
                        Check(neg.Operand);
                        break;
                    case FunctionCall f:
                        foreach (var argument in f.Arguments)
                        {
                            Check(argument);
                        }

                        break;
                    case Conditional c:
                        Check(c.Condition);
                        Check(c.Then);
                        Check(c.Else);
                        break;
                    case Literal:
                        break;
                    default:
                        // A new node must say whether it can hold a property, or having could send one to SQL.
                        throw new InvalidOperationException($"{n.GetType().Name} isn't checked in {clause}.");
                }
            }
        }

        // name(argument[, percentile]); first: the name when the caller has already consumed it.
        private Aggregate ParseAggregateCall(Token? first = null)
        {
            var outer = _clause;
            _clause = null; // no aggregates of aggregates
            try
            {
                return ParseAggregateCallCore(first);
            }
            finally
            {
                _clause = outer;
            }
        }

        private Aggregate ParseAggregateCallCore(Token? first)
        {
            var name = first ?? Advance();
            var function = name.Kind == TokenKind.Identifier ? AggregateName(name.Text) : null;
            if (function is null)
            {
                throw name.Kind == TokenKind.End
                    ? new TqlException("Query ends too early; expected an aggregate, such as count(*).", name.Span)
                    : Unexpected("Expected an aggregate: count, sum, avg, min, max, percentile, first or last, such as count(*).", name);
            }

            // A piped query's later stats aggregates the rows of the stats before, which have no time. A column's name
            // (a key of the stats before, named by its text) is only looked up, so it may read first() or last().
            if (function is AggregateFunction.First or AggregateFunction.Last && _scope is { Events: not null } && !_naming)
            {
                throw new TqlException("first() and last() take events in time order; the rows of stats have none.", name.Span);
            }

            var open = Expect(TokenKind.LeftParen, $"Expected '(' after {name.Text}.");
            Operand? argument = null;
            double? percentile = null;
            if (function == AggregateFunction.Count && _current.Kind == TokenKind.Star)
            {
                Advance();
            }
            else
            {
                if (function == AggregateFunction.Count && IsWord(_current, "distinct") && _current.Kind == TokenKind.Identifier)
                {
                    var distinct = Advance();
                    if (_current.Kind == TokenKind.RightParen)
                    {
                        argument = PropertyOf(distinct)!; // an attribute (or a piped query's field) called distinct
                    }
                    else
                    {
                        function = AggregateFunction.CountDistinct;
                    }
                }

                argument ??= ParseAggregateArgument(function.Value);
                if (function == AggregateFunction.Percentile)
                {
                    Expect(TokenKind.Comma, "percentile() takes a property and a percentile, such as percentile(Elapsed, 95).");
                    var number = Advance();
                    if (number.Kind != TokenKind.Number || number.Number is < 0 or > 100)
                    {
                        throw new TqlException("The percentile is a number from 0 to 100, such as percentile(Elapsed, 95).", number.Span);
                    }

                    percentile = number.Number;
                }
            }

            if (_current.Kind != TokenKind.RightParen)
            {
                throw _current.Kind == TokenKind.End
                    ? new TqlException("Missing ')' to close this '('.", open.Span)
                    : Unexpected(InfixPrecedence(_current) == ComparisonPrecedence
                        ? $"Expected ')' to close {name.Text}(; to aggregate a condition, use if ... then 1 else 0."
                        : $"Expected ')' to close {name.Text}(.");
            }

            var close = Advance();
            return new Aggregate(function.Value, argument, percentile, TextSpan.Between(name.Span, close.Span));
        }

        // A property or an expression: numeric aggregates take an attribute or a number expression; count a property or a
        // number or text expression.
        private Operand ParseAggregateArgument(AggregateFunction function)
        {
            if (!StartsValue(_current))
            {
                throw _current.Kind == TokenKind.End
                    ? new TqlException("Query ends too early; expected a property.", _current.Span)
                    : Unexpected(function == AggregateFunction.Count ? "Expected *, distinct or a property." : "Expected a property.");
            }

            var name = function == AggregateFunction.CountDistinct ? "count(distinct ...)" : function.ToString().ToLowerInvariant() + "()";
            var node = ParseExpression(ComparisonPrecedence);
            if (node is not Operand argument || argument is Literal)
            {
                throw new TqlException($"{name} takes a property or an expression such as Bytes / 1024, not {(node is Literal ? "a value" : "a condition")}.", node.Span);
            }

            RequireNoElement(argument);

            // A column named by its text is looked up, not written: it is a column of the rows or no name, and its
            // argument's type is what it was where it was written (a later field of the name may be of another).
            if (_naming)
            {
                return argument;
            }

            if (function is AggregateFunction.Count or AggregateFunction.CountDistinct)
            {
                return argument is Property ? argument : RequireKeyType(argument, name);
            }

            if (function is AggregateFunction.First or AggregateFunction.Last)
            {
                // A piped query's field of the time or id (eval t = @Timestamp) is that property.
                return Resolve(argument) switch
                {
                    BuiltInProperty { Field: Query.BuiltIn.Timestamp or Query.BuiltIn.Id } => throw new TqlException(
                        $"{name} takes a property other than @Timestamp and @Id, or a number or text expression.", argument.Span),
                    Property => argument,
                    _ => RequireKeyType(argument, name),
                };
            }

            // A computed field that is a property is that property; one that is an expression, that expression.
            var resolved = Resolve(argument);
            if (resolved is Property and not AttributeProperty and not ComputedProperty)
            {
                var plain = function.ToString().ToLowerInvariant();
                throw new TqlException($"{plain}() takes a numeric attribute, such as {plain}(Elapsed); {argument} isn't one.", argument.Span);
            }

            return resolved is AttributeProperty ? argument : RequireNumber(argument, name);
        }

        // An expression grouped or counted by: its type has to be known, and be a number or text.
        private static Operand RequireKeyType(Operand expression, string what) => expression.Types() switch
        {
            ValueTypes.Number or ValueTypes.String => expression,
            ValueTypes.Any => throw UnknownType(expression),
            _ => throw new TqlException($"{what} takes a number or text expression; this one is {Describe(expression.Types())}.", expression.Span),
        };

        private GroupKey ParseGroupKey()
        {
            var token = Advance();
            if (IsWord(token, "time") && _current.Kind == TokenKind.LeftParen)
            {
                return ParseTimeBucket(token);
            }

            return ParseGroupKeyValue(token);
        }

        // time(width); the caller has consumed time and the current token is '('.
        private TimeBucket ParseTimeBucket(Token token)
        {
            var open = Advance();
            var duration = Advance();
            if (duration.Kind != TokenKind.Duration)
            {
                throw new TqlException("time() takes a bucket width such as 30s, 5m, 1h or 1d.", duration.Span);
            }

            var width = duration.Text switch
            {
                "s" => TimeSpan.FromSeconds(1),
                "m" => TimeSpan.FromMinutes(1),
                "h" => TimeSpan.FromHours(1),
                _ => TimeSpan.FromDays(1),
            };
            if (duration.Number * width.Ticks is var ticks && (ticks < MinBucket.Ticks || ticks > MaxBucket.Ticks))
            {
                throw new TqlException("Time buckets are 1s to 366d wide.", duration.Span);
            }

            if (_current.Kind != TokenKind.RightParen)
            {
                throw _current.Kind == TokenKind.End
                    ? new TqlException("Missing ')' to close this '('.", open.Span)
                    : Unexpected("time() takes one bucket width; expected ')'.");
            }

            var close = Advance();
            return new TimeBucket(TimeSpan.FromTicks((long)(duration.Number * width.Ticks)), TextSpan.Between(token.Span, close.Span));
        }

        private GroupKey ParseGroupKeyValue(Token token)
        {
            if (!StartsValue(token))
            {
                throw token.Kind == TokenKind.End
                    ? new TqlException("Query ends too early; expected time(...) or a property to group by.", token.Span)
                    : Unexpected("Group by time(...) or a property, such as group by time(5m), @Service.", token);
            }

            var node = ParseExpression(ComparisonPrecedence, token);
            if (node is Literal or Predicate)
            {
                throw new TqlException("Group by time(...) or a property or expression, such as group by time(5m), @Service.", node.Span);
            }

            RequireNoElement((Operand)node);

            if (node is not Property property)
            {
                return new ExpressionGroup(RequireKeyType((Operand)node, "group by"), node.Span);
            }

            // A piped query's field of the time or id (eval t = @Timestamp) is that property.
            if (Resolve(property) is BuiltInProperty { Field: Query.BuiltIn.Timestamp or Query.BuiltIn.Id } builtIn)
            {
                throw new TqlException(
                    builtIn.Field == Query.BuiltIn.Timestamp ? "Group by time buckets, such as time(5m), not @Timestamp." : "@Id is unique per event, so it can't be grouped by.",
                    token.Span);
            }

            return new PropertyGroup(property, property.Span);
        }

        private Property? PropertyOf(Token token)
        {
            var property = token.Kind switch
            {
                TokenKind.Identifier => Attribute(token),
                TokenKind.BuiltIn => BuiltIn(token),
                TokenKind.Computed => Computed(token),
                _ => null,
            };
            return property is null || _scope is null ? property : Scoped(property);
        }

        // An attribute, or with [?] or [*], an element of one: Orders[?].Items[*].Qty is key Qty of every element of the
        // Items of any element of Orders.
        private static Property Attribute(Token token)
        {
            var path = token.Path!;
            if (token.Elements is not { } elements)
            {
                return new AttributeProperty(path, token.Span);
            }

            Property property = new AttributeProperty([.. path.Take(elements[0].At)], token.Span);
            for (var i = 0; i < elements.Count; i++)
            {
                var (at, end) = (elements[i].At, i + 1 < elements.Count ? elements[i + 1].At : path.Count);
                property = new ElementProperty(property, elements[i].Quantifier, [.. path.Skip(at).Take(end - at)], token.Span);
            }

            return property;
        }

        // A condition that names an array element (Tags[?], Items[*].Qty) holds for any or every element: an ArrayMatch
        // for each [?] or [*] of its path, the first outermost.
        private static Predicate Quantify(Predicate condition)
        {
            var elements = new List<ElementProperty>();
            switch (condition)
            {
                case Comparison c:
                    Elements(c.Property, elements);
                    break;
                case TextMatch m:
                    Elements(m.Property, elements);
                    break;
                case InList l:
                    Elements(l.Property, elements);
                    break;
                case HasPredicate h:
                    Elements(h.Property, elements);
                    break;
                case ValueComparison v:
                    Elements(v.Left, elements);
                    Elements(v.Right, elements);
                    break;
                case TextTest t:
                    Elements(t.Text, elements);
                    Elements(t.Affix, elements);
                    break;
            }

            if (elements.Count == 0)
            {
                return condition;
            }

            if (elements.Count > 1)
            {
                throw new TqlException(
                    "A condition can name one array element ([?] or [*]); test each element on its own and join the conditions with and/or.",
                    elements[1].Span);
            }

            var result = condition;
            for (var element = elements[0]; element is not null; element = element.Array as ElementProperty)
            {
                result = new ArrayMatch(element.Array, element.Quantifier, result, condition.Span);
            }

            return result;
        }

        // The elements an operand names, outside its if conditions (which are matched on their own).
        private static void Elements(Operand operand, List<ElementProperty> found)
        {
            switch (operand)
            {
                case ElementProperty element:
                    found.Add(element);
                    break;
                case Arithmetic a:
                    Elements(a.Left, found);
                    Elements(a.Right, found);
                    break;
                case Negation n:
                    Elements(n.Operand, found);
                    break;
                case FunctionCall f:
                    foreach (var argument in f.Arguments)
                    {
                        Elements(argument, found);
                    }

                    break;
                case Conditional c:
                    Elements(c.Then, found);
                    Elements(c.Else, found);
                    break;
            }
        }

        // [?] and [*] only stand for elements in conditions; aggregates and group keys take one value per event.
        private static void RequireNoElement(Operand operand)
        {
            var elements = new List<ElementProperty>();
            Elements(operand, elements);
            if (elements.Count > 0)
            {
                throw new TqlException("[?] and [*] test the elements of an array in a condition, such as Tags[?] = 'beta'; use an index, such as Tags[0], for one element.", elements[0].Span);
            }
        }

        private static AggregateFunction? AggregateName(string name) => name.ToLowerInvariant() switch
        {
            "count" => AggregateFunction.Count,
            "sum" => AggregateFunction.Sum,
            "avg" => AggregateFunction.Avg,
            "min" => AggregateFunction.Min,
            "max" => AggregateFunction.Max,
            "percentile" => AggregateFunction.Percentile,
            "first" => AggregateFunction.First,
            "last" => AggregateFunction.Last,
            _ => null,
        };

        private bool TrySkip(TokenKind kind)
        {
            if (_current.Kind != kind)
            {
                return false;
            }

            Advance();
            return true;
        }

        private Token Expect(TokenKind kind, string hint) =>
            _current.Kind == kind ? Advance() : throw Unexpected(hint);

        // first: the prefix's token when the caller has already consumed it.
        private TqlNode ParseExpression(int minPrecedence, Token? first = null)
        {
            // The computed field definitions named from here on: in left, when an operator follows it.
            var expansion = _expansion;
            var left = ParsePrefix(first ?? Advance());
            while (InfixPrecedence(_current) is var precedence && precedence > minPrecedence)
            {
                var op = Advance();
                if (precedence is AdditivePrecedence or MultiplicativePrecedence)
                {
                    left = BindArithmetic(left, op, ParseExpression(precedence));
                    continue;
                }

                if (precedence == ComparisonPrecedence)
                {
                    if (Unwrap(left) is TextTest test)
                    {
                        throw new TqlException(
                            $"{test.Operator.Name()}() is a condition, not a value; use it on its own or with and/or, such as {test.Operator.Name()}(@Message, 'GET') and @Level = 'Error'.",
                            op.Span);
                    }

                    if (left is Predicate)
                    {
                        throw new TqlException("Comparisons can't be chained; join them with and/or.", op.Span);
                    }

                    if (op.Kind == TokenKind.Not || IsWord(op, "in"))
                    {
                        var list = ParseInList(left, op, _expansion - expansion);
                        left = list is AllVariableCondition ? list : Quantify(list);
                        continue;
                    }

                    if (_current.Kind == TokenKind.Variable)
                    {
                        left = BindVariable(left, op, Advance(), _expansion - expansion);
                        continue;
                    }

                    var operand = ParseExpression(precedence);
                    left = Quantify(TextOperator(op) is { } textOperator
                        ? BindTextMatch(left, op, textOperator, operand, _clause)
                        : BindComparison(left, op, operand));
                    continue;
                }

                var leftPredicate = RequirePredicate(left);
                var right = RequirePredicate(ParseExpression(precedence));
                var span = TextSpan.Between(leftPredicate.Span, right.Span);

                // A comparison left out (on a variable set to All) leaves the other side on its own; two are one left out.
                // In an if's condition the other side prints with it (AllVariablePart), so two ifs that differ only in
                // their variables stay two columns (and two group keys).
                var and = op.Kind == TokenKind.And;
                left = (leftPredicate, right) switch
                {
                    (AllVariableCondition l, AllVariableCondition r) => new AllVariableCondition(
                        $"({l} {(and ? "and" : "or")} {r})",
                        and ? new AndPredicate(l.Shape, r.Shape, span) : new OrPredicate(l.Shape, r.Shape, span),
                        span),
                    (AllVariableCondition, _) => _condition > 0 ? new AllVariablePart(leftPredicate, and, right, right, span) : right,
                    (_, AllVariableCondition) => _condition > 0 ? new AllVariablePart(leftPredicate, and, right, leftPredicate, span) : leftPredicate,
                    _ => and ? new AndPredicate(leftPredicate, right, span) : new OrPredicate(leftPredicate, right, span),
                };
            }

            return left;
        }

        private TqlNode ParsePrefix(Token token)
        {
            var conditional = IsWord(token, "if") && StartsCondition(_current);
            var negation = token.Kind == TokenKind.Minus && _current.Kind != TokenKind.Number;
            if ((token.Kind is TokenKind.Not or TokenKind.LeftParen || conditional || negation) && ++_depth > MaxDepth)
            {
                throw new TqlException($"Query is nested too deeply (over {MaxDepth} levels).", token.Span);
            }

            switch (token.Kind)
            {
                case TokenKind.Not:
                    var operand = RequirePredicate(ParseExpression(NotPrecedence));
                    _depth--;

                    // A comparison left out stays left out: All is no filter, under not too.
                    var notSpan = TextSpan.Between(token.Span, operand.Span);
                    return operand is AllVariableCondition omitted
                        ? new AllVariableCondition($"(not {omitted})", new NotPredicate(omitted.Shape, notSpan), notSpan)
                        : new NotPredicate(operand, notSpan);
                case TokenKind.LeftParen:
                    if (_current.Kind == TokenKind.RightParen)
                    {
                        throw new TqlException("Empty parentheses; put a condition inside them.", TextSpan.Between(token.Span, _current.Span));
                    }

                    var inner = ParseExpression(0);
                    if (_current.Kind != TokenKind.RightParen)
                    {
                        throw _current.Kind == TokenKind.End
                            ? new TqlException("Missing ')' to close this '('.", token.Span)
                            : Unexpected("Expected ')' or and/or.");
                    }

                    Advance();
                    _depth--;
                    return inner;
                case TokenKind.Identifier when _current.Kind == TokenKind.LeftParen && token.Text.Equals("has", StringComparison.OrdinalIgnoreCase):
                    return ParseHas(token);
                case TokenKind.Identifier when conditional:
                    var result = ParseConditional(token);
                    _depth--;
                    return result;
                // A quoted name is always a property. After a piped query's stats, an aggregate or time bucket is its column.
                case TokenKind.Identifier when _current.Kind == TokenKind.LeftParen && token.Text[0] != '`' && _scope is { Events: { } events }
                    && (AggregateName(token.Text) is not null || IsWord(token, "time")):
                    return StatsColumnOf(token, events);
                case TokenKind.Identifier when _current.Kind == TokenKind.LeftParen && token.Text[0] != '`' && _scope is not null && AggregateName(token.Text) is not null:
                    throw new TqlException(
                        $"{token.Text.ToLowerInvariant()}() is an aggregate: it goes in a stats stage, such as | stats {token.Text.ToLowerInvariant()}(...) by @Service.",
                        token.Span);
                case TokenKind.Identifier when _current.Kind == TokenKind.LeftParen && token.Text[0] != '`' && _clause is not null && AggregateName(token.Text) is not null:
                    {
                        var aggregate = ParseAggregateCall(token);
                        return new AggregateValue(aggregate, aggregate.Span);
                    }

                case TokenKind.Identifier when _current.Kind == TokenKind.LeftParen && token.Text[0] != '`' && AggregateName(token.Text) is not null:
                    throw new TqlException(
                        $"{token.Text.ToLowerInvariant()}() is an aggregate: it goes in select, having or order by, not in a condition on events, a group key or another aggregate.",
                        token.Span);
                case TokenKind.Identifier when _current.Kind == TokenKind.LeftParen && token.Text[0] != '`':
                    return ParseFunction(token);
                case TokenKind.Identifier:
                    {
                        // A list never follows a value, so Tags [0] is an index written with a space.
                        var property = PropertyOf(token)!;
                        if (_current.Kind == TokenKind.LeftBracket && string.IsNullOrWhiteSpace(text[token.Span.End.._current.Span.Start]))
                        {
                            throw new TqlException($"Write [ right after the name, with no space: {property}[0], {property}[?] or {property}[*].", _current.Span);
                        }

                        return property;
                    }

                case TokenKind.BuiltIn or TokenKind.Computed:
                    return PropertyOf(token)!;
                case TokenKind.Variable:
                    _ = Values(token);
                    throw new TqlException(
                        $"Put {Ref(token.Text)} after a comparison or in, such as @Service = {Ref(token.Text)} or @Service in {Ref(token.Text)}.",
                        token.Span);
                case TokenKind.Duration:
                    return new DurationLiteral(Duration(token), token.Span);
                case TokenKind.String:
                    return new StringLiteral(token.Text, token.Span);
                case TokenKind.Number:
                    return new NumberLiteral(token.Number, token.Span) { Integer = token.Integer };
                case TokenKind.Minus when _current.Kind == TokenKind.Number:
                    var number = Advance();
                    return new NumberLiteral(number.Number, number.Span) { Integer = number.Integer }.Negate(TextSpan.Between(token.Span, number.Span));
                case TokenKind.Minus:
                    if (_current.Kind == TokenKind.End)
                    {
                        throw new TqlException("Query ends too early; expected a value after '-'.", _current.Span);
                    }

                    var negated = RequireNumber(RequireValue(ParseExpression(PrefixPrecedence)), "-");
                    _depth--;

                    // -(5) is the number -5, which prints back as one.
                    return negated is NumberLiteral literal
                        ? literal.Negate(TextSpan.Between(token.Span, negated.Span))
                        : CheckDepth(new Negation(negated, TextSpan.Between(token.Span, negated.Span)));
                case TokenKind.True or TokenKind.False:
                    return new BooleanLiteral(token.Kind == TokenKind.True, token.Span);
                case TokenKind.Null:
                    return new NullLiteral(token.Span);
                case TokenKind.LeftBracket:
                    throw new TqlException("A list goes after in, such as @Level in ['Error', 'Fatal'].", token.Span);
                case TokenKind.End:
                    throw new TqlException("Query ends too early; expected a property, value, not or '('.", token.Span);
                default:
                    throw Unexpected("Expected a property, value, not or '('.", token);
            }
        }

        // has(property); the caller has consumed 'has' and the current token is '('.
        private Predicate ParseHas(Token has)
        {
            var open = Advance();
            var argument = Advance();
            var property = PropertyOf(argument) ?? argument.Kind switch
            {
                TokenKind.End => throw new TqlException("Query ends too early; expected a property inside has().", argument.Span),
                _ => throw Unexpected("has() takes one property, such as has(@Exception).", argument),
            };

            if (_current.Kind != TokenKind.RightParen)
            {
                throw _current.Kind == TokenKind.End
                    ? new TqlException("Missing ')' to close this '('.", open.Span)
                    : Unexpected("has() takes one property; expected ')'.");
            }

            var close = Advance();

            // After stats, a time bucket is never missing, and no value to test (as in RequireValueOperand: Neon r3).
            if (StatsColumnIn(property) is { Type: ColumnType.Time })
            {
                RequireValueOperand(property);
            }

            return Quantify(new HasPredicate(property, TextSpan.Between(has.Span, close.Span)));
        }

        // name(argument, ...); the caller has consumed the name and the current token is '('.
        private TqlNode ParseFunction(Token name)
        {
            var open = Advance();
            if (++_depth > MaxDepth)
            {
                throw new TqlException($"Query is nested too deeply (over {MaxDepth} levels).", open.Span);
            }

            var arguments = new List<TqlNode>();
            if (_current.Kind != TokenKind.RightParen)
            {
                do
                {
                    if (_current.Kind == TokenKind.End)
                    {
                        throw new TqlException($"Query ends too early; expected an argument of {name.Text}().", _current.Span);
                    }

                    arguments.Add(ParseExpression(0));
                }
                while (TrySkip(TokenKind.Comma));
            }

            if (_current.Kind != TokenKind.RightParen)
            {
                throw _current.Kind == TokenKind.End
                    ? new TqlException("Missing ')' to close this '('.", open.Span)
                    : Unexpected("Expected a comma or ')'.");
            }

            var close = Advance();
            _depth--;
            var span = TextSpan.Between(name.Span, close.Span);
            return name.Text.ToLowerInvariant() switch
            {
                "now" => arguments.Count == 0 ? new NowLiteral(TimeSpan.Zero, span) : throw new TqlException("now() takes no arguments.", span),
                "starts_with" => Quantify(BindTextTest(TextTestOperator.StartsWith, arguments, span)),
                "ends_with" => Quantify(BindTextTest(TextTestOperator.EndsWith, arguments, span)),
                "lower" => BindFunction(TqlFunction.Lower, arguments, span),
                "upper" => BindFunction(TqlFunction.Upper, arguments, span),
                "length" => BindFunction(TqlFunction.Length, arguments, span),
                "substring" => BindFunction(TqlFunction.Substring, arguments, span),
                "index_of" => BindFunction(TqlFunction.IndexOf, arguments, span),
                "hour_of_day" => BindFunction(TqlFunction.HourOfDay, arguments, span),
                "day_of_week" => BindFunction(TqlFunction.DayOfWeek, arguments, span),
                "typeof" => BindFunction(TqlFunction.TypeOf, arguments, span),
                "extract" => BindExtract(arguments, span),
                "to_number" => BindFunction(TqlFunction.ToNumber, arguments, span),
                "to_text" => BindFunction(TqlFunction.ToText, arguments, span),
                _ => throw new TqlException(
                    $"Unknown function {name.Text}(); use one of {string.Join(", ", FunctionNames.Select(n => n + "()"))}.", name.Span),
            };
        }

        private static readonly string[] FunctionNames =
        [
            "has", "starts_with", "ends_with", .. Enum.GetValues<TqlFunction>().Select(f => f.Name()), "now",
        ];

        private static TextTest BindTextTest(TextTestOperator op, List<TqlNode> arguments, TextSpan span)
        {
            var name = op.Name() + "()";
            if (arguments.Count != 2)
            {
                throw new TqlException($"{name} takes two arguments, such as {op.Name()}(Path, '/api/').", span);
            }

            return new TextTest(RequireText(arguments[0], name), op, RequireText(arguments[1], name), span);
        }

        // extract(text, 'regex'): the pattern is a string written in the query, checked as matches checks one.
        private FunctionCall BindExtract(List<TqlNode> arguments, TextSpan span)
        {
            const string Example = "extract(@Message, 'user=(\\w+)')";
            if (arguments.Count != 2)
            {
                throw new TqlException($"extract() takes two arguments, the text and a regular expression, such as {Example}.", span);
            }

            var source = RequireText(arguments[0], "extract()");
            if (arguments[1] is not StringLiteral pattern)
            {
                throw new TqlException($"extract() takes its regular expression as a quoted string, such as {Example}.", arguments[1].Span);
            }

            CheckRegex(pattern, extract: true);
            return CheckDepth(new FunctionCall(TqlFunction.Extract, [source, pattern], span));
        }

        // A TqlRegex pattern (extract: extract()'s, see TqlRegex.CompileExtract), its errors pointing at the characters of
        // the string literal in the query.
        private void CheckRegex(StringLiteral pattern, bool extract = false) =>
            CheckPattern(pattern, () => _ = extract ? TqlRegex.CompileExtract(pattern.Value) : TqlRegex.Compile(pattern.Value));

        private void CheckSearch(StringLiteral text) => CheckPattern(text, () => _ = SearchQuery.Parse(text.Value));

        // Runs check on a pattern or search text, pointing its error at the query text it is about.
        private void CheckPattern(StringLiteral pattern, Action check)
        {
            try
            {
                check();
            }
            catch (TqlException e)
            {
                // A value bound from a variable ({{name}}) or an ad-hoc filter isn't written in the query: point at all of it.
                if (pattern.Span.Length < 2 || text[pattern.Span.Start] is not ('\'' or '"'))
                {
                    throw new TqlException(e.Message, pattern.Span);
                }

                // The error's span is within the pattern's value; point at the same characters in the query.
                var start = SourceOffset(text, pattern.Span, e.Span.Start);
                var end = SourceOffset(text, pattern.Span, Math.Min(e.Span.End, pattern.Value.Length));
                throw new TqlException(e.Message, new TextSpan(start, Math.Max(end - start, 1)));
            }
        }

        // What a computed field stands for, when its definition is a property (an alias), through a piped query's fields
        // of fields (eval b = a, a = @Timestamp); else the operand itself.
        private static Operand Resolve(Operand operand) => operand is Property property ? Resolve(property) : operand;

        private static Property Resolve(Property property)
        {
            while (property is ComputedProperty { Alias: { } alias })
            {
                property = alias;
            }

            return property;
        }

        private static FunctionCall BindFunction(TqlFunction function, List<TqlNode> arguments, TextSpan span)
        {
            var name = function.Name() + "()";
            var (min, max, example) = function switch
            {
                TqlFunction.Substring => (2, 3, "substring(Path, 0, 4)"),
                TqlFunction.IndexOf => (2, 2, "index_of(Path, '/')"),
                TqlFunction.HourOfDay or TqlFunction.DayOfWeek => (1, 1, $"{function.Name()}(@Timestamp)"),
                TqlFunction.TypeOf => (1, 1, "typeof(Elapsed)"),
                TqlFunction.ToNumber => (1, 1, "to_number(Status)"),
                TqlFunction.ToText => (1, 1, ToTextExample),
                _ => (1, 1, $"{function.Name()}(@Message)"),
            };
            if (arguments.Count < min || arguments.Count > max)
            {
                var count = min == max ? (min == 1 ? "one argument" : $"{min} arguments") : $"{min} or {max} arguments";
                throw new TqlException($"{name} takes {count}, such as {example}.", span);
            }

            Operand[] bound = function switch
            {
                TqlFunction.HourOfDay or TqlFunction.DayOfWeek => arguments[0] is Property p && Resolve(p) is BuiltInProperty { Field: Query.BuiltIn.Timestamp }
                    ? [p] // a field of @Timestamp is printed as named
                    : throw new TqlException($"{name} takes @Timestamp, such as {example}.", arguments[0].Span),
                TqlFunction.TypeOf => arguments[0] is AttributeProperty or ElementProperty or ComputedProperty { Alias: AttributeProperty }
                    || StatsColumnIn(arguments[0]) is { Type: ColumnType.Json } // after stats, a column of an attribute's value
                    ? [(Property)arguments[0]]
                    : throw new TqlException($"{name} takes an attribute, such as {example}; built-ins and resource attributes have fixed types.", arguments[0].Span),
                TqlFunction.Substring => [RequireText(arguments[0], name), .. arguments.Skip(1).Select(a => RequireCount(a, name))],
                TqlFunction.IndexOf => [RequireText(arguments[0], name), RequireText(arguments[1], name)],
                TqlFunction.ToText => [RequireTextable(arguments[0], $"to_text takes a number, text or an attribute, such as {ToTextExample}.")],
                _ => [RequireText(arguments[0], name)],
            };
            return CheckDepth(new FunctionCall(function, bound, span));
        }

        private const string ToTextExample = "to_text(StatusCode)";

        // to_text's argument (refused with message): what can have text, an attribute, a number or text (a property, an
        // expression or a piped query's stats column), but not a literal (its text is written already), a time or a
        // condition.
        private static Operand RequireTextable(TqlNode node, string message)
        {
            if (node is Operand operand and not Literal && StatsColumnIn(operand) is not { Type: ColumnType.Time }
                && (Resolve(operand) is AttributeProperty or ElementProperty || (operand.Types() & (ValueTypes.String | ValueTypes.Number)) != 0))
            {
                return operand;
            }

            throw new TqlException(message, node.Span);
        }

        // to_text of value, for a value that isn't text only (a lookup's, a join key's); text as it is, never wrapped twice.
        private static Operand AsText(Operand value, string message) =>
            value.Types() == ValueTypes.String
                ? value
                : CheckDepth(new FunctionCall(TqlFunction.ToText, [RequireTextable(value, message)], value.Span));

        // A text argument: anything that can hold text (a property, a string, a text function or an if).
        private static Operand RequireText(TqlNode node, string what)
        {
            if (node is Predicate)
            {
                throw new TqlException($"{what} takes text, not a condition.", node.Span);
            }

            var operand = RequireValueOperand((Operand)node);
            var types = operand.Types();
            if ((types & ValueTypes.String) != 0)
            {
                return operand;
            }

            throw new TqlException(
                operand is NullLiteral
                    ? $"{what} on null is always null; use text."
                    : $"{what} works on text; {(operand is Literal ? operand.ToString() : operand.ToColumnText())} is {Describe(types)}.",
                operand.Span);
        }

        // substring's start and length: whole numbers written in the query.
        private static NumberLiteral RequireCount(TqlNode node, string what) =>
            node is NumberLiteral { Value: >= 0 and <= int.MaxValue } number && Math.Floor(number.Value) == number.Value
                ? number
                : throw new TqlException($"{what} takes a start and length that are whole numbers from 0, such as substring(Path, 0, 4).", node.Span);

        // A duration token's length (time(...), now() - 1h).
        private static TimeSpan Duration(Token duration)
        {
            var width = duration.Text switch
            {
                "s" => TimeSpan.FromSeconds(1),
                "m" => TimeSpan.FromMinutes(1),
                "h" => TimeSpan.FromHours(1),
                _ => TimeSpan.FromDays(1),
            };

            // Past the largest offset from now() (and the widest time bucket); kept from overflowing.
            return duration.Number * width.Ticks is var ticks && ticks <= NowLiteral.MaxOffset.Ticks
                ? TimeSpan.FromTicks((long)ticks)
                : NowLiteral.MaxOffset + TimeSpan.FromTicks(1);
        }

        // if condition then a else b; the caller has consumed if. Branches extend over arithmetic, so a comparison after
        // the else branch compares the whole if (if c then 1 else 2 > 1 is (if c then 1 else 2) > 1).
        private Operand ParseConditional(Token start)
        {
            Predicate condition;
            _condition++;
            try
            {
                condition = RequirePredicate(ParseExpression(0));
            }
            finally
            {
                _condition--;
            }

            if (!IsWord(_current, "then"))
            {
                throw _current.Kind == TokenKind.End
                    ? new TqlException("Query ends too early; expected then, such as if Elapsed > 500 then 1 else 0.", _current.Span)
                    : Unexpected("Expected and/or or then, such as if Elapsed > 500 then 1 else 0.");
            }

            Advance();
            var then = ParseBranch();
            if (!IsWord(_current, "else"))
            {
                throw _current.Kind == TokenKind.End
                    ? new TqlException("Query ends too early; expected else, such as if Elapsed > 500 then 1 else 0.", _current.Span)
                    : Unexpected("Expected else, such as if Elapsed > 500 then 1 else 0.");
            }

            Advance();
            var otherwise = ParseBranch();
            var (thenType, elseType) = (then.Types(), otherwise.Types());
            if (thenType is not (ValueTypes.None or ValueTypes.Any) && elseType is not (ValueTypes.None or ValueTypes.Any) && thenType != elseType)
            {
                throw new TqlException(
                    $"The branches of if have different types ({Describe(thenType)} and {Describe(elseType)}); give them the same type.",
                    TextSpan.Between(then.Span, otherwise.Span));
            }

            var conditional = CheckDepth(new Conditional(condition, then, otherwise, TextSpan.Between(start.Span, otherwise.Span)));
            return condition is AllVariableCondition ? Unconditional(conditional) : conditional;
        }

        // An if whose condition was only comparisons on a variable set to All (left out): it is always its then branch.
        // When folding, that branch read as the if's type (an attribute in if c then Elapsed else 0 as a number,
        // Elapsed + 0), the whole if's span; but the if stays (its condition always true) where the then branch is null
        // (null is no number or text of its own) or of another type, or the else branch names an array element (which
        // the conditions on the if still have to allow).
        private Operand Unconditional(Conditional conditional)
        {
            var (type, span, then) = (conditional.Types(), conditional.Span, conditional.Then);
            var elements = new List<ElementProperty>();
            Elements(conditional.Else, elements);
            if (!fold || then is NullLiteral || elements.Count > 0)
            {
                return conditional;
            }

            var zero = new NumberLiteral(0, span) { Integer = 0 };
            Operand? folded = then.Types() == type || type == ValueTypes.Any ? then with { Span = span }
                : then.Types() != ValueTypes.Any ? null
                : type == ValueTypes.Number ? new Arithmetic(then with { Span = span }, ArithmeticOperator.Add, zero, span)
                : type == ValueTypes.String ? new FunctionCall(TqlFunction.Substring, [then with { Span = span }, zero], span)
                : null;
            Folded |= folded is not null;
            return folded ?? conditional;
        }

        private Operand ParseBranch()
        {
            if (_current.Kind == TokenKind.End)
            {
                throw new TqlException("Query ends too early; expected a value.", _current.Span);
            }

            return RequireValueOperand(RequireValue(ParseExpression(ComparisonPrecedence)));
        }

        // Whether the token after if starts its condition, rather than if being an attribute (if = 1, if in [1]).
        private bool StartsCondition(Token next) => next.Kind switch
        {
            TokenKind.LeftParen or TokenKind.BuiltIn or TokenKind.Computed or TokenKind.String or TokenKind.Number or TokenKind.Minus
                or TokenKind.True or TokenKind.False or TokenKind.Null => true,
            TokenKind.Not => !IsWord(_lexer.Peek(), "in"),
            TokenKind.Identifier => TextOperator(next) is null && !IsWord(next, "in") && !IsWord(next, "then") && !IsWord(next, "else"),
            _ => false,
        };

        // Whether the token can start a value (a property, literal, arithmetic, if or a parenthesized expression).
        private static bool StartsValue(Token token) => token.Kind is TokenKind.Identifier or TokenKind.BuiltIn or TokenKind.Computed or TokenKind.String
            or TokenKind.Number or TokenKind.Minus or TokenKind.True or TokenKind.False or TokenKind.Null or TokenKind.LeftParen;

        private static Operand RequireValue(TqlNode node) => node as Operand
            ?? throw new TqlException("Expected a value here, not a condition; use if ... then ... else ... to choose between values.", node.Span);

        // @Timestamp and @Id only compare with their literals (now() only with @Timestamp); everything else can be a
        // value in an expression.
        // (A field of @Timestamp or @Id is that property.)
        private static Operand RequireValueOperand(Operand operand) => Resolve(operand) switch
        {
            BuiltInProperty { Field: Query.BuiltIn.Timestamp } => throw new TqlException("@Timestamp can only be compared with a date/time string or now(), such as @Timestamp > now() - 1h.", operand.Span),
            BuiltInProperty { Field: Query.BuiltIn.Id } => throw new TqlException("@Id can only be compared with a UUID string.", operand.Span),
            NowLiteral => throw NowOnlyWithTimestamp(operand.Span),
            DurationLiteral => throw DurationOnlyWithNow(operand.Span),
            _ when StatsColumnIn(operand) is { Type: ColumnType.Time } => throw TimeBucketUsed(operand),
            _ => operand,
        };

        private static TqlException TimeBucketUsed(Operand operand) => new(
            $"{operand.ToColumnText()} is a time bucket: sort by it or list it as it is; it can't be compared or computed with (filter @Timestamp before stats instead).",
            operand.Span);

        private static TqlException NowOnlyWithTimestamp(TextSpan span) =>
            new("now() can only be compared with @Timestamp, such as @Timestamp > now() - 1h.", span);

        private static TqlException DurationOnlyWithNow(TextSpan span) =>
            new("A duration such as 1h goes after now() + or -, such as @Timestamp > now() - 1h.", span);

        private static Operand RequireNumber(Operand operand, string what)
        {
            RequireValueOperand(operand);
            var types = operand.Types();
            if ((types & ValueTypes.Number) != 0)
            {
                return operand;
            }

            throw new TqlException(
                operand is NullLiteral
                    ? $"{what} on null is always null; use a number."
                    : $"{what} works on numbers; {(operand is Literal ? operand.ToString() : operand.ToColumnText())} is {Describe(types)}.",
                operand.Span);
        }

        private static TqlNode BindArithmetic(TqlNode left, Token opToken, TqlNode right)
        {
            var symbol = opToken.Kind switch
            {
                TokenKind.Plus => ArithmeticOperator.Add,
                TokenKind.Minus => ArithmeticOperator.Subtract,
                TokenKind.Star => ArithmeticOperator.Multiply,
                TokenKind.Slash => ArithmeticOperator.Divide,
                _ => ArithmeticOperator.Modulo,
            };
            if (left is Predicate || right is Predicate)
            {
                throw new TqlException(
                    $"{symbol.Symbol()} works on numbers, not conditions; use if ... then 1 else 0 to count a condition.",
                    (left as Predicate ?? (Predicate)right).Span);
            }

            // now() + or - a duration is a time.
            if (left is NowLiteral now && right is DurationLiteral duration && symbol is ArithmeticOperator.Add or ArithmeticOperator.Subtract)
            {
                var offset = symbol == ArithmeticOperator.Add ? now.Offset + duration.Value : now.Offset - duration.Value;
                return offset.Duration() <= NowLiteral.MaxOffset
                    ? new NowLiteral(offset, TextSpan.Between(now.Span, duration.Span))
                    : throw new TqlException($"now() is offset by at most {NowLiteral.MaxOffset.Days}d.", TextSpan.Between(now.Span, duration.Span));
            }

            if (left is NowLiteral || right is NowLiteral)
            {
                throw new TqlException("now() takes + or - a duration, such as now() - 1h.", opToken.Span);
            }

            var l = RequireNumber((Operand)left, symbol.Symbol());
            var r = RequireNumber((Operand)right, symbol.Symbol());
            return CheckDepth(new Arithmetic(l, symbol, r, TextSpan.Between(l.Span, r.Span)));
        }

        private static T CheckDepth<T>(T expression)
            where T : Operand => Depth(expression) > MaxDepth
            ? throw new TqlException($"Expression is nested too deeply (over {MaxDepth} levels of arithmetic, if, functions and their conditions).", expression.Span)
            : expression;

        // How deeply arithmetic, -, if, not, and runs of and or or nest, through if conditions and fields.
        private static int Depth(TqlNode node) => node switch
        {
            Arithmetic a => 1 + Math.Max(Depth(a.Left), Depth(a.Right)),
            Negation n => 1 + Depth(n.Operand),
            Conditional c => 1 + Math.Max(Depth(c.Condition), Math.Max(Depth(c.Then), Depth(c.Else))),
            FunctionCall f => 1 + f.Arguments.Max(Depth),
            TextTest t => Math.Max(Depth(t.Text), Depth(t.Affix)),
            ArrayMatch m => 1 + Depth(m.Condition),
            AndPredicate a => RunDepth(a, and: true),
            OrPredicate o => RunDepth(o, and: false),
            NotPredicate n => 1 + Depth(n.Operand),
            ValueComparison v => Math.Max(Depth(v.Left), Depth(v.Right)),
            ComputedProperty { Local: not null } c => c.Nesting,
            ComputedProperty c => Depth(c.Value),

            // As with a value (an if in the comparison left out still nests).
            AllVariableCondition c => Depth(c.Shape),
            AllVariablePart p => RunDepth(p, p.And),

            // Any other node nests what it holds (a field compared, matched, listed or tested with has: Neon r3).
            _ => TqlTree.Children(node).Select(Depth).DefaultIfEmpty(0).Max(),
        };

        // A run of and (or of or) is written flat (SqlTranslator.Binary), one level however long; an or in an and run (or
        // the other way round) starts another (Sol r4: alternating them, or not, nests the SQL). Walked without recursion
        // along the run, which can be as long as the query.
        private static int RunDepth(Predicate run, bool and)
        {
            var deepest = 0;
            var pending = new Stack<Predicate>();
            pending.Push(run);
            while (pending.TryPop(out var next))
            {
                switch (next)
                {
                    case AndPredicate a when and:
                        pending.Push(a.Left);
                        pending.Push(a.Right);
                        break;
                    case OrPredicate o when !and:
                        pending.Push(o.Left);
                        pending.Push(o.Right);
                        break;
                    case AllVariablePart p when p.And == and:
                        pending.Push(p.Left);
                        pending.Push(p.Right);
                        break;
                    case AllVariableCondition c:
                        pending.Push(c.Shape);
                        break;
                    default:
                        deepest = Math.Max(deepest, Depth(next));
                        break;
                }
            }

            return 1 + deepest;
        }

        private static string Describe(ValueTypes types) => types switch
        {
            ValueTypes.String => "text",
            ValueTypes.Number => "a number",
            ValueTypes.Boolean => "a boolean",
            ValueTypes.Timestamp => "a date/time",
            ValueTypes.Uuid => "a UUID",
            ValueTypes.None => "null",
            _ => "of any type",
        };

        private static TqlException UnknownType(Operand expression) => new(
            "Can't tell whether this if gives a number, text or a boolean; make one branch a value or arithmetic, such as if c then Retries else 0.",
            expression.Span);

        // Two values compared: both sides have to be able to hold a value of the same type.
        private static ValueComparison BindValueComparison(Operand left, ComparisonOperator op, Operand right, Token opToken, TextSpan span)
        {
            RequireValueOperand(left);
            RequireValueOperand(right);
            foreach (var side in new[] { left, right })
            {
                if (op.IsOrdering() && ReadsLevel(side))
                {
                    throw new TqlException($"@Level {op.Symbol()} compares severity; compare it with a level name such as 'Warning'.", opToken.Span);
                }
            }

            if (left is NullLiteral || right is NullLiteral)
            {
                var other = left is NullLiteral ? right : left;
                if (op.IsOrdering())
                {
                    throw new TqlException("null can only be compared with = or !=.", opToken.Span);
                }

                if (other is Conditional && other.Types() == ValueTypes.Any)
                {
                    throw UnknownType(other);
                }

                return new ValueComparison(left, op, right, span);
            }

            if ((left is Conditional && left.Types() == ValueTypes.Any && right.Types() == ValueTypes.Any)
                || (right is Conditional && right.Types() == ValueTypes.Any && left.Types() == ValueTypes.Any))
            {
                throw UnknownType(left is Conditional && left.Types() == ValueTypes.Any ? left : right);
            }

            var comparison = new ValueComparison(left, op, right, span);
            if (comparison.Types == ValueTypes.None)
            {
                throw new TqlException(
                    left.Types() == ValueTypes.Boolean || right.Types() == ValueTypes.Boolean
                        ? "Booleans can only be compared with = or !=."
                        : $"{Side(left)} is {Describe(left.Types())} and {Side(right)} is {Describe(right.Types())}, so they can't be compared.",
                    span);
            }

            return comparison;

            static string Side(Operand operand) => operand is Literal ? operand.ToString()! : operand.ToColumnText();
        }

        // @Level, or an if that can give it (after a piped query's stats, a column of either).
        private static bool ReadsLevel(Operand operand) => operand switch
        {
            BuiltInProperty { Field: Query.BuiltIn.Level } or TableColumn { Level: true } or TableColumn { MayBeLevel: true } => true,
            ComputedProperty c => ReadsLevel(c.Value),
            Conditional c => ReadsLevel(c.Then) || ReadsLevel(c.Else),
            _ => false,
        };

        // property in [value, ...] / property not in [...] / property in {{variable}}; the caller has consumed in (or not,
        // with in current). On a variable set to All: an AllVariableCondition, left out of the query (see Leave).
        // leftExpansion: the length of the computed field definitions left names (see Bound).
        private Predicate ParseInList(TqlNode left, Token op, int leftExpansion)
        {
            var negated = op.Kind == TokenKind.Not;
            if (negated)
            {
                op = Advance();
            }

            var name = negated ? "not in" : "in";
            if (_clause == "having")
            {
                // A property of events is the error to report, whatever follows. (In order by, a property may be part of
                // a group key, such as if @Service in ['a'] then 'a' else 'b': the whole key is checked once read.)
                RequireAggregates(left, _clause, requireAggregate: false);
            }

            if (left is not Property property)
            {
                throw new TqlException(_clause is not null ? AggregateOperatorHint(left, name, _clause) : $"Put a property before {name} and a list after it, such as @Level {name} ['Error', 'Fatal'].", TextSpan.Between(left.Span, op.Span));
            }

            // After stats, a time bucket is no value to list (as in RequireValueOperand).
            if (StatsColumnIn(property) is { Type: ColumnType.Time })
            {
                RequireValueOperand(property);
            }

            if (_current.Kind == TokenKind.Variable)
            {
                var variable = Advance();
                var span = TextSpan.Between(left.Span, variable.Span);
                var (what, given) = Values(variable);
                RequireStandalone(variable);
                InList Bind(IReadOnlyList<string> values)
                {
                    var literals = values.SelectMany(v => Literals(v, property.Types(), variable.Span)).ToList();

                    // A computed field that is an expression is written out for each value.
                    Bound(literals, property is ComputedProperty { Alias: null } ? property.ToString()!.Length + leftExpansion : null, variable.Span);
                    return new InList(property, [.. literals.Select(l => ListValue(property, l))], negated, span);
                }

                return given is null
                    ? Leave(span, $"({property} {name} {what})", Shape(probe => Quantify(Bind([probe]))))
                    : Bind(given);
            }

            if (_current.Kind != TokenKind.LeftBracket)
            {
                throw Unexpected($"Expected '[' after {name}, such as @Level {name} ['Error', 'Fatal'] or @Level {name} {{{{level}}}}.");
            }

            var open = Advance();
            if (_current.Kind == TokenKind.RightBracket)
            {
                throw new TqlException("Empty list; put at least one value inside it.", TextSpan.Between(open.Span, _current.Span));
            }

            var values = new List<Literal>();
            do
            {
                if (values.Count == MaxListLength)
                {
                    throw new TqlException($"Too many values in the list (over {MaxListLength}).", _current.Span);
                }

                values.Add(ListValue(property, ParseListValue()));
            }
            while (TrySkip(TokenKind.Comma));

            if (_current.Kind != TokenKind.RightBracket)
            {
                throw _current.Kind == TokenKind.End
                    ? new TqlException("Missing ']' to close this '['.", open.Span)
                    : Unexpected("Expected a comma or ']'.");
            }

            var close = Advance();
            return new InList(property, values, negated, TextSpan.Between(left.Span, close.Span));
        }

        // A value of an in list, typed as it would be for property = value.
        private static Literal ListValue(Property property, Literal literal)
        {
            var value = Typed(property, ComparisonOperator.Equal, literal);
            if (property is ComputedProperty { Alias: null } field && value is not NullLiteral && (field.Types() & value.Types()) == 0)
            {
                throw new TqlException($"{field} is {Describe(field.Types())} and {value} is {Describe(value.Types())}, so they can't be compared.", value.Span);
            }

            return value;
        }

        private static string Ref(string name) => "{{" + name + "}}";

        // A variable's values (null: All), and its reference by the name it was given ({{env}} for {{Env}}: what prints,
        // so ifs and keys that name it in other cases print alike), checking it can be used here and is one of the
        // variables given.
        private (string Ref, IReadOnlyList<string>? Values) Values(Token variable)
        {
            var name = Ref(variable.Text);
            if (variables is null)
            {
                throw new TqlException($"Variables such as {name} can only be used in dashboard panel queries.", variable.Span);
            }

            if (!variables.TryGet(variable.Text, out var canonical, out var values))
            {
                throw new TqlException(
                    variables.Names.Count == 0
                        ? $"Unknown variable {name}: add it to the dashboard's variables."
                        : $"Unknown variable {name}; use one of {string.Join(", ", variables.Names.Select(Ref))}, or add it to the dashboard's variables.",
                    variable.Span);
            }

            return (Ref(canonical), values);
        }

        // A variable stands for its values on its own: not part of arithmetic after it (left of it, the comparison would
        // already have taken the arithmetic as its other side).
        private void RequireStandalone(Token variable)
        {
            if (InfixPrecedence(_current) is AdditivePrecedence or MultiplicativePrecedence)
            {
                throw new TqlException($"{Ref(variable.Text)} stands for its values on its own; it can't be part of arithmetic.", _current.Span);
            }
        }

        // left op {{variable}}: a comparison or text match of left with each of the variable's values; left out of the
        // query (Leave) when it is set to All, once it is one that some value makes (Shape). leftExpansion: the length of
        // the computed field definitions left names (see Bound).
        private Predicate BindVariable(TqlNode left, Token op, Token variable, int leftExpansion)
        {
            var (what, values) = Values(variable);
            RequireStandalone(variable);
            if (values is not null)
            {
                return BindValues(left, op, values, variable.Span, what, leftExpansion);
            }

            var symbol = TextOperator(op) is { } textOperator ? textOperator.Keyword() : Operator(op.Kind).Symbol();
            return Leave(
                TextSpan.Between(left.Span, variable.Span),
                $"({left} {symbol} {what})",
                Shape(probe => BindValues(left, op, [probe], variable.Span, what, leftExpansion)));
        }

        // Values standing in for any a variable could be given, to check the comparisons on one set to All: a number, a
        // boolean, a level, a date/time and a UUID (each also text, where the other side can hold text).
        private static readonly string[] Probes = ["0", "true", "Error", "2026-01-01T00:00:00Z", "00000000-0000-0000-0000-000000000000"];

        // The comparison on a variable set to All as it is with a value (bind): one that some value makes, among the
        // Probes, and in having, of aggregates (no property of events outside one; in order by that waits until the key
        // isn't a group key, see ParseOrderKey). None: the first one's error, as every value would get one. A probe adds
        // nothing to the query, so binding one isn't counted (Bound).
        private Predicate Shape(Func<string, Predicate> bind)
        {
            TqlException? first = null;
            _probing++;
            try
            {
                foreach (var probe in Probes)
                {
                    try
                    {
                        var shape = bind(probe);
                        if (_clause == "having")
                        {
                            RequireAggregates(shape, _clause, requireAggregate: false);
                        }

                        return shape;
                    }
                    catch (TqlException ex)
                    {
                        first ??= ex;
                    }
                }
            }
            finally
            {
                _probing--;
            }

            throw first!;
        }

        // left op each of values (at least one), the literals at valueSpan: = and the text operators match any of them,
        // != none of them; an ordering takes one. leftExpansion: the length of the computed field definitions left names.
        private Predicate BindValues(TqlNode left, Token op, IReadOnlyList<string> values, TextSpan valueSpan, string what, int leftExpansion = 0)
        {
            // A time bucket compares with no value, whatever the operator and however many values (Neon r5, Sol r6: say so).
            if (left is Operand bucket && StatsColumnIn(bucket) is { Type: ColumnType.Time })
            {
                throw TimeBucketUsed(bucket);
            }

            var span = TextSpan.Between(left.Span, valueSpan);
            var repeated = left.ToString()!.Length + leftExpansion;
            if (TextOperator(op) is { } textOperator)
            {
                var patterns = values.Select(v => new StringLiteral(v, valueSpan)).ToList();
                Bound(patterns, repeated, valueSpan);
                return Join([.. patterns.Select(p => Quantify(BindTextMatch(left, op, textOperator, p, _clause)))], any: true, span);
            }

            var comparison = Operator(op.Kind);
            var types = left is Operand operand ? operand.Types() : ValueTypes.Any;
            if (comparison.IsOrdering())
            {
                if (values.Count > 1)
                {
                    throw new TqlException(
                        $"{what} holds {values.Count} values; {comparison.Symbol()} compares with one. Use =, != or in to match several.",
                        valueSpan);
                }

                // A number where it reads as one and the other side can hold one; else text.
                Literal literal = (types & ValueTypes.Number) != 0 && Number(values[0], valueSpan) is { } number ? number : new StringLiteral(values[0], valueSpan);
                Bound([literal], null, valueSpan);
                return Quantify(BindComparison(left, op, literal));
            }

            var literals = values.SelectMany(v => Literals(v, types, valueSpan)).ToList();
            var list = literals.Count > 1 && left is Property;

            // An in list names a property once, but a computed field that is an expression is written out for each value.
            Bound(literals, !list || left is ComputedProperty { Alias: null } ? repeated : null, valueSpan);
            if (literals.Count == 1)
            {
                return Quantify(BindComparison(left, op, literals[0]));
            }

            if (list)
            {
                var property = (Property)left;
                return Quantify(new InList(property, [.. literals.Select(l => ListValue(property, l))], comparison == ComparisonOperator.NotEqual, span));
            }

            return Join([.. literals.Select(l => Quantify(BindComparison(left, op, l)))], any: comparison == ComparisonOperator.Equal, span);
        }

        // The literals a variable's value compares as with an operand of these types: a number where it reads as one
        // (TQL's number syntax, with an optional leading -) and the operand can hold one, true or false where it can hold
        // a boolean, and text where it can hold anything else (a date/time or UUID built-in takes text, as typed) or
        // nothing else fits.
        private static IEnumerable<Literal> Literals(string value, ValueTypes types, TextSpan span)
        {
            var number = (types & ValueTypes.Number) != 0 ? Number(value, span) : null;
            if (number is not null)
            {
                yield return number;
            }

            var boolean = (types & ValueTypes.Boolean) != 0 && value is "true" or "false";
            if (boolean)
            {
                yield return new BooleanLiteral(value == "true", span);
            }

            // Text where the operand can hold anything else, or nothing else fits (a boolean-only operand takes no text).
            if ((types & ~(ValueTypes.Number | ValueTypes.Boolean)) != 0 || (number is null && !boolean))
            {
                yield return new StringLiteral(value, span);
            }
        }

        // The value as a number literal, if it is exactly one written in TQL (500, -1.5, 1e3); else null.
        private static NumberLiteral? Number(string value, TextSpan span)
        {
            if (value.Length == 0 || value.Length > 64 || value.Trim().Length != value.Length)
            {
                return null;
            }

            var negative = value[0] == '-';
            try
            {
                var lexer = new TqlLexer(negative ? value[1..] : value);
                var token = lexer.Next();
                if (token.Kind != TokenKind.Number || token.Span.Start != 0 || lexer.Next().Kind != TokenKind.End)
                {
                    return null;
                }

                var literal = new NumberLiteral(token.Number, span) { Integer = token.Integer };
                return negative ? literal.Negate(span) : literal;
            }
            catch (TqlException)
            {
                return null;
            }
        }

        // The conditions (at least one) joined with or (any) or and (all), balanced: a list of n is log2(n) deep, as SQL
        // and as printed TQL (which a long chain would nest past MaxDepth).
        private static Predicate Join(IReadOnlyList<Predicate> conditions, bool any, TextSpan span)
        {
            if (conditions.Count == 0)
            {
                throw new InvalidOperationException("No conditions to join.");
            }

            if (conditions.Count == 1)
            {
                return conditions[0];
            }

            var half = conditions.Count / 2;
            var (left, right) = (Join([.. conditions.Take(half)], any, span), Join([.. conditions.Skip(half)], any, span));
            return any ? new OrPredicate(left, right, span) : new AndPredicate(left, right, span);
        }

        // Counts what binding these literals adds to the query: each value, and the other side again for each one when
        // the binding repeats it (repeated: its length, with the definitions of the computed fields it names, as SQL
        // writes them out each time; like, or a comparison joined with or); refuses past QueryVariables' MaxBoundValues
        // and MaxBoundLength, before building anything. Nothing while probing (Shape).
        private void Bound(IReadOnlyCollection<Literal> literals, int? repeated, TextSpan span)
        {
            if (_probing > 0)
            {
                return;
            }

            _boundValues += literals.Count;
            _boundLength += literals.Sum(l => l is StringLiteral s ? s.Value.Length : l.ToString()!.Length);
            if (repeated is { } length && literals.Count > 1)
            {
                _boundLength += literals.Count * length;
            }

            if (_boundValues > QueryVariables.MaxBoundValues || _boundLength > QueryVariables.MaxBoundLength)
            {
                throw new TqlException(
                    $"The variables' values make this query too large: they can add at most {QueryVariables.MaxBoundValues} values and {QueryVariables.MaxBoundLength} characters to one query, each value counted every time the query uses its variable. Choose fewer values, or use the variable fewer times.",
                    span);
            }
        }

        // A comparison on a variable set to All, left out of the query: as written (text, with the variable), and as it
        // is with a value (shape). In an order by key, its shape is checked once the key isn't a group key.
        private AllVariableCondition Leave(TextSpan span, string text, Predicate shape)
        {
            if (_clause == "order by")
            {
                _orderShapes?.Add(shape);
            }

            return new AllVariableCondition(text, shape, span);
        }

        // A where or having: none when it was only comparisons left out.
        private static Predicate? Kept(Predicate predicate) => predicate is AllVariableCondition ? null : predicate;

        // An ad-hoc filter: the text is one property; op and value as TqlParser.ParseFilterCondition takes them.
        public Predicate ParseFilterCondition(string op, string value)
        {
            Advance();
            var token = Advance();
            var property = token.Kind is TokenKind.Identifier or TokenKind.BuiltIn or TokenKind.Computed ? PropertyOf(token) : null;
            if (property is null || _current.Kind != TokenKind.End)
            {
                throw new TqlException("Enter one property, such as @Service, Http.Route or `http.method`.", new TextSpan(0, text.Length));
            }

            var opToken = op switch
            {
                "=" => new Token(TokenKind.Equal, property.Span),
                "!=" => new Token(TokenKind.NotEqual, property.Span),
                "<" => new Token(TokenKind.Less, property.Span),
                "<=" => new Token(TokenKind.LessOrEqual, property.Span),
                ">" => new Token(TokenKind.Greater, property.Span),
                ">=" => new Token(TokenKind.GreaterOrEqual, property.Span),
                "like" or "ci_contains" or "matches" or "search" => new Token(TokenKind.Identifier, property.Span, op),
                _ => throw new TqlException($"Choose one of {string.Join(", ", FilterOperators)}.", property.Span),
            };
            return BindValues(property, opToken, [value], property.Span, $"The value for {property}");
        }

        private Literal ParseListValue()
        {
            var token = Advance();
            switch (token.Kind)
            {
                case TokenKind.String:
                    return new StringLiteral(token.Text, token.Span);
                case TokenKind.Number:
                    return new NumberLiteral(token.Number, token.Span) { Integer = token.Integer };
                case TokenKind.Minus when _current.Kind == TokenKind.Number:
                    var number = Advance();
                    return new NumberLiteral(number.Number, number.Span) { Integer = number.Integer }.Negate(TextSpan.Between(token.Span, number.Span));
                case TokenKind.True or TokenKind.False:
                    return new BooleanLiteral(token.Kind == TokenKind.True, token.Span);
                case TokenKind.Null:
                    return new NullLiteral(token.Span);
                case TokenKind.End:
                    throw new TqlException("Query ends too early; expected a value.", token.Span);
                default:
                    throw Unexpected("A list holds values: quoted strings, numbers, true, false or null.", token);
            }
        }

        private TextMatch BindTextMatch(TqlNode left, Token opToken, TextMatchOperator op, TqlNode right, string? clause)
        {
            var name = op.Keyword();
            if (right is Predicate)
            {
                throw new TqlException("Expected a property or value here.", right.Span);
            }

            var span = TextSpan.Between(left.Span, right.Span);
            if (left is not Property property || right is not StringLiteral pattern)
            {
                if (clause is not null)
                {
                    throw new TqlException(AggregateOperatorHint(left, name, clause), span);
                }

                var example = op switch
                {
                    TextMatchOperator.Like => "'/api/%'",
                    TextMatchOperator.Matches => @"'^/api/v\d+/'",
                    TextMatchOperator.Search => "'card declined'",
                    _ => "'api'",
                };
                throw new TqlException($"Put a property before {name} and a quoted string after it, such as Path {name} {example}.", span);
            }

            if (Resolve(property) is BuiltInProperty builtIn && !builtIn.Field.IsText())
            {
                throw new TqlException($"{property} isn't text, so it can't be used with {name}.", opToken.Span);
            }

            if (Resolve(property) is ComputedProperty field && (field.Types() & ValueTypes.String) == 0)
            {
                throw new TqlException($"{field} is {Describe(field.Types())}, not text, so it can't be used with {name}.", opToken.Span);
            }

            if (op == TextMatchOperator.Matches)
            {
                CheckRegex(pattern);
            }
            else if (op == TextMatchOperator.Search)
            {
                CheckSearch(pattern);
            }

            return new TextMatch(property, op, pattern, span);
        }

        // Where character `index` of a string literal's value is in the query text (a doubled quote is one character).
        private static int SourceOffset(string source, TextSpan literal, int index)
        {
            var quote = source[literal.Start];
            var position = literal.Start + 1;
            for (var i = 0; i < index && position < literal.End - 1; i++)
            {
                position += source[position] == quote ? 2 : 1;
            }

            return position;
        }

        // @Name, or @Resource.key (the key is the rest of the path, dots included: resource keys are flat).
        private Property BuiltIn(Token token)
        {
            if (token.Text.Equals("Resource", StringComparison.OrdinalIgnoreCase))
            {
                return token.Path is { Count: > 0 } keys
                    ? new ResourceProperty(string.Join('.', keys), token.Span)
                    : throw new TqlException("Name a resource attribute, such as @Resource.service.version.", token.Span);
            }

            if (!Enum.TryParse<BuiltIn>(token.Text, ignoreCase: true, out var field) || !Enum.IsDefined(field) || !field.AppliesTo(target))
            {
                var names = Enum.GetValues<BuiltIn>().Where(f => f.AppliesTo(target)).Select(f => "@" + f);
                var what = target == TqlTarget.Spans ? "span" : target == TqlTarget.Metrics ? "metric" : "built-in";
                throw new TqlException(
                    $"Unknown {what} property @{token.Text}; use one of {string.Join(", ", names)} or @Resource.<key>.", token.Span);
            }

            return token.Path is { Count: > 0 }
                ? throw new TqlException($"@{field} has no keys; only @Resource.<key> does.", token.Span)
                : new BuiltInProperty(field, token.Span);
        }

        private static Predicate BindComparison(TqlNode left, Token opToken, TqlNode right)
        {
            if (right is Predicate)
            {
                throw new TqlException("Expected a property or value here.", right.Span);
            }

            if ((left as DurationLiteral ?? right as DurationLiteral) is { } duration)
            {
                throw DurationOnlyWithNow(duration.Span);
            }

            var op = Operator(opToken.Kind);
            var span = TextSpan.Between(left.Span, right.Span);

            // After a piped query's stats, a column of @Level orders by severity, as @Level does.
            if (op.IsOrdering() && (IsLevelColumn(left) || IsLevelColumn(right)))
            {
                var (column, other) = IsLevelColumn(left) ? (left, right) : (right, Flip(left, ref op));
                var level = other is StringLiteral name
                    ? BuiltInExtensions.LevelsBySeverity.FirstOrDefault(n => n.Equals(name.Value, StringComparison.OrdinalIgnoreCase))
                    : null;
                return level is not null
                    ? new ValueComparison((Operand)column, op, new StringLiteral(level, other.Span), span)
                    : throw new TqlException(
                        $"{column} {op.Symbol()} compares severity; use one of {string.Join(", ", BuiltInExtensions.LevelsBySeverity.Select(n => $"'{n}'"))}.",
                        other.Span);
            }

            // A computed field that is an expression compares as that expression does.
            if ((left, right) is (ComputedProperty { Alias: null }, Literal) or (Literal, ComputedProperty { Alias: null }))
            {
                return BindValueComparison((Operand)left, op, (Operand)right, opToken, span);
            }

            var (property, literal) = (left, right) switch
            {
                (Property p, Literal l) => (p, l),
                (Literal l, Property p) => (p, Flip(l, ref op)),
                (Literal, Literal) => throw new TqlException("Compare a property with a value, such as Elapsed > 500.", span),
                _ => (null, null),
            };

            if (property is null || literal is null)
            {
                return BindValueComparison((Operand)left, op, (Operand)right, opToken, span);
            }

            if (op.IsOrdering() && literal is NullLiteral or BooleanLiteral)
            {
                throw new TqlException($"{literal} can only be compared with = or !=.", opToken.Span);
            }

            return new Comparison(property, op, Typed(property, op, literal), span);
        }

        // A piped query's field that is a stats column of @Level (StatsColumn.Level).
        private static bool IsLevelColumn(TqlNode node) => StatsColumnIn(node) is { Level: true };

        // The column of the stats rows (or of a join) node is, through a piped query's fields of fields; else null.
        private static TableColumn? StatsColumnIn(TqlNode node)
        {
            while (node is ComputedProperty field)
            {
                node = field.Value;
            }

            return node as TableColumn;
        }

        // The condition an ArrayMatch tests on each element (the innermost, for an element of an element).
        private static TqlNode Unwrap(TqlNode node) => node is ArrayMatch match ? Unwrap(match.Condition) : node;

        // node, with op flipped: it compares from the other side.
        private static T Flip<T>(T node, ref ComparisonOperator op)
        {
            op = op.Flip();
            return node;
        }

        // Built-in columns have fixed types; attributes can hold any JSON value, so any literal goes.
        private static Literal Typed(Property property, ComparisonOperator op, Literal literal)
        {
            // A computed field that is a property is typed as that property.
            property = Resolve(property);
            if (literal is NowLiteral && property is not BuiltInProperty { Field: Query.BuiltIn.Timestamp })
            {
                throw NowOnlyWithTimestamp(literal.Span);
            }

            if (property is not BuiltInProperty builtIn || literal is NullLiteral)
            {
                return literal;
            }

            switch (builtIn.Field)
            {
                case Query.BuiltIn.Timestamp when literal is NowLiteral:
                    return literal;
                case Query.BuiltIn.Timestamp:
                    // A full date is required: time-only strings would otherwise take today's date.
                    return literal is StringLiteral s && IsoDate().IsMatch(s.Value) && DateTimeOffset.TryParse(
                            s.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var time)
                        ? new TimestampLiteral(time.ToUniversalTime(), s.Span) { Rounded = PastTicks().Matches(s.Value).Any(m => m.Groups[1].Value.Any(d => d != '0')) }
                        : throw new TqlException("Compare @Timestamp with a date/time string, such as '2026-12-03T10:00:00Z'.", literal.Span);
                case Query.BuiltIn.Id:
                    return literal is StringLiteral id && Guid.TryParse(id.Value, out var uuid)
                        ? new UuidLiteral(uuid, id.Span)
                        : throw new TqlException("Compare @Id with a UUID string, such as '0193a5c2-7d1e-7c3a-8f00-123456789abc'.", literal.Span);
                case Query.BuiltIn.EventType:
                    return literal is NumberLiteral
                        ? literal
                        : throw new TqlException("@EventType is a number; compare it with one, such as @EventType = 3735928559.", literal.Span);
                case Query.BuiltIn.Duration:
                    return literal is NumberLiteral
                        ? literal
                        : throw new TqlException("@Duration is in milliseconds; compare it with a number, such as @Duration > 500.", literal.Span);
                case Query.BuiltIn.Status or Query.BuiltIn.Kind when literal is StringLiteral named:
                    // Stored names are canonical; accept any case.
                    var names = builtIn.Field == Query.BuiltIn.Status ? BuiltInExtensions.SpanStatuses : BuiltInExtensions.SpanKinds;
                    var canonical = names.FirstOrDefault(n => n.Equals(named.Value, StringComparison.OrdinalIgnoreCase));
                    return canonical is null || op.IsOrdering() ? literal : new StringLiteral(canonical, named.Span);
                case Query.BuiltIn.Level when op.IsOrdering():
                    // Ordering compares severity, so the value must be a level that has one.
                    var level = literal is StringLiteral l
                        ? BuiltInExtensions.LevelsBySeverity.FirstOrDefault(n => n.Equals(l.Value, StringComparison.OrdinalIgnoreCase))
                        : null;
                    return level is not null
                        ? new StringLiteral(level, literal.Span)
                        : throw new TqlException(
                            $"@Level {op.Symbol()} compares severity; use one of {string.Join(", ", BuiltInExtensions.LevelsBySeverity.Select(n => $"'{n}'"))}.",
                            literal.Span);
                default:
                    return literal is StringLiteral
                        ? literal
                        : throw new TqlException($"{builtIn} is text; compare it with a quoted string.", literal.Span);
            }
        }

        private static ComparisonOperator Operator(TokenKind kind) => kind switch
        {
            TokenKind.Equal => ComparisonOperator.Equal,
            TokenKind.NotEqual => ComparisonOperator.NotEqual,
            TokenKind.Less => ComparisonOperator.LessThan,
            TokenKind.LessOrEqual => ComparisonOperator.LessThanOrEqual,
            TokenKind.Greater => ComparisonOperator.GreaterThan,
            TokenKind.GreaterOrEqual => ComparisonOperator.GreaterThanOrEqual,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };

        private int InfixPrecedence(Token token) => token.Kind switch
        {
            TokenKind.Or => OrPrecedence,
            TokenKind.And => AndPrecedence,
            TokenKind.Equal or TokenKind.NotEqual or TokenKind.Less or TokenKind.LessOrEqual
                or TokenKind.Greater or TokenKind.GreaterOrEqual => ComparisonPrecedence,
            TokenKind.Plus or TokenKind.Minus => AdditivePrecedence,
            TokenKind.Star or TokenKind.Slash or TokenKind.Percent => MultiplicativePrecedence,
            _ when TextOperator(token) is not null || IsWord(token, "in") => ComparisonPrecedence,
            TokenKind.Not when IsWord(_lexer.Peek(), "in") => ComparisonPrecedence, // not in
            _ => 0,
        };

        // like / ci_contains / matches / search / in are operators only after an operand, so attributes may still be named Like.
        private static TextMatchOperator? TextOperator(Token token) => token.Kind != TokenKind.Identifier ? null
            : token.Text.Equals("like", StringComparison.OrdinalIgnoreCase) ? TextMatchOperator.Like
            : token.Text.Equals("ci_contains", StringComparison.OrdinalIgnoreCase) ? TextMatchOperator.CiContains
            : token.Text.Equals("matches", StringComparison.OrdinalIgnoreCase) ? TextMatchOperator.Matches
            : token.Text.Equals("search", StringComparison.OrdinalIgnoreCase) ? TextMatchOperator.Search
            : null;

        // A string on its own is a message search.
        private Predicate RequirePredicate(TqlNode node) => node switch
        {
            Predicate predicate => predicate,
            // In having or order by, a property on its own: it's one of events.
            // (RequireAggregates always throws for a property; the cast only satisfies the type.)
            Property when _clause is not null => RequireAggregates(node, _clause) as Predicate ?? throw new InvalidOperationException(),
            StringLiteral text when _scope is { Events: not null } => throw new TqlException(
                "A string on its own searches event messages, and after stats the rows are groups; compare a column, such as count(*) > 10.",
                text.Span),
            StringLiteral text => new TextMatch(
                new BuiltInProperty(target != TqlTarget.Events ? Query.BuiltIn.Name : Query.BuiltIn.Message, text.Span),
                TextMatchOperator.CiContains, text, text.Span),

            // A time bucket on its own (t contains 'x'): it compares with nothing, so there's no comparison to suggest (Opus r6).
            Property bucket when StatsColumnIn(bucket) is { Type: ColumnType.Time } => throw TimeBucketUsed(bucket),
            _ => throw new TqlException(
                node is Property p ? $"Expected a comparison for {p}, such as {p} = 'value'."
                : _clause is not null ? "Expected a condition on aggregates, such as count(*) > 10."
                : "Expected a condition, such as Elapsed > 500.",
                node.Span),
        };

        private Token Advance()
        {
            var token = _current;
            _previous = token;
            _current = _lexer.Next();
            return token;
        }

        private TqlException Unexpected(string? hint = null) => Unexpected(hint, _current);

        private TqlException Unexpected(string? hint, Token token)
        {
            var what = token.Kind == TokenKind.End ? "end of query" : $"'{text.Substring(token.Span.Start, token.Span.Length)}'";
            return new TqlException(hint is null ? $"Unexpected {what}." : $"Unexpected {what}. {hint}", token.Span);
        }
    }
}
