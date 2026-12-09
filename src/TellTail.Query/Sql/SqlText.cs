namespace TellTail.Query.Sql;

/// <summary>Checks on SQL text the dialects write.</summary>
internal static class SqlText
{
    /// <summary>
    /// Whether <paramref name="sql"/> is a column name or a bound parameter (<c>{tql0:String}</c>, <c>$tql0</c>): as cheap
    /// to write again as a name bound to it, so <see cref="ISqlDialect.Let"/> needn't bind it.
    /// </summary>
    public static bool IsSimple(string sql) =>
        sql.Length > 0
        && (Name(sql)
            || (sql[0] == '$' && Name(sql.AsSpan(1)))
            || (sql[0] == '{' && sql[^1] == '}' && sql.IndexOf(':', StringComparison.Ordinal) is > 1 and var colon
                && Name(sql.AsSpan(1, colon - 1)) && sql.IndexOfAny(['{', '}', '(', ' '], 1) == sql.Length - 1));

    /// <summary>
    /// <see cref="IsSimple(string)"/> of the fragment's text, written out only when it has neither a parenthesis nor a
    /// space, which no simple SQL has (so not for SQL of any size).
    /// </summary>
    public static bool IsSimple(SqlFragment sql) => !sql.ContainsAny(NotInSimple) && IsSimple(sql.ToString());

    private static readonly System.Buffers.SearchValues<char> NotInSimple = System.Buffers.SearchValues.Create("( ");

    private static bool Name(ReadOnlySpan<char> text) =>
        text.Length > 0 && (char.IsAsciiLetter(text[0]) || text[0] == '_') && !text.ContainsAnyExcept(NameCharacters);

    private static readonly System.Buffers.SearchValues<char> NameCharacters =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_");
}
