using System.Globalization;
using System.Text;

namespace TellTail.Query.Sql;

/// <summary>A bound value of a translated filter.</summary>
public sealed record SqlParameter(string Name, object Value);

/// <summary>A SQL condition plus the parameters it references.</summary>
public sealed record SqlFilter(string Sql, IReadOnlyList<SqlParameter> Parameters);

/// <summary>A SQL statement plus the parameters it references.</summary>
public sealed record SqlStatement(string Sql, IReadOnlyList<SqlParameter> Parameters);

/// <summary>
/// A column already holding the attribute at <paramref name="path"/> (<c>["Client", "Ip"]</c>: key <c>Ip</c> of object
/// <c>Client</c>; <c>["Client.Ip"]</c>: the top-level key <c>Client.Ip</c>) exactly as <see cref="ISqlDialect.JsonValue"/>
/// extracts it as <paramref name="type"/> (NULL when missing or of another type), or <c>null</c> to extract it from the JSON.
/// </summary>
public delegate string? AttributeColumns(IReadOnlyList<string> path, SqlType type);

/// <summary>
/// Translates a TQL <see cref="Predicate"/> into a SQL condition over the logical event schema
/// (columns <c>id</c>, <c>timestamp</c>, <c>level</c>, <c>message</c>, <c>message_template</c>, <c>template_hash</c>,
/// <c>exception</c>, <c>service</c>, <c>environment</c>, <c>trace_id</c>, <c>span_id</c>, JSON <c>attributes</c>,
/// text-to-text map <c>resource</c>). Every literal, pattern, attribute path and resource key becomes a parameter;
/// query text never reaches the SQL.
/// </summary>
/// <remarks>
/// The result is never NULL for a row, so <c>not</c> is plain boolean negation (see <see cref="Comparison"/>). A computed
/// field (<see cref="ComputedProperty"/>) is written out where it is used: its property, or its expression (compared as
/// <see cref="ValueComparison"/> compares).
/// </remarks>
public static partial class SqlTranslator
{
    public const string AttributesColumn = "attributes";
    public const string ResourceColumn = "resource";

    /// <summary>
    /// What the error of a statement whose <c>join</c> stage's query gave more than <see cref="TqlParser.MaxJoinRows"/>
    /// rows holds (see <see cref="ISqlDialect.Fail"/>): a store that reads it in an error refuses the query as too large,
    /// with <see cref="JoinRowsMessage"/>.
    /// </summary>
    public const string JoinRowsMarker = "TELLTAIL_JOIN_ROWS_EXCEEDED";

    /// <summary>Why a query whose <c>join</c> stage's query gave too many rows was refused (see <see cref="JoinRowsMarker"/>).</summary>
    public static readonly string JoinRowsMessage = string.Create(
        CultureInfo.InvariantCulture, $"The joined query gives more than {TqlParser.MaxJoinRows:N0} rows; filter it or group by fewer keys.");

    /// <param name="parameterPrefix">Parameter names are this plus a counter; pick one other parameters of the query don't use.</param>
    /// <param name="target">
    /// The schema the filter runs against (parse it for the same target). <see cref="TqlTarget.Spans"/>: the logical
    /// spans schema (<c>start</c>, <c>name</c>, <c>kind</c>, <c>status</c>, <c>duration_ns</c>, ... plus the shared columns).
    /// </param>
    /// <param name="columns">Typed columns to read attribute values from instead of the JSON (e.g. shredded segment columns).</param>
    /// <param name="now">The time <c>now()</c> stands for; the current time when null.</param>
    public static SqlFilter Translate(
        Predicate filter, ISqlDialect dialect, string parameterPrefix = "tql", TqlTarget target = TqlTarget.Events, AttributeColumns? columns = null,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(dialect);
        var context = new Context(dialect, parameterPrefix, target, columns, now ?? DateTimeOffset.UtcNow);
        return new SqlFilter(context.Condition(filter).ToString(), context.Parameters);
    }

    /// <summary>
    /// Translates an aggregate query into a <c>SELECT</c> over <paramref name="source"/> returning
    /// <see cref="AggregateQuery.Columns"/> in order. Rows are ordered by the query's <c>order by</c>, then by the time
    /// bucket (oldest first), the first aggregate (largest first) and the other group keys; at most
    /// <paramref name="limit"/> rows (the caller applies the query's <c>limit</c>, see <c>EventAggregation</c>).
    /// </summary>
    /// <param name="source">The relation to read, with the logical event schema (a table name or a subquery).</param>
    /// <param name="conditions">Extra SQL conditions, ANDed with the query's <c>where</c> (e.g. the time range); their parameters are the caller's.</param>
    /// <param name="limit">Placeholder (or number) for the row limit.</param>
    /// <param name="parameterPrefix">Parameter names are this plus a counter; pick one other parameters of the query don't use.</param>
    /// <param name="columns">Typed columns <paramref name="source"/> has for attribute values (see <see cref="Translate"/>).</param>
    /// <param name="now">The time <c>now()</c> stands for; the current time when null.</param>
    public static SqlStatement TranslateAggregate(
        AggregateQuery query, ISqlDialect dialect, string source, IReadOnlyList<string> conditions, string limit,
        string parameterPrefix = "tql", AttributeColumns? columns = null, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(dialect);
        var context = new Context(dialect, parameterPrefix, TqlTarget.Events, columns, now ?? DateTimeOffset.UtcNow);
        if (query.Pipeline is { } pipeline)
        {
            return context.Pipeline(query, pipeline, source, conditions, limit);
        }

        return new SqlStatement(context.Select(query, source, conditions, limit), context.Parameters);
    }

    private sealed partial class Context
    {
        // A select query's SQL over source (see TranslateAggregate).
        public string Select(AggregateQuery query, string source, IReadOnlyList<string> conditions, string limit)
        {
            Query(query);

            // Group keys g0.., aggregates a0..: GROUP BY and ORDER BY use the aliases, so each expression (and its
            // parameters) appears once.
            var select = new List<string>();
            for (var i = 0; i < query.GroupBy.Count; i++)
            {
                select.Add($"{GroupKey(query.GroupBy[i])} AS g{i}");
            }

            for (var i = 0; i < query.Aggregates.Count; i++)
            {
                select.Add($"{Aggregate(query.Aggregates[i])} AS a{i}");
                AggregateAliases[query.Aggregates[i].ToString()] = $"a{i}";
            }

            var where = new List<string>(conditions);
            if (query.Where is not null)
            {
                where.Add(Condition(query.Where).ToString());
            }

            var sql = new StringBuilder("SELECT ").AppendJoin(", ", select).Append(" FROM ").Append(source);
            if (where.Count > 0)
            {
                sql.Append(" WHERE ").AppendJoin(" AND ", where);
            }

            if (query.GroupBy.Count > 0)
            {
                sql.Append(" GROUP BY ").AppendJoin(", ", Enumerable.Range(0, query.GroupBy.Count).Select(i => $"g{i}"));
            }

            if (query.Having is not null)
            {
                sql.Append(" HAVING ");
                Write(query.Having, sql);
            }

            if (query.GroupBy.Count > 0 || query.OrderBy.Count > 0)
            {
                // The query's order, then the default one, which also breaks its ties (each group has its own keys).
                var keys = Enumerable.Range(0, query.GroupBy.Count).ToList();
                var time = keys.Where(i => query.GroupBy[i] is TimeBucket).ToList();
                var order = query.OrderBy.SelectMany(OrderKey)
                    .Concat(time.Select(i => $"g{i} ASC"))
                    .Concat(OrderKey(new OrderKey(query.Aggregates[0], Descending: true, query.Aggregates[0].Span)))
                    .Concat(keys.Except(time).Select(i => $"g{i} ASC NULLS LAST"));
                sql.Append(" ORDER BY ").AppendJoin(", ", order);
            }

            sql.Append(" LIMIT ").Append(limit);
            return sql.ToString();
        }
    }

