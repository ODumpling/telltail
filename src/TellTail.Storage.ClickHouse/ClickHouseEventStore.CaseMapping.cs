using System.Globalization;
using TellTail.Core.Events;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    // Marks the end of the mapping's rows (one past the last code point), so a result cut short is noticed.
    private const int CaseMappingEnd = 0x110000;

    // Every code point (U+0080 and up, without surrogates) as UTF-8, and its lower-case form as ci_contains has it,
    // where the two differ, then the end marker. The server's own Unicode data decides, so it may know newer characters
    // than ours. The code points come from an array, not a table, so a limit on rows read doesn't apply, and the query
    // sets the profile limits that could stop it or cut it short.
    private static readonly string CaseMappingSql =
        "SELECT c, lowered FROM (SELECT c, lowered FROM (SELECT toUInt32(arrayJoin(range(128, 1114112))) AS c, multiIf("
        + "c < 0x800, char(bitOr(0xC0, bitShiftRight(c, 6)), bitOr(0x80, bitAnd(c, 0x3F))), "
        + "c < 0x10000, char(bitOr(0xE0, bitShiftRight(c, 12)), bitOr(0x80, bitAnd(bitShiftRight(c, 6), 0x3F)), bitOr(0x80, bitAnd(c, 0x3F))), "
        + "char(bitOr(0xF0, bitShiftRight(c, 18)), bitOr(0x80, bitAnd(bitShiftRight(c, 12), 0x3F)), bitOr(0x80, bitAnd(bitShiftRight(c, 6), 0x3F)), bitOr(0x80, bitAnd(c, 0x3F)))"
        + $") AS text, {ClickHouseDialect.Lower("text")} AS lowered WHERE c < 0xD800 OR c > 0xDFFF) WHERE lowered != text "
        + $"UNION ALL SELECT toUInt32({CaseMappingEnd}) AS c, '' AS lowered) ORDER BY c "
        + "SETTINGS max_rows_to_read = 0, max_result_rows = 0, read_overflow_mode = 'throw', "
        + "result_overflow_mode = 'throw', limit = 0, offset = 0";

    // How long the one read of the mapping may take before it is killed and reported as failed.
    private static readonly TimeSpan CaseMappingTimeout = TimeSpan.FromMinutes(1);

    private readonly Lock _caseMappingLock = new();
    private Task<CaseMapping>? _caseMapping;

    /// <summary>
    /// How this server lower-cases text for <c>ci_contains</c> (<c>lowerUTF8</c>, whose Unicode data comes with the
    /// server build). Read once, when first needed; a failed read is tried again next time.
    /// </summary>
    public Task<CaseMapping> CaseMappingAsync(CancellationToken cancellationToken = default)
    {
        Task<CaseMapping> read;
        lock (_caseMappingLock)
        {
            if (_caseMapping is null || _caseMapping.IsFaulted || _caseMapping.IsCanceled)
            {
                // Not tied to one caller's cancellation: others may be waiting for it too.
                _caseMapping = ReadCaseMappingAsync();
            }

            read = _caseMapping;
        }

        return read.WaitAsync(cancellationToken);
    }

    private async Task<CaseMapping> ReadCaseMappingAsync()
    {
        using var timeout = new CancellationTokenSource(CaseMappingTimeout);
        try
        {
            var lower = await ReadAsync(CaseMappingSql, null, async reader =>
            {
                var lower = new Dictionary<int, string>();
                var ended = false;
                while (await reader.ReadAsync(timeout.Token))
                {
                    var code = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
                    ended = code == CaseMappingEnd;
                    if (!ended)
                    {
                        lower[code] = reader.GetString(1);
                    }
                }

                return ended ? lower : throw new InvalidDataException("The result was cut short.");
            }, timeout.Token);

            return CaseMapping.FromCodePoints(lower);
        }
        catch (Exception ex)
        {
            // Read on its own deadline, so a cancellation here is a timeout.
            var reason = ex is OperationCanceledException ? $"it took longer than {CaseMappingTimeout.TotalSeconds:0} s" : ex.Message;
            throw new InvalidOperationException($"Couldn't read how ClickHouse lower-cases text (for ci_contains): {reason}", ex);
        }
    }
}
