namespace TellTail.Core.Storage;

/// <summary>Storage settings, bound from the <c>Storage</c> configuration section.</summary>
public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    /// <summary>Data folder; relative paths resolve against the server's content root.</summary>
    public string DataPath { get; set; } = "data";
}
