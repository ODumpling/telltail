using System.Net;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Core.Pipelines;
using TellTail.Ingest.Pipelines;

namespace TellTail.Ingest.Tests;

/// <summary>The enrichment processors (geoip, useragent, lookup), the IP address reader and the lookup table CSV parser.</summary>
public sealed class EnrichmentTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("81.2.69.160", "81.2.69.160")]
    [InlineData(" 81.2.69.160 ", "81.2.69.160")]
    [InlineData("81.2.69.160:443", "81.2.69.160")]
    [InlineData("2a02:ff00::1", "2a02:ff00::1")]
    [InlineData("[2a02:ff00::1]", "2a02:ff00::1")]
    [InlineData("[2a02:ff00::1]:8443", "2a02:ff00::1")]
    [InlineData("::ffff:81.2.69.160", "81.2.69.160")]
    [InlineData("fe80::1%eth0", "fe80::1%eth0")]
    public void Ip_addresses_are_read_with_or_without_a_port(string text, string expected)
    {
        Assert.True(IpAddresses.TryParse(text, out var address));
        Assert.Equal(IPAddress.Parse(expected), address);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("127.1")]
    [InlineData("0x7f.0.0.1")]
    [InlineData("256.1.1.1")]
    [InlineData("1.2.3.4.5")]
    [InlineData("1.2.3.4:")]
    [InlineData("1.2.3.4:1234567")]
    [InlineData("1.2.3.4:http")]
    [InlineData("[1.2.3.4]:80")]
    [InlineData("[2a02:ff00::1]x")]
    [InlineData("example.com")]
    [InlineData("2a02:ff00::1:443:x")]
    public void Other_text_isnt_an_address(string text) => Assert.False(IpAddresses.TryParse(text, out _));

    [Theory]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("169.254.1.1")]
    [InlineData("100.64.0.1")]
    [InlineData("192.0.2.1")]
    [InlineData("198.51.100.1")]
    [InlineData("203.0.113.9")]
    [InlineData("198.18.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456::1")]
    [InlineData("fe80::1")]
    [InlineData("ff02::1")]
    [InlineData("2001:db8::1")]
    [InlineData("3fff::1")]
    [InlineData("64:ff9b::1.2.3.4")]
    [InlineData("::ffff:10.0.0.1")]
    public void Private_loopback_and_reserved_addresses_arent_public(string text)
    {
        Assert.True(IpAddresses.TryParse(text, out var address));
        Assert.False(IpAddresses.IsPublic(address));
    }

    [Theory]
    [InlineData("81.2.69.160")]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.1")]
    [InlineData("100.128.0.1")]
    [InlineData("2a02:ff00::1")]
    [InlineData("2001:4860:4860::8888")]
    public void Other_addresses_are_public(string text)
    {
        Assert.True(IpAddresses.TryParse(text, out var address));
        Assert.True(IpAddresses.IsPublic(address));
    }

    [Fact]
    public void Geoip_stores_what_the_databases_know_in_the_target()
    {
        var geo = new FakeGeoIp(new GeoIpResult("NO", "Norway", "03", "Oslo", "Oslo", 59.9127, 10.7461, 64500, "Example Net"));
        var e = Run(Plain("x", ("client", "81.2.69.160:51234")), Services(geo: geo), new GeoIpProcessor { Field = "client" });

        var location = e.Attributes["client_geo"];
        Assert.Equal("NO", location.GetProperty("country_code").GetString());
        Assert.Equal("Norway", location.GetProperty("country").GetString());
        Assert.Equal("03", location.GetProperty("region_code").GetString());
        Assert.Equal("Oslo", location.GetProperty("region").GetString());
        Assert.Equal("Oslo", location.GetProperty("city").GetString());
        Assert.Equal(59.9127, location.GetProperty("latitude").GetDouble());
        Assert.Equal(10.7461, location.GetProperty("longitude").GetDouble());
        Assert.Equal(64500, location.GetProperty("asn").GetInt64());
        Assert.Equal("Example Net", location.GetProperty("as_org").GetString());
        Assert.Equal([IPAddress.Parse("81.2.69.160")], geo.Asked);
    }

    [Fact]
    public void Geoip_leaves_out_what_isnt_known_and_names_a_built_ins_target_without_its_at()
    {
        var geo = new FakeGeoIp(new GeoIpResult(Asn: 64500));
        var e = Run(Plain("81.2.69.160"), Services(geo: geo), new GeoIpProcessor { Field = "@Message" });

        Assert.Equal("""{"asn":64500}""", e.Attributes["Message_geo"].GetRawText());
    }

    [Fact]
    public void Geoip_does_nothing_for_private_addresses_unknown_ones_and_without_a_database()
    {
        var geo = new FakeGeoIp(null);
        var trace = Trace(Plain("x", ("a", "10.0.0.1"), ("b", "81.2.69.160")), Services(geo: geo),
            new GeoIpProcessor { Field = "a" }, new GeoIpProcessor { Field = "b" }, new GeoIpProcessor { Field = "missing" });
        Assert.Equal([StepOutcome.NothingToDo, StepOutcome.NothingToDo, StepOutcome.NothingToDo], trace.Steps.Select(s => s.Outcome));
        Assert.Equal([IPAddress.Parse("81.2.69.160")], geo.Asked);

        var none = Trace(Plain("x", ("b", "81.2.69.160")), PipelineServices.None, new GeoIpProcessor { Field = "b" });
        Assert.Equal(StepOutcome.NothingToDo, Assert.Single(none.Steps).Outcome);
        Assert.False(none.Event.Attributes.ContainsKey("b_geo"));
    }

    [Fact]
    public void Geoip_fails_on_text_that_isnt_an_address()
    {
        var trace = Trace(Plain("x", ("client", "not-an-ip")), Services(geo: new FakeGeoIp(new GeoIpResult("NO"))), new GeoIpProcessor { Field = "client" });

        Assert.Equal(StepOutcome.Failed, Assert.Single(trace.Steps).Outcome);
        Assert.Equal("global[0] geoip: not an IP address", trace.Event.Attributes[Pipeline.ErrorAttribute].GetString());
    }

    [Fact]
    public void Useragent_stores_the_parsed_parts_and_caps_the_input()
    {
        var parser = new FakeUserAgents(new UserAgentInfo("Chrome", "131.0.0", "Windows", "10", "desktop"));
        var long_ = "Mozilla/5.0 " + new string('x', 5000);
        var e = Run(Plain("x", ("ua", long_)), Services(userAgents: parser), new UserAgentProcessor { Field = "ua", Target = "client" });

        Assert.Equal(
            """{"browser":"Chrome","browser_version":"131.0.0","os":"Windows","os_version":"10","device_type":"desktop"}""",
            e.Attributes["client"].GetRawText());
        Assert.Equal(1024, Assert.Single(parser.Asked).Length);
    }

    [Fact]
    public void Useragent_does_nothing_when_nothing_is_known()
    {
        var trace = Trace(Plain("x", ("ua", "???")), Services(userAgents: new FakeUserAgents(new UserAgentInfo())), new UserAgentProcessor { Field = "ua" });

        Assert.Equal(StepOutcome.NothingToDo, Assert.Single(trace.Steps).Outcome);
        Assert.False(trace.Event.Attributes.ContainsKey("ua_ua"));
    }

    [Fact]
    public void Lookup_copies_the_matching_rows_columns_with_a_prefix()
    {
        var tables = new FakeTables(("teams", "service,team,owner,pager\nbilling,payments,ada,\ncheckout,shop,grace,555\nbilling,other,x,y\n"));
        var services = Services(tables: tables);

        var all = Run(Plain("x", ("svc", "billing")), services, new LookupProcessor { Field = "svc", Table = "teams", KeyColumn = "service", Prefix = "svc." });
        Assert.Equal("payments", all.Attributes["svc.team"].GetString());
        Assert.Equal("ada", all.Attributes["svc.owner"].GetString());
        Assert.False(all.Attributes.ContainsKey("svc.pager")); // empty cell: not set
        Assert.False(all.Attributes.ContainsKey("svc.service")); // the key column isn't copied

        var some = Run(Plain("x", ("svc", "checkout")), services, new LookupProcessor { Field = "svc", Table = "teams", KeyColumn = "service", Columns = ["pager"] });
        Assert.Equal("555", some.Attributes["pager"].GetString());
        Assert.False(some.Attributes.ContainsKey("team"));
    }

    [Fact]
    public void Lookup_matches_exactly_or_ignoring_case_and_numbers_as_written()
    {
        var services = Services(tables: new FakeTables(("codes", "code,meaning\n404,Not found\nABC,letters\n")));

        Assert.Equal("Not found", Run(Plain("x", ("status", 404)), services, new LookupProcessor { Field = "status", Table = "codes", KeyColumn = "code" })
            .Attributes["meaning"].GetString());

        var exact = Trace(Plain("x", ("c", "abc")), services, new LookupProcessor { Field = "c", Table = "codes", KeyColumn = "code" });
        Assert.Equal(StepOutcome.NothingToDo, Assert.Single(exact.Steps).Outcome);

        Assert.Equal("letters", Run(Plain("x", ("c", "abc")), services, new LookupProcessor { Field = "c", Table = "codes", KeyColumn = "code", IgnoreCase = true })
            .Attributes["meaning"].GetString());
    }

    [Fact]
    public void Lookup_does_nothing_without_the_table_the_key_column_or_a_row()
    {
        var services = Services(tables: new FakeTables(("codes", "code,meaning\n1,one\n")));
        var trace = Trace(
            Plain("x", ("c", "1"), ("d", "2")),
            services,
            new LookupProcessor { Field = "c", Table = "gone", KeyColumn = "code" },
            new LookupProcessor { Field = "c", Table = "codes", KeyColumn = "other" },
            new LookupProcessor { Field = "d", Table = "codes", KeyColumn = "code" },
            new LookupProcessor { Field = "missing", Table = "codes", KeyColumn = "code" });

        Assert.All(trace.Steps, s => Assert.Equal(StepOutcome.NothingToDo, s.Outcome));
        Assert.False(trace.Event.Attributes.ContainsKey("meaning"));
    }

    [Theory]
    [InlineData("geoip", "field", """{"type":"geoip"}""")]
    [InlineData("geoip", "target", """{"type":"geoip","field":"ip","target":"@Message"}""")]
    [InlineData("geoip", "target", """{"type":"geoip","field":"ip","target":"@Level"}""")]
    [InlineData("useragent", "field", """{"type":"useragent","field":"@Timestamp"}""")]
    [InlineData("lookup", "table", """{"type":"lookup","field":"a","table":"Teams","keyColumn":"k"}""")]
    [InlineData("lookup", "table", """{"type":"lookup","field":"a","keyColumn":"k"}""")]
    [InlineData("lookup", "keyColumn", """{"type":"lookup","field":"a","table":"t"}""")]
    [InlineData("lookup", "columns", """{"type":"lookup","field":"a","table":"t","keyColumn":"k","columns":[" "]}""")]
    [InlineData("lookup", "prefix", """{"type":"lookup","field":"a","table":"t","keyColumn":"k","prefix":"@x"}""")]
    public void Invalid_enrichment_processors_name_their_setting(string type, string setting, string json)
    {
        var processor = Pipeline.Read(JsonDocument.Parse(json).RootElement);
        Assert.Equal(type, processor.Type);
        var ex = Assert.Throws<PipelineConfigException>(() => PipelineCompiler.Compile(processor));
        Assert.Equal(setting, ex.Field);
    }

    [Fact]
    public void Enrichment_processors_round_trip_in_their_stored_form()
    {
        PipelineProcessor[] processors =
        [
            new GeoIpProcessor { Field = "client", Target = "where" },
            new UserAgentProcessor { Field = "ua" },
            new LookupProcessor { Field = "svc", Table = "teams", KeyColumn = "service", Columns = ["team"], Prefix = "t.", IgnoreCase = true },
        ];

        var json = Pipeline.Serialize(processors);
        Assert.Equal(
            """[{"type":"geoip","field":"client","target":"where","ignoreFailure":false},{"type":"useragent","field":"ua","ignoreFailure":false},"""
                + """{"type":"lookup","field":"svc","table":"teams","keyColumn":"service","columns":["team"],"prefix":"t.","ignoreCase":true,"ignoreFailure":false}]""",
            json);
        var read = Pipeline.Deserialize(json);
        Assert.True(Pipeline.SameAs(processors, read));
        Assert.DoesNotContain(read, p => p is UnknownProcessor);
    }

    [Fact]
    public void Csv_reads_quotes_embedded_line_breaks_a_bom_crlf_and_empty_cells()
    {
        var table = LookupTableData.Parse("﻿ key , \"value, quoted\" ,note\r\n1,\"a \"\"b\"\"\r\nc\",\r\n\r\n2,,\"\"\r\n3\n\"\",x,y\r");

        Assert.Equal(["key", "value, quoted", "note"], table.Columns);
        Assert.Equal(4, table.Rows.Count);
        Assert.Equal(["1", "a \"b\"\r\nc", ""], table.Rows[0]);
        Assert.Equal(["2", "", ""], table.Rows[1]);
        Assert.Equal(["3", "", ""], table.Rows[2]); // fewer cells than columns: the rest are empty
        Assert.Equal(["", "x", "y"], table.Rows[3]); // "" alone is a cell, not a blank line
    }

    [Fact]
    public void Csv_keeps_cells_as_written_and_reads_a_header_alone()
    {
        var table = LookupTableData.Parse("a,b\n x , y \n");
        Assert.Equal([" x ", " y "], Assert.Single(table.Rows));

        var empty = LookupTableData.Parse("only,columns");
        Assert.Equal(["only", "columns"], empty.Columns);
        Assert.Empty(empty.Rows);
    }

    [Theory]
    [InlineData("", 1, "empty")]
    [InlineData("\n\n", 1, "empty")]
    [InlineData("a,,b\n", 1, "column 2 needs a name")]
    [InlineData("a,b,a\n", 1, "a is there twice")]
    [InlineData("a,b\n1,2,3\n", 2, "Line 2 has 3 cells")]
    [InlineData("a,b\n1,\"open\n2,3\n", 2, "starts on line 2 isn't closed")]
    [InlineData("a,b\n1,\"x\"y\n", 2, "must end at a comma")]
    [InlineData("a,b\n1,\0\n", 2, "NUL")]
    [InlineData("a,b\n\"multi\nline\",x\n1,2,3\n", 4, "Line 4 has 3 cells")]
    public void Csv_errors_say_where(string csv, int line, string message)
    {
        var ex = Assert.Throws<CsvException>(() => LookupTableData.Parse(csv));
        Assert.Equal(line, ex.Line);
        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Csv_limits_columns_rows_and_cells()
    {
        var columns = string.Join(',', Enumerable.Range(0, LookupTables.MaxColumns + 1).Select(i => $"c{i}"));
        Assert.Contains("at most 64 columns", Assert.Throws<CsvException>(() => LookupTableData.Parse(columns)).Message, StringComparison.Ordinal);

        var cell = $"a\n{new string('x', LookupTables.MaxCellLength + 1)}\n";
        Assert.Contains("a cell can be at most", Assert.Throws<CsvException>(() => LookupTableData.Parse(cell)).Message, StringComparison.Ordinal);

        var rows = "a\n" + string.Concat(Enumerable.Repeat("1\n", LookupTables.MaxRows + 1));
        Assert.Contains("at most 200,000 rows", Assert.Throws<CsvException>(() => LookupTableData.Parse(rows)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Duplicate_keys_the_first_row_wins_and_are_counted()
    {
        var table = LookupTableData.Parse("k,v\na,1\nA,2\na,3\n,4\n,5\n");

        Assert.Equal("1", table.Find(0, "a", ignoreCase: false)![1]);
        Assert.Equal("2", table.Find(0, "A", ignoreCase: false)![1]);
        Assert.Equal("1", table.Find(0, "A", ignoreCase: true)![1]);
        Assert.Null(table.Find(0, "", ignoreCase: false));
        Assert.Equal(1, table.Duplicates(0, ignoreCase: false));
        Assert.Equal(2, table.Duplicates(0, ignoreCase: true));
    }

    [Theory]
    [InlineData("teams", true)]
    [InlineData("a", true)]
    [InlineData("0-codes_v2", true)]
    [InlineData("Teams", false)]
    [InlineData("-x", false)]
    [InlineData("_x", false)]
    [InlineData("a b", false)]
    [InlineData("a.b", false)]
    [InlineData("", false)]
    public void Table_names(string name, bool valid) => Assert.Equal(valid, LookupTables.IsValidName(name));

    private static PipelineServices Services(IGeoIpLookup? geo = null, IUserAgentParser? userAgents = null, ILookupTableSource? tables = null) =>
        new(geo, userAgents, tables);

    private static LogEvent Run(LogEvent e, PipelineServices services, params PipelineProcessor[] processors) => Trace(e, services, processors).Event;

    private static (LogEvent Event, List<StepTrace> Steps) Trace(LogEvent e, PipelineServices services, params PipelineProcessor[] processors)
    {
        var pipeline = new CompiledPipeline("global", [.. processors.Select((p, i) => new CompiledProcessor(i, p.Type, PipelineCompiler.Compile(p, services: services), null, p.IgnoreFailure))]);
        var state = new PipelineEvent(e);
        var steps = new List<StepTrace>();
        pipeline.Run(state, trace: steps);
        return (state.Event, steps);
    }

    private static LogEvent Plain(string message, params (string Name, object Value)[] attributes) => new()
    {
        Id = Guid.CreateVersion7(Now),
        Timestamp = Now,
        IngestedAt = Now,
        Level = LogLevels.Information,
        MessageTemplate = message,
        Message = message,
        TemplateHash = MessageTemplates.Hash(message),
        Attributes = attributes.ToDictionary(a => a.Name, a => JsonSerializer.SerializeToElement(a.Value)),
    };

    private sealed class FakeGeoIp(GeoIpResult? result) : IGeoIpLookup
    {
        public List<IPAddress> Asked { get; } = [];

        public GeoIpResult? Find(IPAddress address)
        {
            Asked.Add(address);
            return result;
        }
    }

    private sealed class FakeUserAgents(UserAgentInfo info) : IUserAgentParser
    {
        public List<string> Asked { get; } = [];

        public UserAgentInfo? Parse(string userAgent)
        {
            Asked.Add(userAgent);
            return info;
        }
    }

    private sealed class FakeTables(params (string Name, string Csv)[] tables) : ILookupTableSource
    {
        private readonly Dictionary<string, LookupTableData> _tables = tables.ToDictionary(t => t.Name, t => LookupTableData.Parse(t.Csv));

        public LookupTableData? Find(string name) => _tables.GetValueOrDefault(name);
    }
}
