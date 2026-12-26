using System.Globalization;

namespace TellTail.Query;

public static partial class TqlParser
{
    /// <summary>
    /// Most nodes a piped query takes as it runs (<see cref="TqlTree.Size"/>: each field counted at each use, as its
    /// definition is written out there).
    /// </summary>
    public const int MaxPipelineSize = 10_000;

    /// <summary>
    /// Most attribute reads a piped query makes as it runs (<see cref="TqlTree.Reads"/>: each field counted at each use):
    /// about as many as the longest <c>select</c> query can make, so fields used again and again can't make it heavier.
    /// </summary>
    public const int MaxPipelineReads = 512;

    /// <summary>Most columns a piped query's result has.</summary>
    public const int MaxColumns = 64;

    /// <summary>
    /// Most capturing groups in a <c>parse</c> stage's regular expression (the embedded store extracts groups 1 to 9 of a
    /// pattern, and wraps each pattern in a group of its own).
    /// </summary>
    public const int MaxParseGroups = 8;

    /// <summary>Most <c>stats</c> stages in a piped query (each after the first groups the rows of the one before).</summary>
    public const int MaxStats = 4;

    /// <summary>Most <c>join</c> stages in a piped query.</summary>
    public const int MaxJoins = 2;

    /// <summary>
    /// Most rows a <c>join</c> stage's query may give: past it the query fails (the store refuses it as too large), never
    /// joins only some of them.
    /// </summary>
    public const int MaxJoinRows = 100_000;

    /// <summary>The stages of a piped query, as written after <c>|</c>.</summary>
    public static readonly IReadOnlyList<string> PipeStages = ["where", "eval", "parse", "lookup", "join", "stats", "sort", "limit", "fields"];

    private const string StageHint = "Start each stage with where, eval, parse, lookup, join, stats, sort, limit or fields, such as | stats count(*) by @Service.";

    private sealed partial class Parser
    {
        // While a piped query's stages are parsed: the fields its names can name.
        private PipeScope? _scope;

        // While a column of stats is named by its text (StatsColumnOf): its aggregate is looked up, not written, so it may
        // be first() or last(), and its names may be of any scope before (see Scoped).
        private bool _naming;

        // The characters the query's lookups bind (see QueryLookups.MaxLength), and the rows bound of each table by key
        // column: a table looked up again by the same column sends the same rows (the same parameters), counted once.
        private long _lookupLength;
        private readonly Dictionary<(string Table, int Key), LookupRows> _lookupRows = [];

        // The fields in scope, by the text that names each (ComputedProperty.Local). Before stats, a field shadows the
        // attribute of its name (a name of one key); after it (Events: the scope stats read), the rows are its groups,
        // and only its columns (and fields made of them) can be named.
        private sealed class PipeScope(PipeScope? events)
        {
            public Dictionary<string, ComputedProperty> Fields { get; } = new(StringComparer.Ordinal);

            public PipeScope? Events { get; } = events;

            // After stats: the texts of its keys that are expressions without an as name (Bytes / 1024), which can't be
            // named (Bytes there is no column).
            public HashSet<string> Unnamed { get; } = new(StringComparer.Ordinal);

            // After stats: the scope each column named by its text was written in (an aggregate's, or that of the column a
            // key keeps), where the names in that text are what they meant.
            public Dictionary<string, PipeScope> Origins { get; } = new(StringComparer.Ordinal);

            // After stats: what a key that keeps a field of the rows before stands for (that field; null for a property of
            // the events), so a name of it means the same as the name of what it keeps.
            public Dictionary<string, ComputedProperty?> Kept { get; } = new(StringComparer.Ordinal);
        }

        // While a column is named by its text: what each name in it stands for, and how to bind it again in another scope.
        private List<(Func<PipeScope, ComputedProperty?> Rebind, ComputedProperty? Means)>? _bindings;

        // A property named in a piped query: the field of its name, if any; after stats, only a column.
        // While a column is named by its text, a name in it may be of a scope further back: a later stats keeps a column of
        // the stats before it as a key (by sum(Bytes)), and Bytes is a name of the events before that.
        private Property Scoped(Property property)
        {
            var text = property.ToString()!;
            var (field, means) = Bind(_scope!, property, text, _naming);
            _bindings?.Add((scope => Bind(scope, property, text, walk: true).Means, means));
            return field is null ? property : field with { Span = property.Span };
        }

        // The field a name binds in a scope (null: a property of the events), walking back through the scopes before if
        // asked, and what it stands for (a key kept of a field stands for that field).
        private (ComputedProperty? Field, ComputedProperty? Means) Bind(PipeScope scope, Property property, string text, bool walk)
        {
            for (var s = scope; ; s = s.Events)
            {
                if (s.Events is null)
                {
                    var field = property is AttributeProperty { Path.Count: 1 } && s.Fields.TryGetValue(text, out var f) ? f : null;
                    return (field, field);
                }

                if (s.Fields.TryGetValue(text, out var column))
                {
                    return (column, Means(s, text));
                }

                if (!walk)
                {
                    throw NotAColumn(text, property.Span);
                }
            }
        }

        private static ComputedProperty? Means(PipeScope scope, string name) =>
            scope.Kept.TryGetValue(name, out var kept) ? kept : scope.Fields.GetValueOrDefault(name);

        // What a column named by its text stands for, looked up from a scope back (null: no such column there).
        private static ComputedProperty? NamedIn(PipeScope scope, string text)
        {
            for (var s = scope; s.Events is not null; s = s.Events)
            {
                if (s.Fields.ContainsKey(text))
                {
                    return Means(s, text);
                }
            }

            return null;
        }

        private TqlException NotAColumn(string text, TextSpan span)
        {
            var scope = _scope!;
            var named = string.Join(", ", scope.Fields.Keys.Where(k => !scope.Unnamed.Contains(k)));
            var hint = scope.Unnamed.Count > 0 ? $" To name a key that is an expression, give it a name with as, such as by {scope.Unnamed.First()} as name." : "";
            return new($"{text} isn't a column of the rows stats gives; name one of {named}.{hint}", span);
        }

        // After stats: an aggregate or time bucket (read as the stats stage reads it) as the column stats gave it.
        private ComputedProperty StatsColumnOf(Token token, PipeScope events)
        {
            var rows = _scope;
            var naming = _naming;
            var outer = _bindings;
            var bindings = new List<(Func<PipeScope, ComputedProperty?> Rebind, ComputedProperty? Means)>();
            TqlNode node;
            _scope = events;
            _naming = true;
            _bindings = bindings;
            try
            {
                node = IsWord(token, "time") ? ParseTimeBucket(token) : ParseAggregateCall(token);
            }
            finally
            {
                _scope = rows;
                _naming = naming;
                _bindings = outer;
            }

            // A name within a name (sum(Bytes) in max(sum(Bytes))) may be a column of a scope further back, as Scoped finds;
            // the outermost is a column of these rows or no name.
            var text = node.ToString()!;
            var found = rows!;
            while (naming && !found.Fields.ContainsKey(text) && found.Events is { Events: not null } before)
            {
                found = before;
            }

            if (!found.Fields.TryGetValue(text, out var column))
            {
                throw NotAColumn(text, node.Span);
            }

            // Read here, a name in the text may be another field than where the column was written (a later column of the
            // same name), and so the text another column's: then the name is refused rather than read as that one.
            if (found.Origins.TryGetValue(text, out var origin) && origin != events && bindings.Any(b => !ReferenceEquals(b.Rebind(origin), b.Means)))
            {
                throw new TqlException(
                    $"{text} reads differently here than where its column was written: a name in it is another column here. Name that column with as in the stats that writes it, and use its name.",
                    node.Span);
            }

            outer?.Add((scope => NamedIn(scope, text), Means(found, text)));
            return column with { Span = node.Span };
        }

