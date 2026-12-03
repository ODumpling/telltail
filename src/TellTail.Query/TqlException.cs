namespace TellTail.Query;

/// <summary>An invalid TQL query: the message says what is wrong, <see cref="Span"/> where.</summary>
public sealed class TqlException(string message, TextSpan span) : Exception(message)
{
    public TextSpan Span { get; } = span;
}
