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
        var sql = new StringBuilder();
        context.WriteFilter(filter, sql);
        return new SqlFilter(sql.ToString(), context.Parameters);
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
        context.Query(query);

        // Group keys g0.., aggregates a0..: GROUP BY and ORDER BY use the aliases, so each expression (and its
        // parameters) appears once.
        var select = new List<string>();
        for (var i = 0; i < query.GroupBy.Count; i++)
        {
            select.Add($"{context.GroupKey(query.GroupBy[i])} AS g{i}");
        }

        for (var i = 0; i < query.Aggregates.Count; i++)
        {
            select.Add($"{context.Aggregate(query.Aggregates[i])} AS a{i}");
            context.AggregateAliases[query.Aggregates[i].ToString()] = $"a{i}";
        }

        var where = new List<string>(conditions);
        if (query.Where is not null)
        {
            var filter = new StringBuilder();
            context.Write(query.Where, filter);
            where.Add(filter.ToString());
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
            context.Write(query.Having, sql);
        }

        if (query.GroupBy.Count > 0 || query.OrderBy.Count > 0)
        {
            // The query's order, then the default one, which also breaks its ties (each group has its own keys).
            var keys = Enumerable.Range(0, query.GroupBy.Count).ToList();
            var time = keys.Where(i => query.GroupBy[i] is TimeBucket).ToList();
            var order = query.OrderBy.SelectMany(context.OrderKey)
                .Concat(time.Select(i => $"g{i} ASC"))
                .Concat(context.OrderKey(new OrderKey(query.Aggregates[0], Descending: true, query.Aggregates[0].Span)))
                .Concat(keys.Except(time).Select(i => $"g{i} ASC NULLS LAST"));
            sql.Append(" ORDER BY ").AppendJoin(", ", order);
        }

        sql.Append(" LIMIT ").Append(limit);
        return new SqlStatement(sql.ToString(), context.Parameters);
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

    private sealed class Context(ISqlDialect dialect, string prefix, TqlTarget target, AttributeColumns? columns, DateTimeOffset now)
    {
        public List<SqlParameter> Parameters { get; } = [];

        private (string Column, SqlType Type, bool Nullable) Column(BuiltIn field) => SqlTranslator.Column(field, target);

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
                    (Number(new AggregateValue(a, a.Span)), ColumnType.Number),
                Aggregate a => (AggregateAliases[a.ToString()], a.Type),
                _ => (Number((Operand)key.Key), ColumnType.Number),
            };

            if (type == ColumnType.Json)
            {
                yield return $"{dialect.JsonTextNumber(column)} {direction}";
            }

            yield return $"{column} {direction}";
        }

        // The filter, with each attribute path it reads more than once read once for all of those reads (ReadEach around
        // them, #210): a filter at the length limit can read one path hundreds of times (a = b or a = b ..., a % a % ...),
        // and each read walks the JSON, which on ClickHouse is most of the SQL and of the time spent analysing it. Its
        // top-level conjuncts that read none of those paths are written outside, where the store's indexes still see
        // them (@TraceId = '...' and ...). Not with typed columns, which read some attributes without the JSON.
        public void WriteFilter(Predicate filter, StringBuilder sql)
        {
            var conjuncts = columns is null ? Conjuncts(filter) : [filter];
            var reads = conjuncts.Select(c => AttributeReads(c).ToList()).ToList();
            var repeated = reads.SelectMany(r => r).GroupBy(PathKey, StringComparer.Ordinal).Where(g => g.Count() > 1)
                .Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            if (columns is not null || repeated.Count == 0)
            {
                Write(filter, sql);
                return;
            }

            var shared = Enumerable.Range(0, conjuncts.Count).Where(i => reads[i].Any(p => repeated.Contains(PathKey(p)))).ToList();
            var outside = Enumerable.Range(0, conjuncts.Count).Except(shared).Select(i => conjuncts[i]).ToList();
            var properties = shared.SelectMany(i => reads[i]).Where(p => repeated.Contains(PathKey(p))).ToList();

            // A path compared with an integer a double may round is also read exactly (see Comparison).
            var exact = AllNodes(filter).Any(n => n is NumberLiteral { IsBeyondDouble: true });
            var read = ReadPaths(properties, exact, () => outside.Count == 0 ? Written(filter) : All(shared.Select(i => conjuncts[i])));
            sql.Append(outside.Count == 0 ? read : $"({string.Join(" AND ", outside.Select(Written))} AND {read})");
        }

        private string Written(Predicate predicate)
        {
            var sql = new StringBuilder();
            Write(predicate, sql);
            return sql.ToString();
        }

        // The predicates' and: (a AND b ...), or the one predicate.
        private string All(IEnumerable<Predicate> predicates) =>
            predicates.Select(Written).ToList() is var written && written.Count == 1 ? written[0] : $"({string.Join(" AND ", written)})";

        // The top-level run of and (see Binary), as its operands.
        private static List<Predicate> Conjuncts(Predicate filter)
        {
            var conjuncts = new List<Predicate>();
            var pending = new Stack<Predicate>();
            pending.Push(filter);
            while (pending.TryPop(out var next))
            {
                switch (next)
                {
                    case AndPredicate both:
                        pending.Push(both.Right);
                        pending.Push(both.Left);
                        break;
                    case AllVariablePart part:
                        pending.Push(part.Rest);
                        break;
                    default:
                        conjuncts.Add(next);
                        break;
                }
            }

            return conjuncts;
        }

        // The nodes of a predicate as it runs (TqlTree.Children).
        private static IEnumerable<TqlNode> AllNodes(TqlNode node)
        {
            var pending = new Stack<TqlNode>();
            pending.Push(node);
            while (pending.TryPop(out var next))
            {
                yield return next;
                foreach (var child in TqlTree.Children(next))
                {
                    pending.Push(child);
                }
            }
        }

        // The attributes a predicate reads from the JSON, once per read: a computed field's at each use, as it is
        // written out there. (An element's array is read by its array match, not by the element.)
        private static IEnumerable<AttributeProperty> AttributeReads(TqlNode node)
        {
            var pending = new Stack<TqlNode>();
            pending.Push(node);
            while (pending.TryPop(out var next))
            {
                if (next is AttributeProperty attribute)
                {
                    yield return attribute;
                }
                else if (next is not ElementProperty)
                {
                    foreach (var child in TqlTree.Children(next))
                    {
                        pending.Push(child);
                    }
                }
            }
        }

        private string PathKey(AttributeProperty property) => dialect.JsonPath(property.Path);

        // body, with each path of the properties read once (ReadEach) for every property at that path.
        private string ReadPaths(IReadOnlyList<AttributeProperty> properties, bool exact, Func<string> body)
        {
            var paths = properties.GroupBy(PathKey, StringComparer.Ordinal).Select(g => g.Distinct(ReferenceEqualityComparer.Instance).Cast<Property>().ToList()).ToList();
            var values = paths.Select(p =>
            {
                var (column, path, keys) = Json(p[0]);
                return new JsonRead(column, path, exact ? keys : null);
            }).ToList();

            return dialect.ReadEach(values, "tql_v" + _reads, read =>
            {
                _reads++;
                for (var i = 0; i < paths.Count; i++)
                {
                    foreach (var property in paths[i])
                    {
                        _read.Add(property, read[i]);
                    }
                }

                try
                {
                    return body();
                }
                finally
                {
                    foreach (var property in paths.SelectMany(p => p))
                    {
                        _read.Remove(property);
                    }

                    _reads--;
                }
            });
        }

        public void Write(Predicate predicate, StringBuilder sql)
        {
            switch (predicate)
            {
                case AndPredicate and:
                    Binary(and.Left, "AND", and.Right, sql);
                    break;
                case OrPredicate or:
                    Binary(or.Left, "OR", or.Right, sql);
                    break;
                case NotPredicate not:
                    sql.Append("(NOT ");
                    Write(not.Operand, sql);
                    sql.Append(')');
                    break;
                case Comparison comparison:
                    sql.Append(Comparison(comparison));
                    break;
                case TextMatch match:
                    sql.Append(TextMatch(match));
                    break;
                case InList list:
                    sql.Append(InList(list));
                    break;
                case ValueComparison comparison:
                    sql.Append(ValueComparison(comparison));
                    break;
                case AllVariableCondition:
                    // A comparison on a dashboard variable set to All, where the parser kept it (the condition of an
                    // if): no filter (see QueryVariables).
                    sql.Append("true");
                    break;
                case AllVariablePart part:
                    // An if's condition joined with such a comparison: the rest of it.
                    Write(part.Rest, sql);
                    break;
                case HasPredicate has:
                    sql.Append(Comparison(new Comparison(has.Property, ComparisonOperator.NotEqual, new NullLiteral(has.Span), has.Span)));
                    break;
                case TextTest test:
                    {
                        var (text, affix) = (Text(test.Text), Text(test.Affix));
                        var condition = test.Operator == TextTestOperator.StartsWith ? dialect.StartsWith(text, affix) : dialect.EndsWith(text, affix);
                        sql.Append("coalesce(").Append(condition).Append(", false)");
                        break;
                    }

                case ArrayMatch match:
                    {
                        // The array is read where the match is (an element's array in the enclosing element); its
                        // condition reads the element.
                        var (column, path, _) = Json(match.Array);
                        var element = "tql_e" + _elements.Count;
                        _elements.Push(element);
                        var condition = new StringBuilder();
                        Write(match.Condition, condition);
                        _elements.Pop();
                        sql.Append(match.Quantifier == Quantifier.Any
                            ? dialect.AnyElement(column, path, element, condition.ToString())
                            : dialect.EveryElement(column, path, element, condition.ToString()));
                        break;
                    }

                default:
                    throw new NotSupportedException($"Unsupported predicate {predicate.GetType().Name}.");
            }
        }

        public string GroupKey(GroupKey key) => key switch
        {
            TimeBucket bucket => dialect.TimeBucket(Column(BuiltIn.Timestamp).Column, Bind((long)bucket.Width.TotalMilliseconds, SqlType.Integer)),
            PropertyGroup group => Value(group.Property),
            ExpressionGroup group => KeyValue(group.Expression),
            _ => throw new NotSupportedException($"Unsupported group key {key.GetType().Name}."),
        };

        public string Aggregate(Aggregate aggregate)
        {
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
            return aggregate.Function switch
            {
                AggregateFunction.Sum => $"sum({number})",
                AggregateFunction.Avg => $"avg({number})",
                AggregateFunction.Min => $"min({number})",
                AggregateFunction.Max => $"max({number})",
                AggregateFunction.Percentile => dialect.Percentile(number, Bind(aggregate.Percentile!.Value / 100, SqlType.Number)),
                _ => throw new NotSupportedException($"Unsupported aggregate {aggregate.Function}."),
            };
        }

        // A property's value to group or count by: the column, or the attribute's JSON text; NULL when missing or null.
        private string Value(Property property) => property switch
        {
            ComputedProperty c => KeyValue(c.Value),
            BuiltInProperty b => Column(b.Field).Column,
            AttributeProperty a => dialect.JsonText(AttributesColumn, Key(dialect.JsonPath(a.Path))),
            ResourceProperty r => Resource(r),
            _ => throw Unsupported(property),
        };

        // A property's value or an expression's (a finite number with -0 as 0, or text), to group, count or count
        // distinct by. A non-finite number is NULL, as results hold no infinity.
        private string KeyValue(Operand operand) => operand switch
        {
            Property property => Value(property),
            _ when operand.Types() == ValueTypes.Number => $"({dialect.NullIfNotFinite(Typed(operand, SqlType.Number) ?? "CAST(NULL AS DOUBLE)")} + 0)",
            _ => Typed(operand, SqlType.String) ?? throw new NotSupportedException($"Can't group by {operand}."),
        };

        // Both sides as each type they can share (numbers, text, booleans): true when one of them compares true.
        private string ValueComparison(ValueComparison c)
        {
            if (c.Operator == ComparisonOperator.NotEqual)
            {
                return $"(NOT {ValueComparison(c with { Operator = ComparisonOperator.Equal })})";
            }

            if (c.Left is NullLiteral || c.Right is NullLiteral)
            {
                var other = c.Left is NullLiteral ? c.Right : c.Left;
                var value = other.Types() switch
                {
                    ValueTypes.Number => Number(other),
                    ValueTypes.String => Typed(other, SqlType.String),
                    ValueTypes.Boolean => Typed(other, SqlType.Boolean),
                    _ => null,
                };
                return value is null ? "true" : $"({value} IS NULL)";
            }

            var types = new[] { (ValueTypes.String, SqlType.String), (ValueTypes.Number, SqlType.Number), (ValueTypes.Boolean, SqlType.Boolean) }
                .Where(t => (c.Types & t.Item1) != 0).Select(t => t.Item2).ToList();
            string Terms()
            {
                var terms = types.Select(type =>
                {
                    var (left, right) = type == SqlType.Number ? (Number(c.Left), Number(c.Right)) : (Typed(c.Left, type)!, Typed(c.Right, type)!);
                    return $"coalesce({left} {Symbol(c.Operator)} {right}, false)";
                }).ToList();
                return terms.Count switch
                {
                    0 => "false",
                    1 => terms[0],
                    _ => $"({string.Join(" OR ", terms)})",
                };
            }

            // A property compared as more than one type (a = b: text, number and boolean) is read once for all of them.
            var read = types.Count > 1 ? new[] { c.Left, c.Right }.Select(Resolve).OfType<Property>().Where(IsJson).ToList() : [];
            return read.Count > 0 ? ReadEach(read, exact: false, Terms) : Terms();
        }

        // body, with operand written as type once for it (see ISqlDialect.Let): Typed gives the bound name. A number is
        // bound as Number writes it, NULL if NaN, so its uses don't check again.
        private string WithValue(Operand operand, SqlType type, Func<string> body)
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
        private string Let(string value, Func<string, string> body) => dialect.Let(value, NextName(), body);

        private string NextName() => "tql_l" + _names++;

        // The operand as a number, NULL when it has none: arithmetic that isn't a number (inf - inf) is NULL here, at
        // its use, rather than at each step, where checking would read every step twice. Skipped when NaN can't arise.
        private string Number(Operand operand)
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
        private string? Typed(Operand operand, SqlType type)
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
                case Conditional c when (c.Types() & Flag(type)) != 0:
                    {
                        var condition = new StringBuilder();
                        Write(c.Condition, condition);
                        return $"CASE WHEN {condition} THEN {Typed(c.Then, type) ?? "NULL"} ELSE {Typed(c.Else, type) ?? "NULL"} END";
                    }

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
        private string Function(FunctionCall f)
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
                case TqlFunction.TypeOf:
                    {
                        var (column, path, _) = Json((Property)Resolve(arguments[0]));
                        return dialect.JsonTypeName(column, path);
                    }

                case TqlFunction.Extract:
                    {
                        var pattern = ((StringLiteral)arguments[1]).Value;
                        var groups = TqlRegex.CompileExtract(pattern).Groups;
                        return dialect.Extract(Text(arguments[0]), Bind(dialect.RegexPattern(pattern), SqlType.String), groups, NextName());
                    }
                default:
                    throw new NotSupportedException($"Unsupported function {f.Function}.");
            }
        }

        // A text argument (the parser only lets operands that can hold text through).
        private string Text(Operand operand) => Typed(operand, SqlType.String) ?? throw new NotSupportedException($"{operand} has no text.");

        // A run of the same operator is written flat, (a OR b OR c) rather than ((a OR b) OR c): a filter at the length
        // limit can chain hundreds of terms, and nested parentheses would pass ClickHouse's max_parser_depth.
        private void Binary(Predicate left, string op, Predicate right, StringBuilder sql)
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

            sql.Append('(');
            for (var i = 0; i < operands.Count; i++)
            {
                if (i > 0)
                {
                    sql.Append(' ').Append(op).Append(' ');
                }

                Write(operands[i], sql);
            }

            sql.Append(')');
        }

        private string Comparison(Comparison c)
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
                return $"coalesce({LevelRank()} {Symbol(c.Operator)} {Bind(rank, SqlType.Number)}, false)";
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
                (expression, bound) = (dialect.Double(expression), dialect.Double(bound));
            }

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
        private string InList(InList list)
        {
            if (list.Property is ComputedProperty computed)
            {
                if (computed.Alias is { } alias)
                {
                    return InList(list with { Property = alias });
                }

                // The OR of the expression = each value, with the expression (a number or text) written once for them all.
                string Any()
                {
                    var terms = list.Comparisons.Select(Comparison).ToList();
                    var any = terms.Count == 1 ? terms[0] : $"({string.Join(" OR ", terms)})";
                    return list.Negated ? $"(NOT {any})" : any;
                }

                return list.Values.Count < 2 ? Any()
                    : WithValue(computed.Value, computed.Value.Types() == ValueTypes.Number ? SqlType.Number : SqlType.String, Any);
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

        private string InListTerms(InList list)
        {
            var terms = new List<string>();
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
                terms.Add(nullable ? $"coalesce({expression} IN ({bound}), false)" : $"({expression} IN ({bound}))");
            }

            var any = terms.Count switch
            {
                0 => "false",
                1 => terms[0],
                _ => $"({string.Join(" OR ", terms)})",
            };
            return list.Negated ? $"(NOT {any})" : any;
        }

        private string TextMatch(TextMatch m)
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

            var condition = m.Operator switch
            {
                TextMatchOperator.Like => dialect.Like(expression, Bind(dialect.LikePattern(m.Pattern.Value), SqlType.String)),
                TextMatchOperator.Matches => dialect.Matches(expression, Bind(dialect.RegexPattern(m.Pattern.Value), SqlType.String)),
                _ => dialect.ContainsIgnoreCase(expression, Bind(m.Pattern.Value, SqlType.String)),
            };
            return nullable ? $"coalesce({condition}, false)" : $"({condition})";
        }

        // Severity rank of the level column; NULL for a level outside LevelsBySeverity. Names are ours, not query text.
        private static string LevelRank()
        {
            var rank = new StringBuilder("CASE level");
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

        // The property a computed field stands for, when it is one; else the operand itself.
        private static Operand Resolve(Operand operand) => operand is ComputedProperty { Alias: { } alias } ? alias : operand;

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
        private string ReadEach(IReadOnlyList<Property> properties, bool exact, Func<string> body)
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

        private string Resource(ResourceProperty resource) => dialect.MapValue(ResourceColumn, Key(resource.Key));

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

        private string Bind(object value, SqlType type)
        {
            var name = prefix + Parameters.Count;
            Parameters.Add(new SqlParameter(name, value));
            return dialect.Parameter(name, type);
        }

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
