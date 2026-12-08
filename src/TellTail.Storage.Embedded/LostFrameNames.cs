namespace TellTail.Storage.Embedded;

/// <summary>
/// Where <see cref="DuckDbEventStore.WriteProfileSegmentWithNamesAsync"/> looks for the names of frame ids a profile
/// segment's frames file lacks (the file lost), and what it writes for those found nowhere.
/// </summary>
/// <param name="Folder">Searched, with its subfolders, for other frames files (the profile segments folder).</param>
/// <param name="HotNames">The names the hot table holds of the given ids, when the store is open in this process.</param>
/// <param name="Placeholders">Write ids found nowhere as <c>&lt;unknown frame …&gt;</c>, as reads show them, instead of failing.</param>
internal sealed record LostFrameNames(
    string? Folder,
    Func<IReadOnlyCollection<ulong>, CancellationToken, Task<IReadOnlyDictionary<ulong, string>>>? HotNames,
    bool Placeholders);

/// <summary>
/// A profile segment uses frame ids whose names are in neither its frames file (missing, or lacking them) nor anywhere
/// else looked.
/// </summary>
public sealed class MissingFrameNamesException(string segment, string framesFile, bool missingFile, int count, ulong example)
    : Exception(
        $"The profile segment {segment} has {count} frame ids with no name (one: {example:x16}): its frames file {framesFile} " +
        $"{(missingFile ? "is missing" : "lacks them")}, and no other frames file or the hot table has them.")
{
    /// <summary>The segment file.</summary>
    public string Segment { get; } = segment;

    /// <summary>Its frames file.</summary>
    public string FramesFile { get; } = framesFile;

    /// <summary>Whether the frames file is missing (else it lacks the names).</summary>
    public bool MissingFile { get; } = missingFile;

    /// <summary>How many frame ids have no name.</summary>
    public int Count { get; } = count;
}
