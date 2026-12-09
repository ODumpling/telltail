using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;

namespace TellTail.Query.Sql;

/// <summary>
/// SQL text (an expression, a condition) made of text and other fragments, joined once, when it is written out
/// (<see cref="ToString"/>, <see cref="WriteTo"/>, or as a hole of an interpolated string). A fragment holds the
/// fragments it is made of, not a copy of their text: SQL nested n levels deep is copied once rather than once per level,
/// which took hundreds of MB to translate one filter at the term cap (#322). Written as an interpolated string, whose
/// holes it keeps as they are: <c>SqlFragment sql = $"toFloat64({expression})";</c>. Text converts to one.
/// </summary>
/// <remarks>
/// A fragment another holds can't be added to (that one counted its length): it throws. Where SQL that holds a
/// fragment is typed as text instead (an interpolated string given to a <c>string</c> or <c>var</c>, a <c>?:</c> whose
/// branches are both interpolated strings, the result of a lambda without a declared type, <c>+</c>,
/// <c>string.Join</c>), the fragment is copied there: the same SQL, at the cost this type saves.
/// </remarks>
[InterpolatedStringHandler]
public sealed class SqlFragment : ISpanFormattable
{
    // A fragment of one text (converted from it) holds just that; any other its parts, the first _count of _parts, each a
    // string or a SqlFragment.
    private string? _text;
    private object[] _parts;
    private int _count;

    // Held by another fragment, which counted its length: no longer to be added to.
    private bool _held;

    /// <summary>An empty fragment, to add to (<see cref="AppendLiteral"/>, <see cref="AppendFormatted(SqlFragment?)"/>).</summary>
    public SqlFragment() => _parts = [];

    /// <summary>A fragment written as an interpolated string (the compiler calls this, then the Append methods in turn).</summary>
    public SqlFragment(int literalLength, int formattedCount) => _parts = new object[2 * formattedCount + 1];

    /// <summary>An empty fragment with room for <paramref name="parts"/> parts (texts and fragments) before it grows.</summary>
    public SqlFragment(int parts) => _parts = new object[parts];

    private SqlFragment(string text)
    {
        _text = text;
        _parts = [];
        Length = text.Length;
    }

    /// <summary>The number of characters of the text.</summary>
    public int Length { get; private set; }

    [return: NotNullIfNotNull(nameof(text))]
    public static implicit operator SqlFragment?(string? text) => text is null ? null : new(text);

    /// <summary>A fragment of the text (see the implicit conversion).</summary>
    public static SqlFragment FromString(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new(text);
    }

    /// <summary><paramref name="parts"/> with <paramref name="separator"/> between each two, as <see cref="string.Join(string?, IEnumerable{string?})"/>.</summary>
    public static SqlFragment Join(string separator, IEnumerable<SqlFragment> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var joined = new SqlFragment();
        var first = true;
        foreach (var part in parts)
        {
            if (!first)
            {
                joined.AppendLiteral(separator);
            }

            joined.AppendFormatted(part);
            first = false;
        }

        return joined;
    }

    public void AppendLiteral(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > 0)
        {
            Add(value, value.Length);
        }
    }

    public void AppendFormatted(string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            Add(value, value.Length);
        }
    }

    public void AppendFormatted(SqlFragment? value)
    {
        if (value is not null)
        {
            value._held = true;
        }

        if (value is { Length: > 0 })
        {
            // A fragment of one part is held as that part.
            Add(value._text ?? (value._count == 1 ? value._parts[0] : value), value.Length);
        }
    }

    // Written as an interpolated string writes it (formatted for the current culture).
    public void AppendFormatted<T>(T value) =>
        AppendFormatted(value is IFormattable formattable ? formattable.ToString(null, null) : value?.ToString());

    public override string ToString() =>
        _text ?? (Length == 0 ? "" : string.Create(Length, this, static (destination, sql) => sql.CopyTo(destination)));

    string IFormattable.ToString(string? format, IFormatProvider? formatProvider) =>
        string.IsNullOrEmpty(format) ? ToString() : throw new FormatException($"SQL has no format; got \"{format}\".");

    // SQL has no formats: a hole with one ($"{sql:x}") is a mistake, refused rather than ignored.
    bool ISpanFormattable.TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
    {
        if (!format.IsEmpty)
        {
            throw new FormatException($"SQL has no format; got \"{format}\".");
        }

        if (destination.Length < Length)
        {
            charsWritten = 0;
            return false;
        }

        charsWritten = CopyTo(destination);
        return true;
    }

    /// <summary>Appends the text to <paramref name="builder"/>.</summary>
    public void WriteTo(StringBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Append(_text);
        for (var i = 0; i < _count; i++)
        {
            if (_parts[i] is string text)
            {
                builder.Append(text);
            }
            else
            {
                Nested(i).WriteTo(builder);
            }
        }
    }

    /// <summary>Whether any character of the text is one of <paramref name="characters"/>, reading only as far as the first.</summary>
    internal bool ContainsAny(SearchValues<char> characters)
    {
        if (_text is not null)
        {
            return _text.AsSpan().ContainsAny(characters);
        }

        for (var i = 0; i < _count; i++)
        {
            if (_parts[i] is string text ? text.AsSpan().ContainsAny(characters) : Nested(i).ContainsAny(characters))
            {
                return true;
            }
        }

        return false;
    }

    private void Add(object part, int length)
    {
        if (_held)
        {
            throw new InvalidOperationException("A fragment another holds can't be added to: that one counted its length already. Build a new fragment instead.");
        }

        if (_text is not null)
        {
            (_parts, _count, _text) = ([_text, null!, null!, null!], 1, null);
        }

        if (_count == _parts.Length)
        {
            Array.Resize(ref _parts, Math.Max(4, 2 * _count));
        }

        _parts[_count++] = part;
        Length += length;
    }

    private int CopyTo(Span<char> destination)
    {
        if (_text is not null)
        {
            _text.CopyTo(destination);
            return _text.Length;
        }

        var position = 0;
        for (var i = 0; i < _count; i++)
        {
            if (_parts[i] is string text)
            {
                text.CopyTo(destination[position..]);
                position += text.Length;
            }
            else
            {
                position += Nested(i).CopyTo(destination[position..]);
            }
        }

        return position;
    }

    // Part i, a fragment, entered by a recursive walk: as deep as the SQL nests (bounded by the parser's depth limit),
    // with an exception rather than a stack overflow past what the thread's stack holds.
    private SqlFragment Nested(int i)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return (SqlFragment)_parts[i];
    }
}
