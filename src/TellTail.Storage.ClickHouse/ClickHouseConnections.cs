using ClickHouse.Driver;
using ClickHouse.Driver.ADO;

namespace TellTail.Storage.ClickHouse;

/// <summary>How TellTail connects to ClickHouse.</summary>
public static class ClickHouseConnections
{
    /// <summary>
    /// The client settings of a connection string, as TellTail queries with them: by default the driver sends
    /// <c>output_format_binary_write_json_as_string</c> and <c>input_format_binary_read_json_as_string</c> with every
    /// query, for its JSON type, which older releases refuse (<c>UNKNOWN_SETTING</c> on 24.3 and 24.8 LTS), so no query
    /// ran there (#357). TellTail keeps JSON as text in <c>String</c> columns and never reads or writes the JSON type, so
    /// it sends neither.
    /// </summary>
    public static ClickHouseClientSettings Settings(string connectionString) =>
        new(new ClickHouseClientSettings(connectionString)) { JsonReadMode = JsonReadMode.None, JsonWriteMode = JsonWriteMode.None };
}
