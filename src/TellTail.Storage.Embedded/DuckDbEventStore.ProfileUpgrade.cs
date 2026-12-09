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
    /// does. Archived segments are left as they are: rewriting one means downloading it and uploading the result. So is
    /// one whose stacks' sizes (<see cref="SegmentInfo.StackBytes"/>, read from the file when the catalog lacks them) are
    /// over <paramref name="maxStackBytes"/>, as a rewrite sorts all its rows, like a merge
    /// (<c>Storage:Compaction:MaxProfileStackBytes</c>); at 0 or less, none is rewritten. Runs under the maintenance lock,
    /// like compaction; stops (<see cref="ProfileUpgradeResult.Paused"/>) while rewrites aren't allowed
    /// (<see cref="RewritesAllowed"/>). A segment whose rewrite fails is reported and tried again next time; it doesn't
    /// count against <paramref name="maxSegments"/> or stop the others, but no more than twice that many rewrites are
    /// tried in all, so a failure every segment meets (a full disk) costs a call no more than that.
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
            static bool Older(SegmentInfo s) => s.ArchiveKey is null && s.Format < SegmentInfo.FrameIdsFormat;

            IReadOnlyList<SegmentInfo> segments;
            await using (var connection = await OpenConnectionAsync(cancellationToken))
            {
                segments = await ReadSegmentsAsync(connection, ProfileSignal, id: null, cancellationToken);
            }

            var (filled, unreadableSizes) = await BackfillStackBytesAsync(ProfileSignal, segments, Older, cancellationToken);
            var unreadable = new List<UnreadableSegment>(unreadableSizes);

            // Newest data first, as listed; one whose size is unknown (its file unreadable: reported) waits for it to be read.
            var older = filled.Where(Older).ToList();
            var tooLarge = older.Count(s => s.StackBytes > maxStackBytes);
            var result = ProfileUpgradeResult.None with { TooLarge = tooLarge };
            var expiry = Expiry.For(ProfileSignal, policy, now);
            var attempts = 0;
            foreach (var segment in older.Where(s => s.StackBytes <= maxStackBytes))
            {
                if (result.Upgraded >= maxSegments || attempts >= 2 * maxSegments)
                {
                    break;
                }

                if (!RewritesAllowed())
                {
                    result = result with { Paused = true };
                    break;
                }

                attempts++;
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
                    // Rewrites not allowed (checked again before the commit), or the segment no longer cataloged.
                    if (!RewritesAllowed())
                    {
                        result = result with { Paused = true };
                        break;
                    }

                    continue;
                }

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

            // Still to do, as the catalog now stands: whatever happened to each one tried.
            await using (var connection = await OpenConnectionAsync(cancellationToken))
            {
                segments = await ReadSegmentsAsync(connection, ProfileSignal, id: null, cancellationToken);
            }

            var sizes = filled.ToDictionary(s => s.Id, s => s.StackBytes);
            var remaining = segments.Count(s => Older(s) && !((s.StackBytes ?? sizes.GetValueOrDefault(s.Id)) > maxStackBytes));
            return result with { Remaining = remaining, Unreadable = unreadable };
        }
        finally
        {
            _maintenanceLock.Release();
        }
    }
}

/// <summary>
/// What <see cref="DuckDbEventStore.UpgradeProfileSegmentsAsync"/> did: profile segments rewritten with frame ids (those
/// whose rows had all expired, removed, among them), those still to do (local ones of an older format within the stack
/// bytes limit), rows dropped as expired, and the bytes before and after (the rewritten segments' frames files included).
/// </summary>
public sealed record ProfileUpgradeResult(int Upgraded, int Remaining, long BytesBefore, long BytesAfter)
{
    public static ProfileUpgradeResult None { get; } = new(0, 0, 0, 0);

    /// <summary>Stopped early because rewrites are not allowed (an event migration is copying segments).</summary>
    public bool Paused { get; init; }

    public long RowsDropped { get; init; }

    /// <summary>Local segments of an older format left as they are: their stacks are over the limit on stack bytes.</summary>
    public int TooLarge { get; init; }

    /// <summary>Segments whose rewrite failed (a missing or damaged file, say), or whose size couldn't be read, tried again on the next pass.</summary>
    public IReadOnlyList<UnreadableSegment> Unreadable { get; init; } = [];
}
