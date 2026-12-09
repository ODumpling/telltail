using System.Data.Common;
using System.Text.RegularExpressions;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;

namespace TellTail.Storage.ClickHouse;

// Spilling to disk: sorts that spill at their byte limit alone, whatever the server's free memory (see
// ReadSpillingSortAsync), and the tests' two-level aggregations.
public sealed partial class ClickHouseEventStore
{
    /// <summary>
    /// The setting that makes a query's sorts spill at their byte limit alone (see <see cref="ReadSpillingSortAsync"/>).
    /// A server before ClickHouse 24.12 doesn't know it, and a settings profile may forbid changing it: such a server
    /// rejects the query, which then runs again without it.
    /// </summary>
    internal const string SortRatioSetting = "max_bytes_ratio_before_external_sort";

    /// <summary>
    /// How long the queries that send <see cref="SortRatioSetting"/> leave it out after the server rejected it, before
    /// one query sends it again: an upgrade, a changed profile or another replica may take it by then. (Behind a load
    /// balancer over servers of mixed versions, one rejection leaves it out on every replica for that long.)
    /// </summary>
    internal static readonly TimeSpan SortRatioRetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The size of the blocks a spilled sort writes (prefer_external_sort_block_bytes; 16 MiB by default), which its merge
    /// of the files back holds one of per file: at 16 MiB, a sort that spilled hundreds of files can peak above the same
    /// sort held in memory (measured on trace search, #317). Smaller blocks make that merge slower (three to five times,
    /// measured there) and leave a sort that doesn't spill as it is.
    /// </summary>
    internal const long SpilledSortBlockBytes = 1024 * 1024;

    // The server errors that reject a query's setting, when they name it: UNKNOWN_SETTING (a server before 24.12),
    // SETTING_CONSTRAINT_VIOLATION (a profile's const or readonly, min, max or disallowed values) and READONLY (a readonly
    // user, or a profile that doesn't let this source set it; a readonly user whose profile makes the query's other
    // settings changeable in readonly mode is rejected for this one alone, and the query runs without it).
    private static readonly int[] SettingRejections = [115, 452, 164];

    // An UNKNOWN_SETTING error ends with the settings its name is close to ("Maybe you meant [...]"), which may name this
    // one when the unknown setting is another.
    private const string SettingHint = "Maybe you meant";

    // NeverRejected while the server takes SortRatioSetting (every query sends it); otherwise when (Time's timestamp) the
    // server last rejected it, or when the one query trying it again (the probe) claimed that: the others leave it out
    // until the probe settles. A monotonic timestamp: a wall clock set back would leave the setting out for as much
    // longer. One for every query that sends it: whether the server takes it doesn't depend on the query.
    private const long NeverRejected = long.MinValue;
    private long _sortRatioRejectedAt = NeverRejected;

    /// <summary>Tests: the clock (its monotonic timestamps) that times <see cref="SortRatioRetryAfter"/>.</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>
    /// Tests: makes the service map's, service performance's and the trace reads' aggregations two-level whatever their
    /// size. ClickHouse spills only a two-level aggregation, which a few spans never become, so the spill settings alone
    /// don't spill them.
    /// </summary>
    internal bool ForceTwoLevelAggregation { get; set; }

    // The settings that make an aggregation two-level from its first key when ForceTwoLevelAggregation is set.
    private void AddTwoLevelAggregation(Dictionary<string, object> settings)
    {
        if (ForceTwoLevelAggregation)
        {
            settings["group_by_two_level_threshold"] = 1;
            settings["group_by_two_level_threshold_bytes"] = 1;
        }
    }

