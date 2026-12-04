namespace TellTail.Data.Pins;

/// <summary>
/// A pinned event: a copy of one stored event, kept in the metadata store so retention never deletes it. At most one
/// pin per event; its key is the event's id, so the event's URL keeps working after the original is gone.
/// </summary>
public sealed class PinnedEvent
{
    public const int MaxNoteLength = 2000;

    /// <summary>The longest message kept for listing; the full message stays in <see cref="Event"/>.</summary>
    public const int MaxSummaryLength = 500;

    public const int MaxNameLength = 256;

    /// <summary>The event's id.</summary>
    public Guid EventId { get; set; }

    /// <summary>When the event happened.</summary>
    public DateTimeOffset Timestamp { get; set; }

    public required string Level { get; set; }

    /// <summary>The event's message, cut to <see cref="MaxSummaryLength"/> characters.</summary>
    public required string Summary { get; set; }

    public string? Service { get; set; }

    /// <summary>The whole event as JSON, as the event API returns it.</summary>
    public required string Event { get; set; }

    /// <summary>Why it was pinned; optional.</summary>
    public string? Note { get; set; }

    public DateTimeOffset PinnedAt { get; set; }

    /// <summary>The user who pinned it; null when sign-in is off.</summary>
    public string? PinnedById { get; set; }

    /// <summary>That user's name when pinning, kept if the user is later renamed or deleted.</summary>
    public string? PinnedByName { get; set; }
}
