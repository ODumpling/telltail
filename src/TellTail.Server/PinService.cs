using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TellTail.Core.Events;
using TellTail.Data;
using TellTail.Data.Pins;

namespace TellTail.Server;

/// <summary>Who pinned an event: the signed-in user's id and name, or nulls when sign-in is off.</summary>
public sealed record PinAuthor(string? Id, string? Name);

/// <summary>
/// Pinned events (<see cref="PinnedEvent"/>): copies of stored events in the metadata store, which retention never
/// touches, so an incident's evidence and its links outlive the events' retention.
/// </summary>
public sealed class PinService(MetadataDbContext db, TimeProvider time)
{
    /// <summary>How events are stored in <see cref="PinnedEvent.Event"/>: as the API serializes them.</summary>
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 512 };

    /// <summary>Every pin without its event copy, most recently pinned first.</summary>
    public async Task<IReadOnlyList<PinnedEvent>> ListAsync(CancellationToken cancellationToken = default) =>
        // Sorted here: SQLite can't order by DateTimeOffset.
        (await Summaries().ToListAsync(cancellationToken)).OrderByDescending(p => p.PinnedAt).ThenByDescending(p => p.Timestamp).ToList();

    /// <summary>The pin without its event copy, or null.</summary>
    public Task<PinnedEvent?> GetSummaryAsync(Guid eventId, CancellationToken cancellationToken = default) =>
        Summaries().SingleOrDefaultAsync(p => p.EventId == eventId, cancellationToken);

    /// <summary>Pins with <see cref="PinnedEvent.Event"/> left empty, so the copies aren't read.</summary>
    private IQueryable<PinnedEvent> Summaries() => db.PinnedEvents.AsNoTracking().Select(p => new PinnedEvent
    {
        EventId = p.EventId,
        Timestamp = p.Timestamp,
        Level = p.Level,
        Summary = p.Summary,
        Service = p.Service,
        Event = "",
        Note = p.Note,
        PinnedAt = p.PinnedAt,
        PinnedById = p.PinnedById,
        PinnedByName = p.PinnedByName,
    });

    public Task<bool> IsPinnedAsync(Guid eventId, CancellationToken cancellationToken = default) =>
        db.PinnedEvents.AnyAsync(p => p.EventId == eventId, cancellationToken);

    public Task<PinnedEvent?> GetAsync(Guid eventId, CancellationToken cancellationToken = default) =>
        db.PinnedEvents.AsNoTracking().SingleOrDefaultAsync(p => p.EventId == eventId, cancellationToken);

    /// <summary>The pinned copy of the event, or null if it isn't pinned.</summary>
    public async Task<LogEvent?> GetEventAsync(Guid eventId, CancellationToken cancellationToken = default)
    {
        var json = await db.PinnedEvents.AsNoTracking().Where(p => p.EventId == eventId).Select(p => p.Event).SingleOrDefaultAsync(cancellationToken);
        return json is null ? null : ReadEvent(json);
    }

    public static LogEvent ReadEvent(string json) => JsonSerializer.Deserialize<LogEvent>(json, Json)!;

    /// <summary>Pins a copy of <paramref name="e"/>; null if it's already pinned.</summary>
    public async Task<PinnedEvent?> PinAsync(LogEvent e, string? note, PinAuthor author, CancellationToken cancellationToken = default)
    {
        if (await IsPinnedAsync(e.Id, cancellationToken))
        {
            return null;
        }

        var pin = new PinnedEvent
        {
            EventId = e.Id,
            Timestamp = e.Timestamp.ToUniversalTime(),
            Level = Cut(e.Level, 16)!,
            Summary = Cut(e.Message, PinnedEvent.MaxSummaryLength)!,
            Service = Cut(e.Service, PinnedEvent.MaxNameLength),
            Event = JsonSerializer.Serialize(e, Json),
            Note = note,
            PinnedAt = time.GetUtcNow(),
            PinnedById = Cut(author.Id, PinnedEvent.MaxNameLength),
            PinnedByName = Cut(author.Name, PinnedEvent.MaxNameLength),
        };
        db.PinnedEvents.Add(pin);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Pinned by someone else meanwhile (the key is taken), or a real failure.
            db.Entry(pin).State = EntityState.Detached;
            if (await db.PinnedEvents.AsNoTracking().AnyAsync(p => p.EventId == e.Id, cancellationToken))
            {
                return null;
            }

            throw;
        }

        return pin;
    }

    /// <summary>False if it isn't pinned.</summary>
    public async Task<bool> UnpinAsync(Guid eventId, CancellationToken cancellationToken = default) =>
        await db.PinnedEvents.Where(p => p.EventId == eventId).ExecuteDeleteAsync(cancellationToken) > 0;

    /// <summary>The note to store (trimmed; null when blank), or null with <paramref name="error"/> set when too long.</summary>
    public static string? NormalizeNote(string? note, out string? error)
    {
        error = null;
        var trimmed = note?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        if (trimmed.Length > PinnedEvent.MaxNoteLength)
        {
            error = $"Keep the note to {PinnedEvent.MaxNoteLength} characters or fewer.";
            return null;
        }

        return trimmed.Replace('\0', '\uFFFD');
    }

    /// <summary>
    /// At most <paramref name="max"/> characters, never splitting a surrogate pair, NULs replaced (Postgres text can't
    /// hold them).
    /// </summary>
    internal static string? Cut(string? value, int max)
    {
        value = value?.Replace('\0', '\uFFFD');
        if (value is null || value.Length <= max)
        {
            return value;
        }

        var end = char.IsHighSurrogate(value[max - 1]) ? max - 1 : max;
        return value[..end];
    }
}
