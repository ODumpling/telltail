using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using TellTail.Core.Events;

namespace TellTail.Ingest.Text;

/// <summary>An event's pattern: its <see cref="Key"/> (<see cref="LogEvent.Pattern"/>) and how it reads.</summary>
/// <param name="Key">16 lowercase hex digits, the same for every event of the pattern.</param>
/// <param name="Text">
/// The message template for a templated event; otherwise the message masked (<see cref="MessageMasker"/>). Either is cut
/// to <see cref="MessageMasker.MaxLength"/> characters, then <c>…</c>.
/// </param>
/// <param name="Templated">
/// Whether the event has a message template: one other than its message, or one sent apart from it with a property
/// (<c>{Name}</c>) in it.
/// </param>
public sealed record EventPattern(string Key, string Text, bool Templated);

/// <summary>
/// Log patterns: events that say the same thing share a pattern, so a few patterns sum up many events. Set at ingest
/// (<see cref="LogEvent.Pattern"/>, <c>@Pattern</c>).
/// </summary>
/// <remarks>
/// An event with a message template (one that differs from its message, as CLEF <c>@mt</c> gives, or one the source sent
/// apart from the message with a property token in it, <see cref="LogEvent.ExplicitTemplate"/>, whose properties may all
/// be missing) takes the template's pattern: its events are the event type's (<c>@EventType</c>), unless the client set
/// the type itself. Plain text with braces in it (<c>got status {200}</c>) is plain text. An event without a template
/// takes its message masked (<see cref="MessageMasker"/>), so <c>Disk 91% full on /dev/sda1</c> and
/// <c>Disk 97% full on /dev/sdb2</c> share <c>Disk &lt;n&gt;% full on &lt;path&gt;</c>. The key hashes the kind and
/// the text (SHA-256, first 8 bytes), versioned so that a change to masking starts new patterns instead of reusing keys.
/// Pure and deterministic, so the text is worked out again from any event of the pattern and its key
/// (<see cref="Of(string, string, string)"/>).
/// </remarks>
public static class EventPatterns
{
    /// <summary>Hex digits in a key.</summary>
    public const int KeyLength = 16;

    // Bumped when what a pattern is made of changes (masking, the kinds), so a new scheme never shares an old key.
    private const string Version = "v1";

    /// <summary>Whether <paramref name="value"/> is a pattern key (16 lowercase hex digits).</summary>
    public static bool IsKey(string? value) =>
        value is { Length: KeyLength } && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    /// <summary>
    /// The pattern of an event with <paramref name="messageTemplate"/> and <paramref name="message"/>;
    /// <paramref name="explicitTemplate"/> as <see cref="LogEvent.ExplicitTemplate"/>.
    /// </summary>
    public static EventPattern Of(string messageTemplate, string message, bool explicitTemplate = false)
    {
        ArgumentNullException.ThrowIfNull(messageTemplate);
        ArgumentNullException.ThrowIfNull(message);
        // A template whose properties are all missing renders as itself: when the source sent it as a template, it is
        // still one (the same pattern as its events that have them).
        if (!string.Equals(messageTemplate, message, StringComparison.Ordinal)
            || (explicitTemplate && MessageTemplates.HasProperty(messageTemplate)))
        {
            return new EventPattern(Key('t', messageTemplate), Shorten(messageTemplate), Templated: true);
        }

        var masked = MessageMasker.Mask(message);
        return new EventPattern(Key('m', masked), masked, Templated: false);
    }

    /// <summary>The pattern of <paramref name="e"/>.</summary>
    public static EventPattern Of(LogEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return Of(e.MessageTemplate, e.Message, e.ExplicitTemplate);
    }

    /// <summary>
    /// The pattern <paramref name="key"/> of a stored event with <paramref name="messageTemplate"/> and
    /// <paramref name="message"/>: a stored event doesn't say whether its template was explicit
    /// (<see cref="LogEvent.ExplicitTemplate"/>), so the reading whose key is <paramref name="key"/>; the plain reading
    /// when neither is (the key is from another version, or a client's).
    /// </summary>
    public static EventPattern Of(string messageTemplate, string message, string? key)
    {
        var plain = Of(messageTemplate, message);
        if (key is null || plain.Key == key || plain.Templated)
        {
            return plain;
        }

        var templated = Of(messageTemplate, message, explicitTemplate: true);
        return templated.Key == key ? templated : plain;
    }

    /// <summary>
    /// Whether <paramref name="e"/>'s template is one though its message is the same (all its properties missing): sent
    /// apart from the message (<see cref="LogEvent.ExplicitTemplate"/>), or, for an event read back (stored or queued, which
    /// don't keep that), given the template's pattern. Forwarding sends such a template as one, so the receiver gives the
    /// event the same pattern.
    /// </summary>
    public static bool IsTemplateAlone(LogEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return string.Equals(e.MessageTemplate, e.Message, StringComparison.Ordinal)
            && MessageTemplates.HasProperty(e.MessageTemplate)
            && (e.ExplicitTemplate || (e.Pattern is { } key && Key('t', e.MessageTemplate) == key));
    }

    /// <summary>
    /// <paramref name="events"/> with their <see cref="LogEvent.Pattern"/> set (a new list; the events are copies). An event
    /// whose pattern can't be worked out (a bug: it would throw) gets none and is passed to <paramref name="failed"/>: a
    /// bug here must cost an event its pattern, never the request that carried it (which a client would retry for good).
    /// </summary>
    public static IReadOnlyList<LogEvent> Assign(IReadOnlyList<LogEvent> events, Action<Exception>? failed = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        var assigned = new LogEvent[events.Count];
        for (var i = 0; i < assigned.Length; i++)
        {
            var e = events[i];
            string? pattern;
            try
            {
                pattern = Of(e).Key;
            }
            catch (Exception ex)
            {
                failed?.Invoke(ex);
                pattern = null;
            }

            assigned[i] = e with { Pattern = pattern };
        }

        return assigned;
    }

    // A templated pattern's text: the template, cut like a masked one (its key is the whole template's).
    private static string Shorten(string template) =>
        template.Length <= MessageMasker.MaxLength
            ? template
            : template[..(char.IsHighSurrogate(template[MessageMasker.MaxLength - 1]) ? MessageMasker.MaxLength - 1 : MessageMasker.MaxLength)]
                + MessageMasker.Cut;

    private static string Key(char kind, string text)
    {
        var length = Encoding.UTF8.GetMaxByteCount(text.Length) + Version.Length + 3;
        var rented = length <= 1024 ? null : ArrayPool<byte>.Shared.Rent(length);
        try
        {
            Span<byte> buffer = rented ?? stackalloc byte[length];
            var written = Encoding.UTF8.GetBytes(Version, buffer);
            buffer[written++] = (byte)'\n';
            buffer[written++] = (byte)kind;
            buffer[written++] = (byte)'\n';
            written += Encoding.UTF8.GetBytes(text, buffer[written..]);

            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(buffer[..written], hash);
            return Convert.ToHexStringLower(hash[..(KeyLength / 2)]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
