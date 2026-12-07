namespace TellTail.Data.Errors;

/// <summary>What an Editor decided about an error group.</summary>
public enum ErrorGroupStatus
{
    /// <summary>Needs attention: new, or regressed (<see cref="ErrorGroup.RegressedAt"/>).</summary>
    Unresolved,

    /// <summary>Fixed as of <see cref="ErrorGroup.ResolvedAt"/>; an occurrence after it reopens the group as regressed.</summary>
    Resolved,

    /// <summary>Not worth attention, for good or until <see cref="ErrorGroup.IgnoredUntil"/>.</summary>
    Ignored,
}

/// <summary>Where a group's occurrences come from.</summary>
public enum ErrorGroupSource
{
    /// <summary>Events with an exception.</summary>
    Event,

    /// <summary>Spans with status Error.</summary>
    Span,
}

/// <summary>
/// An error group: the occurrences (events or spans) sharing a fingerprint, as ingest computes it. The row is made the
/// first time a node commits an occurrence (title and culprit from that one); counts, trends and samples come from storage.
/// Groups whose occurrences retention has deleted stay (so a resolve is remembered), but list only for ranges with
/// occurrences.
/// </summary>
public sealed class ErrorGroup
{
    public const int FingerprintLength = 16;
    public const int MaxTitleLength = 300;
    public const int MaxTypeLength = 300;
    public const int MaxCulpritLength = 300;
    public const int MaxNameLength = 256;

    /// <summary>16 lowercase hex digits; the key.</summary>
    public required string Fingerprint { get; set; }

    public ErrorGroupSource Source { get; set; }

    /// <summary>The error's type and normalised first line of the message, from the first occurrence recorded.</summary>
    public required string Title { get; set; }

    /// <summary>The exception type, if it named one.</summary>
    public string? Type { get; set; }

    /// <summary>Where it happened: the top stack frame of an event, the normalised name of a span.</summary>
    public string? Culprit { get; set; }

    /// <summary>The first occurrence's timestamp (of the batch that made the row).</summary>
    public DateTimeOffset FirstSeenAt { get; set; }

    /// <summary>When the row was made (the server's clock, unlike <see cref="FirstSeenAt"/>): what new-group alerts read.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    public ErrorGroupStatus Status { get; set; }

    /// <summary>When it was marked resolved; occurrences after this regress it. Null unless resolved.</summary>
    public DateTimeOffset? ResolvedAt { get; set; }

    /// <summary>While ignored: when it counts as unresolved again; null for good.</summary>
    public DateTimeOffset? IgnoredUntil { get; set; }

    /// <summary>
    /// When an occurrence after <see cref="ResolvedAt"/> reopened the group (its timestamp); null if it hasn't regressed since
    /// it was last marked.
    /// </summary>
    public DateTimeOffset? RegressedAt { get; set; }

    /// <summary>When the status last changed (by an Editor, or a regression).</summary>
    public DateTimeOffset? StatusChangedAt { get; set; }

    /// <summary>The user who last set the status (their name then); null for a regression or with sign-in off.</summary>
    public string? StatusChangedBy { get; set; }

    /// <summary>The status as of <paramref name="now"/>: ignored until a time that has passed is unresolved.</summary>
    public ErrorGroupStatus StatusAt(DateTimeOffset now) =>
        Status == ErrorGroupStatus.Ignored && IgnoredUntil is { } until && until <= now ? ErrorGroupStatus.Unresolved : Status;
}
