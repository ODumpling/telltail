using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

// TEMPORARY (#327): how each ClickHouse release reads large numbers from JSON. Removed before merge.
public abstract partial class StorageConformanceTests<TBackend>
{
    [Fact]
    public async Task Diagnostic_json_number_reads()
    {
        var data = await Backend.DatasetAsync("fields", FieldData);
        if (data.Query is not ClickHouseEventStore)
        {
            Assert.Skip("ClickHouse only.");
        }

        string[] docs =
        [
            """{"n":1e20}""", """{"n":1E+20}""", """{"n":100000000000000000000}""", """{"n":1.8446744073709552E+19}""",
            """{"n":-9.223372036854776E+18}""", """{"n":-1e19}""", """{"n":18446744073709551615}""", """{"n":-9223372036854775808}""",
            """{"n":9007199254740993}""", """{"n":1e300}""", """{"n":9223372036854775808.0}""", """{"n":"x"}""", """{"m":1}""",
            """{"n":[1e20,"x",{"a":1e20,"b":"y"},[-1e19,"z"]]}""",
        ];
        using var client = new ClickHouseClient(ClickHouseQueryLog.ConnectionString(data));
        var version = await ClickHouseQueryLog.VersionAsync(data, Ct);
        foreach (var doc in docs)
        {
            var parameters = new ClickHouseParameterCollection();
            parameters.AddParameter("doc", doc);
            const string sql = """
                SELECT JSONExtractRaw({doc:String}, 'n') AS r,
                       toString(JSONType(r)), toString(JSONType({doc:String}, 'n')), toString(JSONType({doc:String})),
                       toString(JSONExtractFloat(r)), toString(JSONExtractFloat({doc:String}, 'n')), toString(toFloat64OrNull(r)),
                       toString(JSONExtractInt({doc:String}, 'n')), toString(JSONExtractUInt({doc:String}, 'n')),
                       toString(JSONExtractArrayRaw({doc:String}, 'n')), JSONExtractRaw({doc:String}), toString(JSONLength({doc:String}, 'n')),
                       toString(JSONExtract({doc:String}, 'n', 'Nullable(Int128)'))
                """;
            try
            {
                using var reader = await client.ExecuteReaderAsync(sql, parameters, null, Ct);
                Assert.True(await reader.ReadAsync(Ct));
                var cells = Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "NULL" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture));
                ClickHouseQueryLog.Note($"JSON numbers on {version}: {doc}", string.Join(" | ", cells));
            }
            catch (ClickHouseServerException e)
            {
                ClickHouseQueryLog.Note($"JSON numbers on {version}: {doc}", "error: " + e.Message.Split('\n')[0]);
            }
        }
    }
}
