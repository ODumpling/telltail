using System.Globalization;
using System.Text.RegularExpressions;

namespace TellTail.Query;

/// <summary>
/// Parses TQL filters into a typed <see cref="Predicate"/> tree (Pratt parser). Precedence, loosest first:
/// <c>or</c>, <c>and</c>, prefix <c>not</c>, comparisons (<c>= != &lt;&gt; &lt; &lt;= &gt; &gt;=</c>, not chainable).
/// </summary>
public static partial class TqlParser
{
    public const int MaxLength = 4096;

    /// <summary>Deepest nesting of parentheses and <c>not</c> accepted.</summary>
    public const int MaxDepth = 64;

    /// <exception cref="TqlException">The query is invalid; the exception says what and where.</exception>
    public static Predicate Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxLength)
        {
            throw new TqlException($"Query is too long (over {MaxLength} characters).", new TextSpan(MaxLength, text.Length - MaxLength));
        }

        return new Parser(text).ParseFilter();
    }

    [GeneratedRegex(@"^\s*\d{4}-\d{2}-\d{2}")]
    private static partial Regex IsoDate();

    private sealed class Parser(string text)
    {
        private const int OrPrecedence = 1;
        private const int AndPrecedence = 2;
        private const int NotPrecedence = 3;
        private const int ComparisonPrecedence = 4;

        private readonly TqlLexer _lexer = new(text);
        private Token _current;
        private int _depth;

        public Predicate ParseFilter()
        {
            Advance();
            if (_current.Kind == TokenKind.End)
            {
                throw new TqlException("Enter a condition, such as @Level = 'Error'.", _current.Span);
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

        private TqlNode ParseExpression(int minPrecedence)
        {
            var left = ParsePrefix();
            while (InfixPrecedence(_current.Kind) is var precedence && precedence > minPrecedence)
            {
                var op = Advance();
                if (precedence == ComparisonPrecedence)
                {
                    if (left is Predicate)
                    {
                        throw new TqlException("Comparisons can't be chained; join them with and/or.", op.Span);
                    }

                    left = BindComparison(left, op, ParseExpression(precedence));
                    continue;
                }

                var leftPredicate = RequirePredicate(left);
                var right = RequirePredicate(ParseExpression(precedence));
                var span = TextSpan.Between(leftPredicate.Span, right.Span);
                left = op.Kind == TokenKind.And
                    ? new AndPredicate(leftPredicate, right, span)
                    : new OrPredicate(leftPredicate, right, span);
            }

            return left;
        }

        private TqlNode ParsePrefix()
        {
            var token = Advance();
            if (token.Kind is TokenKind.Not or TokenKind.LeftParen && ++_depth > MaxDepth)
            {
                throw new TqlException($"Query is nested too deeply (over {MaxDepth} levels).", token.Span);
            }

            switch (token.Kind)
            {
                case TokenKind.Not:
                    var operand = RequirePredicate(ParseExpression(NotPrecedence));
                    _depth--;
                    return new NotPredicate(operand, TextSpan.Between(token.Span, operand.Span));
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
                case TokenKind.Identifier:
                    return new AttributeProperty(token.Text.Split('.'), token.Span);
                case TokenKind.BuiltIn:
                    return BuiltIn(token);
                case TokenKind.String:
                    return new StringLiteral(token.Text, token.Span);
                case TokenKind.Number:
                    return new NumberLiteral(token.Number, token.Span);
                case TokenKind.Minus when _current.Kind == TokenKind.Number:
                    var number = Advance();
                    return new NumberLiteral(-number.Number, TextSpan.Between(token.Span, number.Span));
                case TokenKind.True or TokenKind.False:
                    return new BooleanLiteral(token.Kind == TokenKind.True, token.Span);
                case TokenKind.Null:
                    return new NullLiteral(token.Span);
                case TokenKind.End:
                    throw new TqlException("Query ends too early; expected a property, value, not or '('.", token.Span);
                default:
                    throw Unexpected("Expected a property, value, not or '('.", token);
            }
        }

        private static BuiltInProperty BuiltIn(Token token) =>
            Enum.TryParse<BuiltIn>(token.Text, ignoreCase: true, out var field)
                ? new BuiltInProperty(field, token.Span)
                : throw new TqlException(
                    $"Unknown built-in property @{token.Text}; use one of {string.Join(", ", Enum.GetNames<BuiltIn>().Select(n => "@" + n))}.",
                    token.Span);

        private static Comparison BindComparison(TqlNode left, Token opToken, TqlNode right)
        {
            if (right is Predicate)
            {
                throw new TqlException("Expected a property or value here.", right.Span);
            }

            var op = Operator(opToken.Kind);
            var span = TextSpan.Between(left.Span, right.Span);
            var (property, literal) = (left, right) switch
            {
                (Property p, Literal l) => (p, l),
                (Literal l, Property p) => (p, Flip(l, ref op)),
                (Property, Property) => throw new TqlException("Compare a property with a value, not with another property.", span),
                _ => throw new TqlException("Compare a property with a value, such as Elapsed > 500.", span),
            };

            if (op.IsOrdering() && literal is NullLiteral or BooleanLiteral)
            {
                throw new TqlException($"{literal} can only be compared with = or !=.", opToken.Span);
            }

            return new Comparison(property, op, Typed(property, literal), span);
        }

        private static Literal Flip(Literal literal, ref ComparisonOperator op)
        {
            op = op.Flip();
            return literal;
        }

        // Built-in columns have fixed types; attributes can hold any JSON value, so any literal goes.
        private static Literal Typed(Property property, Literal literal)
        {
            if (property is not BuiltInProperty builtIn || literal is NullLiteral)
            {
                return literal;
            }

            if (builtIn.Field == Query.BuiltIn.Timestamp)
            {
                // A full date is required: time-only strings would otherwise take today's date.
                return literal is StringLiteral s && IsoDate().IsMatch(s.Value) && DateTimeOffset.TryParse(
                        s.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var time)
                    ? new TimestampLiteral(time.ToUniversalTime(), s.Span)
                    : throw new TqlException("Compare @Timestamp with a date/time string, such as '2026-12-03T10:00:00Z'.", literal.Span);
            }

            return literal is StringLiteral
                ? literal
                : throw new TqlException($"{builtIn} is text; compare it with a quoted string.", literal.Span);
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

        private static int InfixPrecedence(TokenKind kind) => kind switch
        {
            TokenKind.Or => OrPrecedence,
            TokenKind.And => AndPrecedence,
            TokenKind.Equal or TokenKind.NotEqual or TokenKind.Less or TokenKind.LessOrEqual
                or TokenKind.Greater or TokenKind.GreaterOrEqual => ComparisonPrecedence,
            _ => 0,
        };

        private static Predicate RequirePredicate(TqlNode node) => node as Predicate
            ?? throw new TqlException(
                node is Property p ? $"Expected a comparison for {p}, such as {p} = 'value'." : "Expected a condition, such as Elapsed > 500.",
                node.Span);

        private Token Advance()
        {
            var token = _current;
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
