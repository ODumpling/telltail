using System.Globalization;
using System.Text;

namespace TellTail.Query;

internal enum TokenKind
{
    End,
    Identifier,
    BuiltIn,
    Computed,
    Variable,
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
    LeftBracket,
    RightBracket,
    Minus,
    Plus,
    Slash,
    Percent,
    Comma,
    Star,
    Duration,
    Equal,
    NotEqual,
    Less,
    LessOrEqual,
    Greater,
    GreaterOrEqual,

    /// <summary><c>|</c>, between the stages of a piped query.</summary>
    Pipe,
}

/// <param name="Text">
/// An identifier's source text (quotes included); a built-in's name (without <c>@</c>); a computed field's (without
/// <c>$</c>); a variable's (without the braces); the unescaped value of a string; a duration's unit.
/// </param>
/// <param name="Number">A number's value; a duration's count of <see cref="Text"/> units.</param>
/// <param name="Path">An identifier's key path, unquoted; the keys after a built-in's name (<c>@Resource.a.b</c>), else empty.</param>
/// <param name="Integer">A number's exact value when written as digits only (<see cref="NumberLiteral.ParseInteger"/>).</param>
/// <param name="Elements">
/// An identifier's <c>[?]</c> and <c>[*]</c>, in order: each with the number of <see cref="Path"/> keys before it
/// (<c>Orders[?].Items[*].Qty</c> has (1, Any) and (2, Every)); null when it has none. An index (<c>[0]</c>) is a key.
/// </param>
internal readonly record struct Token(
    TokenKind Kind, TextSpan Span, string Text = "", double Number = 0, IReadOnlyList<string>? Path = null, Int128? Integer = null,
    IReadOnlyList<(int At, Quantifier Quantifier)>? Elements = null);

