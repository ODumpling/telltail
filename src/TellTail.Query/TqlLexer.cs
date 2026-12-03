using System.Globalization;
using System.Text;

namespace TellTail.Query;

internal enum TokenKind
{
    End,
    Identifier,
    BuiltIn,
    String,
    Number,
    And,
    Or,
    Not,
    True,
    False,
    Null,
    LeftParen,
    RightParen,
    Minus,
    Comma,
    Star,
    Duration,
    Equal,
    NotEqual,
    Less,
    LessOrEqual,
    Greater,
    GreaterOrEqual,
}

/// <param name="Text">Identifier path or built-in name (without <c>@</c>); the unescaped value of a string; a duration's unit.</param>
/// <param name="Number">A number's value; a duration's count of <see cref="Text"/> units.</param>
internal readonly record struct Token(TokenKind Kind, TextSpan Span, string Text = "", double Number = 0);

/// <summary>Splits TQL into tokens. Keywords are case-insensitive; property names are not.</summary>
internal sealed class TqlLexer(string text)
{
    private static readonly Dictionary<string, TokenKind> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["and"] = TokenKind.And,
        ["or"] = TokenKind.Or,
        ["not"] = TokenKind.Not,
        ["true"] = TokenKind.True,
        ["false"] = TokenKind.False,
        ["null"] = TokenKind.Null,
    };

    private int _position;

    public Token Next()
    {
        while (_position < text.Length && char.IsWhiteSpace(text[_position]))
        {
            _position++;
        }

        if (_position >= text.Length)
        {
            return new Token(TokenKind.End, new TextSpan(text.Length, 0));
        }

        var start = _position;
        var c = text[_position];
        switch (c)
        {
            case '(':
                return Single(TokenKind.LeftParen);
            case ')':
                return Single(TokenKind.RightParen);
            case '-':
                return Single(TokenKind.Minus);
            case ',':
                return Single(TokenKind.Comma);
            case '*':
                return Single(TokenKind.Star);
            case '=':
                return Single(TokenKind.Equal);
            case '!':
                if (Peek(1) == '=')
                {
                    return Double(TokenKind.NotEqual);
                }

                throw new TqlException("Use != for 'not equal' or the keyword not to negate.", new TextSpan(start, 1));
            case '<':
                return Peek(1) switch
                {
                    '=' => Double(TokenKind.LessOrEqual),
                    '>' => Double(TokenKind.NotEqual),
                    _ => Single(TokenKind.Less),
                };
            case '>':
                return Peek(1) == '=' ? Double(TokenKind.GreaterOrEqual) : Single(TokenKind.Greater);
            case '\'' or '"':
                return ReadString(c);
            case '@':
                _position++;
                if (!IsIdentifierStart(Peek(0)))
                {
                    throw new TqlException("Expected a built-in property name after '@', such as @Level.", new TextSpan(start, 1));
                }

                ReadIdentifierPart();
                return new Token(TokenKind.BuiltIn, new TextSpan(start, _position - start), text[(start + 1).._position]);
        }

        if (char.IsAsciiDigit(c) || (c == '.' && char.IsAsciiDigit(Peek(1))))
        {
            return ReadNumber();
        }

        if (IsIdentifierStart(c))
        {
            return ReadIdentifier();
        }

        throw new TqlException($"Unexpected character '{c}'.", new TextSpan(start, char.IsSurrogatePair(text, start) ? 2 : 1));
    }

    private char Peek(int offset) => _position + offset < text.Length ? text[_position + offset] : '\0';

    private Token Single(TokenKind kind) => new(kind, new TextSpan(_position++, 1));

    private Token Double(TokenKind kind)
    {
        _position += 2;
        return new Token(kind, new TextSpan(_position - 2, 2));
    }

    // 'text' or "text"; the quote is escaped by doubling it.
    private Token ReadString(char quote)
    {
        var start = _position++;
        var value = new StringBuilder();
        while (true)
        {
            if (_position >= text.Length)
            {
                throw new TqlException(
                    $"Unterminated string; close it with {quote} (write {quote}{quote} for a {quote} inside it).",
                    new TextSpan(start, text.Length - start));
            }

            var c = text[_position++];
            if (c == '\0')
            {
                throw new TqlException("Strings can't contain NUL characters.", new TextSpan(_position - 1, 1));
            }

            if (c == quote)
            {
                if (Peek(0) != quote)
                {
                    return new Token(TokenKind.String, new TextSpan(start, _position - start), value.ToString());
                }

                _position++;
            }

            value.Append(c);
        }
    }

    private Token ReadNumber()
    {
        var start = _position;
        SkipDigits();
        if (Peek(0) == '.')
        {
            _position++;
            SkipDigits();
        }

        if (Peek(0) is 'e' or 'E')
        {
            var mark = _position;
            _position++;
            if (Peek(0) is '+' or '-')
            {
                _position++;
            }

            if (!char.IsAsciiDigit(Peek(0)))
            {
                _position = mark;
            }
            else
            {
                SkipDigits();
            }
        }

        var span = new TextSpan(start, _position - start);
        if (ReadDurationUnit(start) is { } duration)
        {
            return duration;
        }

        if (IsIdentifierPart(Peek(0)) || Peek(0) == '.')
        {
            while (IsIdentifierPart(Peek(0)) || Peek(0) == '.')
            {
                _position++;
            }

            throw new TqlException($"Invalid number '{text[start.._position]}'.", new TextSpan(start, _position - start));
        }

        var value = double.Parse(text.AsSpan(start, span.Length), NumberStyles.Float, CultureInfo.InvariantCulture);
        if (double.IsInfinity(value))
        {
            throw new TqlException("Number is too large.", span);
        }

        return new Token(TokenKind.Number, span, Number: value);
    }

    // An integer followed directly by a unit (5m, 30s, 1h, 7d) is a duration, used by time(...).
    private Token? ReadDurationUnit(int start)
    {
        var end = _position;
        while (end < text.Length && char.IsAsciiLetter(text[end]))
        {
            end++;
        }

        var unit = text[_position..end];
        if (unit is not ("s" or "m" or "h" or "d") || (end < text.Length && IsIdentifierPart(text[end]))
            || !long.TryParse(text.AsSpan(start, _position - start), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
        {
            return null;
        }

        _position = end;
        return new Token(TokenKind.Duration, new TextSpan(start, end - start), unit, count);
    }

    private void SkipDigits()
    {
        while (char.IsAsciiDigit(Peek(0)))
        {
            _position++;
        }
    }

    // name ('.' name)*: one token, so 'a.b.c' is a single property path.
    private Token ReadIdentifier()
    {
        var start = _position;
        ReadIdentifierPart();
        if (Keywords.TryGetValue(text[start.._position], out var keyword))
        {
            return new Token(keyword, new TextSpan(start, _position - start));
        }

        while (Peek(0) == '.')
        {
            _position++;
            if (!IsIdentifierStart(Peek(0)))
            {
                throw new TqlException("Expected a property name after '.'.", new TextSpan(_position - 1, 1));
            }

            ReadIdentifierPart();
        }

        return new Token(TokenKind.Identifier, new TextSpan(start, _position - start), text[start.._position]);
    }

    private void ReadIdentifierPart()
    {
        _position++;
        while (IsIdentifierPart(Peek(0)))
        {
            _position++;
        }
    }

    private static bool IsIdentifierStart(char c) => c == '_' || char.IsLetter(c);

    private static bool IsIdentifierPart(char c) => c == '_' || char.IsLetterOrDigit(c);
}