    /// <summary>
    /// Reads a query whose sorts spill to disk at <c>max_bytes_before_external_sort</c> (in <paramref name="settings"/>),
    /// divided across the query's streams. From ClickHouse 24.12 a sort also waits until the query uses a share of the
    /// memory free when it starts (max_bytes_ratio_before_external_sort: 0 in 24.12, half from 25.1), which on a large
    /// server can come after max_memory_usage: <see cref="SortRatioSetting"/> at 0 turns that wait off, so the byte limit
    /// alone decides, as before 24.12. It applies to every sort of the query, and so do blocks of
    /// <see cref="SpilledSortBlockBytes"/> for a sort that spills. A server that rejects the ratio gets the
    /// query without it for <see cref="SortRatioRetryAfter"/>, then one query tries it again. (An aggregation spills at the
    /// lower of its byte limit and that ratio's, so it needs no such setting.)
    /// </summary>
    private async Task<T> ReadSpillingSortAsync<T>(
        string sql, ClickHouseParameterCollection parameters, Func<DbDataReader, Task<T>> read,
        Dictionary<string, object> settings, CancellationToken cancellationToken)
    {
        settings = new Dictionary<string, object>(settings) { ["prefer_external_sort_block_bytes"] = SpilledSortBlockBytes };
        if (SortRatioToSend() is { } sent)
        {
            var settled = false;
            try
            {
                var result = await ReadAsync(sql, parameters, read, cancellationToken,
                    settings: new Dictionary<string, object>(settings) { [SortRatioSetting] = 0 });
                settled = true;
                if (sent != NeverRejected)
                {
                    // The probe: the server takes it now.
                    Interlocked.CompareExchange(ref _sortRatioRejectedAt, NeverRejected, sent);
                }

                return result;
            }
            catch (ClickHouseServerException e) when (RejectsSortRatio(e))
            {
                // Without it a sort spills only once the query also uses that share of the memory free when it starts
                // (or, before 24.12, at its byte limit alone). The rejected query sent no rows.
                settled = true;
                Interlocked.Exchange(ref _sortRatioRejectedAt, Time.GetTimestamp());
            }
            finally
            {
                // A probe that failed otherwise (or was cancelled) tells nothing: the next query tries again.
                if (!settled && sent != NeverRejected)
                {
                    Interlocked.CompareExchange(ref _sortRatioRejectedAt, RetryNow(), sent);
                }
            }

            // Not run again once cancelled (nor a kill sent for a query that never started).
            cancellationToken.ThrowIfCancellationRequested();
        }

        return await ReadAsync(sql, parameters, read, cancellationToken, settings: settings);
    }

    // Whether this query sends SortRatioSetting: null to leave it out, else the state it saw, NeverRejected or, for the
    // one query that claimed the probe once the retry time passed, the timestamp it claimed it at.
    private long? SortRatioToSend()
    {
        var rejectedAt = Interlocked.Read(ref _sortRatioRejectedAt);
        if (rejectedAt == NeverRejected)
        {
            return NeverRejected;
        }

        if (Time.GetElapsedTime(rejectedAt) < SortRatioRetryAfter)
        {
            return null;
        }

        // Claimed by moving the timestamp to now: the other queries leave it out until this probe settles (or for the
        // retry time, should it never do so).
        var claimed = Time.GetTimestamp();
        if (claimed == NeverRejected)
        {
            claimed++;
        }

        return Interlocked.CompareExchange(ref _sortRatioRejectedAt, claimed, rejectedAt) == rejectedAt ? claimed : null;
    }

    // A rejection time whose retry time has passed.
    private long RetryNow() => Time.GetTimestamp() - (long)(SortRatioRetryAfter.TotalSeconds * Time.TimestampFrequency) - 1;

    // Whether a rejection names SortRatioSetting itself, not a setting whose name starts with it, before any hint.
    private static bool RejectsSortRatio(ClickHouseServerException e)
    {
        var message = e.Message;
        var hint = message.IndexOf(SettingHint, StringComparison.Ordinal);
        return SettingRejections.Contains(e.ErrorCode) && SortRatioName().IsMatch(hint < 0 ? message : message[..hint]);
    }

    [GeneratedRegex($"(?<![A-Za-z0-9_]){SortRatioSetting}(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex SortRatioName();
}
