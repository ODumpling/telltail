using TellTail.Core.Storage;

namespace TellTail.Storage.Embedded;

// Profile segments written before frame ids (SegmentInfo.FrameIdsFormat) hold every frame's name in their stacks, and are
// read at that cost (#280) until compaction merges them or retention deletes them. Compaction leaves alone a segment that is
// already big enough, so the server's compaction pass also rewrites a few of the others each time (#303), one at a time
// through RewriteAsync, until none is left.
public sealed partial class DuckDbEventStore
{
    /// <summary>
    /// Rewrites up to <paramref name="maxSegments"/> local profile segments written before frame ids
    /// (<see cref="SegmentInfo.FrameIdsFormat"/>), newest data first (the most read), each into one with frame ids and a
    /// frames file, dropping the rows <paramref name="policy"/> has expired as of <paramref name="now"/>, as compaction
    /// does. Archived segments are left as they are: rewriting one means downloading it and uploading the result. Runs
    /// under the maintenance lock, like compaction; stops (<see cref="ProfileUpgradeResult.Paused"/>) while rewrites aren't
    /// allowed (<see cref="RewritesAllowed"/>). A segment whose rewrite fails is reported and tried again next time; it
    /// doesn't count against <paramref name="maxSegments"/> or stop the others.
    /// </summary>
    public async Task<ProfileUpgradeResult> UpgradeProfileSegmentsAsync(
        RetentionPolicy policy, DateTimeOffset now, int maxSegments, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        await _maintenanceLock.WaitAsync(cancellationToken);
        try
        {
            IReadOnlyList<SegmentInfo> segments;
            await using (var connection = await OpenConnectionAsync(cancellationToken))
            {
                segments = await ReadSegmentsAsync(connection, ProfileSignal, id: null, cancellationToken);
            }

            // Newest data first, as listed.
            var older = segments.Where(s => s.ArchiveKey is null && s.Format < SegmentInfo.FrameIdsFormat).ToList();
            var result = new ProfileUpgradeResult(0, older.Count, 0, 0);
            var expiry = Expiry.For(ProfileSignal, policy, now);
            var unreadable = new List<UnreadableSegment>();
            foreach (var segment in older)
            {
                if (result.Upgraded >= maxSegments)
                {
                    break;
                }

                if (!RewritesAllowed())
                {
                    return result with { Paused = true, Unreadable = unreadable };
                }

                Rewrite? rewrite;
                try
                {
                    rewrite = await RewriteAsync(ProfileSignal, [segment], expiry, cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    unreadable.Add(new UnreadableSegment(segment.Path, $"it couldn't be rewritten with frame ids ({ex.Message})"));
                    continue;
                }

                if (rewrite is null)
                {
                    // Rewrites not allowed any more (checked again before the commit), or the segment no longer cataloged.
                    if (!RewritesAllowed())
                    {
                        return result with { Paused = true, Unreadable = unreadable };
                    }

                    result = result with { Remaining = result.Remaining - 1 };
                    continue;
                }

                result = result with
                {
                    Upgraded = result.Upgraded + 1,
                    Remaining = result.Remaining - 1,
                    RowsDropped = result.RowsDropped + rewrite.RowsDropped,
                    BytesBefore = result.BytesBefore + segment.Bytes,
                    BytesAfter = result.BytesAfter + (rewrite.Output is null ? 0 : rewrite.Output.Bytes + FileLength(FullPath(rewrite.Output.Frames!))),
                };
            }

            return result with { Unreadable = unreadable };
        }
        finally
        {
            _maintenanceLock.Release();
        }
    }
}

/// <summary>
/// What <see cref="DuckDbEventStore.UpgradeProfileSegmentsAsync"/> did: profile segments rewritten with frame ids, those
/// still to do (local ones of an older format), rows dropped as expired, and the bytes before and after (the rewritten
/// segments' frames files included).
/// </summary>
/// <param name="Paused">Stopped early because rewrites are not allowed (an event migration is copying segments).</param>
public sealed record ProfileUpgradeResult(int Upgraded, int Remaining, long BytesBefore, long BytesAfter, bool Paused = false)
{
    public long RowsDropped { get; init; }

    /// <summary>Segments whose rewrite failed (a missing or damaged file, say), tried again on the next pass.</summary>
    public IReadOnlyList<UnreadableSegment> Unreadable { get; init; } = [];
}
