using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TellTail.Data;
using TellTail.Data.Signals;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>A signal as submitted for create or update.</summary>
public sealed record SignalInput(string? Title, string? Filter);

/// <summary>
/// Validates and stores signals, and turns a selection of them into one filter. Always read from the metadata
/// store, so every user and node sees the same signals.
/// </summary>
public sealed class SignalService(MetadataDbContext db, TimeProvider time)
{
    /// <summary>Most signals one request may select.</summary>
    public const int MaxSelected = 50;

    public async Task<IReadOnlyList<Signal>> ListAsync(CancellationToken cancellationToken = default) =>
        (await db.Signals.AsNoTracking().ToListAsync(cancellationToken))
            .OrderBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Id).ToList();

    public Task<Signal?> GetAsync(int id, CancellationToken cancellationToken = default) =>
        db.Signals.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    /// <summary>The new signal, or the field errors.</summary>
    public async Task<(Signal? Signal, Dictionary<string, string[]>? Errors)> CreateAsync(
        SignalInput input, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var signal = new Signal { Title = "", Filter = "", CreatedAt = now };
        if (Apply(input, signal) is { } errors)
        {
            return (null, errors);
        }

        signal.UpdatedAt = now;
        db.Signals.Add(signal);
        await db.SaveChangesAsync(cancellationToken);
        return (signal, null);
    }

    /// <summary>
    /// The signal as read for this update (for the audit entry) and as saved, or the field errors; all null if it
    /// doesn't exist.
    /// </summary>
    public async Task<(Signal? Before, Signal? Signal, Dictionary<string, string[]>? Errors)> UpdateAsync(
        int id, SignalInput input, CancellationToken cancellationToken = default)
    {
        var signal = await db.Signals.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (signal is null)
        {
            return (null, null, null);
        }

        var before = new Signal { Id = signal.Id, Title = signal.Title, Filter = signal.Filter, CreatedAt = signal.CreatedAt, UpdatedAt = signal.UpdatedAt };
        if (Apply(input, signal) is { } errors)
        {
            return (null, null, errors);
        }

        signal.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return (before, signal, null);
    }

    /// <summary>False if it doesn't exist.</summary>
    public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default) =>
        await db.Signals.Where(s => s.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;

    /// <summary>
    /// The selected signals' filters joined with <c>and</c>, then <paramref name="filter"/> (the user's own) on the end.
    /// Ids with no signal (deleted meanwhile) are skipped. Error = a stored filter no longer parses.
    /// </summary>
    public async Task<(Predicate? Filter, string? Error)> CombineAsync(
        IReadOnlyCollection<int> ids, Predicate? filter, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
        {
            return (filter, null);
        }

        var signals = await db.Signals.AsNoTracking().Where(s => ids.Contains(s.Id)).OrderBy(s => s.Id).ToListAsync(cancellationToken);
        Predicate? combined = null;
        foreach (var signal in signals)
        {
            try
            {
                combined = And(combined, TqlParser.Parse(signal.Filter));
            }
            catch (TqlException ex)
            {
                return (null, $"Signal “{signal.Title}” has an invalid filter: {ex.Message}");
            }
        }

        return (And(combined, filter), null);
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

    private static Predicate? And(Predicate? left, Predicate? right) =>
        left is null ? right : right is null ? left : new AndPredicate(left, right, new TextSpan(0, 0));

    /// <summary>Copies valid input onto <paramref name="signal"/>; returns the errors instead if any field is invalid.</summary>
    private static Dictionary<string, string[]>? Apply(SignalInput input, Signal signal)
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
                TqlParser.Parse(filter);
            }
            catch (TqlException ex)
            {
                errors["filter"] = [ex.Message];
            }
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        signal.Title = title;
        signal.Filter = filter;
        return null;
    }
}