/// <summary>
/// Splits TQL into tokens. Keywords are case-insensitive; property names are not. A property path is dot-separated
/// names, each either bare (letters, digits, <c>_</c>; not starting with a digit) or backtick-quoted, for any other
/// key (<c>`http.method`</c>, <c>Customer.`a-b`</c>; write <c>``</c> for a backtick inside one). A quoted name is never
/// a keyword. An attribute path can step into arrays, right after a name: <c>[0]</c> (an element), <c>[?]</c> (any
/// element) or <c>[*]</c> (every element), as in <c>Items[0].Sku</c>. <c>$name</c> names a computed field (it has no
/// keys or elements). <c>{{name}}</c> names a dashboard variable (see <see cref="QueryVariables"/>).
/// </summary>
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

    /// <summary>What <see cref="Next"/> would return, without consuming it.</summary>
    public Token Peek()
    {
        var position = _position;
        try
        {
            return Next();
        }
        finally
        {
            _position = position;
        }
    }

    /// <summary>Reads on from <paramref name="position"/> (the start of a token read before), as if it hadn't been read.</summary>
    public void Reset(int position) => _position = position;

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
            case '[':
                return Single(TokenKind.LeftBracket);
            case ']':
                return Single(TokenKind.RightBracket);
            case '-':
                return Single(TokenKind.Minus);
            case '+':
                return Single(TokenKind.Plus);
            case '/':
                return Single(TokenKind.Slash);
            case '%':
                return Single(TokenKind.Percent);
            case ',':
                return Single(TokenKind.Comma);
            case '*':
                return Single(TokenKind.Star);
            case '|':
                return Single(TokenKind.Pipe);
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
                var name = text[(start + 1).._position];
                var keys = new List<string>();
                ReadPathTail(keys);
                return new Token(TokenKind.BuiltIn, new TextSpan(start, _position - start), name, Path: keys);
            case '`':
                return ReadIdentifier();
            case '$':
                return ReadComputed();
            case '{':
                return ReadVariable();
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

    // $name: a bare name, with no path after it.
    private Token ReadComputed()
    {
        var start = _position++;
        if (!IsIdentifierStart(Peek(0)))
        {
            throw new TqlException("Expected a computed field name after '$', such as $user.", new TextSpan(start, 1));
        }

        ReadIdentifierPart();
        if (Peek(0) is '.' or '[')
        {
            throw new TqlException(
                $"{text[start.._position]} is a computed field, which has no keys or elements; define another field for the value inside it.",
                new TextSpan(start, _position + 1 - start));
        }

        return new Token(TokenKind.Computed, new TextSpan(start, _position - start), text[(start + 1).._position]);
    }

    // {{name}}: a dashboard variable, its name as QueryVariables.IsValidName reads one; spaces may pad it inside the braces.
    private Token ReadVariable()
    {
        const string Hint = "Write a variable as {{name}}, such as {{service}}: letters, digits and _, not starting with a digit.";
        var start = _position;
        if (Peek(1) != '{')
        {
            throw new TqlException($"Unexpected character '{{'. {Hint}", new TextSpan(start, 1));
        }

        _position += 2;
        SkipSpaces();
        var nameStart = _position;
        while (Peek(0) is var c && (c == '_' || char.IsAsciiLetterOrDigit(c)))
        {
            _position++;
        }

        var name = text[nameStart.._position];
        SkipSpaces();
        if (!QueryVariables.IsValidName(name) || Peek(0) != '}' || Peek(1) != '}')
        {
            // Up to the closing braces, if there are any, else the opening ones.
            var close = text.IndexOf("}}", start, StringComparison.Ordinal);
            var span = close < 0 ? new TextSpan(start, 2) : new TextSpan(start, close + 2 - start);

            // Only spaces pad the name: a tab or line break right inside the braces says so.
            throw new TqlException(
                Peek(0) is var next && char.IsWhiteSpace(next) && next != ' '
                    ? "Only spaces can pad a variable's name inside the braces, not tabs or line breaks: write {{name}} or {{ name }}."
                    : Hint,
                span);
        }

        _position += 2;
        return new Token(TokenKind.Variable, new TextSpan(start, _position - start), name);

        void SkipSpaces()
        {
            while (Peek(0) == ' ')
            {
                _position++;
            }
        }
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

        return new Token(TokenKind.Number, span, Number: value, Integer: NumberLiteral.ParseInteger(text.AsSpan(start, span.Length)));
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

    // segment ('.' segment | [n] | [?] | [*])*: one token, so 'a.b.c', 'a.`b.c`' and 'a[0].b' are single property paths.
    private Token ReadIdentifier()
    {
        var start = _position;
        var path = new List<string> { ReadSegment() };
        if (text[start] != '`' && Keywords.TryGetValue(path[0], out var keyword))
        {
            return new Token(keyword, new TextSpan(start, _position - start));
        }

        var elements = new List<(int At, Quantifier Quantifier)>();
        ReadPathTail(path, elements, bareIn: text[start] != '`' && path[0].Equals("in", StringComparison.OrdinalIgnoreCase));
        return new Token(
            TokenKind.Identifier, new TextSpan(start, _position - start), text[start.._position], Path: path, Elements: elements.Count > 0 ? elements : null);
    }

    // ('.' segment | '[' index ']' | '[?]' | '[*]')*, the brackets only with elements (attribute paths). A list never
    // follows a name directly, but for in itself: a bare in followed by [ is the operator and a list (x in['a']), so an
    // attribute called in is quoted to index it (`in`[0]).
    private void ReadPathTail(List<string> path, List<(int At, Quantifier Quantifier)>? elements = null, bool bareIn = false)
    {
        while (true)
        {
            if (elements is not null && Peek(0) == '[' && !(bareIn && path.Count == 1))
            {
                ReadArrayStep(path, elements);
                continue;
            }

            if (Peek(0) != '.')
            {
                return;
            }

            _position++;
            if (!IsIdentifierStart(Peek(0)) && Peek(0) != '`')
            {
                throw new TqlException("Expected a property name after '.'; quote names like `http.method` with backticks.", new TextSpan(_position - 1, 1));
            }

            path.Add(ReadSegment());
        }
    }

    // [n], [?] or [*] at '['.
    private void ReadArrayStep(List<string> path, List<(int At, Quantifier Quantifier)> elements)
    {
        var start = _position;
        if (Peek(1) is '?' or '*' && Peek(2) == ']')
        {
            elements.Add((path.Count, Peek(1) == '?' ? Quantifier.Any : Quantifier.Every));
            if (elements.Count > TqlParser.MaxElementSteps)
            {
                throw new TqlException($"Too many [?] and [*] in one path (over {TqlParser.MaxElementSteps}).", new TextSpan(start, 3));
            }

            _position += 3;
            return;
        }

        var end = _position + 1;
        while (end < text.Length && char.IsAsciiDigit(text[end]))
        {
            end++;
        }

        if (end == _position + 1 || end >= text.Length || text[end] != ']')
        {
            throw new TqlException("After a name, [ takes an array index, ? or *, such as Items[0].Sku, Tags[?] or Items[*].Qty.", new TextSpan(start, 1));
        }

        var digits = text[(_position + 1)..end];
        var span = new TextSpan(start, end + 1 - start);
        if (digits.Length > 1 && digits[0] == '0')
        {
            throw new TqlException("Write an array index without leading zeros, such as [1].", span);
        }

        // The stores take an index as a 32-bit int; no array has that many elements.
        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index == int.MaxValue)
        {
            throw new TqlException("Array index is too large.", span);
        }

        path.Add(digits);
        _position = end + 1;
    }

    // A bare name, or a backtick-quoted one (`` is an escaped backtick).
    private string ReadSegment()
    {
        var start = _position;
        if (text[_position] != '`')
        {
            ReadIdentifierPart();
            return text[start.._position];
        }

        _position++;
        var name = new StringBuilder();
        while (true)
        {
            if (_position >= text.Length)
            {
                throw new TqlException("Unterminated quoted name; close it with ` (write `` for a ` inside it).", new TextSpan(start, text.Length - start));
            }

            var c = text[_position++];
            if (c == '\0')
            {
                throw new TqlException("Property names can't contain NUL characters.", new TextSpan(_position - 1, 1));
            }

            if (c == '`')
            {
                if (Peek(0) != '`')
                {
                    return name.Length > 0 ? name.ToString() : throw new TqlException("Empty property name; put the name between the backticks.", new TextSpan(start, 2));
                }

                _position++;
            }

            name.Append(c);
        }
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
