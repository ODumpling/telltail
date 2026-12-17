namespace TellTail.Storage.Embedded;

/// <summary>
/// Where <see cref="DuckDbEventStore.WriteProfileSegmentWithNamesAsync"/> looks for the names of frame ids a profile
/// segment's frames file lacks (the file lost), and what it writes for those found nowhere.
/// </summary>
/// <param name="Folder">Searched, with its subfolders, for other frames files (the profile segments folder).</param>
/// <param name="HotNames">The names the hot table holds of the given ids, when the store is open in this process.</param>
/// <param name="Placeholders">Write ids found nowhere as <c>&lt;unknown frame …&gt;</c>, as reads show them, instead of failing.</param>
/// <param name="Allowed">
/// Ids written so when found nowhere even without <paramref name="Placeholders"/>: those an earlier write of the segment
/// wrote as placeholders (the event migration stages a copied segment again as it was copied, so a name that copy found
/// and has lost since fails rather than become a placeholder).
/// </param>
internal sealed record LostFrameNames(
    string? Folder,
    Func<IReadOnlyCollection<ulong>, CancellationToken, Task<IReadOnlyDictionary<ulong, string>>>? HotNames,
    bool Placeholders,
    IReadOnlySet<ulong>? Allowed = null)
{
    /// <summary>The ids the last write given these settings wrote as placeholders, in order.</summary>
    public IReadOnlyList<ulong> Written { get; internal set; } = [];
}

/// <summary>What became of a profile segment's frames file whose names had to be looked up elsewhere.</summary>
public enum FramesFileState
{
    /// <summary>It is gone.</summary>
    Missing,

    /// <summary>It is there but can't be read (cut short, or not Parquet).</summary>
    Unreadable,

    /// <summary>It reads, but lacks some names its segment uses.</summary>
    Incomplete,
}

/// <summary>
/// A profile segment uses frame ids whose names are in neither its frames file (missing, unreadable, or lacking them) nor
/// anywhere else looked.
/// </summary>
public sealed class MissingFrameNamesException(string segment, string framesFile, FramesFileState state, string? problem, int count, ulong example)
    : Exception(
        $"The profile segment {segment} has {count} frame {(count == 1 ? "id" : "ids")} with no name (one: {example:x16}): its frames file " +
        $"{framesFile} {Describe(state, problem)}, and no other frames file or the hot table has {(count == 1 ? "it" : "them")}.")
{
    /// <summary>The segment file.</summary>
    public string Segment { get; } = segment;

    /// <summary>Its frames file.</summary>
    public string FramesFile { get; } = framesFile;

    /// <summary>What became of the frames file.</summary>
    public FramesFileState State { get; } = state;

    /// <summary>How many frame ids have no name.</summary>
    public int Count { get; } = count;

    private static string Describe(FramesFileState state, string? problem) => state switch
    {
        FramesFileState.Missing => "is missing",
        FramesFileState.Unreadable => $"can't be read ({problem})",
        _ => "lacks names its segment uses",
    };
}
