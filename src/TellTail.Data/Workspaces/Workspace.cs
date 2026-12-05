using TellTail.Data.Dashboards;
using TellTail.Data.QueryHistory;
using TellTail.Data.Signals;

namespace TellTail.Data.Workspaces;

/// <summary>
/// A named selection of signals, dashboards and saved queries. Choosing a workspace narrows the signals sidebar and the
/// dashboard list to its selection. A shared workspace (no <see cref="OwnerId"/>) is seen by everyone and managed by
/// Editors; a personal one is seen and managed only by its owner. Deleting a signal or dashboard takes it out of every
/// workspace; deleting a user deletes their personal workspaces.
/// </summary>
public sealed class Workspace
{
    public const int MaxTitleLength = 200;

    /// <summary>Most signals, and most dashboards, one workspace holds.</summary>
    public const int MaxItems = 500;

    public const int MaxQueries = 100;

    /// <summary>Most personal workspaces one user keeps.</summary>
    public const int MaxPersonal = 50;

    /// <summary>Most shared workspaces.</summary>
    public const int MaxShared = 500;

    public int Id { get; set; }

    public required string Title { get; set; }

    /// <summary>The owning user's id for a personal workspace; null for a shared one.</summary>
    public string? OwnerId { get; set; }

    public List<Signal> Signals { get; set; } = [];

    public List<Dashboard> Dashboards { get; set; } = [];

    /// <summary>In the order shown. Stored with the workspace (one JSON column).</summary>
    public List<SavedQuery> Queries { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>
    /// Goes up by one on every change (a concurrency token): an edit based on an older version is refused, so two
    /// people can't silently overwrite each other.
    /// </summary>
    public int Version { get; set; }
}

/// <summary>A titled TQL query kept in a workspace, run from the Events (events and aggregates) or Traces page.</summary>
public sealed class SavedQuery
{
    public const int MaxTitleLength = 200;

    public required string Title { get; set; }

    public QueryKind Kind { get; set; }

    /// <summary>Up to <see cref="QueryHistoryEntry.MaxQueryLength"/> characters, valid TQL of <see cref="Kind"/> when saved.</summary>
    public required string Query { get; set; }

    /// <summary>Signals selected when it was saved (events and aggregates); ids deleted since are ignored when it runs.</summary>
    public List<int> SignalIds { get; set; } = [];
}

/// <summary>The workspace a user starts in (a shared one, or one of their own). Deleting either deletes the row.</summary>
public sealed class WorkspaceDefault
{
    public required string UserId { get; set; }

    public int WorkspaceId { get; set; }
}
