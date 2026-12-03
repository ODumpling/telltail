using System.Text;

namespace TellTail.Query.Sql;

/// <summary>A bound value of a translated filter.</summary>
public sealed record SqlParameter(string Name, object Value);

/// <summary>A SQL condition plus the parameters it references.</summary>
public sealed record SqlFilter(string Sql, IReadOnlyList<SqlParameter> Parameters);

/// <summary>
/// Translates a TQL <see cref="Predicate"/> into a SQL condition over the logical event schema
/// (columns <c>id</c>, <c>timestamp</c>, <c>level</c>, <c>message</c>, <c>message_template</c>, <c>template_hash</c>,
/// <c>exception</c>, <c>service</c>, <c>environment</c>, <c>trace_id</c>, <c>span_id</c>, JSON <c>attributes</c>).
/// Every literal, pattern and attribute path becomes a parameter; query text never reaches the SQL.
/// </summary>
/// <remarks>The result is never NULL for a row, so <c>not</c> is plain boolean negation (see <see cref="Comparison"/>).</remarks>
public static class SqlTranslator
{
    public const string AttributesColumn = "attributes";

    /// <param name="parameterPrefix">Parameter names are this plus a counter; pick one other parameters of the query don't use.</param>
    public static SqlFilter Translate(Predicate filter, ISqlDialect dialect, string parameterPrefix = "tql")
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(dialect);
        var context = new Context(dialect, parameterPrefix);
        var sql = new StringBuilder();
        context.Write(filter, sql);
        return new SqlFilter(sql.ToString(), context.Parameters);
    }

    private static (string Column, SqlType Type, bool Nullable) Column(BuiltIn field) => field switch
    {
        BuiltIn.Level => ("level", SqlType.String, false),
        BuiltIn.Message => ("message", SqlType.String, false),
        BuiltIn.MessageTemplate => ("message_template", SqlType.String, false),
        BuiltIn.Timestamp => ("timestamp", SqlType.Timestamp, false),
        BuiltIn.Exception => ("exception", SqlType.String, true),
        BuiltIn.TraceId => ("trace_id", SqlType.String, true),
        BuiltIn.SpanId => ("span_id", SqlType.String, true),
        BuiltIn.Service => ("service", SqlType.String, true),
        BuiltIn.Environment => ("environment", SqlType.String, true),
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

    private sealed class Context(ISqlDialect dialect, string prefix)
    {
        public List<SqlParameter> Parameters { get; } = [];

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
                case HasPredicate has:
                    sql.Append(Comparison(new Comparison(has.Property, ComparisonOperator.NotEqual, new NullLiteral(has.Span), has.Span)));
                    break;
                default:
                    throw new NotSupportedException($"Unsupported predicate {predicate.GetType().Name}.");
            }
        }

        private void Binary(Predicate left, string op, Predicate right, StringBuilder sql)
        {
            sql.Append('(');
            Write(left, sql);
            sql.Append(' ').Append(op).Append(' ');
            Write(right, sql);
            sql.Append(')');
        }

        private string Comparison(Comparison c)
        {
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
                    AttributeProperty a => $"({dialect.JsonIsNull(AttributesColumn, Path(a))})",
                    _ => throw Unsupported(c.Property),
                };
            }

            if (c.Property is BuiltInProperty { Field: BuiltIn.Level } && c.Operator.IsOrdering())
            {
                // Severity, not alphabetical. The parser only lets canonical names through; other stored levels have no rank (false).
                var rank = BuiltInExtensions.Severity(((StringLiteral)c.Value).Value);
                return $"coalesce({LevelRank()} {Symbol(c.Operator)} {Bind(rank, SqlType.Number)}, false)";
            }

            var (value, type) = Value(c.Value);
            var (expression, nullable) = c.Property switch
            {
                BuiltInProperty b => (Column(b.Field).Column, Column(b.Field).Nullable),
                AttributeProperty a => (dialect.JsonValue(AttributesColumn, Path(a), type), true),
                _ => throw Unsupported(c.Property),
            };

            var comparison = $"{expression} {Symbol(c.Operator)} {Bind(value, type)}";
            return nullable ? $"coalesce({comparison}, false)" : $"({comparison})";
        }

        private string TextMatch(TextMatch m)
        {
            var (expression, nullable) = m.Property switch
            {
                BuiltInProperty b => (Column(b.Field).Column, Column(b.Field).Nullable),
                AttributeProperty a => (dialect.JsonValue(AttributesColumn, Path(a), SqlType.String), true),
                _ => throw Unsupported(m.Property),
            };

            var condition = m.Operator == TextMatchOperator.Like
                ? dialect.Like(expression, Bind(dialect.LikePattern(m.Pattern.Value), SqlType.String))
                : dialect.ContainsIgnoreCase(expression, Bind(m.Pattern.Value, SqlType.String));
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

        private static bool IsNullable(Property property) => property is not BuiltInProperty b || Column(b.Field).Nullable;

        private string Path(AttributeProperty attribute) => Bind(dialect.JsonPath(attribute.Path), SqlType.String);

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

        private static NotSupportedException Unsupported(Property property) => new($"Unsupported property {property.GetType().Name}.");
    }
}
