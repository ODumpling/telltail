using TellTail.Core.Storage;

namespace TellTail.Storage.Embedded;

// Profile segments written before frame ids (SegmentInfo.FrameIdsFormat) hold every frame's name in their stacks, and are
// read at that cost (#280) until compaction merges them or retention deletes them. Compaction leaves alone a segment that is
// already big enough, so the server's compaction pass also rewrites a few of the others each time (#303), one at a time
// through RewriteAsync, until none is left.
public sealed partial class DuckDbEventStore
{
    // Older profile segments whose rewrite, or the read of their stacks' sizes, failed in an earlier upgrade, each with the
    // count of failures when it last did: tried after the others, the longest since failing first, so a few that keep
    // failing don't take every call's tries, and one that failed once among them gets its turn again. Under the
    // maintenance lock.
    private readonly Dictionary<Guid, long> _upgradeFailures = [];
    private long _upgradeFailureCount;

    /// <summary>
    /// Rewrites up to <paramref name="maxSegments"/> local profile segments written before frame ids
    /// (<see cref="SegmentInfo.FrameIdsFormat"/>), newest data first (the most read), each into one with frame ids and a
    /// frames file, dropping the rows <paramref name="policy"/> has expired as of <paramref name="now"/>, as compaction
    /// does. Archived segments are left as they are: rewriting one means downloading it and uploading the result. So is
    /// one whose stacks' sizes (<see cref="SegmentInfo.StackBytes"/>) are over <paramref name="maxStackBytes"/>, as a
    /// rewrite sorts all its rows, like a merge (<c>Storage:Compaction:MaxProfileStackBytes</c>); at 0 or less, none is
    /// rewritten. A size the catalog lacks is read from the file (and recorded) when the segment's turn comes. Runs under
    /// the maintenance lock, like compaction; does nothing (<see cref="ProfileUpgradeResult.Paused"/>) while rewrites
    /// aren't allowed (<see cref="RewritesAllowed"/>), and stops before the next segment once they stop being. A segment
    /// whose rewrite or size read fails is reported, tried again next time after the others (those that failed longest
    /// ago first), and doesn't count against <paramref name="maxSegments"/>; but each rewrite and each
    /// size read is a try, and a call makes no more than twice <paramref name="maxSegments"/>, so failures every segment
    /// meets (a full disk) cost a call no more than that.
    /// </summary>
    public async Task<ProfileUpgradeResult> UpgradeProfileSegmentsAsync(
        RetentionPolicy policy, DateTimeOffset now, int maxSegments, long maxStackBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (maxStackBytes <= 0)
        {
            return ProfileUpgradeResult.None;
        }

        await _maintenanceLock.WaitAsync(cancellationToken);
        try
        {
            if (!RewritesAllowed())
            {
                return await CountAsync(ProfileUpgradeResult.None with { Paused = true });
            }

            IReadOnlyList<SegmentInfo> segments;
            await using (var connection = await OpenConnectionAsync(cancellationToken))
            {
                segments = await ReadSegmentsAsync(connection, ProfileSignal, id: null, cancellationToken);
            }

            // Newest data first, as listed (the sort is stable), then those that failed before, the longest since failing first.
            var older = segments.Where(Older).OrderBy(s => _upgradeFailures.GetValueOrDefault(s.Id)).ToList();
            var result = ProfileUpgradeResult.None;
            var unreadable = new List<UnreadableSegment>();
            var expiry = Expiry.For(ProfileSignal, policy, now);
            var maxTries = 2L * maxSegments;
            var tries = 0L;
            foreach (var listed in older)
            {
                if (result.Upgraded >= maxSegments || tries >= maxTries)
                {
                    break;
                }

                // Before each segment, as a size read records what it reads too: nothing more once a migration starts.
                if (!RewritesAllowed())
                {
                    result = result with { Paused = true };
                    break;
                }

                var segment = listed;
                var sizeRead = segment.StackBytes is null;
                if (sizeRead)
                {
                    tries++;
                    var (filled, sizeUnreadable) = await BackfillStackBytesAsync(ProfileSignal, [segment], _ => true, cancellationToken);
                    segment = filled[0];
                    if (sizeUnreadable.Count > 0)
                    {
                        unreadable.AddRange(sizeUnreadable);
                        Failed(segment.Id);
                        continue;
                    }

                    // A size is read only while the catalog lacks it, so whatever failed before was this read.
                    _upgradeFailures.Remove(segment.Id);
                }

                if (segment.StackBytes > maxStackBytes)
                {
                    continue;
                }

                if (tries >= maxTries)
                {
                    break;
                }

                if (sizeRead && !RewritesAllowed())
                {
                    result = result with { Paused = true };
                    break;
                }

                tries++;
                Rewrite? rewrite;
                try
                {
                    rewrite = await RewriteAsync(ProfileSignal, [segment], expiry, cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    unreadable.Add(new UnreadableSegment(segment.Path, $"it couldn't be rewritten with frame ids ({ex.Message})"));
                    Failed(segment.Id);
                    result = result with { Failed = result.Failed + 1 };
                    continue;
                }

                if (rewrite is null)
                {
                    // Rewrites not allowed (checked again before the commit), or the segment no longer cataloged.
                    if (!RewritesAllowed())
                    {
                        result = result with { Paused = true };
                        break;
                    }

                    continue;
                }

                _upgradeFailures.Remove(segment.Id);
                result = result with
                {
                    Upgraded = result.Upgraded + 1,
                    RowsDropped = result.RowsDropped + rewrite.RowsDropped,
                    BytesBefore = result.BytesBefore + segment.Bytes,
                    BytesAfter = result.BytesAfter + (rewrite.Output is not { } output
                        ? 0
                        : output.Bytes + (output.Frames is { } frames ? FileLength(FullPath(frames)) : 0)),
                };
            }

            return await CountAsync(result with { Unreadable = unreadable });
        }
        finally
        {
            _maintenanceLock.Release();
        }

        void Failed(Guid id) => _upgradeFailures[id] = ++_upgradeFailureCount;

        static bool Older(SegmentInfo s) => s.ArchiveKey is null && s.Format < SegmentInfo.FrameIdsFormat;

        // Still to do and left as they are, as the catalog now stands: whatever happened to each one tried.
        async Task<ProfileUpgradeResult> CountAsync(ProfileUpgradeResult result)
        {
            IReadOnlyList<SegmentInfo> segments;
            await using (var connection = await OpenConnectionAsync(cancellationToken))
            {
                segments = await ReadSegmentsAsync(connection, ProfileSignal, id: null, cancellationToken);
            }

            var older = segments.Where(Older).ToList();
            var ids = older.Select(s => s.Id).ToHashSet();
            foreach (var id in _upgradeFailures.Keys.Where(id => !ids.Contains(id)).ToList())
            {
                _upgradeFailures.Remove(id);
            }

            var tooLarge = older.Count(s => s.StackBytes > maxStackBytes);
            return result with { Remaining = older.Count - tooLarge, TooLarge = tooLarge };
        }
    }
}

/// <summary>
/// What <see cref="DuckDbEventStore.UpgradeProfileSegmentsAsync"/> did: profile segments rewritten with frame ids (those
/// whose rows had all expired, removed, among them), those still to do (local ones of an older format within the stack
/// bytes limit, or whose size is unknown), rows dropped as expired, and the bytes before and after (the rewritten
/// segments' frames files included).
/// </summary>
public sealed record ProfileUpgradeResult(int Upgraded, int Remaining, long BytesBefore, long BytesAfter)
{
    public static ProfileUpgradeResult None { get; } = new(0, 0, 0, 0);

    /// <summary>Stopped, or did nothing, because rewrites are not allowed (an event migration is copying segments).</summary>
    public bool Paused { get; init; }

    public long RowsDropped { get; init; }

    /// <summary>Rewrites that failed (each also in <see cref="Unreadable"/>).</summary>
    public int Failed { get; init; }

    /// <summary>Local segments of an older format left as they are: their stacks are over the limit on stack bytes.</summary>
    public int TooLarge { get; init; }

    /// <summary>Segments whose rewrite failed (a missing or damaged file, say), or whose size couldn't be read, tried again on the next call.</summary>
    public IReadOnlyList<UnreadableSegment> Unreadable { get; init; } = [];
}