    private static (string Column, SqlType Type, bool Nullable) Column(BuiltIn field, TqlTarget target) => field switch
    {
        BuiltIn.Timestamp when target == TqlTarget.Spans => ("start", SqlType.Timestamp, false),
        BuiltIn.Name => ("name", SqlType.String, false),
        BuiltIn.Kind => ("kind", SqlType.String, false),
        BuiltIn.Status => ("status", SqlType.String, false),
        BuiltIn.Duration => ("(duration_ns / 1000000.0)", SqlType.Number, false),
        BuiltIn.Level => ("level", SqlType.String, false),
        BuiltIn.Message => ("message", SqlType.String, false),
        BuiltIn.MessageTemplate => ("message_template", SqlType.String, false),
        BuiltIn.Timestamp => ("timestamp", SqlType.Timestamp, false),
        BuiltIn.Exception => ("exception", SqlType.String, true),
        BuiltIn.TraceId => ("trace_id", SqlType.String, true),
        BuiltIn.SpanId => ("span_id", SqlType.String, true),
        BuiltIn.Service => ("service", SqlType.String, true),
        BuiltIn.Environment => ("environment", SqlType.String, true),
        BuiltIn.ErrorGroup => ("error_group", SqlType.String, true),
        BuiltIn.Pattern => ("pattern", SqlType.String, true),
        BuiltIn.EventType => ("template_hash", SqlType.Number, false),
        BuiltIn.Id => ("id", SqlType.Uuid, false),
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, null),
    };

    private static string Symbol(ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => "=",
        ComparisonOperator.NotEqual => "<>",
        ComparisonOperator.LessThan => "<",
        ComparisonOperator.LessThanOrEqual => "<=",
        ComparisonOperator.GreaterThan => ">",
        ComparisonOperator.GreaterThanOrEqual => ">=",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
    };

    private sealed partial class Context(ISqlDialect dialect, string prefix, TqlTarget target, AttributeColumns? columns, DateTimeOffset now)
    {
        public List<SqlParameter> Parameters { get; } = [];

        private (string Column, SqlType Type, bool Nullable) Column(BuiltIn field)
        {
            if (field == BuiltIn.Timestamp && _time is { } time)
            {
                // A condition of a WholeInterval read at a data point's start (see AtStart).
                return (time, SqlType.Timestamp, false);
            }

            var column = SqlTranslator.Column(field, target);

            // Over a rollup's rows, a key is its column there (it holds the value the event's column did).
            return _rollup is { } rollup && rollup.Properties.TryGetValue("@" + field, out var key) ? (key, column.Type, column.Nullable) : column;
        }

        // An aggregate query's aggregates (by their text) and their result column aliases: having and order by read
        // a selected aggregate from its column.
        public Dictionary<string, string> AggregateAliases { get; } = new(StringComparer.Ordinal);

        private AggregateQuery? _query;

        public void Query(AggregateQuery query) => _query = query;

        // An order by key's SQL, nulls last: a group key's or aggregate's column (a JSON value's number first, so
        // numbers order by value, before text), or a number expression of aggregates.
        public IEnumerable<string> OrderKey(OrderKey key)
        {
            var direction = key.Descending ? "DESC NULLS LAST" : "ASC NULLS LAST";
            // A number aggregate that can be infinite or NaN goes through Number, as in an expression, so those (shown
            // as null) come last too; counts can't.
            var (column, type) = key.Key switch
            {
                GroupKey g => ($"g{_query!.GroupBy.ToList().IndexOf(g)}", g.Type),
                Aggregate { Type: ColumnType.Number, Function: not (AggregateFunction.Count or AggregateFunction.CountDistinct) } a =>
                    (Number(new AggregateValue(a, a.Span)).ToString(), ColumnType.Number),
                Aggregate a => (AggregateAliases[a.ToString()], a.Type),
                _ => (Number((Operand)key.Key).ToString(), ColumnType.Number),
            };

            if (type == ColumnType.Json)
            {
                yield return $"{dialect.JsonTextNumber(column)} {direction}";
            }

            yield return $"{column} {direction}";
        }

        public void Write(Predicate predicate, StringBuilder sql) => Condition(predicate).WriteTo(sql);

        // The predicate's SQL. Like every SQL that can hold an expression or condition, it is a fragment that holds the
        // fragments it is made of, so nesting doesn't copy them (#322).
        public SqlFragment Condition(Predicate predicate)
        {
            switch (predicate)
            {
                case AndPredicate and:
                    return Binary(and.Left, "AND", and.Right);
                case OrPredicate or:
                    return Binary(or.Left, "OR", or.Right);
                case NotPredicate not:
                    return $"(NOT {Condition(not.Operand)})";
                case Comparison comparison:
                    return Comparison(comparison);
                case TextMatch match:
                    return TextMatch(match);
                case InList list:
                    return InList(list);
                case ValueComparison comparison:
                    return ValueComparison(comparison);
                case AllVariableCondition:
                    // A comparison on a dashboard variable set to All, where the parser kept it (the condition of an
                    // if): no filter (see QueryVariables).
                    return "true";
                case AllVariablePart part:
                    // An if's condition joined with such a comparison: the rest of it.
                    return Condition(part.Rest);
                case HasPredicate has:
                    return Comparison(new Comparison(has.Property, ComparisonOperator.NotEqual, new NullLiteral(has.Span), has.Span));
                case WholeInterval whole:
                    return WholeInterval(whole);
                case CumulativePoint:
                    return target == TqlTarget.Metrics
                        ? $"(type <> {Bind(nameof(MetricType.Gauge), SqlType.String)} AND temporality <> {Bind("Delta", SqlType.String)})"
                        : throw new NotSupportedException("A cumulative point is a metric data point.");
                case AttributesAbsent absent:
                    // Each key bound as it is (a whole name, not a path), tested on the set of the row's keys.
                    return dialect.JsonHasNoKey(AttributesColumn, [.. absent.Keys.Select(k => Bind(k, SqlType.String))]);
                case TextTest test:
                    {
                        var (text, affix) = (Text(test.Text), Text(test.Affix));
                        var condition = test.Operator == TextTestOperator.StartsWith ? dialect.StartsWith(text, affix) : dialect.EndsWith(text, affix);
                        return $"coalesce({condition}, false)";
                    }

                case ArrayMatch match:
                    {
                        // The array is read where the match is (an element's array in the enclosing element); its
                        // condition reads the element.
                        var (column, path, _) = Json(match.Array);
                        var element = "tql_e" + _elements.Count;
                        _elements.Push(element);
                        var condition = Condition(match.Condition);
                        _elements.Pop();
                        return match.Quantifier == Quantifier.Any
                            ? dialect.AnyElement(column, path, element, condition)
                            : dialect.EveryElement(column, path, element, condition);
                    }

                default:
                    throw new NotSupportedException($"Unsupported predicate {predicate.GetType().Name}.");
            }
        }

        public SqlFragment GroupKey(GroupKey key) => _rollup is not null ? RollupGroupKey(key) : key switch
        {
            // A piped query's later stats: the time column of the stats before, bucketed again.
            TimeBucket { Column: { } column } bucket => dialect.TimeBucket(StatsAlias(column), Bind((long)bucket.Width.TotalMilliseconds, SqlType.Integer)),
            TimeBucket bucket => dialect.TimeBucket(Column(BuiltIn.Timestamp).Column, Bind((long)bucket.Width.TotalMilliseconds, SqlType.Integer)),
            PropertyGroup group => Value(group.Property),
            ExpressionGroup group => KeyValue(group.Expression),
            _ => throw new NotSupportedException($"Unsupported group key {key.GetType().Name}."),
        };

        public SqlFragment Aggregate(Aggregate aggregate)
        {
            if (_rollup is not null)
            {
                return RollupAggregate(aggregate);
            }

            if (aggregate.Argument is null)
            {
                return "count(*)";
            }

            switch (aggregate.Function)
            {
                case AggregateFunction.Count:
                    return $"count({KeyValue(aggregate.Argument)})";
                case AggregateFunction.CountDistinct:
                    return $"count(DISTINCT {KeyValue(aggregate.Argument)})";
                case AggregateFunction.First or AggregateFunction.Last:
                    // By time, then id: the order the event list uses, so ties go the same way on every backend.
                    return dialect.FirstValue(
                        KeyValue(aggregate.Argument),
                        $"({Column(BuiltIn.Timestamp).Column}, {dialect.UuidOrder(Column(BuiltIn.Id).Column)})",
                        aggregate.Function == AggregateFunction.Last,
                        NextName());
            }

            // The parser only lets attributes and number expressions through to numeric aggregates.
            var number = Number(aggregate.Argument);
            switch (aggregate.Function)
            {
                case AggregateFunction.Sum:
                    return $"sum({number})";
                case AggregateFunction.Avg:
                    return $"avg({number})";
                case AggregateFunction.Min:
                    return $"min({number})";
                case AggregateFunction.Max:
                    return $"max({number})";
                case AggregateFunction.Percentile:
                    return dialect.Percentile(number, Bind(aggregate.Percentile!.Value / 100, SqlType.Number));
                default:
                    throw new NotSupportedException($"Unsupported aggregate {aggregate.Function}.");
            }
        }

        // A property's value to group or count by: the column, or the attribute's JSON text; NULL when missing or null.
        private SqlFragment Value(Property property) => property switch
        {
            ComputedProperty c => KeyValue(c.Value),
            BuiltInProperty b => Column(b.Field).Column,
            AttributeProperty a => dialect.JsonText(AttributesColumn, Key(dialect.JsonPath(a.Path))),
            ResourceProperty r => Resource(r),
            _ => throw Unsupported(property),
        };

        // A property's value or an expression's (a finite number with -0 as 0, or text), to group, count or count
        // distinct by. A non-finite number is NULL, as results hold no infinity.
        private SqlFragment KeyValue(Operand operand)
        {
            if (operand is TableColumn column)
            {
                // A column of the rows of a piped query's stats (grouped or counted by a later one): as it is, a number as
                // one, finite or NULL, with -0 as 0, as any number key.
                return column.Type == ColumnType.Number ? $"({StatsValue(column, SqlType.Number)} + 0)" : ColumnAlias(column);
            }

            if (operand is Property property)
            {
                return Value(property);
            }

            return operand.Types() == ValueTypes.Number
                ? $"({dialect.NullIfNotFinite(Typed(operand, SqlType.Number) ?? "CAST(NULL AS DOUBLE)")} + 0)"
                : Typed(operand, SqlType.String) ?? throw new NotSupportedException($"Can't group by {operand}.");
        }

        // Both sides as each type they can share (numbers, text, booleans): true when one of them compares true.
        private SqlFragment ValueComparison(ValueComparison c)
        {
            if (c.Operator == ComparisonOperator.NotEqual)
            {
                return $"(NOT {ValueComparison(c with { Operator = ComparisonOperator.Equal })})";
            }

            if (c.Left is NullLiteral || c.Right is NullLiteral)
            {
                var other = c.Left is NullLiteral ? c.Right : c.Left;
                if (Unaliased(other) is TableColumn column)
                {
                    // A column of a piped query's stats rows: NULL whatever its type; a number also when it isn't finite
                    // (an overflowed sum), as the result shows it.
                    return column.Type == ColumnType.Number
                        ? $"({StatsValue(column, SqlType.Number)} IS NULL)"
                        : $"({ColumnAlias(column)} IS NULL)";
                }

                var value = other.Types() switch
                {
                    ValueTypes.Number => Number(other),
                    ValueTypes.String => Typed(other, SqlType.String),
                    ValueTypes.Boolean => Typed(other, SqlType.Boolean),
                    _ => null,
                };
                return value is null ? "true" : (SqlFragment)$"({value} IS NULL)";
            }

            if (c.Operator.IsOrdering() && Unaliased(c.Left) is TableColumn { Level: true } level && c.Right is StringLiteral name)
            {
                // A stats column of @Level orders by severity, as @Level does (the parser checked the name).
                var rank = BuiltInExtensions.Severity(name.Value);
                return $"coalesce({LevelRank(ColumnAlias(level))} {Symbol(c.Operator)} {Bind(rank, SqlType.Number)}, false)";
            }

            if ((StatsInteger(c.Left, c.Operator, c.Right) ?? StatsInteger(c.Right, c.Operator.Flip(), c.Left)) is { } exact)
            {
                return exact;
            }

            var types = new[] { (ValueTypes.String, SqlType.String), (ValueTypes.Number, SqlType.Number), (ValueTypes.Boolean, SqlType.Boolean) }
                .Where(t => (c.Types & t.Item1) != 0).Select(t => t.Item2).ToList();
            SqlFragment Terms()
            {
                var terms = types.Select(SqlFragment (type) =>
                {
                    var (left, right) = type == SqlType.Number ? (Number(c.Left), Number(c.Right)) : (Typed(c.Left, type)!, Typed(c.Right, type)!);
                    return $"coalesce({left} {Symbol(c.Operator)} {right}, false)";
                }).ToList();
                return Any(terms);
            }

            // A property compared as more than one type (a = b: text, number and boolean) is read once for all of them.
            var read = types.Count > 1 ? new[] { c.Left, c.Right }.Select(Resolve).OfType<Property>().Where(IsJson).ToList() : [];
            return read.Count > 0 ? ReadEach(read, exact: false, Terms) : Terms();
        }

        // column op value, when column is a JSON column of a piped query's stats rows (an attribute's group) and value an
        // integer of 2^53 or more in size, which a double may round: a key that is an integer compares with it exactly,
        // any other number as a double (as the attribute does before stats). Else null.
        private SqlFragment? StatsInteger(Operand column, ComparisonOperator op, Operand value)
        {
            if (Unaliased(column) is not TableColumn { Type: ColumnType.Json } stats
                || value is not NumberLiteral { IsBeyondDouble: true, Integer: { } integer })
            {
                return null;
            }

            var text = Bind(integer.ToString(CultureInfo.InvariantCulture), SqlType.String);
            var exact = $"{dialect.JsonTextInteger(ColumnAlias(stats))} {Symbol(op)} {dialect.ExactInteger(text)}";
            return $"coalesce({exact}, {Number(column)} {Symbol(op)} {Number(value)}, false)";
        }

        // The OR of terms: false for none.
        private static SqlFragment Any(List<SqlFragment> terms) => terms.Count switch
        {
            0 => "false",
            1 => terms[0],
            _ => (SqlFragment)$"({SqlFragment.Join(" OR ", terms)})",
        };

        // body, with operand written as type once for it (see ISqlDialect.Let): Typed gives the bound name. A number is
        // bound as Number writes it, NULL if NaN, so its uses don't check again.
        private SqlFragment WithValue(Operand operand, SqlType type, Func<SqlFragment> body)
        {
            var value = type == SqlType.Number ? Number(operand) : Typed(operand, type) ?? "NULL";
            return Let(value, name =>
            {
                _values.Add(operand, (type, name));
                try
                {
                    return body();
                }
                finally
                {
                    _values.Remove(operand);
                }
            });
        }

        // dialect.Let with a name nothing else in the statement uses.
        private SqlFragment Let(SqlFragment value, Func<string, SqlFragment> body) => dialect.Let(value, NextName(), body);

        private string NextName() => "tql_l" + _names++;

        // The operand as a number, NULL when it has none: arithmetic that isn't a number (inf - inf) is NULL here, at
        // its use, rather than at each step, where checking would read every step twice. Skipped when NaN can't arise.
        private SqlFragment Number(Operand operand)
        {
            var value = Typed(operand, SqlType.Number) ?? "CAST(NULL AS DOUBLE)";
            return MayBeNaN(operand) && !BoundNumber(operand) ? dialect.NullIfNaN(value) : value;
        }

        // Whether operand (or the computed field it reads) is bound as a number by WithValue: NaN is already NULL there.
        private bool BoundNumber(Operand operand) =>
            _values.TryGetValue(operand, out var bound) ? bound.Type == SqlType.Number : operand is ComputedProperty c && BoundNumber(c.Value);

        // Whether the number operand can be NaN. Attributes can be infinite (1e400) but never NaN; columns are finite.
        private static bool MayBeNaN(Operand operand) => operand switch
        {
            Arithmetic x => MayBeNaN(x.Left) || MayBeNaN(x.Right) || x.Operator switch
            {
                ArithmeticOperator.Add or ArithmeticOperator.Subtract => MayBeInfinite(x.Left) && MayBeInfinite(x.Right),
                ArithmeticOperator.Multiply => (MayBeZero(x.Left) && MayBeInfinite(x.Right)) || (MayBeInfinite(x.Left) && MayBeZero(x.Right)),

                // A zero divisor is NULL (see Typed), so only inf / inf.
                ArithmeticOperator.Divide => MayBeInfinite(x.Left) && MayBeInfinite(x.Right),
                _ => MayBeInfinite(x.Left) || MayBeInfinite(x.Right) || MayBeZero(x.Right),
            },
            Negation n => MayBeNaN(n.Operand),
            Conditional c => MayBeNaN(c.Then) || MayBeNaN(c.Else),
            ComputedProperty c => MayBeNaN(c.Value),
            _ => false,
        };

        private static bool MayBeInfinite(Operand operand) => operand switch
        {
            NumberLiteral or BuiltInProperty or FunctionCall or AggregateValue => false,
            Negation n => MayBeInfinite(n.Operand),
            Conditional c => MayBeInfinite(c.Then) || MayBeInfinite(c.Else),
            ComputedProperty c => MayBeInfinite(c.Value),

            // Arithmetic can overflow, a remainder too: 1e300 % 1e-300 overflows a / b.
            _ => true,
        };

        private static bool MayBeZero(Operand operand) => operand switch
        {
            NumberLiteral n => n.Value == 0,
            Negation n => MayBeZero(n.Operand),
            Conditional c => MayBeZero(c.Then) || MayBeZero(c.Else),
            ComputedProperty c => MayBeZero(c.Value),
            _ => true,
        };

        // The operand's value as `type` (NULL when missing, null or of another type); null when it can never be one.
        private SqlFragment? Typed(Operand operand, SqlType type)
        {
            if (_values.TryGetValue(operand, out var bound) && bound.Type == type)
            {
                return bound.Name;
            }

            switch (operand)
            {
                case ComputedProperty c:
                    return Typed(c.Value, type);
                case NumberLiteral n:
                    return type == SqlType.Number ? dialect.Double(Bind(n.Value, SqlType.Number)) : null;
                case StringLiteral s:
                    return type == SqlType.String ? Bind(s.Value, SqlType.String) : null;
                case BooleanLiteral b:
                    return type == SqlType.Boolean ? Bind(b.Value, SqlType.Boolean) : null;
                case AttributeProperty or ElementProperty:
                    return type is SqlType.String or SqlType.Number or SqlType.Boolean ? Attribute((Property)operand, type) : null;
                case ResourceProperty r:
                    return type == SqlType.String ? Resource(r) : null;
                case BuiltInProperty b:
                    var (column, columnType, _) = Column(b.Field);
                    return columnType != type ? null : type == SqlType.Number ? dialect.Double(column) : column;
                case Arithmetic x when type == SqlType.Number:
                    {
                        var left = Typed(x.Left, SqlType.Number) ?? "CAST(NULL AS DOUBLE)";
                        var right = Typed(x.Right, SqlType.Number) ?? "CAST(NULL AS DOUBLE)";
                        if (x.Operator == ArithmeticOperator.Modulo)
                        {
                            return dialect.Remainder(left, right);
                        }

                        if (x.Operator == ArithmeticOperator.Divide && x.Right is not NumberLiteral { Value: not 0.0 })
                        {
                            right = dialect.NullIfZero(right);
                        }

                        return $"({left} {x.Operator.Symbol()} {right})";
                    }

                case Negation x when type == SqlType.Number:
                    return $"(- {Typed(x.Operand, SqlType.Number) ?? "CAST(NULL AS DOUBLE)"})";
                case FunctionCall f when f.Function.Result() == Flag(type):
                    return Function(f);
                case AggregateValue a when type == SqlType.Number:
                    // A selected aggregate from its column; finite or NULL, as the result holds it.
                    return dialect.NullIfNotFinite(dialect.Double(AggregateAliases.GetValueOrDefault(a.Aggregate.ToString()) ?? Aggregate(a.Aggregate)));
                case TableColumn s:
                    return StatsValue(s, type);
                case LookupColumn l when type == SqlType.String:
                    return LookupColumnName(l);
                case Conditional c when (c.Types() & Flag(type)) != 0:
                    return $"CASE WHEN {Condition(c.Condition)} THEN {Typed(c.Then, type) ?? "NULL"} ELSE {Typed(c.Else, type) ?? "NULL"} END";

                default:
                    return null;
            }

            static ValueTypes Flag(SqlType type) => type switch
            {
                SqlType.String => ValueTypes.String,
                SqlType.Number => ValueTypes.Number,
                SqlType.Boolean => ValueTypes.Boolean,
                _ => ValueTypes.None,
            };
        }

        // A function's value: text or a double; NULL when a text argument has no text.
        private SqlFragment Function(FunctionCall f)
        {
            var arguments = f.Arguments;
            switch (f.Function)
            {
                case TqlFunction.Lower:
                    return dialect.ToLower(Text(arguments[0]));
                case TqlFunction.Upper:
                    return dialect.ToUpper(Text(arguments[0]));
                case TqlFunction.Length when Resolve(arguments[0]) is AttributeProperty or ElementProperty:
                    {
                        var property = (Property)Resolve(arguments[0]);
                        return ReadEach([property], exact: false, () =>
                        {
                            // Text's code points (from a typed column, when the source has one), else an array's elements.
                            var text = dialect.Length(Text(property));
                            var (column, path, _) = Json(property);
                            return $"coalesce({text}, {dialect.JsonArrayLength(column, path)})";
                        });
                    }

                case TqlFunction.Length when Unaliased(arguments[0]) is TableColumn { Type: ColumnType.Json } column:
                    // A piped query's stats column of an attribute: as the attribute's length, text's code points, else an array's elements.
                    return $"coalesce({dialect.Length(Text(arguments[0]))}, {dialect.JsonTextArrayLength(ColumnAlias(column))})";

                case TqlFunction.Length:
                    return dialect.Length(Text(arguments[0]));
                case TqlFunction.Substring:
                    {
                        // Counted from 1 in SQL.
                        var text = Text(arguments[0]);
                        var start = Bind((long)((NumberLiteral)arguments[1]).Value + 1, SqlType.Integer);
                        var length = arguments.Count > 2 ? Bind((long)((NumberLiteral)arguments[2]).Value, SqlType.Integer) : null;
                        return dialect.Substring(text, start, length);
                    }

                case TqlFunction.IndexOf:
                    return dialect.IndexOf(Text(arguments[0]), Text(arguments[1]));
                case TqlFunction.HourOfDay:
                    return dialect.HourOfDay(Column(BuiltIn.Timestamp).Column);
                case TqlFunction.DayOfWeek:
                    return dialect.DayOfWeek(Column(BuiltIn.Timestamp).Column);
                case TqlFunction.TypeOf when Unaliased(arguments[0]) is TableColumn column:
                    return dialect.JsonTextTypeName(ColumnAlias(column));
                case TqlFunction.TypeOf:
                    {
                        var (column, path, _) = Json((Property)Resolve(arguments[0]));
                        return dialect.JsonTypeName(column, path);
                    }

                case TqlFunction.Extract:
                    {
                        // The group a parse stage's field takes (see TqlFunction.Extract), else the first (or the match).
                        var pattern = ((StringLiteral)arguments[1]).Value;
                        var group = arguments.Count > 2 ? (int)((NumberLiteral)arguments[2]).Value : TqlRegex.CompileExtract(pattern).Groups > 0 ? 1 : 0;
                        return dialect.Extract(Text(arguments[0]), Bind(dialect.RegexPattern(pattern), SqlType.String), group, NextName());
                    }

                case TqlFunction.ToNumber:
                    return dialect.ToNumber(Text(arguments[0]), NextName());
                case TqlFunction.ToText:
                    return ToText(arguments[0]);
                default:
                    throw new NotSupportedException($"Unsupported function {f.Function}.");
            }
        }

        // A text argument (the parser only lets operands that can hold text through).
        private SqlFragment Text(Operand operand) => Typed(operand, SqlType.String) ?? throw new NotSupportedException($"{operand} has no text.");

        // to_text of the operand (see TqlFunction.ToText): an attribute's JSON value by its type, read once (a JSON integer
        // by its exact digits, from the JSON even where the source has a typed column); a stats column's JSON value the
        // same way; an if by its branches'; anything else as text, a number or a boolean, whichever it holds.
        private SqlFragment ToText(Operand operand)
        {
            switch (Unaliased(operand))
            {
                case AttributeProperty or ElementProperty:
                    {
                        var property = (Property)Unaliased(operand);
                        return ReadEach([property], exact: true, () =>
                        {
                            var (column, path, keys) = Json(property);
                            return AnyText(
                                Attribute(property, SqlType.String),
                                dialect.IntegerText(dialect.JsonInteger(column, path, keys)),
                                Attribute(property, SqlType.Number),
                                Attribute(property, SqlType.Boolean));
                        });
                    }

                case TableColumn { Type: ColumnType.Json } stats:
                    {
                        var text = ColumnAlias(stats);
                        return AnyText(
                            dialect.JsonTextValue(text, SqlType.String),
                            dialect.IntegerText(dialect.JsonTextInteger(text)),
                            dialect.JsonTextValue(text, SqlType.Number),
                            dialect.JsonTextValue(text, SqlType.Boolean));
                    }

                case Conditional c:
                    return $"CASE WHEN {Condition(c.Condition)} THEN {ToText(c.Then)} ELSE {ToText(c.Else)} END";
                default:
                    return AnyText(Typed(operand, SqlType.String), null, Typed(operand, SqlType.Number), Typed(operand, SqlType.Boolean));
            }
        }

        // The first of text, an exact integer's text, a number's (TqlText.Number) and a boolean's that isn't NULL (each may
        // be null: the value is never one).
        private SqlFragment AnyText(SqlFragment? text, SqlFragment? integer, SqlFragment? number, SqlFragment? boolean)
        {
            var terms = new List<SqlFragment>(4);
            if (text is not null)
            {
                terms.Add(text);
            }

            if (integer is not null)
            {
                terms.Add(integer);
            }

            if (number is not null)
            {
                terms.Add(dialect.NumberText(number, NextName()));
            }

            if (boolean is not null)
            {
                terms.Add($"CASE WHEN {boolean} THEN 'true' WHEN NOT {boolean} THEN 'false' END");
            }

            return terms.Count switch
            {
                0 => "NULL",
                1 => terms[0],
                _ => $"coalesce({SqlFragment.Join(", ", terms)})",
            };
        }

        // A run of the same operator is written flat, (a OR b OR c) rather than ((a OR b) OR c): a filter at the length
        // limit can chain hundreds of terms, and nested parentheses would pass ClickHouse's max_parser_depth.
        private SqlFragment Binary(Predicate left, string op, Predicate right)
        {
            var operands = new List<Predicate>();
            var pending = new Stack<Predicate>(new[] { right, left });
            while (pending.TryPop(out var next))
            {
                switch (next)
                {
                    case AndPredicate both when op == "AND":
                        pending.Push(both.Right);
                        pending.Push(both.Left);
                        break;
                    case OrPredicate either when op == "OR":
                        pending.Push(either.Right);
                        pending.Push(either.Left);
                        break;
                    case AllVariablePart part:
                        // Written as the side that runs (see Write), which joins this run when it is the same operator.
                        pending.Push(part.Rest);
                        break;
                    default:
                        operands.Add(next);
                        break;
                }
            }

            var separator = op == "AND" ? " AND " : " OR ";
            var sql = new SqlFragment(2 * operands.Count + 1); // the operands, the operators between, the parentheses
            sql.AppendLiteral("(");
            for (var i = 0; i < operands.Count; i++)
            {
                if (i > 0)
                {
                    sql.AppendLiteral(separator);
                }

                sql.AppendFormatted(Condition(operands[i]));
            }

            sql.AppendLiteral(")");
            return sql;
        }

        private SqlFragment Comparison(Comparison c)
        {
            if (c.Property is ComputedProperty computed)
            {
                // Its property's comparison, or its expression compared as a value (= null: it has no value of its type).
                return computed.Alias is { } alias
                    ? Comparison(c with { Property = alias })
                    : ValueComparison(new ValueComparison(computed.Value, c.Operator, c.Value, c.Span));
            }

            if (IsJson(c.Property) && c.Value is NumberLiteral { IsBeyondDouble: true } && !_read.ContainsKey(c.Property))
            {
                // Read twice (exactly, and as a double), from one read of the value. (An in list reads it for all its
                // values: exactly too, when it holds such an integer.)
                return ReadEach([c.Property], exact: true, () => Comparison(c));
            }

            // != is not(=), so it holds wherever = is false, including for a missing or differently typed value.
            if (c.Operator == ComparisonOperator.NotEqual && (c.Value is NullLiteral || IsNullable(c.Property)))
            {
                return $"(NOT {Comparison(c with { Operator = ComparisonOperator.Equal })})";
            }

            if (c.Value is NullLiteral)
            {
                return c.Property switch
                {
                    BuiltInProperty b => $"({Column(b.Field).Column} IS NULL)",
                    AttributeProperty or ElementProperty => $"({JsonIsNull(c.Property)})",
                    ResourceProperty r => $"({Resource(r)} IS NULL)",
                    _ => throw Unsupported(c.Property),
                };
            }

            if (c.Property is BuiltInProperty { Field: BuiltIn.Level } && c.Operator.IsOrdering())
            {
                // Severity, not alphabetical. The parser only lets canonical names through; other stored levels have no rank (false).
                var rank = BuiltInExtensions.Severity(((StringLiteral)c.Value).Value);
                return $"coalesce({LevelRank(Column(BuiltIn.Level).Column)} {Symbol(c.Operator)} {Bind(rank, SqlType.Number)}, false)";
            }

            var (value, type) = c.Value is NowLiteral current ? (now + current.Offset, SqlType.Timestamp) : Value(c.Value);
            if (c.Property is ResourceProperty && type != SqlType.String)
            {
                return "false"; // resource values are always text
            }

            var (expression, nullable) = c.Property switch
            {
                BuiltInProperty b => (Column(b.Field).Column, Column(b.Field).Nullable),
                AttributeProperty or ElementProperty => (Attribute(c.Property, type), true),
                ResourceProperty r => (Resource(r), true),
                _ => throw Unsupported(c.Property),
            };

            var bound = Bind(value, type);
            if (value is DateTimeOffset time)
            {
                bound = dialect.TimeBound(bound, time);
            }

            if (type == SqlType.Uuid && c.Operator.IsOrdering())
            {
                (expression, bound) = (dialect.UuidOrder(expression), dialect.UuidOrder(bound));
            }
            else if (c.Property is BuiltInProperty { Field: BuiltIn.EventType } && value is double number && !IsEventType(number))
            {
                // template_hash is an unsigned 32-bit column: a number it can't hold (negative, fractional, too large)
                // would be converted to the column's type (an error, or rounded), so compare both as doubles, like live tail.
                (expression, bound) = (dialect.Double(expression).ToString(), dialect.Double(bound).ToString());
            }

            // A property and a value: SQL of a size of its own, cheaper written as text than as fragments.
            var comparison = $"{expression} {Symbol(c.Operator)} {bound}";
            if (c.Property is AttributeProperty or ElementProperty && c.Value is NumberLiteral { IsBeyondDouble: true, Integer: { } integer })
            {
                // An integer of 2^53 or more in size, which a double may round: a stored integer compares with it exactly,
                // any other number as a double (like live tail).
                var text = Bind(integer.ToString(CultureInfo.InvariantCulture), SqlType.String);
                var (column, path, keys) = Json(c.Property);
                var exact = $"{dialect.JsonInteger(column, path, keys)} {Symbol(c.Operator)} {dialect.ExactInteger(text)}";
                return $"coalesce({exact}, {comparison}, false)";
            }

            return nullable ? $"coalesce({comparison}, false)" : $"({comparison})";
        }

        // Exactly the OR of property = value for each value: values of one type share one IN list over the same
        // expression (one JSON extraction for an attribute, and short SQL for a long list); null and a type with one
        // value are plain comparisons. Resource values are text, so other types can't match.
        private SqlFragment InList(InList list)
        {
            if (list.Property is ComputedProperty computed)
            {
                if (computed.Alias is { } alias)
                {
                    return InList(list with { Property = alias });
                }

                // The OR of the expression = each value, with the expression (a number or text) written once for them all.
                SqlFragment Either()
                {
                    var any = Any([.. list.Comparisons.Select(Comparison)]);
                    return list.Negated ? $"(NOT {any})" : any;
                }

                return list.Values.Count < 2 ? Either()
                    : WithValue(computed.Value, computed.Value.Types() == ValueTypes.Number ? SqlType.Number : SqlType.String, Either);
            }

            _listKeys = [];
            try
            {
                if (IsJson(list.Property))
                {
                    // Each term (see InListTerms) reads the property: it is read once for all of them.
                    var exact = list.Values.Count(v => v is NumberLiteral { IsBeyondDouble: true });
                    var groups = list.Values.Where(v => v is not NumberLiteral { IsBeyondDouble: true })
                        .Select(v => v is NullLiteral ? null : (SqlType?)Value(v).Type).Distinct().Count();
                    if (exact + groups > 1)
                    {
                        return ReadEach([list.Property], exact: exact > 0, () => InListTerms(list));
                    }
                }

                return InListTerms(list);
            }
            finally
            {
                _listKeys = null;
            }
        }

        private SqlFragment InListTerms(InList list)
        {
            var terms = new List<SqlFragment>();
            IReadOnlyList<Literal> listed = list.Values;
            if (list.Property is BuiltInProperty { Field: BuiltIn.EventType })
            {
                listed = [.. list.Values.Where(v => v is not NumberLiteral n || IsEventType(n.Value))]; // no event type equals the others
            }
            else if (list.Property is AttributeProperty or ElementProperty)
            {
                // Integers a double may round are compared exactly, one by one.
                foreach (var integer in list.Values.OfType<NumberLiteral>().Where(n => n.IsBeyondDouble))
                {
                    terms.Add(Comparison(new Comparison(list.Property, ComparisonOperator.Equal, integer, integer.Span)));
                }

                listed = [.. list.Values.Where(v => v is not NumberLiteral { IsBeyondDouble: true })];
            }

            foreach (var group in listed.GroupBy(v => v is NullLiteral ? null : (SqlType?)Value(v).Type))
            {
                var values = group.ToList();
                if (list.Property is ResourceProperty && group.Key is { } other && other != SqlType.String)
                {
                    continue;
                }

                if (group.Key is not { } type || values.Count == 1)
                {
                    terms.Add(Comparison(new Comparison(list.Property, ComparisonOperator.Equal, values[0], values[0].Span)));
                    continue;
                }

                var (expression, nullable) = list.Property switch
                {
                    BuiltInProperty b => (Column(b.Field).Column, Column(b.Field).Nullable),
                    AttributeProperty or ElementProperty => (Attribute(list.Property, type), true),
                    ResourceProperty r => (Resource(r), true),
                    _ => throw Unsupported(list.Property),
                };

                if (type == SqlType.Number && list.Property is not BuiltInProperty { Field: BuiltIn.EventType })
                {
                    // ClickHouse's IN sets (and the IN it makes of an or of =) tell -0 from 0, which = doesn't; adding 0
                    // turns a stored -0 into 0, and -0 is bound as 0. (@EventType is an integer column: no -0.)
                    expression = $"({expression} + 0)";
                }

                var bound = string.Join(", ", values.Select(v => Value(v).Value).Select(x => Bind(x is 0.0 ? 0.0 : x, type)));
                // Both branches interpolated strings: this ?: is text, fine for a property and its values (a size of their
                // own), but where a fragment of any size flows in, cast a branch to SqlFragment (see TextMatch).
                terms.Add(nullable ? $"coalesce({expression} IN ({bound}), false)" : $"({expression} IN ({bound}))");
            }

            var any = Any(terms);
            return list.Negated ? $"(NOT {any})" : any;
        }

        private SqlFragment TextMatch(TextMatch m)
        {
            if (m.Property is ComputedProperty { Alias: { } alias })
            {
                return TextMatch(m with { Property = alias });
            }

            var (expression, nullable) = m.Property switch
            {
                ComputedProperty c => (Text(c.Value), true),
                BuiltInProperty b => (Column(b.Field).Column, Column(b.Field).Nullable),
                AttributeProperty or ElementProperty => (Attribute(m.Property, SqlType.String), true),
                ResourceProperty r => (Resource(r), true),
                _ => throw Unsupported(m.Property),
            };

            if (m.Operator == TextMatchOperator.Search)
            {
                // NULL for a missing value (or, on ClickHouse, a term the store finds no word in): never under not.
                return $"coalesce({Search(expression, m.Pattern.Value)}, false)";
            }

            var condition = m.Operator switch
            {
                TextMatchOperator.Like => dialect.Like(expression, Bind(dialect.LikePattern(m.Pattern.Value), SqlType.String)),
                TextMatchOperator.Matches => dialect.Matches(expression, Bind(dialect.RegexPattern(m.Pattern.Value), SqlType.String)),
                _ => dialect.ContainsIgnoreCase(expression, Bind(m.Pattern.Value, SqlType.String)),
            };
            return nullable ? (SqlFragment)$"coalesce({condition}, false)" : $"({condition})";
        }

        // A word search of text expression (read once): every term holds in its words (SearchWords, made once). Each
        // term's ASCII piece (SearchTerm.Piece) is tested first, a substring test far cheaper than making the words, so
        // only values that have them all are split (CASE evaluates its THEN for those rows only, on both stores).
        private SqlFragment Search(SqlFragment expression, string text)
        {
            var terms = SearchQuery.Parse(text);
            return Let(expression, value =>
            {
                var matched = Let(dialect.SearchWords(value), words => All(terms.Select(t => t.Fuzzy
                    ? dialect.SearchFuzzy(words, Bind(t.Text, SqlType.String), t.Distance, NextName())
                    : dialect.SearchPhrase(words, Bind(t.Text, SqlType.String), t.Prefix)).ToList()));
                var pieces = terms.Select(t => t.Piece).OfType<string>().Distinct(StringComparer.Ordinal)
                    .Select(p => dialect.ContainsIgnoreCase(value, Bind(p, SqlType.String))).ToList();
                return pieces.Count == 0 ? matched : $"CASE WHEN {All(pieces)} THEN {matched} ELSE false END";
            });
        }

        private static SqlFragment All(List<SqlFragment> terms) => terms.Count switch
        {
            0 => "true",
            1 => terms[0],
            _ => (SqlFragment)$"({SqlFragment.Join(" AND ", terms)})",
        };

        // Severity rank of the level column (or a piped query's stats column of it); NULL for a level outside
        // LevelsBySeverity. Names are ours, not query text.
        private static string LevelRank(string column = "level")
        {
            var rank = new StringBuilder("CASE ").Append(column);
            for (var i = 0; i < BuiltInExtensions.LevelsBySeverity.Count; i++)
            {
                rank.Append(" WHEN '").Append(BuiltInExtensions.LevelsBySeverity[i]).Append("' THEN ").Append(i);
            }

            return rank.Append(" END").ToString();
        }

        private bool IsNullable(Property property) => property is not BuiltInProperty b || Column(b.Field).Nullable;

        // The attribute or element as `type` (NULL when missing or of another type): a typed column if the source has one
        // for the attribute, else from the JSON.
        private string Attribute(Property property, SqlType type)
        {
            if (property is AttributeProperty { Path: var keys } && columns?.Invoke(keys, type) is { } typed)
            {
                return typed;
            }

            var (column, path, _) = Json(property);
            return dialect.JsonValue(column, path, type);
        }

        private string JsonIsNull(Property property)
        {
            var (column, path, _) = Json(property);
            return dialect.JsonIsNull(column, path);
        }

        // Where an attribute's or element's JSON is: the column holding it (the attributes, or the element the innermost
        // ArrayMatch is testing) and the path in it (bound), with that path's keys; or where ReadEach read it.
        private (string Column, string Path, IReadOnlyList<string> Keys) Json(Property property)
        {
            var (column, keys) = property switch
            {
                AttributeProperty a => (AttributesColumn, a.Path),
                ElementProperty e => (_elements.Peek(), e.Path),
                _ => throw Unsupported(property),
            };
            return _read.TryGetValue(property, out var read) ? (read.Column, read.Path, keys) : (column, Key(dialect.JsonPath(keys)), keys);
        }

        private static bool IsJson(Property property) => property is AttributeProperty or ElementProperty;

        // The property a computed field stands for, when it is one (through a piped query's fields of fields); else the
        // operand itself.
        private static Operand Resolve(Operand operand)
        {
            while (operand is ComputedProperty { Alias: { } alias })
            {
                operand = alias;
            }

            return operand;
        }

        // Operands written once as a type, as the name they are bound to (see WithValue).
        private readonly Dictionary<Operand, (SqlType Type, string Name)> _values = new(ReferenceEqualityComparer.Instance);

        // Names bound so far (see NextName): never reused in a statement, since ClickHouse's old analyzer binds a lambda
        // inside one of the same name wrongly.
        private int _names;

        // The columns ArrayMatch conditions read their elements from, innermost on top.
        private readonly Stack<string> _elements = new();

        // Properties (these nodes of the filter) that the expression being written reads where ReadEach read them.
        private readonly Dictionary<Property, JsonRead> _read = new(ReferenceEqualityComparer.Instance);

        // ReadEach calls around the expression being written: each names its values after its depth.
        private int _reads;

        // body, with each of the JSON properties read once for it (see ISqlDialect.ReadEach); exact: also read with JsonInteger.
        // A node can be in the list twice: every reference to a computed field shares its parsed definition ($p = $p).
        private SqlFragment ReadEach(IReadOnlyList<Property> properties, bool exact, Func<SqlFragment> body)
        {
            properties = [.. properties.Where(p => !_read.ContainsKey(p)).Distinct(ReferenceEqualityComparer.Instance).Cast<Property>()];
            if (properties.Count == 0)
            {
                return body();
            }

            var values = properties.Select(p =>
            {
                var (column, path, keys) = Json(p);
                return new JsonRead(column, path, exact ? keys : null);
            }).ToList();

            return dialect.ReadEach(values, "tql_v" + _reads, read =>
            {
                _reads++;
                for (var i = 0; i < properties.Count; i++)
                {
                    _read.Add(properties[i], read[i]);
                }

                try
                {
                    return body();
                }
                finally
                {
                    foreach (var property in properties)
                    {
                        _read.Remove(property);
                    }

                    _reads--;
                }
            });
        }

        private string Resource(ResourceProperty resource) =>
            _rollup is { } rollup && rollup.Properties.TryGetValue(resource.ToString(), out var key) ? key : dialect.MapValue(ResourceColumn, Key(resource.Key));

        // In an in list, each read of the property goes through the same parameter (a resource key: its terms read the
        // map each), so the SQL repeats one expression rather than one per read.
        private Dictionary<string, string>? _listKeys;

        private string Key(string key)
        {
            if (_listKeys is null)
            {
                return Bind(key, SqlType.String);
            }

            if (!_listKeys.TryGetValue(key, out var parameter))
            {
                _listKeys[key] = parameter = Bind(key, SqlType.String);
            }

            return parameter;
        }

        /// <summary>Binds a value the caller supplies (not query text), returning its placeholder.</summary>
        public string BindValue(object value, SqlType type) => Bind(value, type);

        // The placeholders of the values bound so far, by type and value (see SameValue).
        private readonly Dictionary<(SqlType Type, object Value), string> _bound = [];

        // A value is bound once and its placeholder placed wherever it recurs: a filter at the length limit repeats its
        // values and paths hundreds of times (a = b or a = b or ...), and current ClickHouse releases (26.11, measured)
        // refuse a request of more than 1000 query parameters (http_max_fields, read before the query's own settings,
        // #210). Past that, the ClickHouse store packs the rest into arrays (ClickHouseParameters, #327).
        private string Bind(object value, SqlType type)
        {
            var same = SameValue(value);
            if (same is not null && _bound.TryGetValue((type, same), out var bound))
            {
                return bound;
            }

            var name = prefix + Parameters.Count;
            Parameters.Add(new SqlParameter(name, dialect.ParameterValue(value, type)));
            bound = dialect.Parameter(name, type);
            if (same is not null)
            {
                _bound[(type, same)] = bound;
            }

            return bound;
        }

        // What makes two values of a type the same value to bind: equal text, integers, booleans or ids; a double's
        // bits (0 and -0 differ); a time's instant and offset. Null for any other value, which is never shared.
        private static object? SameValue(object value) => value switch
        {
            string or bool or long or int or Guid => value,
            double d => (typeof(double), BitConverter.DoubleToInt64Bits(d)),
            DateTimeOffset t => (typeof(DateTimeOffset), t.UtcTicks, t.Offset),
            _ => null,
        };

        private static (object Value, SqlType Type) Value(Literal literal) => literal switch
        {
            StringLiteral s => (s.Value, SqlType.String),
            NumberLiteral n => (n.Value, SqlType.Number),
            BooleanLiteral b => (b.Value, SqlType.Boolean),
            TimestampLiteral t => (t.Value, SqlType.Timestamp),
            UuidLiteral u => (u.Value, SqlType.Uuid),
            _ => throw new NotSupportedException($"Unsupported literal {literal.GetType().Name}."),
        };

        // A number the unsigned 32-bit event type column holds exactly.
        private static bool IsEventType(double value) => value is >= 0 and <= uint.MaxValue && Math.Floor(value) == value;

        private static NotSupportedException Unsupported(Property property) => new($"Unsupported property {property.GetType().Name}.");
    }
}
