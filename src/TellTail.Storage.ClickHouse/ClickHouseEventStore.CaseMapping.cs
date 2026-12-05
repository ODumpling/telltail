using System.Globalization;
using ClickHouse.Driver;
using TellTail.Core.Events;
using TellTail.Query.Sql;

namespace TellTail.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    // Every code point (U+0080 and up, without surrogates) as UTF-8, and its lower-case form as ci_contains has it,
    // where the two differ. The server's own Unicode data decides, so it may know newer characters than ours. The code
    // points come from an array, not a table, so a profile's limit on rows read doesn't apply.
    private static readonly string CaseMappingSql =
        "SELECT c, lowered FROM (SELECT arrayJoin(range(128, 1114112)) AS c, multiIf("
        + "c < 0x800, char(bitOr(0xC0, bitShiftRight(c, 6)), bitOr(0x80, bitAnd(c, 0x3F))), "
        + "c < 0x10000, char(bitOr(0xE0, bitShiftRight(c, 12)), bitOr(0x80, bitAnd(bitShiftRight(c, 6), 0x3F)), bitOr(0x80, bitAnd(c, 0x3F))), "
        + "char(bitOr(0xF0, bitShiftRight(c, 18)), bitOr(0x80, bitAnd(bitShiftRight(c, 12), 0x3F)), bitOr(0x80, bitAnd(bitShiftRight(c, 6), 0x3F)), bitOr(0x80, bitAnd(c, 0x3F)))"
        + $") AS text, {ClickHouseDialect.Lower("text")} AS lowered WHERE c < 0xD800 OR c > 0xDFFF) "
        + "WHERE lowered != text ORDER BY c";

    // A profile's limits must not stop or cut short the one read of the mapping (a cut-off result would be wrong).
    private static readonly Dictionary<string, object> CaseMappingSettings = new()
    {
        ["max_rows_to_read"] = 0,
        ["max_result_rows"] = 0,
        ["max_execution_time"] = 0,
        ["read_overflow_mode"] = "throw",
        ["result_overflow_mode"] = "throw",
    };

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
                _caseMapping = ReadCaseMappingAsync(CancellationToken.None);
            }

            read = _caseMapping;
        }

        return read.WaitAsync(cancellationToken);
    }

    private async Task<CaseMapping> ReadCaseMappingAsync(CancellationToken cancellationToken)
    {
        try
        {
            var lower = new Dictionary<int, string>();
            using var reader = await _client.ExecuteReaderAsync(
                CaseMappingSql, null, new QueryOptions { CustomSettings = CaseMappingSettings }, cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                lower[Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture)] = reader.GetString(1);
            }

            return CaseMapping.FromCodePoints(lower);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"Couldn't read how ClickHouse lower-cases text (for ci_contains): {ex.Message}", ex);
        }
    }
}
