using System.Globalization;
using System.Text.RegularExpressions;

namespace TellTail.Query;

/// <summary>
/// Parses TQL filters into a typed <see cref="Predicate"/> tree (Pratt parser). Precedence, loosest first:
/// <c>or</c>, <c>and</c>, prefix <c>not</c>, comparisons (<c>= != &lt;&gt; &lt; &lt;= &gt; &gt;= like ci_contains</c>,
/// not chainable). Strings are single- or double-quoted. A string standing alone as a condition is a message search
/// (<c>@Message ci_contains</c>); <c>has(property)</c> tests that a property is present and not null.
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
            while (InfixPrecedence(_current) is var precedence && precedence > minPrecedence)
            {
                var op = Advance();
                if (precedence == ComparisonPrecedence)
                {
                    if (left is Predicate)
                    {
                        throw new TqlException("Comparisons can't be chained; join them with and/or.", op.Span);
                    }

                    var operand = ParseExpression(precedence);
                    left = TextOperator(op) is { } textOperator
                        ? BindTextMatch(left, op, textOperator, operand)
                        : BindComparison(left, op, operand);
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
                case TokenKind.Identifier when _current.Kind == TokenKind.LeftParen && token.Text.Equals("has", StringComparison.OrdinalIgnoreCase):
                    return ParseHas(token);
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

        // has(property); the caller has consumed 'has' and the current token is '('.
        private HasPredicate ParseHas(Token has)
        {
            var open = Advance();
            var argument = Advance();
            Property property = argument.Kind switch
            {
                TokenKind.Identifier => new AttributeProperty(argument.Text.Split('.'), argument.Span),
                TokenKind.BuiltIn => BuiltIn(argument),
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
            return new HasPredicate(property, TextSpan.Between(has.Span, close.Span));
        }

        private static TextMatch BindTextMatch(TqlNode left, Token opToken, TextMatchOperator op, TqlNode right)
        {
            var name = op == TextMatchOperator.Like ? "like" : "ci_contains";
            if (right is Predicate)
            {
                throw new TqlException("Expected a property or value here.", right.Span);
            }

            var span = TextSpan.Between(left.Span, right.Span);
            if (left is not Property property || right is not StringLiteral pattern)
            {
                throw new TqlException($"Put a property before {name} and a quoted string after it, such as Path {name} '/api/%'.", span);
            }

            if (property is BuiltInProperty builtIn && !builtIn.Field.IsText())
            {
                throw new TqlException($"{builtIn} isn't text, so it can't be used with {name}.", opToken.Span);
            }

            return new TextMatch(property, op, pattern, span);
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

            return new Comparison(property, op, Typed(property, op, literal), span);
        }

        private static Literal Flip(Literal literal, ref ComparisonOperator op)
        {
            op = op.Flip();
            return literal;
        }

        // Built-in columns have fixed types; attributes can hold any JSON value, so any literal goes.
        private static Literal Typed(Property property, ComparisonOperator op, Literal literal)
        {
            if (property is not BuiltInProperty builtIn || literal is NullLiteral)
            {
                return literal;
            }

            switch (builtIn.Field)
            {
                case Query.BuiltIn.Timestamp:
                    // A full date is required: time-only strings would otherwise take today's date.
                    return literal is StringLiteral s && IsoDate().IsMatch(s.Value) && DateTimeOffset.TryParse(
                            s.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var time)
                        ? new TimestampLiteral(time.ToUniversalTime(), s.Span)
                        : throw new TqlException("Compare @Timestamp with a date/time string, such as '2026-12-03T10:00:00Z'.", literal.Span);
                case Query.BuiltIn.Id:
                    return literal is StringLiteral id && Guid.TryParse(id.Value, out var uuid)
                        ? new UuidLiteral(uuid, id.Span)
                        : throw new TqlException("Compare @Id with a UUID string, such as '0193a5c2-7d1e-7c3a-8f00-123456789abc'.", literal.Span);
                case Query.BuiltIn.EventType:
                    return literal is NumberLiteral
                        ? literal
                        : throw new TqlException("@EventType is a number; compare it with one, such as @EventType = 3735928559.", literal.Span);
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

        private static int InfixPrecedence(Token token) => token.Kind switch
        {
            TokenKind.Or => OrPrecedence,
            TokenKind.And => AndPrecedence,
            TokenKind.Equal or TokenKind.NotEqual or TokenKind.Less or TokenKind.LessOrEqual
                or TokenKind.Greater or TokenKind.GreaterOrEqual => ComparisonPrecedence,
            _ when TextOperator(token) is not null => ComparisonPrecedence,
            _ => 0,
        };

        // like / ci_contains are operators only after an operand, so attributes may still be named Like.
        private static TextMatchOperator? TextOperator(Token token) => token.Kind != TokenKind.Identifier ? null
            : token.Text.Equals("like", StringComparison.OrdinalIgnoreCase) ? TextMatchOperator.Like
            : token.Text.Equals("ci_contains", StringComparison.OrdinalIgnoreCase) ? TextMatchOperator.CiContains
            : null;

        // A string on its own is a message search.
        private static Predicate RequirePredicate(TqlNode node) => node switch
        {
            Predicate predicate => predicate,
            StringLiteral text => new TextMatch(new BuiltInProperty(Query.BuiltIn.Message, text.Span), TextMatchOperator.CiContains, text, text.Span),
            _ => throw new TqlException(
                node is Property p ? $"Expected a comparison for {p}, such as {p} = 'value'." : "Expected a condition, such as Elapsed > 500.",
                node.Span),
        };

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
