using System.Globalization;
using System.Net;
using System.Text;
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
    [InlineData("010.001.002.003", "10.1.2.3")] // leading zeros are decimal, never octal
    [InlineData("081.002.069.160:0", "81.2.69.160")]
    [InlineData("81.2.69.160:65535", "81.2.69.160")]
    [InlineData("81.2.69.160, 10.0.0.1", "81.2.69.160")] // a forwarded list: its first entry
    [InlineData(" 2a02:ff00::1 ,10.0.0.1,10.0.0.2", "2a02:ff00::1")]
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
    [InlineData("1.2.3.4:65536")]
    [InlineData("1.2.3.4:99999")]
    [InlineData("0100.1.2.3")]
    [InlineData(", 1.2.3.4")]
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
        Assert.Equal(4, table.RowCount);
        var rows = table.FirstRows(10);
        Assert.Equal(["1", "a \"b\"\r\nc", ""], rows[0]);
        Assert.Equal(["2", "", ""], rows[1]);
        Assert.Equal(["3", "", ""], rows[2]); // fewer cells than columns: the rest are empty
        Assert.Equal(["", "x", "y"], rows[3]); // "" alone is a cell, not a blank line

        // Looked up, the same cells.
        var row = table.Find(0, "1", ignoreCase: false);
        Assert.Equal("a \"b\"\r\nc", table.Cell(row, 1));
        Assert.Equal("y", table.Cell(table.Find(1, "x", ignoreCase: false), 2));
        Assert.Equal("", table.Cell(table.Find(0, "3", ignoreCase: false), 2));
    }

    [Fact]
    public void Csv_keeps_cells_as_written_and_reads_a_header_alone()
    {
        var table = LookupTableData.Parse("a,b\n x , y \n");
        Assert.Equal([" x ", " y "], Assert.Single(table.FirstRows(10)));
        Assert.Equal(" y ", table.Cell(table.Find(0, " x ", ignoreCase: false), 1));
        Assert.Equal(-1, table.Find(0, "x", ignoreCase: false));

        var empty = LookupTableData.Parse("only,columns");
        Assert.Equal(["only", "columns"], empty.Columns);
        Assert.Equal(0, empty.RowCount);
        Assert.Equal(-1, empty.Find(0, "x", ignoreCase: false));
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
    [InlineData("key,@Level\n", 1, "@Level can't start with @")]
    [InlineData(" @x ,y\n", 1, "@x can't start with @")]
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

        Assert.Equal("1", table.Cell(table.Find(0, "a", ignoreCase: false), 1));
        Assert.Equal("2", table.Cell(table.Find(0, "A", ignoreCase: false), 1));
        Assert.Equal("1", table.Cell(table.Find(0, "A", ignoreCase: true), 1));
        Assert.Equal(-1, table.Find(0, "", ignoreCase: false));
        Assert.Equal(-1, table.Find(0, "b", ignoreCase: true));
        Assert.Equal(1, table.Duplicates(0, ignoreCase: false));
        Assert.Equal(2, table.Duplicates(0, ignoreCase: true));
    }

    [Fact]
    public void Lookups_find_every_key_of_a_large_table_and_none_that_isnt_there()
    {
        var csv = new StringBuilder("key,quoted,value\n");
        for (var i = 0; i < 50_000; i++)
        {
            csv.Append(CultureInfo.InvariantCulture, $"k{i},\"q,\"\"{i}\"\"\",v{i}\n");
        }

        var table = LookupTableData.Parse(csv.ToString());
        Assert.Equal(50_000, table.RowCount);

        // Concurrent first lookups share one index (built once), by key and by a quoted column.
        Parallel.For(0, 50_000, i =>
        {
            var row = table.Find(0, $"k{i}", ignoreCase: false);
            Assert.Equal($"v{i}", table.Cell(row, 2));
            Assert.Equal(row, table.Find(1, $"q,\"{i}\"", ignoreCase: false));
            Assert.Equal(row, table.Find(0, $"K{i}", ignoreCase: true));
        });
        Assert.Equal(-1, table.Find(0, "k50000", ignoreCase: false));
        Assert.Equal(-1, table.Find(0, "K1", ignoreCase: false));
        Assert.Equal(0, table.Duplicates(0, ignoreCase: true));

        string[] values = ["", ""];
        table.Read(table.Find(0, "k7", ignoreCase: false), [2, 1], values);
        Assert.Equal(["v7", "q,\"7\""], values);
    }

    [Fact]
    public void A_preview_reads_only_the_first_rows()
    {
        // The rows after the ones previewed (here, a quoted cell that isn't closed) aren't read.
        var csv = "a,b\n\n1,\"x\ny\"\n2,z\n3\n" + string.Concat(Enumerable.Repeat("4,4\n", 100_000)) + "\"open";
        Assert.Throws<CsvException>(() => LookupTableData.Parse(csv));
        Assert.Equal([["1", "x\ny"], ["2", "z"], ["3", ""]], LookupTableData.Preview(csv, 3));
        Assert.Equal([["1", "x\ny"]], LookupTableData.Preview("\uFEFFa,b\r\n1,\"x\ny\"", 20));
        Assert.Empty(LookupTableData.Preview("a,b", 20));
    }

    // Tables are held compactly (every node holds the ones pipelines use): the file's bytes and an index of 4-byte slots,
    // not a string per cell. Parsed as a string per cell, the shapes below took 9 to 33 times their file's size.
    [Theory]
    [InlineData(64, 1)] // 64 columns of 1-character cells: the most cells a file can have
    [InlineData(2, 1)] // 2 columns of 1-character cells
    [InlineData(64, 0)] // empty cells
    [InlineData(1, 5)] // a unique key per row, nothing else: the index's share is at its largest
    [InlineData(4, 20)]
    public void A_parsed_table_takes_about_its_files_size(int columns, int cellLength)
    {
        var csv = new StringBuilder(string.Join(',', Enumerable.Range(0, columns).Select(c => $"c{c}"))).Append('\n');
        for (var row = 0; row < LookupTables.MaxRows && csv.Length < LookupTables.MaxBytes - 1024; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                var cell = cellLength switch
                {
                    0 => "",
                    1 => "a",
                    _ => row.ToString("x" + cellLength, CultureInfo.InvariantCulture),
                };
                csv.Append(column == 0 ? "" : ",").Append(cell);
            }

            csv.Append('\n');
        }

        var text = csv.ToString();
        var bytes = Encoding.UTF8.GetByteCount(text);
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var table = LookupTableData.Parse(text);
        table.Prepare(0, ignoreCase: false);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        // Held: the file, and at most 4/3 of a 4-byte slot per row for the index.
        Assert.InRange(table.MemoryBytes, bytes, bytes + 1024 + (long)(LookupTableData.IndexBytesPerRow * table.RowCount) + 16);
        Assert.True(table.MemoryBytes <= 2.5 * bytes, $"{table.MemoryBytes} bytes held for a {bytes}-byte file");
        // Everything parsing allocated (what is held, and what was briefly needed): a small multiple, not one per cell.
        Assert.True(allocated <= (3 * bytes) + (1 << 20), $"{allocated} bytes allocated for a {bytes}-byte file");
    }

    // A held table builds indexes only when prepared: a lookup by another column builds nothing (and says so), a temporary
    // view builds its own, and Keeping drops what no lookup uses.
    [Fact]
    public void A_held_table_builds_indexes_only_when_prepared_and_temporary_views_keep_theirs()
    {
        var table = LookupTableData.Parse("k,v\na,1\nb,1\nc,2\n", indexOnFirstLookup: false);
        Assert.Equal(LookupTableData.NotIndexed, table.Find(0, "a", ignoreCase: false));
        Assert.False(table.IsIndexed(0, ignoreCase: false));

        table.Prepare(0, ignoreCase: false);
        var bytes = table.MemoryBytes;
        Assert.Equal("1", table.Cell(table.Find(0, "a", ignoreCase: false), 1));
        Assert.Equal(LookupTableData.NotIndexed, table.Find(1, "2", ignoreCase: false));
        Assert.Equal(LookupTableData.NotIndexed, table.Find(0, "A", ignoreCase: true));

        // Counting repeated keys by another column builds an index for the count only.
        Assert.Equal(1, table.Duplicates(1, ignoreCase: false));
        Assert.Equal(bytes, table.MemoryBytes);

        var view = table.Temporary();
        Assert.True(view.IsIndexed(0, ignoreCase: false));
        Assert.Equal("c", view.Cell(view.Find(1, "2", ignoreCase: false), 0));
        Assert.Equal(1, view.Duplicates(1, ignoreCase: false));
        Assert.True(view.IsIndexed(1, ignoreCase: false));
        Assert.Equal(bytes, table.MemoryBytes);
        Assert.Equal(new[] { (0, false) }, table.Indexed);

        Assert.Same(table, table.Keeping(new HashSet<(int, bool)> { (0, false), (1, true) }));
        var none = table.Keeping(new HashSet<(int, bool)>());
        Assert.Empty(none.Indexed);
        Assert.Equal(LookupTableData.NotIndexed, none.Find(0, "a", ignoreCase: false));
        Assert.True(table.IsIndexed(0, ignoreCase: false));
    }

    [Fact]
    public void A_lookup_by_a_column_the_held_table_hasnt_indexed_does_nothing_and_tells_the_source()
    {
        var tables = new FakeTables(indexOnFirstLookup: false, ("teams", "service,team\nbilling,one\n"));
        var e = Run(Plain("m", ("svc", "billing")), Services(tables: tables), new LookupProcessor { Field = "svc", Table = "teams", KeyColumn = "service" });
        Assert.False(e.Attributes.ContainsKey("team"));
        Assert.Equal([("teams", "service", false)], tables.NotIndexedCalls);
        Assert.False(tables.Find("teams")!.IsIndexed(0, ignoreCase: false));

        tables.Find("teams")!.Prepare(0, ignoreCase: false);
        e = Run(Plain("m", ("svc", "billing")), Services(tables: tables), new LookupProcessor { Field = "svc", Table = "teams", KeyColumn = "service" });
        Assert.Equal("one", e.Attributes["team"].GetString());
        Assert.Single(tables.NotIndexedCalls);
    }

    [Fact]
    public void A_file_too_large_for_an_index_names_the_limit_it_hit()
    {
        var csv = "a\n" + new string('x', (1 << 24) - 3);
        var message = Assert.Throws<CsvException>(() => LookupTableData.Parse(csv)).Message;
        Assert.Equal("The file is 16,777,215 bytes as UTF-8; a lookup table can be at most 16,777,214 bytes.", message);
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

    private sealed class FakeTables(bool indexOnFirstLookup, params (string Name, string Csv)[] tables) : ILookupTableSource
    {
        private readonly Dictionary<string, LookupTableData> _tables = tables.ToDictionary(t => t.Name, t => LookupTableData.Parse(t.Csv, indexOnFirstLookup));

        public FakeTables(params (string Name, string Csv)[] tables)
            : this(true, tables)
        {
        }

        public List<(string Name, string KeyColumn, bool IgnoreCase)> NotIndexedCalls { get; } = [];

        public LookupTableData? Find(string name) => _tables.GetValueOrDefault(name);

        public void NotIndexed(string name, string keyColumn, bool ignoreCase) => NotIndexedCalls.Add((name, keyColumn, ignoreCase));
    }
}
