namespace TellTail.Core.Access;

/// <summary>
/// Marks the store reads made for a caller an access policy applies to (<see cref="AccessScope.IsRestricted"/>), for what
/// a store must do differently for them whatever the read (#430): the embedded store's archive charges such a read no
/// bytes of archived segments, and by default reads none (<c>Storage:Archive:RestrictedReads</c>), since a limit in bytes
/// would tell the caller how much archived data their scope leaves out. The scoped read services
/// (<see cref="ScopedEventQuery"/>, ...) enter it around the store's call; so does what reads the store directly on such a
/// caller's behalf.
/// </summary>
/// <remarks>
/// Ambient (an <see cref="AsyncLocal{T}"/>), as the store's own query lease is: it flows into what the read awaits, and
/// back out of it when <see cref="Enter"/>'s result is disposed. Enter it only inside an <c>async</c> method, which keeps
/// the change from flowing back to its caller even if it isn't disposed.
/// </remarks>
public static class RestrictedReads
{
    private static readonly AsyncLocal<bool> s_active = new();

    /// <summary>Whether the reads made now are for a caller an access policy applies to.</summary>
    public static bool Active => s_active.Value;

    /// <summary>Marks the reads made until the result is disposed as for a restricted caller.</summary>
    public static Mark Enter()
    {
        var previous = s_active.Value;
        s_active.Value = true;
        return new Mark(previous, restore: true);
    }

    /// <summary>Enters the mark when <paramref name="scope"/> is restricted; else changes nothing.</summary>
    public static Mark EnterFor(AccessScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.IsRestricted ? Enter() : default;
    }

    /// <summary>Puts back what was marked before <see cref="Enter"/> (the default one changes nothing).</summary>
    public readonly struct Mark : IDisposable
    {
        private readonly bool _previous;
        private readonly bool _restore;

        internal Mark(bool previous, bool restore)
        {
            _previous = previous;
            _restore = restore;
        }

        public void Dispose()
        {
            if (_restore)
            {
                s_active.Value = _previous;
            }
        }
    }
}
