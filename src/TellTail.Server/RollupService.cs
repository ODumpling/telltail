using Microsoft.EntityFrameworkCore;
using TellTail.Alerts;
using TellTail.Data;
using TellTail.Data.Rollups;
using TellTail.Query;
using TellTail.Query.Rollups;

namespace TellTail.Server;

/// <summary>
/// A rollup as submitted for create or update. <c>Interval</c> is a duration as alert rules write one (<c>5m</c>,
/// <c>1h</c>, <c>1d</c>); <c>RetainDays</c> null keeps buckets for good; <c>Description</c> blank = none.
/// </summary>
public sealed record RollupInput(string? Name, string? Query, string? Interval, int? RetainDays = null, string? Description = null);

/// <summary>
/// The outcome of a change: the rollup as saved (and as it was, for an update), or why not: field <c>Errors</c> (with
/// where in the query, <c>QuerySpan</c>), or a <c>Conflict</c>. All null: no such rollup.
/// </summary>
public sealed record RollupChange(
    RollupDefinition? Rollup,
    RollupDefinition? Before = null,
    Dictionary<string, string[]>? Errors = null,
    TextSpan? QuerySpan = null,
    string? Conflict = null);

/// <summary>
/// Validates and stores rollup definitions (<see cref="RollupDefinition"/>). A definition whose query or interval changes
/// so that its buckets hold something else (<see cref="RollupShape.Signature"/>) gets a new data key: its buckets are
/// built again from the events (by <see cref="RollupRunner"/>), and queries read the events until they are. Renaming it,
/// or changing its description or retention, keeps its buckets. Callers invalidate the <see cref="RollupCatalog"/> once
/// a change commits (before, a query could cache the definitions as they were).
/// </summary>
public sealed class RollupService(MetadataDbContext db, TimeProvider time)
{
    public async Task<IReadOnlyList<RollupDefinition>> ListAsync(CancellationToken cancellationToken = default) =>
        (await db.Rollups.AsNoTracking().ToListAsync(cancellationToken))
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Id).ToList();

    public Task<RollupDefinition?> GetAsync(int id, CancellationToken cancellationToken = default) =>
        db.Rollups.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);

    /// <summary>
    /// Adds a rollup (<paramref name="managedBy"/>: what declares it, <see cref="RollupDefinition.ManagedBy"/>); inside the
    /// caller's transaction, which holds the count's lock (Postgres) until it commits.
    /// </summary>
    public async Task<RollupChange> CreateAsync(RollupInput input, string? managedBy = null, CancellationToken cancellationToken = default)
    {
        if (db.Database.CurrentTransaction is null)
        {
            // Without one, the lock would be released before the count.
            throw new InvalidOperationException("Create a rollup inside a transaction.");
        }

        await db.Database.WaitForTransactionLockAsync(RollupDefinition.LockKey, cancellationToken);
        if (await db.Rollups.CountAsync(cancellationToken) >= RollupDefinition.MaxCount)
        {
            return new(null, Conflict: $"There are already {RollupDefinition.MaxCount} rollups; delete one first.");
        }

        var now = time.GetUtcNow();
        var rollup = new RollupDefinition { Name = "", NormalizedName = "", Query = "", CreatedAt = now, UpdatedAt = now, ManagedBy = managedBy };
        if (await ApplyAsync(input, rollup, cancellationToken) is { } refused)
        {
            return refused;
        }

        (rollup.DataKey, rollup.DataKeyAt) = (Guid.NewGuid(), now);
        db.Rollups.Add(rollup);
        return await SaveAsync(rollup, null, cancellationToken);
    }

    /// <summary>
    /// Changes a rollup; <paramref name="managedBy"/> marks it as declared by that (<see cref="RollupDefinition.ManagedBy"/>),
    /// null leaves the mark as it is.
    /// </summary>
    public async Task<RollupChange> UpdateAsync(int id, RollupInput input, string? managedBy = null, CancellationToken cancellationToken = default)
    {
        var rollup = await db.Rollups.SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (rollup is null)
        {
            return new(null);
        }

        var before = Copy(rollup);
        if (await ApplyAsync(input, rollup, cancellationToken) is { } refused)
        {
            return refused;
        }

        if (Signature(before) is not { } signature || signature != Signature(rollup))
        {
            // Its buckets would hold something else: build them again.
            (rollup.DataKey, rollup.DataKeyAt) = (Guid.NewGuid(), time.GetUtcNow());
            rollup.BuildError = null;
        }

        if (managedBy is not null)
        {
            rollup.ManagedBy = managedBy;
        }

        rollup.UpdatedAt = time.GetUtcNow();
        return await SaveAsync(rollup, before, cancellationToken);
    }

    /// <summary>Builds the rollup's buckets again from the events (a new data key); null: no such rollup.</summary>
    public async Task<RollupChange> RebuildAsync(int id, CancellationToken cancellationToken = default)
    {
        var rollup = await db.Rollups.SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (rollup is null)
        {
            return new(null);
        }

        var before = Copy(rollup);
        var now = time.GetUtcNow();
        (rollup.DataKey, rollup.DataKeyAt) = (Guid.NewGuid(), now);
        rollup.BuildError = null;
        rollup.UpdatedAt = now;
        return await SaveAsync(rollup, before, cancellationToken);
    }

    /// <summary>The rollup as it was; <c>Rollup</c> null: no such rollup. Its buckets are deleted by the leader's next pass.</summary>
    public async Task<RollupChange> DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var rollup = await db.Rollups.SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (rollup is null)
        {
            return new(null);
        }

        db.Rollups.Remove(rollup);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Deleted meanwhile.
            db.ChangeTracker.Clear();
            return new(null);
        }

        return new(rollup);
    }

    /// <summary>The definition's shape, or why it has none (its query no longer parses).</summary>
    public static (RollupShape? Shape, string? Error) Parse(RollupDefinition rollup)
    {
        try
        {
            return (RollupShape.Parse(rollup.Query, rollup.Interval), null);
        }
        catch (Exception ex) when (ex is TqlException or ArgumentException)
        {
            return (null, ex.Message);
        }
    }

    private static string? Signature(RollupDefinition rollup) => Parse(rollup).Shape?.Signature;

    private async Task<RollupChange> SaveAsync(RollupDefinition rollup, RollupDefinition? before, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException) when (before is not null)
        {
            db.ChangeTracker.Clear();
            return new(null);
        }
        catch (DbUpdateException) when (before is null || rollup.NormalizedName != before.NormalizedName)
        {
            // The name's unique index: another change took it meanwhile. EF Core rolled the caller's transaction back to
            // the savepoint it took before saving, so the transaction can still be asked (Postgres included).
            db.ChangeTracker.Clear();
            if (!await NameTakenAsync(rollup.NormalizedName, rollup.Id, CancellationToken.None))
            {
                throw;
            }

            return new(null, Errors: new() { ["name"] = [Taken(rollup.Name)] });
        }

        return new(rollup, before);
    }

    private Task<bool> NameTakenAsync(string normalized, int id, CancellationToken cancellationToken) =>
        db.Rollups.AnyAsync(r => r.NormalizedName == normalized && r.Id != id, cancellationToken);

    private static string Taken(string name) => $"There's already a rollup called {name} (names ignore case).";

    /// <summary>Copies valid input onto <paramref name="rollup"/>, or returns why it isn't valid.</summary>
    private async Task<RollupChange?> ApplyAsync(RollupInput input, RollupDefinition rollup, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        TextSpan? span = null;

        var name = input.Name?.Trim() ?? "";
        if (name.Length == 0 || name.Length > RollupDefinition.MaxNameLength || name.Any(char.IsControl))
        {
            errors["name"] = [$"Use 1–{RollupDefinition.MaxNameLength} characters."];
        }
        else if (await NameTakenAsync(RollupDefinition.Normalize(name), rollup.Id, cancellationToken))
        {
            errors["name"] = [Taken(name)];
        }

        var interval = TimeSpan.Zero;
        if (!AlertDuration.TryParse(input.Interval?.Trim(), out interval) || RollupShape.IntervalProblem(interval) is not null)
        {
            errors["interval"] = ["Use a whole number of minutes, hours or a day, from 1m to 1d (such as 5m or 1h)."];
            interval = RollupShape.MinInterval;
        }

        var query = input.Query?.Trim() ?? "";
        if (query.Length == 0)
        {
            errors["query"] = ["Enter a select query, such as select count(*) group by @Level."];
        }
        else if (query.Length > TqlParser.MaxLength || query.Contains('\0'))
        {
            errors["query"] = [$"Use at most {TqlParser.MaxLength} characters."];
        }
        else
        {
            try
            {
                RollupShape.Parse(query, interval);
            }
            catch (TqlException ex)
            {
                errors["query"] = [ex.Message];
                span = ex.Span;
            }
        }

        if (input.RetainDays is { } days && (days < 1 || days > RollupDefinition.MaxRetainDays))
        {
            errors["retainDays"] = [$"Keep buckets 1–{RollupDefinition.MaxRetainDays} days, or leave it empty to keep them for good."];
        }

        var description = input.Description?.Trim() is { Length: > 0 } d ? d : null;
        if (description is not null && (description.Length > RollupDefinition.MaxDescriptionLength || description.Contains('\0')))
        {
            errors["description"] = [$"Use at most {RollupDefinition.MaxDescriptionLength} characters, or leave it empty."];
        }

        if (errors.Count > 0)
        {
            return new(null, Errors: errors, QuerySpan: span);
        }

        rollup.Name = name;
        rollup.NormalizedName = RollupDefinition.Normalize(name);
        rollup.Query = query;
        rollup.Interval = interval;
        rollup.RetainDays = input.RetainDays;
        rollup.Description = description;
        return null;
    }

    private static RollupDefinition Copy(RollupDefinition rollup) => new()
    {
        Id = rollup.Id,
        Name = rollup.Name,
        NormalizedName = rollup.NormalizedName,
        Description = rollup.Description,
        Query = rollup.Query,
        Interval = rollup.Interval,
        RetainDays = rollup.RetainDays,
        DataKey = rollup.DataKey,
        DataKeyAt = rollup.DataKeyAt,
        BuildError = rollup.BuildError,
        ManagedBy = rollup.ManagedBy,
        CreatedAt = rollup.CreatedAt,
        UpdatedAt = rollup.UpdatedAt,
    };
}
