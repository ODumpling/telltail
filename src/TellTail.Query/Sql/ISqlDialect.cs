namespace TellTail.Query.Sql;

/// <summary>Value types a translated filter binds and compares.</summary>
public enum SqlType
{
    String,
    Number,
    Boolean,
    Timestamp,
}

/// <summary>
/// The backend-specific SQL that <see cref="SqlTranslator"/> needs. Everything else (boolean structure,
/// comparison semantics, the column layout of the logical event schema) is shared.
/// </summary>
public interface ISqlDialect
{
    /// <summary>Placeholder for the bound parameter <paramref name="name"/> holding a <paramref name="type"/> value.</summary>
    string Parameter(string name, SqlType type);

    /// <summary>
    /// The path value (bound as a <see cref="SqlType.String"/> parameter, never inlined) that addresses
    /// <paramref name="keys"/>, outermost first, inside a JSON column.
    /// </summary>
    string JsonPath(IReadOnlyList<string> keys);

    /// <summary>
    /// SQL expression for the JSON value at <paramref name="path"/> (a placeholder) in <paramref name="column"/>
    /// as <paramref name="type"/>; NULL when the path is missing or holds another JSON type.
    /// </summary>
    string JsonValue(string column, string path, SqlType type);

    /// <summary>SQL condition: the path is missing from <paramref name="column"/> or holds JSON null.</summary>
    string JsonIsNull(string column, string path);
}
