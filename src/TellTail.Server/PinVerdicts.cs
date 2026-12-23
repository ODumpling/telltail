using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// Whether a scope's row filter lets each pin's copy through, remembered per scope (#362), so that listing pins under a
/// row filter reads and tests only the copies it hasn't tested before instead of every copy on every request.
/// </summary>
/// <remarks>
/// <para>
/// A verdict is a fact about two things that never change: the pin's copy and the filter. The copy is written once, when
/// pinning, and never updated (unpinning deletes it; pinning again makes a new row with a new
/// <see cref="PinKey.PinnedAt"/>), so a pin is known by its event id and when it was pinned; a restore brings rows back as
/// they were, so other nodes' verdicts stay right (the node that restores forgets its own anyway). The filter is known by the
/// scope's <see cref="AccessScope.Key"/> (what every policy of the scope says: equal keys are the same filter), with the
/// store's <see cref="CaseMapping"/> when the filter changes case; editing, adding or removing a policy makes another key.
/// A filter whose answer depends on anything else is never remembered (<see cref="CanRemember"/>): policy filters can't
/// use <c>now()</c>, computed fields or dashboard variables (<see cref="AccessScope.ParseFilter"/>), and <c>now()</c> is
/// checked here again.
/// </para>
/// <para>
/// Held in memory, per node and per tenant (a singleton of the tenant's own container), not in the metadata store: what a
/// filter matches is decided by this build's <see cref="EventPredicate"/>, so a stored verdict could outlive the code
/// that made it, and storing would turn a read into writes on every node. A node that starts (or a scope it hasn't seen)
/// tests every copy once. At most <see cref="MaxScopes"/> scopes are kept (the least recently used goes first), each with
/// a verdict for each pin there was when all were last listed (only listings remember: one pin's lookup doesn't), so
/// memory is bounded by scopes × pins. Copies are read a hundred at a time and not kept.
/// </para>
/// </remarks>
public sealed class PinVerdicts
{
    /// <summary>The most scopes whose verdicts are kept.</summary>
    public const int MaxScopes = 32;

    private static readonly Remembered None = new(new Dictionary<PinKey, bool>(), 0);

    private readonly Lock _lock = new();
    private readonly Dictionary<ScopeId, Entry> _scopes = [];
    private long _clock;
    private long _copiesTested;

    /// <summary>A pin as its verdicts know it: its event and when it was pinned (a pin made again is another).</summary>
    public readonly record struct PinKey(Guid EventId, DateTimeOffset PinnedAt);

    /// <summary>The verdicts remembered for a scope (never changed afterwards), and which version of them (0: none).</summary>
    public readonly record struct Remembered(IReadOnlyDictionary<PinKey, bool> Verdicts, long Version);

    // The filter, as the scope's key, and the case mapping it was tested with (by instance: a store reads its own once).
    private readonly record struct ScopeId(string Key, CaseMapping? Mapping);

    private sealed class Entry(Remembered remembered, long used)
    {
        public Remembered Remembered { get; set; } = remembered;

        public long Used { get; set; } = used;
    }

    /// <summary>How many copies have been tested since the node started (for tests).</summary>
    internal long CopiesTested => Interlocked.Read(ref _copiesTested);

    /// <summary>
    /// Whether verdicts under <paramref name="scope"/> may be remembered: its row filter (it has one) applies, and decides
    /// from the event alone.
    /// </summary>
    public static bool CanRemember(AccessScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope is { Problem: null, Key.Length: > 0, EventFilter: { } filter } && !filter.Nodes().Any(n => n is NowLiteral);
    }

    /// <summary>The verdicts remembered for <paramref name="scope"/> tested with <paramref name="mapping"/>; none if it can't be.</summary>
    public Remembered Get(AccessScope scope, CaseMapping? mapping)
    {
        if (!CanRemember(scope))
        {
            return None;
        }

        lock (_lock)
        {
            if (!_scopes.TryGetValue(new ScopeId(scope.Key, mapping), out var entry))
            {
                return None;
            }

            entry.Used = ++_clock;
            return entry.Remembered;
        }
    }

    /// <summary>
    /// Remembers <paramref name="verdicts"/> (a verdict for each pin there is, never changed afterwards) for
    /// <paramref name="scope"/> in place of <paramref name="basedOn"/>, what <see cref="Get"/> returned before they were
    /// worked out, so those of deleted pins go. If what is remembered changed meanwhile (another listing), both are kept
    /// instead: a verdict is never wrong, and the newer one may know pins these don't.
    /// </summary>
    public void Set(AccessScope scope, CaseMapping? mapping, Remembered basedOn, IReadOnlyDictionary<PinKey, bool> verdicts)
    {
        ArgumentNullException.ThrowIfNull(verdicts);
        if (!CanRemember(scope))
        {
            return;
        }

        lock (_lock)
        {
            var id = new ScopeId(scope.Key, mapping);
            if (_scopes.TryGetValue(id, out var entry))
            {
                if (entry.Remembered.Version != basedOn.Version)
                {
                    var merged = new Dictionary<PinKey, bool>(entry.Remembered.Verdicts);
                    foreach (var (key, allowed) in verdicts)
                    {
                        merged[key] = allowed;
                    }

                    verdicts = merged;
                }

                entry.Remembered = new Remembered(verdicts, ++_clock);
                entry.Used = _clock;
                return;
            }

            if (_scopes.Count >= MaxScopes)
            {
                _scopes.Remove(_scopes.MinBy(s => s.Value.Used).Key);
            }

            _scopes[id] = new Entry(new Remembered(verdicts, ++_clock), _clock);
        }
    }

    /// <summary>Counts copies read and tested.</summary>
    public void Tested(int copies) => Interlocked.Add(ref _copiesTested, copies);

    /// <summary>Forgets every verdict (after a restore replaced the pins: not needed to be right, but frees them).</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _scopes.Clear();
        }
    }
}