        public AggregateQuery ParsePipeline()
        {
            Advance();
            if (_current.Kind != TokenKind.Pipe && IsSelectQuery(text))
            {
                throw new TqlException(
                    "select queries can't be piped; write the aggregates as a stats stage, such as @Level = 'Error' | stats count(*) by @Service.",
                    _current.Span);
            }

            _scope = new PipeScope(null);
            var query = ParsePipedQuery(joined: null);

            // (A joined query is counted with the query it is in: what it reads, and the SQL it becomes, are this query's.)
            if (TqlTree.Size(query, recorded: true) is var size && size > MaxPipelineSize)
            {
                throw new TqlException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"This piped query is too large as it runs: {size:N0} terms, at most {MaxPipelineSize:N0} (a field counts its definition each time it is used). Use fields fewer times, or define them more simply."),
                    query.Span);
            }

            if (TqlTree.Reads(query, recorded: true) is var reads && reads > MaxPipelineReads)
            {
                throw new TqlException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"This piped query reads attributes too many times as it runs: {reads:N0}, at most {MaxPipelineReads:N0} (a field reads what its definition reads each time it is used). Use fields fewer times, or read fewer attributes."),
                    query.Span);
            }

            return query;
        }

        // A piped query's filter and stages, in the current scope (a new one), up to the end of the query, or for a join's
        // query (joined: the join's open parenthesis) up to the ')' that closes it, which is then current.
        private AggregateQuery ParsePipedQuery(Token? joined)
        {
            var first = _current;
            Predicate? filter = null;
            if (joined is { } open && _current.Kind is TokenKind.RightParen or TokenKind.End)
            {
                throw new TqlException(NoJoinedStats, TextSpan.Between(open.Span, _current.Span));
            }

            if (_current.Kind != TokenKind.Pipe)
            {
                if (joined is not null && IsWord(_current, "select") && _lexer.Peek() is { Kind: TokenKind.Identifier or TokenKind.BuiltIn } next && !IsOperatorWord(next))
                {
                    throw new TqlException(
                        "A joined query is piped, not a select: write its aggregates as a stats stage, such as join (@EventType = 'Deploy' | stats count(*) as deploys by @Service).",
                        _current.Span);
                }

                filter = Kept(RequirePredicate(ParseExpression(0)));
                if (_current.Kind != TokenKind.Pipe)
                {
                    throw _current.Kind == TokenKind.RightParen
                        ? joined is { } opened ? new TqlException(NoJoinedStats, TextSpan.Between(opened.Span, _current.Span)) : new TqlException("Unmatched ')'.", _current.Span)
                        : Unexpected("Join conditions with and/or, or start a stage with |.");
                }
            }

            var pipeline = new PipelineState();
            var end = joined is null ? "the end of the query" : "the ) that closes the joined query";
            while (_current.Kind == TokenKind.Pipe)
            {
                var bar = Advance();
                var keyword = Advance();
                if (keyword.Kind == TokenKind.Pipe)
                {
                    throw DoubleBar(TextSpan.Between(bar.Span, keyword.Span));
                }

                var stage = keyword.Kind == TokenKind.Identifier && keyword.Text[0] != '`' ? keyword.Text.ToLowerInvariant() : null;
                if (joined is not null && stage is "lookup" or "join")
                {
                    throw new TqlException("A joined query can't have a lookup or join of its own.", keyword.Span);
                }

                var parsed = stage switch
                {
                    "where" => ParseWhereStage(keyword, pipeline),
                    "eval" => ParseEvalStage(keyword, pipeline),
                    "parse" => ParseParseStage(keyword, pipeline),
                    "lookup" => ParseLookupStage(keyword, pipeline),
                    "join" => ParseJoinStage(keyword, pipeline),
                    "stats" => ParseStatsStage(keyword, pipeline),
                    "sort" => ParseSortStage(keyword, pipeline),
                    "limit" => ParseLimitStage(keyword, pipeline),
                    "fields" => ParseFieldsStage(keyword, pipeline),
                    _ => throw (keyword.Kind == TokenKind.End
                        ? new TqlException($"Query ends too early; expected a stage after |. {StageHint}", TextSpan.Between(bar.Span, keyword.Span))
                        : Unexpected(StageHint, keyword)),
                };

                if (_current.Kind is not (TokenKind.Pipe or TokenKind.End) && !(joined is not null && _current.Kind == TokenKind.RightParen))
                {
                    throw _current.Kind == TokenKind.RightParen
                        ? new TqlException("Unmatched ')'.", _current.Span)
                        : Unexpected($"Expected {(parsed.Next is { } next ? next + ", " : "")}| and the next stage, or {end}.");
                }

                if (parsed.Stage is { } added)
                {
                    pipeline.Stages.Add(added);
                }
            }

            if (joined is not null && _current.Kind == TokenKind.End)
            {
                throw new TqlException("Query ends too early; expected the ) that closes the joined query.", TextSpan.Between(joined.Value.Span, _previous.Span));
            }

            if (_current.Kind != (joined is null ? TokenKind.End : TokenKind.RightParen))
            {
                throw Unexpected($"Expected | and the next stage, or {end}.");
            }

            var span = TextSpan.Between(first.Span, _previous.Span);
            if (pipeline.Output.Count > MaxColumns)
            {
                throw new TqlException(
                    $"This piped query gives too many columns ({pipeline.Output.Count}, at most {MaxColumns}); choose some with fields, such as | fields @Timestamp, team.",
                    span);
            }

            var columns = pipeline.Output.Select(o => Column(o.Name, o.Value, pipeline)).ToList();
            return new AggregateQuery(pipeline.Aggregates, filter, pipeline.Keys, span)
            {
                Limit = pipeline.Limit,
                LimitSpan = pipeline.LimitSpan,
                Pipeline = new Pipeline(pipeline.Stages, columns, span),
            };
        }

        private const string NoJoinedStats = "A joined query needs a stats stage: join matches rows to its groups.";

        // What the stages so far have made: the stages, the result's columns (by name, in order), the first stats stage's
        // aggregates and keys, the stats stages' columns, and what a later stage may follow (in the part of the last stats,
        // if any: sort and limit are each part's own).
        private sealed class PipelineState
        {
            public List<PipeStage> Stages { get; } = [];

            // Events show their time, level and message, then the fields given them.
            public List<(string Name, Operand Value)> Output { get; set; } =
            [
                ("@Timestamp", new BuiltInProperty(Query.BuiltIn.Timestamp, default)),
                ("@Level", new BuiltInProperty(Query.BuiltIn.Level, default)),
                ("@Message", new BuiltInProperty(Query.BuiltIn.Message, default)),
            ];

            public List<Aggregate> Aggregates { get; } = [];

            public List<GroupKey> Keys { get; } = [];

            public bool Stats => StatsCount > 0;

            public int StatsCount { get; set; }

            // The stats columns so far (the next one's StatsColumn.Index), and the index of the last stats' first aggregate.
            public int StatsColumns { get; set; }

            public int FirstAggregate { get; set; }

            // The last stats' time key, if it has one: its column and its buckets' width.
            public (StatsColumn Column, TimeSpan Width)? TimeKey { get; set; }

            public bool Sorted { get; set; }

            public int? Limit { get; set; }

            public TextSpan? LimitSpan { get; set; }

            public int Lookups { get; set; }

            public int Joins { get; set; }

            // Sets the column of the name (in its place), or adds it.
            public void Set(string name, Operand value)
            {
                var at = Output.FindIndex(o => o.Name == name);
                if (at >= 0)
                {
                    Output[at] = (name, value);
                }
                else
                {
                    Output.Add((name, value));
                }
            }
        }

        // A stage as parsed (null when it does nothing: a where left out on a variable set to All), and what may follow
        // it but the next stage (for the error when something else does).
        private readonly record struct Parsed(PipeStage? Stage, string? Next);

        private Parsed ParseWhereStage(Token keyword, PipelineState pipeline)
        {
            if (pipeline.Limit is not null)
            {
                throw new TqlException("where can't follow limit: put it before limit, which keeps the first rows of those it leaves.", keyword.Span);
            }

            if (_current.Kind is TokenKind.End or TokenKind.Pipe)
            {
                throw new TqlException("Expected a condition after where, such as where Elapsed > 500.", keyword.Span);
            }

            var condition = Kept(RequirePredicate(ParseExpression(0)));
            return new(condition is null ? null : new WhereStage(condition, TextSpan.Between(keyword.Span, _previous.Span)), "and/or");
        }

        private Parsed ParseEvalStage(Token keyword, PipelineState pipeline)
        {
            var fields = new List<ComputedProperty>();
            do
            {
                var name = FieldName(Advance(), "eval", "eval kb = Bytes / 1024");
                Expect(TokenKind.Equal, $"Expected = after {TqlNames.Name(name.Name)}, such as eval kb = Bytes / 1024.");
                if (_current.Kind is TokenKind.End or TokenKind.Pipe)
                {
                    throw new TqlException("Expected a value after =, such as eval kb = Bytes / 1024.", _previous.Span);
                }

                var value = FieldValue(ParseExpression(0), "eval");
                fields.Add(Define(name.Name, value, name.Span, pipeline));
            }
            while (TrySkip(TokenKind.Comma));

            return new(new EvalStage(fields, TextSpan.Between(keyword.Span, _previous.Span)), "a comma");
        }

        private Parsed ParseParseStage(Token keyword, PipelineState pipeline)
        {
            const string Example = "parse @Message 'took (\\d+)ms' as ms";
            if (!StartsValue(_current))
            {
                throw _current.Kind is TokenKind.End or TokenKind.Pipe
                    ? new TqlException($"Expected the text to parse after parse, such as {Example}.", keyword.Span)
                    : Unexpected($"Expected the text to parse, such as {Example}.");
            }

            var source = RequireText(ParseExpression(ComparisonPrecedence), "parse");
            RequireNoElement(source);
            if (_current.Kind != TokenKind.String)
            {
                throw Unexpected($"Expected the regular expression, a string, such as {Example}.");
            }

            var token = Advance();
            var pattern = new StringLiteral(token.Text, token.Span);
            CheckRegex(pattern, extract: true);
            var groups = TqlRegex.CompileExtract(pattern.Value).Groups;
            if (groups > MaxParseGroups)
            {
                throw new TqlException(
                    $"parse takes a regular expression of at most {MaxParseGroups} capturing groups; this one has {groups}. Make the others non-capturing, such as (?:a|b).",
                    pattern.Span);
            }

            if (!IsWord(_current, "as"))
            {
                throw Unexpected($"Expected as and a name for {(groups > 1 ? "each capturing group" : groups == 1 ? "the capturing group" : "the match")}, such as {Example}.");
            }

            Advance();
            var names = new List<(string Name, TextSpan Span)>();
            do
            {
                names.Add(FieldName(Advance(), "parse", Example));
            }
            while (TrySkip(TokenKind.Comma));

            var wanted = Math.Max(groups, 1);
            if (names.Count != wanted)
            {
                throw new TqlException(
                    groups == 0
                        ? $"The regular expression has no capturing group, so parse gives one field, the match; name one."
                        : $"The regular expression has {groups} capturing group{(groups == 1 ? "" : "s")}; name {(groups == 1 ? "it" : "each, in order")} (a field per group).",
                    TextSpan.Between(names[0].Span, names[^1].Span));
            }

            // Each field is extract()'s (of its group), so it reads the same as one.
            var fields = names.Select((name, i) => Define(
                name.Name,
                new FunctionCall(TqlFunction.Extract, i == 0 ? [source, pattern] : [source, pattern, new NumberLiteral(i + 1, name.Span)], name.Span),
                name.Span,
                pipeline)).ToList();
            return new(new ParseStage(source, pattern, fields, TextSpan.Between(keyword.Span, _previous.Span)), "a comma");
        }

        private Parsed ParseLookupStage(Token keyword, PipelineState pipeline)
        {
            const string Example = "lookup owners on service = @Service";
            if (_scope!.Events is not null)
            {
                throw new TqlException("lookup gives events fields from a lookup table, so it goes before stats.", keyword.Span);
            }

            if (pipeline.Lookups == QueryLookups.MaxLookups)
            {
                throw new TqlException($"Too many lookup stages (over {QueryLookups.MaxLookups}).", keyword.Span);
            }

            var tableToken = Advance();
            var table = TableName(tableToken) ?? throw (tableToken.Kind is TokenKind.End or TokenKind.Pipe
                ? new TqlException($"Expected the lookup table's name after lookup, such as {Example}.", keyword.Span)
                : Unexpected($"Expected the lookup table's name (quote one with - in it: lookup `geo-ip` on ...), such as {Example}.", tableToken));
            if (!IsWord(_current, "on"))
            {
                throw Unexpected($"Expected on and the table's key column, such as {Example}.");
            }

            Advance();
            var columnToken = Advance();
            var keyColumn = TableName(columnToken) ?? throw Unexpected($"Expected the table's key column after on, such as {Example}.", columnToken);
            Expect(TokenKind.Equal, $"Expected = and the value to look up, such as {Example}.");
            if (!StartsValue(_current))
            {
                throw _current.Kind is TokenKind.End or TokenKind.Pipe
                    ? new TqlException($"Expected the value to look up after =, such as {Example}.", _previous.Span)
                    : Unexpected($"Expected the value to look up, such as {Example}.");
            }

            // A value that isn't text is looked up by its text (to_text), as it prints.
            var parsed = ParseExpression(ComparisonPrecedence);
            if (parsed is Literal || (parsed is Operand operand && !ReadsEvents(operand)))
            {
                throw new TqlException("lookup looks up a value of each event, such as @Service; this one is the same for all of them.", parsed.Span);
            }

            var value = AsText(
                parsed as Operand ?? throw new TqlException($"lookup looks up a value, not a condition, such as {Example}.", parsed.Span),
                $"lookup looks up a number, text or an attribute, such as {Example}.");
            RequireNoElement(value);

            // ci: the key compared ignoring case, as ci_contains does.
            var ignoreCase = IsWord(_current, "ci");
            if (ignoreCase)
            {
                Advance();
            }

            var span = TextSpan.Between(keyword.Span, _previous.Span);
            var join = pipeline.Lookups++;
            var found = lookups?.Find(table);
            if (lookups is null || (found is null && lookups is { Checking: true, Complete: false }))
            {
                // Checked only (see ParseAggregate): the table's columns aren't known, and any field defined before may be
                // one of them after it. Those are read as attributes after it (any value), so the check refuses nothing the
                // table could make right; a field of a built-in stays one (a column of that name is rarely meant), unless
                // the query is checked again because it didn't parse so (see ParseAggregate).
                foreach (var field in _scope!.Fields.ToList())
                {
                    if (field.Value.Alias is not BuiltInProperty || forgetsBuiltIns)
                    {
                        _scope.Fields.Remove(field.Key);
                    }
                    else
                    {
                        KeptBuiltIns = true;
                    }
                }

                return new(new LookupStage(table, keyColumn, value, [], null, join, span) { IgnoreCase = ignoreCase }, null);
            }

            if (found is null)
            {
                throw new TqlException($"There's no lookup table named {table}.", tableToken.Span);
            }

            if (lookups.Checking && found is { Rows: null, TooLarge: false })
            {
                // Checked with the table's columns (see QueryLookups.ForChecking): its fields as they run, no rows.
                var at = found.Columns.ToList().IndexOf(keyColumn);
                if (at < 0)
                {
                    throw new TqlException($"Lookup table {table} has no column {keyColumn}; its columns are {string.Join(", ", found.Columns)}.", columnToken.Span);
                }

                var columns = found.Columns.Where((_, i) => i != at)
                    .Select((column, i) => Define(column, new LookupColumn(join, i, column, span), span, pipeline))
                    .ToList();
                return new(new LookupStage(table, keyColumn, value, columns, null, join, span) { IgnoreCase = ignoreCase }, null);
            }

            if (found.Rows is null && found.Count <= QueryLookups.MaxRows)
            {
                // Described only, too large in bytes (see QueryLookups.MaxTableBytes).
                throw new TqlException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Lookup table {table} is too large for a query to look up: {(found.Bytes + 1023) / 1024:N0} KB, at most {QueryLookups.MaxTableBytes / 1024:N0} KB."),
                    tableToken.Span);
            }

            if (found.Rows is null || found.Count > QueryLookups.MaxRows)
            {
                // Its rows given (read as the table grew, say): more than a query looks up, however many.
                var count = found.Rows is null ? found.Count.ToString("N0", CultureInfo.InvariantCulture) : "more than " + QueryLookups.MaxRows.ToString("N0", CultureInfo.InvariantCulture);
                throw new TqlException(
                    string.Create(CultureInfo.InvariantCulture, $"Lookup table {table} has {count} rows; a query can look up a table of at most {QueryLookups.MaxRows:N0}."),
                    tableToken.Span);
            }

            var key = found.Columns.ToList().IndexOf(keyColumn);
            if (key < 0)
            {
                throw new TqlException($"Lookup table {table} has no column {keyColumn}; its columns are {string.Join(", ", found.Columns)}.", columnToken.Span);
            }

            // (Bound only up to what the query has left to send: past it, no more rows are written out.)
            if (!_lookupRows.TryGetValue((table, key), out var rows))
            {
                rows = _lookupRows[(table, key)] = QueryLookups.Bind(found, key, table, tableToken.Span, QueryLookups.MaxLength - _lookupLength);
                _lookupLength += rows.Length;
            }

            if (_lookupLength > QueryLookups.MaxLength)
            {
                throw new TqlException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"The lookup tables of this query are too large to send with it (over {QueryLookups.MaxLength / 1024:N0} KB as sent, URL-encoded: often three times their size as CSV or more). Look up smaller tables."),
                    tableToken.Span);
            }

            var fields = rows.Columns
                .Select((column, i) => Define(column, new LookupColumn(join, i, column, span), span, pipeline))
                .ToList();
            return new(new LookupStage(table, keyColumn, value, fields, rows, join, span) { IgnoreCase = ignoreCase }, null);
        }

        private Parsed ParseJoinStage(Token keyword, PipelineState pipeline)
        {
            const string Example = "join (@EventType = 'Deploy' | stats count(*) as deploys by @Service) on @Service";
            if (pipeline.Limit is not null)
            {
                throw new TqlException("join can't follow limit: join the rows, then limit them.", keyword.Span);
            }

            if (pipeline.Joins == MaxJoins)
            {
                throw new TqlException($"Too many join stages (over {MaxJoins}).", keyword.Span);
            }

            // left (the default): rows no row matches stay, their joined fields null; inner: they're left out.
            var inner = false;
            if (IsWord(_current, "left") || IsWord(_current, "inner"))
            {
                inner = IsWord(Advance(), "inner");
            }

            if (_current.Kind != TokenKind.LeftParen)
            {
                throw _current.Kind is TokenKind.End or TokenKind.Pipe
                    ? new TqlException($"Expected the query to join, in parentheses, such as {Example}.", _previous.Span)
                    : Unexpected($"Expected ( and the query to join, such as {Example}.");
            }

            // The joined query, in a scope of its own: it names the events' properties, never the fields of these rows.
            var open = Advance();
            var rows = _scope!;
            AggregateQuery query;
            PipeScope joinedRows;
            _scope = new PipeScope(null);
            try
            {
                query = ParsePipedQuery(open);
                joinedRows = _scope;
            }
            finally
            {
                _scope = rows;
            }

            var close = Advance();
            var joined = query.Pipeline!;
            var last = joined.StatsStages.LastOrDefault() ?? throw new TqlException(NoJoinedStats, TextSpan.Between(open.Span, close.Span));

            // The key (of the last stats) a column of the joined rows holds, if any (by its own name, or a field of it).
            int? KeyOf(PipelineColumn column) =>
                Unaliased(column.Value) is StatsColumn { Index: var index } && index >= last.Index && index < last.Index + last.Keys.Count ? index : null;
            string KeyName(int index) => last.KeyNames[index - last.Index] is { } name ? TqlNames.Name(name) : last.Keys[index - last.Index].ToString()!;

            var keys = new List<JoinKey>();
            var matched = new Dictionary<int, int>(); // key → the column that matches it
            if (IsWord(_current, "on"))
            {
                var on = Advance();
                if (last.Keys.Count == 0)
                {
                    throw new TqlException("The joined query's stats has no keys (no by), so its one row joins every row: leave out on.", on.Span);
                }

                do
                {
                    keys.Add(ParseJoinKey(joined, joinedRows, KeyOf, matched, last, KeyName, Example));
                }
                while (TrySkip(TokenKind.Comma));
            }

            if (last.Keys.Count > 0 && Enumerable.Range(last.Index, last.Keys.Count).FirstOrDefault(k => !matched.ContainsKey(k), -1) is var missing and >= 0)
            {
                // A key that is an expression has no name but an as name (Opus r1).
                var unnamed = last.KeyNames[missing - last.Index] is null && last.Keys[missing - last.Index] is ExpressionGroup { Expression: not ComputedProperty };
                // A key the joined query's fields leave out can't be matched (Opus r2).
                var dropped = !joined.Columns.Any(c => KeyOf(c) == missing);
                throw new TqlException(
                    dropped ? Dropped(KeyName(missing))
                    : unnamed
                        ? $"join matches on all the keys of the joined query's stats: name {KeyName(missing)} with as there, and list it in on."
                        : $"join matches on all the keys of the joined query's stats: add {KeyName(missing)}, or drop it from by.",
                    keys.Count > 0 ? TextSpan.Between(keys[0].Span, keys[^1].Span) : TextSpan.Between(keyword.Span, close.Span));
            }

            // Every other column of the joined rows: a field of these rows, of its name.
            var span = TextSpan.Between(keyword.Span, _previous.Span);
            var join = pipeline.Joins++;
            var fields = new List<ComputedProperty>();
            var values = new List<Operand>();
            for (var i = 0; i < joined.Columns.Count; i++)
            {
                if (matched.ContainsValue(i))
                {
                    continue;
                }

                var column = joined.Columns[i];

                // Another name of a key matched by one of its names (@Service beside its eval name svc): a field only if it
                // can be one, else left out, as the rows have its value already (Opus r4).
                if ((PlainName(column.Name) is null || ListedBare(joined, column)) && KeyOf(column) is { } held && matched.ContainsKey(held))
                {
                    continue;
                }

                var name = PlainName(column.Name)
                    ?? throw new TqlException($"Name {column.Name} with as to join it.", TextSpan.Between(open.Span, close.Span));
                if (_scope!.Fields.ContainsKey(column.Name))
                {
                    throw new TqlException($"The rows already have {column.Name}; name the joined column otherwise with as.", TextSpan.Between(open.Span, close.Span));
                }

                // A column of @Level (or that may hold a level) orders as it did there.
                var table = StatsColumnIn(column.Value);
                var value = new JoinColumn(join, fields.Count, column.Type, column.Name, span)
                {
                    Level = table?.Level ?? false,
                    MayBeLevel = table?.MayBeLevel ?? ReadsLevel(column.Value),
                    Of = column.Of,
                    Width = column.Type == ColumnType.Time ? BucketWidth(joined, column.Value) : null,
                };
                fields.Add(Define(name, value, span, pipeline));
                values.Add(column.Value);
            }

            return new(new JoinStage(inner, query, keys, fields, values, join, span), keys.Count > 0 ? "a comma" : last.Keys.Count > 0 ? "on" : null);
        }

        // name [= value]: a key of the joined query's last stats (named as its rows name it), and the value of these rows it
        // matches (name alone: the rows' own of that name).
        private JoinKey ParseJoinKey(
            Pipeline joined, PipeScope joinedRows, Func<PipelineColumn, int?> keyOf, Dictionary<int, int> matched, StatsStage last,
            Func<int, string> keyName, string example)
        {
            var start = _current;
            if (!StartsValue(_current))
            {
                throw _current.Kind is TokenKind.End or TokenKind.Pipe
                    ? new TqlException($"Expected a key of the joined query after on, such as {example}.", _previous.Span)
                    : Unexpected($"Expected a key of the joined query, such as {example}.");
            }

            var keys = string.Join(", ", Enumerable.Range(last.Index, last.Keys.Count).Select(keyName));
            var rows = _scope;
            TqlNode named;
            _scope = joinedRows;
            try
            {
                named = ParseExpression(ComparisonPrecedence);
            }
            finally
            {
                _scope = rows;
            }

            var at = named is ComputedProperty { Local: { } local } ? FindColumn(joined, local) : -1;
            if (at < 0 && Enumerable.Range(last.Index, last.Keys.Count).FirstOrDefault(k => keyName(k) == TextOf(named) && !joined.Columns.Any(c => keyOf(c) == k), -1) is var dropped and >= 0)
            {
                throw new TqlException(Dropped(keyName(dropped)), named.Span);
            }

            if (at < 0)
            {
                throw new TqlException($"{TextOf(named)} isn't a column of the joined query; join on its stats' keys: {keys}.", named.Span);
            }

            var column = joined.Columns[at];
            if (keyOf(column) is not { } key)
            {
                throw new TqlException($"{column.Name} isn't a key of the joined query's stats; join on its keys: {keys}.", named.Span);
            }

            if (!matched.TryAdd(key, at))
            {
                throw new TqlException($"{keyName(key)} is matched twice; join matches on each key of the joined query's stats once.", named.Span);
            }

            // The value of these rows: after =, or (on name alone) the name read again here.
            var written = TrySkip(TokenKind.Equal);
            if (written && !StartsValue(_current))
            {
                throw _current.Kind is TokenKind.End or TokenKind.Pipe
                    ? new TqlException($"Expected the value to match after =, such as {example}.", _previous.Span)
                    : Unexpected($"Expected the value to match, such as {example}.");
            }

            if (!written)
            {
                _lexer.Reset(start.Span.Start);
                _current = _lexer.Next();
            }

            TqlNode parsed;
            try
            {
                parsed = ParseExpression(ComparisonPrecedence);
            }
            catch (TqlException) when (!written && column.Type == ColumnType.Time)
            {
                // on time(1h) where these rows have no time(1h) (before stats): what to match it on instead (Opus r1).
                throw new TqlException(
                    $"{column.Name} is a time: join it on a time of these rows, such as on {column.Name} = @Timestamp.",
                    TextSpan.Between(start.Span, _previous.Span));
            }

            if (parsed is not Operand value)
            {
                throw new TqlException($"join matches a value, not a condition, such as {example}.", parsed.Span);
            }

            if (value is Literal || !ReadsEvents(value))
            {
                throw new TqlException("join matches a value of each row, such as @Service; this one is the same for all of them.", value.Span);
            }

            RequireNoElement(value);
            var span = TextSpan.Between(start.Span, _previous.Span);

            // Times match times (the same instant); anything else matches by its text.
            var time = column.Type == ColumnType.Time;
            if (time != IsTime(value))
            {
                throw new TqlException(
                    time
                        ? $"{column.Name} is a time: join it on a time, such as @Timestamp or a time(...) column of stats."
                        : $"{value.ToColumnText()} is a time: join it on a time(...) key of the joined query.",
                    value.Span);
            }

            const string Textable = "join matches a number, text or an attribute, such as @Service.";
            var joinKey = time
                ? new JoinKey(column.Name, column.Value, value, !written, span)
                : new JoinKey(column.Name, AsText(column.Value, Textable), AsText(value, Textable), !written, span);
            return joinKey with { Reference = (ComputedProperty)named };
        }

        // A column a fields stage lists without as (fields s, s as t): the key again under its own name, not a name given it.
        // (Printed to parse again, one named by its text can read as a plain name: fields column_1.)
        private static bool ListedBare(Pipeline pipeline, PipelineColumn column) =>
            pipeline.Stages.OfType<FieldsStage>().Any(f => f.Fields.Where((_, i) => !f.Named[i]).Any(field => ReferenceEquals(field, column.Value)));

        private static string Dropped(string key) => $"The joined query's fields leave out its key {key}: keep it in fields to join on it.";

        private static int FindColumn(Pipeline pipeline, string name)
        {
            for (var i = 0; i < pipeline.Columns.Count; i++)
            {
                if (pipeline.Columns[i].Name == name)
                {
                    return i;
                }
            }

            return -1;
        }

        private static string TextOf(TqlNode node) => node is Operand operand ? operand.ToColumnText() : node.ToString()!;

        // Whether the value is a time: @Timestamp, or a time column of stats rows (a time(...) key).
        private static bool IsTime(Operand value) =>
            Unaliased(value) is BuiltInProperty { Field: Query.BuiltIn.Timestamp } or TableColumn { Type: ColumnType.Time };

        // The width of the buckets a time column of a piped query's stats rows holds: its time(w) key's, or (a key of a time
        // column of the stats before) that column's; null for another time.
        private static TimeSpan? BucketWidth(Pipeline pipeline, Operand value)
        {
            switch (Unaliased(value))
            {
                case JoinColumn join:
                    return join.Width;
                case StatsColumn column:
                    var stats = pipeline.StatsStages.LastOrDefault(s => s.Index <= column.Index);
                    if (stats is null || column.Index - stats.Index >= stats.Keys.Count)
                    {
                        return null;
                    }

                    return stats.Keys[column.Index - stats.Index] switch
                    {
                        TimeBucket bucket => bucket.Width,
                        PropertyGroup { Property: var key } => BucketWidth(pipeline, key),
                        ExpressionGroup { Expression: var key } => BucketWidth(pipeline, key),
                        _ => null,
                    };
                default:
                    return null;
            }
        }

        // What a piped query's field stands for, through the fields it names.
        private static Operand Unaliased(Operand operand)
        {
            while (operand is ComputedProperty { Local: not null } field)
            {
                operand = field.Value;
            }

            return operand;
        }

        // A column's name as a field's (one key, bare or quoted with backticks, as eval and as take), else null.
        private static string? PlainName(string name)
        {
            try
            {
                var lexer = new TqlLexer(name);
                return lexer.Next() is { Kind: TokenKind.Identifier, Elements: null, Path: [var key] } && key.Length > 0 && lexer.Next().Kind == TokenKind.End
                    ? key
                    : null;
            }
            catch (TqlException)
            {
                return null;
            }
        }

        private Parsed ParseStatsStage(Token keyword, PipelineState pipeline)
        {
            if (pipeline.StatsCount == MaxStats)
            {
                throw new TqlException($"Too many stats stages (over {MaxStats}).", keyword.Span);
            }

            // After a stats, a sort or limit is of its rows (a part's own; see Pipeline.Parts), which a later stats groups.
            if (!pipeline.Stats && (pipeline.Sorted || pipeline.Limit is not null))
            {
                throw new TqlException("stats can't follow sort or limit: it groups all the events; sort and limit its rows after it.", keyword.Span);
            }

            if (_current.Kind is TokenKind.End or TokenKind.Pipe)
            {
                throw new TqlException("Expected an aggregate after stats, such as stats count(*) by @Service.", keyword.Span);
            }

            var aggregates = new List<Aggregate>();
            var aggregateNames = new List<string?>();
            do
            {
                if (aggregates.Count == MaxAggregates)
                {
                    throw new TqlException($"Too many aggregates (over {MaxAggregates}).", _current.Span);
                }

                aggregates.Add(ParseAggregateCall());
                aggregateNames.Add(As("stats count(*) as events"));
            }
            while (TrySkip(TokenKind.Comma));

            var keys = new List<GroupKey>();
            var keyNames = new List<string?>();
            if (IsWord(_current, "by"))
            {
                Advance();
                do
                {
                    if (keys.Count == MaxGroupKeys)
                    {
                        throw new TqlException($"Too many stats keys (over {MaxGroupKeys}).", _current.Span);
                    }

                    var key = ParseGroupKey();
                    if (_scope!.Events is not null)
                    {
                        key = RowsKey(key, pipeline);
                    }

                    if (key.Type == ColumnType.Time && keys.Any(k => k.Type == ColumnType.Time))
                    {
                        throw new TqlException("Group by one time(...) only.", key.Span);
                    }

                    keys.Add(key);
                    keyNames.Add(As("stats count(*) by @Service as service"));
                }
                while (TrySkip(TokenKind.Comma));
            }

            // The rows: a column per key then per aggregate (numbered on from the columns of the stats before), named by its
            // as name or its text.
            var rows = new PipeScope(_scope);
            var output = new List<(string Name, Operand Value)>();
            var nodes = keys.Cast<TqlNode>().Concat(aggregates).ToList();
            var names = keyNames.Concat(aggregateNames).ToList();
            var start = pipeline.StatsColumns;
            (StatsColumn Column, TimeSpan Width)? timeKey = null;
            for (var i = 0; i < nodes.Count; i++)
            {
                var name = names[i] is { } given ? TqlNames.Name(given) : nodes[i].ToString()!;
                var type = nodes[i] is GroupKey g ? g.Type : ((Aggregate)nodes[i]).Type;
                if (rows.Fields.ContainsKey(name))
                {
                    throw new TqlException($"{name} is listed twice; name one with as.", nodes[i].Span);
                }

                if (names[i] is null && nodes[i] is ExpressionGroup)
                {
                    rows.Unnamed.Add(name);
                }

                // A key of @Level (or of a column of it), or its first or last; else one that may hold a level (an if that
                // can give it).
                var held = nodes[i] switch
                {
                    PropertyGroup { Property: var key } => key,
                    ExpressionGroup { Expression: var expression } => expression,
                    Aggregate { Function: AggregateFunction.First or AggregateFunction.Last, Argument: { } argument } => argument,
                    _ => null,
                };
                var level = held is Property p && (Resolve(p) is BuiltInProperty { Field: Query.BuiltIn.Level } || IsLevelColumn(p));

                // A time key says its buckets' width (charts read it): time(w), a joined time column (its joined query's, Sol r2),
                // or a time column of the stats before (whose buckets it keeps) as its time(w).
                var width = nodes[i] switch
                {
                    TimeBucket bucket => bucket.Width,
                    PropertyGroup { Property: var key } when Unaliased(key) is JoinColumn { Width: { } joinedWidth } => joinedWidth,
                    ExpressionGroup { Expression: var key } when Unaliased(key) is JoinColumn { Width: { } joinedWidth } => joinedWidth,
                    GroupKey { Type: ColumnType.Time } => pipeline.TimeKey?.Width,
                    _ => (TimeSpan?)null,
                };
                var text = width is { } w ? new TimeBucket(w, default).ToString() : nodes[i].ToString()!;
                var column = new StatsColumn(start + i, type, name, nodes[i].Span)
                {
                    Level = level,
                    MayBeLevel = !level && held is not null && ReadsLevel(held),
                    Of = name == text ? null : text,
                };
                var byText = names[i] is null || name == nodes[i].ToString();
                rows.Fields[name] = new ComputedProperty(names[i] ?? name, column, nodes[i].Span)
                {
                    Local = name,
                    Nodes = 1,
                    Written = byText && names[i] is null ? nodes[i] : null,
                };
                if (byText)
                {
                    // Named by its text (or an as of the same name): an aggregate's names mean what they do here; a key that
                    // keeps a field of the rows before stands for it, and its text means what it did where that was written.
                    switch (nodes[i])
                    {
                        case Aggregate:
                            rows.Origins[name] = _scope!;
                            break;
                        case PropertyGroup { Property: var kept }:
                            rows.Kept[name] = kept is ComputedProperty ? Means(_scope!, name) : null;
                            if (_scope!.Origins.TryGetValue(name, out var origin))
                            {
                                rows.Origins[name] = origin;
                            }

                            break;
                    }
                }

                output.Add((name, rows.Fields[name]));
                if (width is { } time)
                {
                    timeKey = (column, time);
                }
            }

            if (!pipeline.Stats)
            {
                pipeline.Aggregates.AddRange(aggregates);
                pipeline.Keys.AddRange(keys);
            }

            // A new part: its rows aren't sorted or limited yet.
            pipeline.StatsCount++;
            pipeline.StatsColumns = start + nodes.Count;
            pipeline.FirstAggregate = start + keys.Count;
            pipeline.TimeKey = timeKey;
            pipeline.Sorted = false;
            pipeline.Limit = null;
            pipeline.LimitSpan = null;
            pipeline.Output = output;
            _scope = rows;
            return new(
                new StatsStage(aggregates, aggregateNames, keys, keyNames, TextSpan.Between(keyword.Span, _previous.Span)) { Index = start },
                keys.Count > 0 ? "a comma" : "a comma, by");
        }

        // A key of a later stats (of the rows of the one before): time(w) buckets that one's time column again, w a whole
        // number of its buckets; any other key is a value of its rows, as after it.
        private static GroupKey RowsKey(GroupKey key, PipelineState pipeline)
        {
            if (key is not TimeBucket bucket)
            {
                return key;
            }

            if (pipeline.TimeKey is not { } before)
            {
                throw new TqlException("time() needs a time column: the stats before didn't group by time(...).", key.Span);
            }

            if (bucket.Width.Ticks % before.Width.Ticks != 0)
            {
                throw new TqlException($"{bucket} isn't a whole number of the {new TimeBucket(before.Width, default)} buckets before it.", key.Span);
            }

            return bucket with { Column = before.Column };
        }

        private Parsed ParseSortStage(Token keyword, PipelineState pipeline)
        {
            const string Example = "sort count(*) desc";
            if (pipeline.Limit is not null)
            {
                throw new TqlException("sort can't follow limit: sort the rows, then limit them.", keyword.Span);
            }

            var keys = new List<OrderKey>();
            do
            {
                if (keys.Count == MaxOrderKeys)
                {
                    throw new TqlException($"Too many sort keys (over {MaxOrderKeys}).", _current.Span);
                }

                if (!StartsValue(_current))
                {
                    throw _current.Kind is TokenKind.End or TokenKind.Pipe
                        ? new TqlException($"Expected a value to sort by, such as {Example}.", _previous.Span)
                        : Unexpected($"Expected a value to sort by, such as {Example}.");
                }

                var start = _current;
                var node = ParseExpression(ComparisonPrecedence);
                if (node is not Operand value || node is Literal)
                {
                    throw new TqlException($"sort takes a value of the rows, such as {Example}.", node.Span);
                }

                RequireNoElement(value);
                if (value.Types() is ValueTypes.Boolean or ValueTypes.None)
                {
                    throw new TqlException($"sort takes a number, text, a time or a property; this is {Describe(value.Types())}.", value.Span);
                }

                if (value is not Property && value.Types() == ValueTypes.Any)
                {
                    throw UnknownType(value); // an if of attributes: sorted as text, a number would be null
                }

                var descending = false;
                if (IsWord(_current, "desc") || IsWord(_current, "asc"))
                {
                    descending = IsWord(Advance(), "desc");
                }

                keys.Add(new OrderKey(value, descending, TextSpan.Between(start.Span, _previous.Span)));
            }
            while (TrySkip(TokenKind.Comma));

            pipeline.Sorted = true;
            return new(new SortStage(keys, TextSpan.Between(keyword.Span, _previous.Span)), IsWord(_previous, "asc") || IsWord(_previous, "desc") ? "a comma" : "asc, desc, a comma");
        }

        private Parsed ParseLimitStage(Token keyword, PipelineState pipeline)
        {
            var count = Advance();
            if (count.Kind != TokenKind.Number || count.Number is < 1 or > MaxLimit || count.Number != Math.Floor(count.Number))
            {
                throw count.Kind is TokenKind.End or TokenKind.Pipe
                    ? new TqlException("Expected a number of rows after limit, such as limit 10.", keyword.Span)
                    : new TqlException($"limit takes a whole number of rows from 1 to {MaxLimit}, such as limit 10.", count.Span);
            }

            var span = TextSpan.Between(keyword.Span, count.Span);
            if (pipeline.Limit is null || count.Number < pipeline.Limit)
            {
                pipeline.Limit = (int)count.Number;
                pipeline.LimitSpan = span;
            }

            return new(new LimitStage((int)count.Number, span), null);
        }

        private Parsed ParseFieldsStage(Token keyword, PipelineState pipeline)
        {
            const string Example = "fields @Timestamp, Bytes / 1024 as kb";
            var fields = new List<ComputedProperty>();
            var named = new List<bool>();
            var output = new List<(string Name, Operand Value)>();
            do
            {
                if (output.Count == MaxColumns)
                {
                    throw new TqlException($"Too many columns (over {MaxColumns}).", _current.Span);
                }

                if (!StartsValue(_current))
                {
                    throw _current.Kind is TokenKind.End or TokenKind.Pipe
                        ? new TqlException($"Expected a value after fields, such as {Example}.", _previous.Span)
                        : Unexpected($"Expected a value, such as {Example}.");
                }

                var value = FieldValue(ParseExpression(ComparisonPrecedence), "fields");
                var name = As(Example);
                var text = name is null ? value.ToColumnText() : TqlNames.Name(name);
                if (output.Any(o => o.Name == text))
                {
                    throw new TqlException($"{text} is listed twice; name one with as.", value.Span);
                }

                var field = name is null
                    ? new ComputedProperty(text, value, value.Span)
                    {
                        Local = text,
                        Nodes = TqlTree.Size(value, recorded: true),
                        Nesting = Depth(value),
                        Reads = TqlTree.Reads(value, recorded: true),
                    }
                    : Define(name, value, value.Span, null);
                fields.Add(field);
                named.Add(name is not null);
                output.Add((text, field));
            }
            while (TrySkip(TokenKind.Comma));

            pipeline.Output = output;
            return new(new FieldsStage(fields, named, TextSpan.Between(keyword.Span, _previous.Span)), "a comma, as");
        }

        // [as name]: a column's name, if given.
        private string? As(string example)
        {
            if (!IsWord(_current, "as"))
            {
                return null;
            }

            Advance();
            return FieldName(Advance(), "as", example).Name;
        }

        // A field's name: one key, bare or quoted with backticks.
        private (string Name, TextSpan Span) FieldName(Token token, string after, string example) => token switch
        {
            { Kind: TokenKind.Identifier, Elements: null, Path: [var name] } when name.Length > 0 => (name, token.Span),
            { Kind: TokenKind.End or TokenKind.Pipe } => throw new TqlException($"Expected a name after {after}, such as {example}.", _previous.Span),
            _ => throw Unexpected($"Expected a name (one word, or quoted with backticks), such as {example}.", token),
        };

        // A field's value: a property, or a number or text (not a condition, a boolean, a time or null).
        private Operand FieldValue(TqlNode node, string stage)
        {
            if (node is Predicate)
            {
                throw new TqlException($"{stage} gives a value, not a condition; to give one value or another, use if ... then ... else ...", node.Span);
            }

            // A property is the field (any, @Timestamp and @Id too: a column shows it); else a value of one.
            var operand = node is Property ? (Operand)node : RequireValueOperand((Operand)node);
            RequireNoElement(operand);
            return operand switch
            {
                Property => operand,
                _ when operand.Types() is ValueTypes.Number or ValueTypes.String => operand,
                _ when operand.Types() == ValueTypes.Any => throw UnknownType(operand),
                _ => throw new TqlException($"{stage} gives a number or text (or a property); this is {Describe(operand.Types())}.", operand.Span),
            };
        }

        // A field of the name: in scope from here on (shadowing an attribute of its name, before stats) and a result
        // column. pipeline: null for a fields column (fields sets the columns itself).
        private ComputedProperty Define(string name, Operand value, TextSpan span, PipelineState? pipeline)
        {
            var text = TqlNames.Name(name);
            var field = new ComputedProperty(name, value, span)
            {
                Local = text,
                Nodes = TqlTree.Size(value, recorded: true),
                Nesting = Depth(value),
                Reads = TqlTree.Reads(value, recorded: true),
            };
            // A fields column, as one with no name: counted where it is used (the query's columns, a later stage), as a
            // column renamed with as (printed to parse again) must parse wherever the column did.
            if (pipeline is not null && field.Nodes > MaxPipelineSize)
            {
                throw new TqlException(
                    string.Create(CultureInfo.InvariantCulture, $"{text} is too large as it runs: {field.Nodes:N0} terms, at most {MaxPipelineSize:N0} (a field counts its definition each time it is used)."),
                    span);
            }

            if (pipeline is not null && field.Nesting > MaxDepth)
            {
                throw new TqlException($"{text} is nested too deeply (over {MaxDepth} levels of arithmetic, if, functions and their conditions, with the fields it uses written out).", span);
            }

            // A new field of a column's name is itself: it no longer keeps a field before, nor was written as that text;
            // unless, after stats, it is that field again (eval Status = Status), which stands for what it did. (Before stats
            // a field stands for itself: Bind reads no Kept there.)
            if (_scope!.Events is not null && value is ComputedProperty { Local: var local } && local == text && _scope.Fields.ContainsKey(text))
            {
                _scope.Kept[text] = Means(_scope, text);
            }
            else
            {
                _scope!.Kept.Remove(text);
                _scope.Origins.Remove(text);
            }

            _scope.Fields[text] = field;
            if (pipeline is not null)
            {
                // (The result's columns are counted at the end: a later fields or stats can choose fewer.)
                pipeline.Set(text, field);
            }

            return field;
        }

        // Whether a value of the last stats' rows reads an aggregate's column (firstAggregate: the index of its first), each
        // field walked once however often it is used.
        private static bool ReadsAggregate(Operand value, int firstAggregate)
        {
            var seen = new HashSet<TqlNode>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<TqlNode>([value]);
            while (pending.TryPop(out var node))
            {
                // (A joined number is one of these rows' too, as their aggregates are: one per row.)
                if ((node is StatsColumn column && column.Index >= firstAggregate) || node is JoinColumn { Type: ColumnType.Number })
                {
                    return true;
                }

                if (node is not ComputedProperty || seen.Add(node))
                {
                    foreach (var child in TqlTree.Children(node))
                    {
                        pending.Push(child);
                    }
                }
            }

            return false;
        }

        // Whether the value reads the events or rows (a property, a column of stats, a lookup or a join), not only constants
        // (lower('api')): ClickHouse can't join on a constant, and every event would get the same row.
        private static bool ReadsEvents(Operand value)
        {
            var seen = new HashSet<TqlNode>(ReferenceEqualityComparer.Instance); // each field walked once, however often used
            var pending = new Stack<TqlNode>([value]);
            while (pending.TryPop(out var node))
            {
                if (node is LookupColumn or TableColumn or (Property and not ComputedProperty))
                {
                    return true;
                }

                if (node is not ComputedProperty || seen.Add(node))
                {
                    foreach (var child in TqlTree.Children(node))
                    {
                        pending.Push(child);
                    }
                }
            }

            return false;
        }

        // A result column: its type, and whether it is a group (a key, text, ...) or an aggregate (a number of a stats
        // stage's rows, as charts plot them).
        private static PipelineColumn Column(string name, Operand value, PipelineState pipeline)
        {
            var resolved = value;
            while (resolved is ComputedProperty c)
            {
                resolved = c.Value;
            }

            var type = resolved switch
            {
                BuiltInProperty { Field: Query.BuiltIn.Timestamp } => ColumnType.Time,
                BuiltInProperty { Field: Query.BuiltIn.Id } => ColumnType.String,
                TableColumn s => s.Type,
                _ => resolved.KeyType(),
            };
            // (After the last stats only its columns can be named: one past its keys is its aggregates'.)
            var aggregate = pipeline.Stats && resolved switch
            {
                StatsColumn s2 => s2.Index >= pipeline.FirstAggregate,
                JoinColumn j => j.Type == ColumnType.Number,
                _ => type == ColumnType.Number && ReadsAggregate(value, pipeline.FirstAggregate),
            };
            var of = resolved is TableColumn s3 ? s3.Of ?? s3.Name : null;
            return new PipelineColumn(name, value, type, aggregate ? ColumnKind.Aggregate : ColumnKind.Group, of == name ? null : of);
        }
    }
}
