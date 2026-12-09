using System.Data.Common;
using System.Text.RegularExpressions;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;

namespace TellTail.Storage.ClickHouse;

// Sorts that spill at their byte limit alone, whatever the server's free memory (see ReadSpillingSortAsync).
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
    /// sending it again: an upgrade, a changed profile or another replica may take it by then. (Behind a load balancer
    /// over servers of mixed versions, one rejection leaves it out on every replica for that long.)
    /// </summary>
    internal static readonly TimeSpan SortRatioRetryAfter = TimeSpan.FromMinutes(5);

    // The server errors that reject a query's setting, when they name it: UNKNOWN_SETTING (a server before 24.12),
    // SETTING_CONSTRAINT_VIOLATION (a profile's const or readonly, min, max or disallowed values) and READONLY (a readonly
    // user, or a profile that doesn't let this source set it; a readonly user whose profile makes the query's other
    // settings changeable in readonly mode is rejected for this one alone, and the query runs without it).
    private static readonly int[] SettingRejections = [115, 452, 164];

    // An UNKNOWN_SETTING error ends with the settings its name is close to ("Maybe you meant [...]"), which may name this
    // one when the unknown setting is another.
    private const string SettingHint = "Maybe you meant";

    // When (Time's timestamp) the server last rejected SortRatioSetting, or NeverRejected. A monotonic timestamp: a wall
    // clock set back would leave the setting out for as much longer. One for every query that sends it: whether the
    // server takes it doesn't depend on the query.
    private const long NeverRejected = long.MinValue;
    private long _sortRatioRejectedAt = NeverRejected;

    /// <summary>Tests: the clock (its monotonic timestamps) that times <see cref="SortRatioRetryAfter"/>.</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>
    /// Reads a query whose sorts spill to disk at <c>max_bytes_before_external_sort</c> (in <paramref name="settings"/>),
    /// divided across the query's streams. From ClickHouse 24.12 a sort also waits until the query uses a share of the
    /// memory free when it starts (max_bytes_ratio_before_external_sort: 0 in 24.12, half from 25.1), which on a large
    /// server can come after max_memory_usage: <see cref="SortRatioSetting"/> at 0 turns that wait off, so the byte limit
    /// alone decides, as before 24.12. It applies to every sort of the query. A server that rejects it
    /// (<see cref="SortRatioRetryAfter"/>) gets the query without it. (An aggregation spills at the lower of its byte limit
    /// and that ratio's, so it needs no such setting.)
    /// </summary>
    private async Task<T> ReadSpillingSortAsync<T>(
        string sql, ClickHouseParameterCollection parameters, Func<DbDataReader, Task<T>> read,
        Dictionary<string, object> settings, CancellationToken cancellationToken)
    {
        if (SendsSortRatio())
        {
            try
            {
                return await ReadAsync(sql, parameters, read, cancellationToken,
                    settings: new Dictionary<string, object>(settings) { [SortRatioSetting] = 0 });
            }
            catch (ClickHouseServerException e) when (RejectsSortRatio(e))
            {
                // Without it a sort spills only once the query also uses that share of the memory free when it starts
                // (or, before 24.12, at its byte limit alone). The rejected query sent no rows.
                Interlocked.Exchange(ref _sortRatioRejectedAt, Time.GetTimestamp());
            }

            // Not run again once cancelled (nor a kill sent for a query that never started).
            cancellationToken.ThrowIfCancellationRequested();
        }

        return await ReadAsync(sql, parameters, read, cancellationToken, settings: settings);
    }

    private bool SendsSortRatio()
    {
        var rejectedAt = Interlocked.Read(ref _sortRatioRejectedAt);
        return rejectedAt == NeverRejected || Time.GetElapsedTime(rejectedAt) >= SortRatioRetryAfter;
    }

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
