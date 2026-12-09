using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TellTail.Data;
using TellTail.Data.Computed;
using TellTail.Data.Signals;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>A signal as submitted for create or update; <c>Group</c> null or blank = none.</summary>
public sealed record SignalInput(string? Title, string? Filter, string? Group = null);

/// <summary>A group an update re-spelled for all its <c>Count</c> signals: <c>From</c> its old spelling.</summary>
public sealed record GroupRename(string From, string To, int Count);

/// <summary>
/// Validates and stores signals, and turns a selection of them into one filter (<see cref="SignalFilter.Combine"/>).
/// Always read from the metadata store, so every user and node sees the same signals.
/// </summary>
public sealed class SignalService(MetadataDbContext db, TimeProvider time)
{
    /// <summary>Most signals one request may select.</summary>
    public const int MaxSelected = Signal.MaxSelected;

    public async Task<IReadOnlyList<Signal>> ListAsync(CancellationToken cancellationToken = default) =>
        (await db.Signals.AsNoTracking().ToListAsync(cancellationToken))
            .OrderBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Id).ToList();

    public Task<Signal?> GetAsync(int id, CancellationToken cancellationToken = default) =>
        db.Signals.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    /// <summary>The new signal, or the field errors.</summary>
    public async Task<(Signal? Signal, Dictionary<string, string[]>? Errors)> CreateAsync(
        SignalInput input, CancellationToken cancellationToken = default)
    {
        // One that uses computed fields is checked and saved holding their lock, so none it uses goes meanwhile.
        await using var locked = ComputedFieldStore.UseComputedFields(input.Filter) ? await db.LockComputedFieldsAsync(cancellationToken) : null;
        var now = time.GetUtcNow();
        var signal = new Signal { Title = "", Filter = "", CreatedAt = now };
        if (await ApplyAsync(input, signal, cancellationToken) is { } errors)
        {
            return (null, errors);
        }

        signal.UpdatedAt = now;
        db.Signals.Add(signal);
        await db.SaveChangesAsync(cancellationToken);
        if (locked is not null)
        {
            await locked.CommitAsync(cancellationToken);
        }

        return (signal, null);
    }

    /// <summary>
    /// The signal as read for this update (for the audit entry) and as saved, or the field errors; all null if it
    /// doesn't exist. Alert rules that use it change with it. Changing only the case of its own group renames the
    /// group: every signal in it takes the new spelling in the same save (<c>Renamed</c>, if any other signal is in it).
    /// </summary>
    public async Task<(Signal? Before, Signal? Signal, Dictionary<string, string[]>? Errors, GroupRename? Renamed)> UpdateAsync(
        int id, SignalInput input, CancellationToken cancellationToken = default)
    {
        await using var locked = ComputedFieldStore.UseComputedFields(input.Filter) ? await db.LockComputedFieldsAsync(cancellationToken) : null;
        var signal = await db.Signals.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (signal is null)
        {
            return (null, null, null, null);
        }

        var before = new Signal
        {
            Id = signal.Id,
            Title = signal.Title,
            Filter = signal.Filter,
            Group = signal.Group,
            CreatedAt = signal.CreatedAt,
            UpdatedAt = signal.UpdatedAt,
        };
        if (await ApplyAsync(input, signal, cancellationToken) is { } errors)
        {
            return (null, null, errors, null);
        }

        var now = time.GetUtcNow();
        signal.UpdatedAt = now;
        GroupRename? renamed = null;
        await db.SaveChangesAsync(cancellationToken);

        // The user changed only the case of the signal's group (not a spelling the save normalised): re-spell the whole
        // group, or the next save into it would spell it back.
        if (signal.Group is { } group && before.Group is { } oldGroup && group != oldGroup
            && SignalFilter.GroupComparer.Equals(group, oldGroup) && SignalFilter.NormalizeGroup(input.Group) == group)
        {
            var others = (await db.Signals.AsNoTracking().Where(s => s.Id != id && s.Group != null).ToListAsync(cancellationToken))
                .Where(s => SignalFilter.GroupComparer.Equals(s.Group, group)).ToList();
            var spellings = others.Select(s => s.Group!).Where(g => g != group).Distinct().ToArray();

            // Set-based, on the spellings read: a member moved or deleted meanwhile drops out rather than being undone.
            var respelled = spellings.Length == 0
                ? 0
                : await db.Signals
                    .Where(s => s.Id != id && s.Group != null && spellings.Contains(s.Group))
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.Group, group).SetProperty(s => s.UpdatedAt, now), cancellationToken);
            if (others.Count > 0)
            {
                renamed = new GroupRename(SignalFilter.GroupName([.. others, before])!, group, respelled + others.Count(s => s.Group == group) + 1);
            }
        }

        if (locked is not null)
        {
            await locked.CommitAsync(cancellationToken);
        }

        return (before, signal, null, renamed);
    }

    /// <summary>
    /// Deletes a signal no alert rule uses: <c>Deleted</c> false and <c>UsedBy</c> the rule titles (never empty) if rules
    /// still use it (deleting it would silently broaden them); null if it doesn't exist or was deleted meanwhile.
    /// </summary>
    public async Task<(bool Deleted, IReadOnlyList<string> UsedBy)?> DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var signal = await db.Signals.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (signal is null)
        {
            return null;
        }

        if (await RulesUsingAsync(id, cancellationToken) is { Count: > 0 } usedBy)
        {
            return (false, usedBy);
        }

        db.Signals.Remove(signal);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Deleted meanwhile: the delete matched no row.
            db.ChangeTracker.Clear();
            return null;
        }
        catch (DbUpdateException)
        {
            // A rule picked it up meanwhile, so the foreign key refused the delete. Any other failure isn't a conflict.
            db.ChangeTracker.Clear();
            if (await RulesUsingAsync(id, cancellationToken) is { Count: > 0 } nowUsedBy)
            {
                return (false, nowUsedBy);
            }

            throw;
        }

        return (true, []);
    }

    private async Task<IReadOnlyList<string>> RulesUsingAsync(int id, CancellationToken cancellationToken) =>
        (await db.AlertRules.Where(r => r.Signals.Any(s => s.Id == id)).Select(r => r.Title).ToListAsync(cancellationToken))
            .Order(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The computed fields queries (and signal filters) may use, as they are now.</summary>
    public Task<ComputedFields> ComputedFieldsAsync(CancellationToken cancellationToken = default) => db.LoadComputedFieldsAsync(cancellationToken);

    /// <summary>
    /// The selected signals combined (<see cref="SignalFilter.Combine"/>: OR within a group, AND across groups), then
    /// <paramref name="filter"/> (the user's own) ANDed on the end. Ids with no signal (deleted meanwhile) are skipped.
    /// Error = a stored filter no longer parses, or (<c>TooLarge</c>) the signals and <paramref name="filter"/> are too
    /// large to run together (<see cref="SignalFilter.MaxCombinedSize"/>). <paramref name="computed"/>: the computed fields
    /// the filters may use, as the user's own was parsed with.
    /// </summary>
    public async Task<(Predicate? Filter, string? Error, bool TooLarge)> CombineAsync(
        IReadOnlyCollection<int> ids, Predicate? filter, ComputedFields computed, AggregateQuery? query = null, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
        {
            return (filter, null, false);
        }

        var signals = await db.Signals.AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(cancellationToken);
        return SignalFilter.Combine(signals, filter, computed, query);
    }

    /// <summary>
    /// Parses a comma-separated id list (<c>1,4</c>); false if any part isn't a positive integer or there are more than
    /// <see cref="MaxSelected"/>. Null or empty = none.
    /// </summary>
    public static bool TryParseIds(string? text, out int[] ids)
    {
        ids = [];
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var parsed = new List<int>();
        foreach (var part in text.Split(','))
        {
            if (!int.TryParse(part.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            {
                return false;
            }

            parsed.Add(id);
        }

        ids = [.. parsed.Distinct()];
        return ids.Length <= MaxSelected;
    }

    public static string InvalidIdsMessage => $"List at most {MaxSelected} signal ids, comma-separated.";

    /// <summary>
    /// Copies valid input onto <paramref name="signal"/>; returns the errors instead if any field is invalid. A group
    /// that matches another signal's but for case takes the group's spelling (<see cref="SignalFilter.GroupName"/>), so
    /// the sidebar shows one heading; unless it is the signal's own group with only the case changed, which renames the
    /// group (<see cref="UpdateAsync"/>).
    /// </summary>
    private async Task<Dictionary<string, string[]>?> ApplyAsync(SignalInput input, Signal signal, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();

        var title = input.Title?.Trim() ?? "";
        if (title.Length == 0 || title.Length > Signal.MaxTitleLength || title.Contains('\0'))
        {
            errors["title"] = [$"Enter a title of 1–{Signal.MaxTitleLength} characters."];
        }

        var filter = input.Filter?.Trim() ?? "";
        if (filter.Length == 0)
        {
            errors["filter"] = ["Enter a filter."];
        }
        else if (filter.Length > Signal.MaxFilterLength)
        {
            errors["filter"] = [$"Use at most {Signal.MaxFilterLength} characters."];
        }
        else
        {
            try
            {
                TqlParser.Parse(filter, computed: await db.LoadComputedFieldsAsync(cancellationToken));
            }
            catch (TqlException ex)
            {
                errors["filter"] = [ex.Message];
            }
        }

        var group = SignalFilter.NormalizeGroup(input.Group);
        if (group is not null && (group.Length > Signal.MaxGroupLength || group.Contains('\0')))
        {
            errors["group"] = [$"Use at most {Signal.MaxGroupLength} characters, or leave it empty."];
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        var renaming = group is not null && signal.Group is not null && group != signal.Group && SignalFilter.GroupComparer.Equals(group, signal.Group);
        if (group is not null && !renaming)
        {
            var members = (await db.Signals.AsNoTracking().Where(s => s.Id != signal.Id && s.Group != null).ToListAsync(cancellationToken))
                .Where(s => SignalFilter.GroupComparer.Equals(s.Group, group)).ToList();
            group = SignalFilter.GroupName(members) ?? group;
        }

        signal.Title = title;
        signal.Filter = filter;
        signal.Group = group;
        return null;
    }
}
