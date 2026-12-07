namespace TellTail.Core.Pipelines;

/// <summary>Limits and names of lookup tables: CSV files uploaded for <see cref="LookupProcessor"/>s.</summary>
public static class LookupTables
{
    /// <summary>Longest table name.</summary>
    public const int MaxNameLength = 64;

    /// <summary>Largest CSV file, in bytes (UTF-8).</summary>
    public const int MaxBytes = 10 * 1024 * 1024;

    /// <summary>Most bytes of every table together: each node holds them all in memory, and backups include them.</summary>
    public const long MaxTotalBytes = 50L * 1024 * 1024;

    /// <summary>Most tables.</summary>
    public const int MaxTables = 100;

    /// <summary>Most rows in one table, the header not counted.</summary>
    public const int MaxRows = 200_000;

    /// <summary>Most columns in one table.</summary>
    public const int MaxColumns = Pipeline.MaxListLength;

    /// <summary>Longest cell, in characters.</summary>
    public const int MaxCellLength = Pipeline.MaxValueLength;

    /// <summary>
    /// Whether <paramref name="name"/> can name a table: 1–<see cref="MaxNameLength"/> lower-case ASCII letters, digits,
    /// <c>_</c> and <c>-</c>, starting with a letter or digit.
    /// </summary>
    public static bool IsValidName(string? name) =>
        name is { Length: > 0 and <= MaxNameLength }
        && (char.IsAsciiLetterLower(name[0]) || char.IsAsciiDigit(name[0]))
        && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-');
}
