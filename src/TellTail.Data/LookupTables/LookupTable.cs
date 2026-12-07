namespace TellTail.Data.LookupTables;

/// <summary>
/// A lookup table: a CSV file uploaded for parsing pipelines' <c>lookup</c> processors, stored here so every node has it.
/// <see cref="Content"/> is the file as uploaded (its byte order mark left out); the rest describes it, so listing tables
/// never reads their contents.
/// </summary>
public sealed class LookupTable
{
    public int Id { get; set; }

    /// <summary>Unique; lower-case letters, digits, <c>_</c> and <c>-</c> (<see cref="Core.Pipelines.LookupTables.IsValidName"/>).</summary>
    public required string Name { get; set; }

    /// <summary>The header's column names, in order.</summary>
    public List<string> Columns { get; set; } = [];

    /// <summary>Rows, the header not counted.</summary>
    public int Rows { get; set; }

    /// <summary>Size of <see cref="Content"/> in bytes (UTF-8).</summary>
    public long Bytes { get; set; }

    public required string Content { get; set; }

    /// <summary>New with every upload: nodes reload a table whose version differs from the one they hold.</summary>
    public Guid Version { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
