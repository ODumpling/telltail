using System.Diagnostics;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Core.Pipelines;
using TellTail.Ingest.Pipelines;

namespace TellTail.Ingest.Tests;

public sealed class PipelineTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    // A pattern's 100 ms limit can run out on a busy test machine, and the field is then left out (#292).
    private static readonly PipelineServices Generous = new(matchTimeout: TimeSpan.FromSeconds(30));

    [Fact]
    public void Extract_with_named_patterns_sets_typed_attributes_and_built_ins()
    {
        var e = Run(
            Plain("203.0.113.9 GET /orders?id=7 200 0.25 checkout started"),
            new ExtractProcessor { Pattern = @"^%{ip:client} %{word:method} %{uripath:path} %{int:status} %{number:elapsed} %{greedy:@Message}$" });

        Assert.Equal("203.0.113.9", Attr(e, "client").GetString());
        Assert.Equal("GET", Attr(e, "method").GetString());
        Assert.Equal("/orders?id=7", Attr(e, "path").GetString());
        Assert.Equal(200, Attr(e, "status").GetInt32());
        Assert.Equal(0.25, Attr(e, "elapsed").GetDouble());
        Assert.Equal("checkout started", e.Message);

        // A plain-text event's template follows its message, so it gets its own event type.
        Assert.Equal("checkout started", e.MessageTemplate);
        Assert.Equal(MessageTemplates.Hash("checkout started"), e.TemplateHash);
        Assert.False(e.Attributes.ContainsKey(Pipeline.ErrorAttribute));
    }

    [Fact]
    public void Extract_with_regex_groups_and_type_overrides()
    {
        var e = Run(Plain("user=42 took 17ms"), new ExtractProcessor { Pattern = @"user=(?<user>\d+) took %{int:ms:string}ms" });

        Assert.Equal("42", Attr(e, "user").GetString());
        Assert.Equal("17", Attr(e, "ms").GetString());
    }

    [Fact]
    public void A_failing_processor_tags_the_event_and_the_next_one_runs()
    {
        var e = Run(
            Plain("no match here"),
            new ExtractProcessor { Pattern = "^%{int:n}$" },
            new SetProcessor { Field = "after", Value = JsonSerializer.SerializeToElement(true) },
            new JsonParseProcessor());

        Assert.True(Attr(e, "after").GetBoolean());
        Assert.Equal(
            "global[0] extract: the pattern didn't match; global[2] json: there is no JSON object",
            Attr(e, Pipeline.ErrorAttribute).GetString());
    }

    [Fact]
    public void Ignore_failure_counts_but_doesnt_tag()
    {
        var pipeline = Compile([new ExtractProcessor { Pattern = "^%{int:n}$", IgnoreFailure = true }]);
        var counters = new PipelineCounters(1);
        var state = new PipelineEvent(Plain("text"));

        pipeline.Run(state, counters);

        Assert.False(state.Event.Attributes.ContainsKey(Pipeline.ErrorAttribute));
        Assert.Equal(1, counters.Runs[0]);
        Assert.Equal(1, counters.Failures[0]);
        Assert.Equal(0, counters.Matches[0]);
    }

    [Fact]
    public void Conditions_choose_the_events_a_processor_runs_on()
    {
        var pipeline = Compile(
            [new SetProcessor { Field = "tagged", Value = JsonSerializer.SerializeToElement("yes"), Condition = "@Message like 'a%'" }],
            condition: text => text == "@Message like 'a%'" ? e => e.Message.StartsWith('a') : null);
        var counters = new PipelineCounters(1);

        var a = new PipelineEvent(Plain("abc"));
        var b = new PipelineEvent(Plain("xyz"));
        pipeline.Run(a, counters);
        pipeline.Run(b, counters);

        Assert.True(a.Event.Attributes.ContainsKey("tagged"));
        Assert.False(b.Changed);
        Assert.Same(b.Event, b.Snapshot());
        Assert.Equal(1, counters.Runs[0]);
        Assert.Equal(1, counters.Matches[0]);
    }

    [Fact]
    public void Split_names_columns_and_the_last_takes_the_rest()
    {
        var e = Run(Plain("a, b ,c,d"), new SplitProcessor { Delimiter = ",", Columns = ["first", "", "rest"] });

        Assert.Equal("a", Attr(e, "first").GetString());
        Assert.False(e.Attributes.ContainsKey(""));
        Assert.Equal("c,d", Attr(e, "rest").GetString());

        var short_ = Run(Plain("a"), new SplitProcessor { Delimiter = ",", Columns = ["x", "y"] });
        Assert.Equal("global[0] split: found 1 parts, expected 2", Attr(short_, Pipeline.ErrorAttribute).GetString());
        Assert.False(short_.Attributes.ContainsKey("x"));
    }

    [Fact]
    public void Json_embedded_in_the_message_merges_or_nests()
    {
        var merged = Run(Plain("request done {\"status\":200,\"@m\":\"x\",\"big\":1e400,\"user\":{\"id\":7}} trailing"), new JsonParseProcessor());

        Assert.Equal(200, Attr(merged, "status").GetInt32());
        Assert.Equal("x", Attr(merged, "@m").GetString());
        Assert.Equal("request done {\"status\":200,\"@m\":\"x\",\"big\":1e400,\"user\":{\"id\":7}} trailing", merged.Message);
        Assert.Equal(double.MaxValue, Attr(merged, "big").GetDouble());
        Assert.Equal(7, Attr(merged, "user").GetProperty("id").GetInt32());

        var nested = Run(Plain("{\"a\":1}"), new JsonParseProcessor { Target = "body" });
        Assert.Equal(1, Attr(nested, "body").GetProperty("a").GetInt32());

        var invalid = Run(Plain("oops {\"a\":"), new JsonParseProcessor());
        Assert.Equal("global[0] json: not a valid JSON object", Attr(invalid, Pipeline.ErrorAttribute).GetString());
    }

    [Theory]
    [InlineData("", "=", "user=ada status=ok msg=\"hello \\\"world\\\"\" junk", "user=ada|status=ok|msg=hello \"world\"")]
    [InlineData("&", "=", "a=1&b=two words&c=", "a=1|b=two words|c=")]
    [InlineData(";", ":", "a: 1; b:2 ;", "a=1|b=2")]
    public void Key_value_pairs(string pairs, string values, string text, string expected)
    {
        var e = Run(Plain(text), new KeyValueProcessor { PairSeparator = pairs, ValueSeparator = values, Prefix = "" });

        var actual = string.Join('|', e.Attributes.OrderBy(a => text.IndexOf(a.Key, StringComparison.Ordinal)).Select(a => $"{a.Key}={a.Value.GetString()}"));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Key_value_prefix_and_no_pairs()
    {
        var e = Run(Plain("a=1"), new KeyValueProcessor { Prefix = "kv." });
        Assert.Equal("1", Attr(e, "kv.a").GetString());

        var none = Run(Plain("nothing to see"), new KeyValueProcessor());
        Assert.Equal("global[0] kv: there are no key/value pairs", Attr(none, Pipeline.ErrorAttribute).GetString());
    }

    [Fact]
    public void Rename_remove_and_set()
    {
        var e = Run(
            Plain("m", ("svc", "checkout"), ("tmp", 1), ("keep", "x")),
            new RenameProcessor { Field = "svc", To = "@service" },
            new RenameProcessor { Field = "missing", To = "other" },
            new RemoveProcessor { Fields = ["tmp", "@Exception", "nope"] },
            new SetProcessor { Field = "copy", CopyFrom = "@Service" },
            new SetProcessor { Field = "@Environment", Value = JsonSerializer.SerializeToElement("prod") },
            new SetProcessor { Field = "@Level", Value = JsonSerializer.SerializeToElement("warn") });

        Assert.Equal("checkout", e.Service);
        Assert.False(e.Attributes.ContainsKey("svc"));
        Assert.False(e.Attributes.ContainsKey("tmp"));
        Assert.Equal("checkout", Attr(e, "copy").GetString());
        Assert.Equal("prod", e.Environment);
        Assert.Equal(LogLevels.Warning, e.Level);
        Assert.False(e.Attributes.ContainsKey(Pipeline.ErrorAttribute));
    }

    [Fact]
    public void Setting_a_built_in_to_an_object_fails()
    {
        var e = Run(Plain("m", ("obj", new { a = 1 })), new RenameProcessor { Field = "obj", To = "@Service" });

        Assert.Equal("global[0] rename: @Service can't be set to an object", Attr(e, Pipeline.ErrorAttribute).GetString());
        Assert.True(e.Attributes.ContainsKey("obj"));
    }

    [Theory]
    [InlineData("2026-12-01T10:30:00.123Z", "iso8601", null, "2026-12-01T10:30:00.1230000+00:00")]
    [InlineData("2026-12-01 10:30:00", "iso8601", "Europe/Oslo", "2026-12-01T09:30:00.0000000+00:00")]
    [InlineData("2026-12-01T10:30:00+02:00", "iso8601", "Europe/Oslo", "2026-12-01T08:30:00.0000000+00:00")]
    [InlineData("1764585000", "unix", null, "2025-12-01T10:30:00.0000000+00:00")]
    [InlineData("1764585000.5", "unix", null, "2025-12-01T10:30:00.5000000+00:00")]
    [InlineData("1764585000123", "unix_ms", null, "2025-12-01T10:30:00.1230000+00:00")]
    [InlineData("1764585000123456", "unix_us", null, "2025-12-01T10:30:00.1234560+00:00")]
    [InlineData("1764585000123456789", "unix_ns", null, "2025-12-01T10:30:00.1234568+00:00")]
    [InlineData("01/Dec/2026:10:30:00 +0100", "dd/MMM/yyyy:HH:mm:ss zzz", null, "2026-12-01T09:30:00.0000000+00:00")]
    [InlineData("2026/12/01 10:30", "yyyy/MM/dd HH:mm", "America/New_York", "2026-12-01T15:30:00.0000000+00:00")]
    public void Timestamps(string value, string format, string? zone, string expected)
    {
        var e = Run(Plain("m", ("ts", value)), new TimestampProcessor { Field = "ts", Formats = [format], TimeZone = zone });

        Assert.False(e.Attributes.ContainsKey(Pipeline.ErrorAttribute), e.Attributes.GetValueOrDefault(Pipeline.ErrorAttribute).ToString());
        Assert.Equal(expected, e.Timestamp.ToString("O", System.Globalization.CultureInfo.InvariantCulture));

        // Ids stay ordered by time.
        Assert.Equal(Guid.CreateVersion7(e.Timestamp).ToByteArray(true)[..6], e.Id.ToByteArray(true)[..6]);
    }

    [Fact]
    public void Timestamps_that_dont_parse_or_are_out_of_range_fail()
    {
        var e = Run(Plain("m", ("a", "yesterday"), ("b", "99999999999999")),
            new TimestampProcessor { Field = "a", Formats = ["iso8601", "unix"] },
            new TimestampProcessor { Field = "b", Formats = ["unix"] });

        Assert.Equal(Now, e.Timestamp);
        Assert.Equal(
            "global[0] timestamp: no format matched the time; global[1] timestamp: the time is before 1970 or after 2149-06-06",
            Attr(e, Pipeline.ErrorAttribute).GetString());
    }

    [Theory]
    [InlineData("WARN", null, "Warning")]
    [InlineData("crit", null, "Fatal")]
    [InlineData("notice", "notice", "Information")]
    [InlineData("30", "30", "Information")]
    public void Levels(string value, string? mapped, string expected)
    {
        var mapping = mapped is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [mapped.ToUpperInvariant()] = "info" };
        var e = Run(Plain("m", ("lvl", value)), new LevelProcessor { Field = "lvl", Mapping = mapping });

        Assert.Equal(expected, e.Level);
    }

    [Fact]
    public void Unknown_levels_fail()
    {
        var e = Run(Plain("m", ("lvl", 99)), new LevelProcessor { Field = "lvl" });

        Assert.Equal(LogLevels.Information, e.Level);
        Assert.Equal("global[0] level: not a known level", Attr(e, Pipeline.ErrorAttribute).GetString());
    }

    [Fact]
    public void Missing_fields_are_nothing_to_do_not_failures()
    {
        var pipeline = Compile([new TimestampProcessor { Field = "ts" }, new LevelProcessor { Field = "lvl" }]);
        var counters = new PipelineCounters(2);
        var trace = new List<StepTrace>();
        var state = new PipelineEvent(Plain("m"));

        pipeline.Run(state, counters, trace);

        Assert.False(state.Changed);
        Assert.Equal([StepOutcome.NothingToDo, StepOutcome.NothingToDo], trace.Select(t => t.Outcome));
        Assert.Equal([1L, 1L], counters.Runs);
        Assert.Equal([0L, 0L], counters.Failures);
    }

    [Fact]
    public void Traces_list_each_steps_changes()
    {
        var pipeline = Compile([new KeyValueProcessor(), new RemoveProcessor { Fields = ["a"] }]);
        var trace = new List<StepTrace>();
        var original = Plain("a=1 b=2");

        pipeline.Run(new PipelineEvent(original), trace: trace);

        Assert.Empty(original.Attributes);
        Assert.Equal(["a", "b"], trace[0].Changes.Select(c => c.Field));
        Assert.Null(trace[0].Changes[0].Before);
        var removed = Assert.Single(trace[1].Changes);
        Assert.Equal("a", removed.Field);
        Assert.Null(removed.After);
    }

    [Theory]
    [InlineData("(?<=a)b", "pattern", "Lookarounds")]
    [InlineData(@"(?<x>a)\k<x>", "pattern", "Lookarounds")]
    [InlineData("%{nope:x}", "pattern", "Unknown named pattern")]
    [InlineData("%{int:x:bool}", "pattern", "number or string")]
    [InlineData("(?<_np0>a)", "pattern", "can't start with")]
    [InlineData("abc", "pattern", "captures nothing")]
    [InlineData("(unclosed", "pattern", "Not a valid regular expression")]
    [InlineData("%{int:@Timestamp}", "pattern", "timestamp processor")]
    [InlineData("%{int:@Nope}", "pattern", "isn't a built-in")]
    public void Invalid_extraction_patterns(string pattern, string field, string message)
    {
        var ex = Assert.Throws<PipelineConfigException>(() => PipelineCompiler.Compile(new ExtractProcessor { Pattern = pattern }));

        Assert.Equal(field, ex.Field);
        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_processors()
    {
        Assert.Equal("fields", Assert.Throws<PipelineConfigException>(() => PipelineCompiler.Compile(new RemoveProcessor { Fields = ["@Message"] })).Field);
        Assert.Equal("field", Assert.Throws<PipelineConfigException>(() => PipelineCompiler.Compile(new RenameProcessor { Field = "@Level", To = "x" })).Field);
        Assert.Equal("value", Assert.Throws<PipelineConfigException>(() => PipelineCompiler.Compile(new SetProcessor { Field = "x" })).Field);
        Assert.Equal("value", Assert.Throws<PipelineConfigException>(
            () => PipelineCompiler.Compile(new SetProcessor { Field = "@Message", Value = JsonSerializer.SerializeToElement((string?)null) })).Field);
        Assert.Equal("timeZone", Assert.Throws<PipelineConfigException>(
            () => PipelineCompiler.Compile(new TimestampProcessor { Field = "t", TimeZone = "Mars/Olympus" })).Field);
        Assert.Equal("formats", Assert.Throws<PipelineConfigException>(() => PipelineCompiler.Compile(new TimestampProcessor { Field = "t", Formats = ["o"] })).Field);
        Assert.Equal("mapping", Assert.Throws<PipelineConfigException>(
            () => PipelineCompiler.Compile(new LevelProcessor { Mapping = new Dictionary<string, string> { ["x"] = "loud" } })).Field);
        Assert.Equal("columns", Assert.Throws<PipelineConfigException>(() => PipelineCompiler.Compile(new SplitProcessor { Columns = ["", " "] })).Field);
        Assert.Equal("valueSeparator", Assert.Throws<PipelineConfigException>(
            () => PipelineCompiler.Compile(new KeyValueProcessor { PairSeparator = "=", ValueSeparator = "=" })).Field);
    }

    [Fact]
    public void Every_named_pattern_compiles_on_the_linear_engine()
    {
        foreach (var name in NamedPatterns.All.Keys)
        {
            _ = PipelineCompiler.Compile(new ExtractProcessor { Pattern = $"%{{{name}:x}}" });
        }
    }

    [Theory]
    [InlineData("ip", "fe80::1%eth0", "fe80::1")]
    [InlineData("ip", "::ffff:10.0.0.1 x", "::ffff:10.0.0.1")]
    [InlineData("ipv4", "10.0.0.255", "10.0.0.255")]
    [InlineData("level", "WARNING: disk", "WARNING")]
    [InlineData("iso8601", "at 2026-12-07T10:30:00.5+01:00 ok", "2026-12-07T10:30:00.5+01:00")]
    [InlineData("httpdate", "[07/Dec/2026:10:30:00 +0000]", "07/Dec/2026:10:30:00 +0000")]
    [InlineData("syslogtime", "Dec  7 10:30:00 host", "Dec  7 10:30:00")]
    [InlineData("quoted", "say \"hi \\\"there\\\"\" now", "\"hi \\\"there\\\"\"")]
    [InlineData("uuid", "id 0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b.", "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b")]
    public void Named_patterns_match(string name, string text, string expected)
    {
        var e = Run(Plain(text), new ExtractProcessor { Pattern = $"%{{{name}:x:string}}" });

        Assert.Equal(expected, Attr(e, "x").GetString());
    }

    [Fact]
    public void Stored_form_round_trips()
    {
        List<PipelineProcessor> processors =
        [
            new ExtractProcessor { Pattern = "%{int:n}", Condition = "A = 1", IgnoreFailure = true },
            new SetProcessor { Field = "x", Value = JsonSerializer.SerializeToElement(new { a = 1 }) },
            new LevelProcessor { Mapping = new Dictionary<string, string> { ["n"] = "Information" } },
        ];

        var json = Pipeline.Serialize(processors);
        var back = Pipeline.Deserialize(json);

        Assert.StartsWith("[{\"type\":\"extract\"", json, StringComparison.Ordinal);
        Assert.True(Pipeline.SameAs(processors, back));
        Assert.IsType<SetProcessor>(back[1]);
    }

    [Fact]
    public void Stored_processors_this_server_cant_read_are_kept_as_placeholders_and_written_back_unchanged()
    {
        const string Json = """[{"type":"future","settings":{"a":[1,2.50]}},{"type":"set","field":"x","value":1,"ignoreFailure":false},{"type":"extract","pattern":5},null]""";
        var processors = Pipeline.Deserialize(Json);

        Assert.Equal(Json, processors.Json);
        var future = Assert.IsType<UnknownProcessor>(processors[0]);
        Assert.Equal("future", future.Type);
        Assert.IsType<SetProcessor>(processors[1]);
        Assert.Equal("extract", Assert.IsType<UnknownProcessor>(processors[2]).Type);
        Assert.Equal(UnknownProcessor.UnknownTypeName, Assert.IsType<UnknownProcessor>(processors[3]).Type);
        Assert.Equal(Json, Pipeline.Serialize(processors));
        Assert.Equal("type", Assert.Throws<PipelineConfigException>(() => PipelineCompiler.Compile(future)).Field);

        // A type this server knows, with a setting it doesn't (a newer version's): not read without it, and kept whole.
        const string NewSetting = """[{"type":"set","field":"x","value":1,"since":"v9"},{"type":"set","field":"y","value":2,"ignoreFailure":false}]""";
        var withSetting = Pipeline.Deserialize(NewSetting);
        var unread = Assert.IsType<UnknownProcessor>(withSetting[0]);
        Assert.Equal("set", unread.Type);
        Assert.Contains("can't read the settings of this set processor", unread.Reason, StringComparison.Ordinal);
        Assert.Contains("doesn't know the processor type future", future.Reason, StringComparison.Ordinal);
        Assert.IsType<SetProcessor>(withSetting[1]);
        Assert.Equal(NewSetting, Pipeline.Serialize(withSetting));

        // Not an array, or not JSON at all: still read, and kept.
        Assert.Equal("""[{"type":"future"}]""", Pipeline.Serialize(Pipeline.Deserialize("""{"type":"future"}""")));
        Assert.IsType<UnknownProcessor>(Assert.Single(Pipeline.Deserialize("not json")));
        Assert.Empty(Pipeline.Deserialize("null"));
    }

    [Fact]
    public void Times_without_a_year_take_the_current_year_or_the_one_before_when_more_than_a_day_ahead()
    {
        var clock = new FixedTime(new DateTimeOffset(2027, 1, 2, 0, 30, 0, TimeSpan.Zero));
        DateTimeOffset At(string text, string? zone = null)
        {
            var state = new PipelineEvent(Plain("m", ("ts", text)));
            var processor = new TimestampProcessor { Field = "ts", Formats = ["MMM dd HH:mm:ss"], TimeZone = zone };
            new CompiledPipeline("global", [new CompiledProcessor(0, processor.Type, PipelineCompiler.Compile(processor, clock), null, false)]).Run(state);
            Assert.False(state.Event.Attributes.ContainsKey(Pipeline.ErrorAttribute));
            return state.Event.Timestamp;
        }

        Assert.Equal(new DateTimeOffset(2026, 12, 31, 23, 59, 0, TimeSpan.Zero), At("Dec 31 23:59:00"));
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero), At("Jan 01 10:00:00"));
        Assert.Equal(new DateTimeOffset(2027, 1, 3, 0, 0, 0, TimeSpan.Zero), At("Jan 03 00:00:00"));
        Assert.Equal(new DateTimeOffset(2026, 1, 3, 12, 0, 0, TimeSpan.Zero), At("Jan 03 12:00:00"));

        // The year is the time zone's: still 2027 in Tokyo, where Jan 02 09:00 is now.
        Assert.Equal(new DateTimeOffset(2027, 1, 2, 9, 0, 0, TimeSpan.FromHours(9)), At("Jan 02 09:00:00", "Asia/Tokyo"));

        Assert.True(PipelineCompiler.IsYearLess("MMM dd HH:mm:ss"));
        Assert.True(PipelineCompiler.IsYearLess("MMM d 'year' HH:mm"));
        Assert.False(PipelineCompiler.IsYearLess("yyyy-MM-dd"));
        Assert.False(PipelineCompiler.IsYearLess("HH:mm:ss"));

        // On December 31st, a line dated January 1st (a clock a little ahead) is next year's; one dated a few days into
        // January is still this year's (next year's would be days ahead).
        var newYearsEve = new FixedTime(new DateTimeOffset(2026, 12, 31, 23, 30, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 10, 0, TimeSpan.Zero), ReadAt(newYearsEve, "MMM dd HH:mm:ss", "Jan 01 00:10:00"));
        Assert.Equal(new DateTimeOffset(2026, 1, 5, 10, 0, 0, TimeSpan.Zero), ReadAt(newYearsEve, "MMM dd HH:mm:ss", "Jan 05 10:00:00"));
    }

    [Fact]
    public void Times_without_a_date_take_the_clocks_date_in_the_time_zone_or_the_nearer_day()
    {
        // Years away from the system clock: the date is the TimeProvider's.
        var clock = new FixedTime(new DateTimeOffset(2031, 3, 10, 0, 30, 0, TimeSpan.Zero));

        Assert.Equal(new DateTimeOffset(2031, 3, 10, 0, 10, 0, TimeSpan.Zero), ReadAt(clock, "HH:mm:ss", "00:10:00"));
        Assert.Equal(new DateTimeOffset(2031, 3, 10, 9, 0, 0, TimeSpan.Zero), ReadAt(clock, "HH:mm:ss", "09:00:00"));

        // Just before midnight, read just after it: yesterday's.
        Assert.Equal(new DateTimeOffset(2031, 3, 9, 23, 50, 0, TimeSpan.Zero), ReadAt(clock, "HH:mm:ss", "23:50:00"));

        // The date is the time zone's: in Tokyo it is already 09:30 on the 10th; in Los Angeles still the 9th (17:30).
        Assert.Equal(new DateTimeOffset(2031, 3, 10, 9, 0, 0, TimeSpan.FromHours(9)), ReadAt(clock, "HH:mm:ss", "09:00:00", "Asia/Tokyo"));
        Assert.Equal(new DateTimeOffset(2031, 3, 9, 17, 0, 0, TimeSpan.FromHours(-7)), ReadAt(clock, "HH:mm:ss", "17:00:00", "America/Los_Angeles"));

        // Just after midnight, read just before it (a clock a little ahead): tomorrow's.
        var late = new FixedTime(new DateTimeOffset(2031, 3, 10, 23, 55, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2031, 3, 11, 0, 2, 0, TimeSpan.Zero), ReadAt(late, "HH:mm:ss", "00:02:00"));

        Assert.True(PipelineCompiler.IsTimeOnly("HH:mm:ss"));
        Assert.True(PipelineCompiler.IsTimeOnly("HH:mm:ss.fff 'day'"));
        Assert.False(PipelineCompiler.IsTimeOnly("dd HH:mm"));
        Assert.False(PipelineCompiler.IsTimeOnly("MMM d HH:mm"));
    }

    private static DateTimeOffset ReadAt(TimeProvider clock, string format, string text, string? zone = null)
    {
        var state = new PipelineEvent(Plain("m", ("ts", text)));
        var processor = new TimestampProcessor { Field = "ts", Formats = [format], TimeZone = zone };
        new CompiledPipeline("global", [new CompiledProcessor(0, processor.Type, PipelineCompiler.Compile(processor, clock), null, false)]).Run(state);
        Assert.False(state.Event.Attributes.ContainsKey(Pipeline.ErrorAttribute));
        return state.Event.Timestamp;
    }

    [Theory]
    [InlineData("unix")]
    [InlineData("unix_ns")]
    public void Huge_unix_times_are_out_of_range_not_an_overflow(string format)
    {
        var e = Run(Plain("m", ("ts", "79228162514264337593543950335")), new TimestampProcessor { Field = "ts", Formats = [format] });

        Assert.Equal("global[0] timestamp: the time is before 1970 or after 2149-06-06", Attr(e, Pipeline.ErrorAttribute).GetString());
    }

    [Fact]
    public void Extract_reads_only_the_first_64_KiB_of_its_field()
    {
        var text = "start " + new string('x', PipelineCompiler.MaxExtractInput) + " end";

        Assert.Equal("start", Attr(Run(Plain(text), new ExtractProcessor { Pattern = "^%{word:first}" }), "first").GetString());
        Assert.Equal(
            "global[0] extract: the pattern didn't match",
            Attr(Run(Plain(text), new ExtractProcessor { Pattern = "(?<last>end)$" }), Pipeline.ErrorAttribute).GetString());
        Assert.Equal("end", Attr(Run(Plain("start end"), new ExtractProcessor { Pattern = "(?<last>end)$" }), "last").GetString());
    }

    [Fact]
    public void An_extract_or_split_that_fails_part_way_writes_nothing()
    {
        var extracted = Run(Plain("abc \0def"), new ExtractProcessor { Pattern = "^%{word:first} %{greedy:@Message}$" });
        Assert.False(extracted.Attributes.ContainsKey("first"));
        Assert.Equal("abc \0def", extracted.Message);
        Assert.Equal("global[0] extract: @Message can't contain NUL characters", Attr(extracted, Pipeline.ErrorAttribute).GetString());

        var split = Run(Plain("abc|\0def"), new SplitProcessor { Delimiter = "|", Columns = ["first", "@Service"] });
        Assert.False(split.Attributes.ContainsKey("first"));
        Assert.Null(split.Service);
    }

    [Fact]
    public void A_pipeline_error_the_event_arrived_with_is_replaced_not_added_to()
    {
        var e = Run(Plain("text", (Pipeline.ErrorAttribute, "forged")), new ExtractProcessor { Pattern = "^%{int:n}$" }, new JsonParseProcessor());

        Assert.Equal(
            "global[0] extract: the pattern didn't match; global[1] json: there is no JSON object",
            Attr(e, Pipeline.ErrorAttribute).GetString());

        // Without a failure, it is left as sent.
        Assert.Equal("kept", Attr(Run(Plain("1", (Pipeline.ErrorAttribute, "kept")), new ExtractProcessor { Pattern = "^%{int:n}$" }), Pipeline.ErrorAttribute).GetString());
    }

    [Fact]
    public void Once_the_time_budget_runs_out_the_processors_left_dont_run_and_the_event_is_tagged()
    {
        var pipeline = Compile([new SetProcessor { Field = "a", Value = JsonSerializer.SerializeToElement(1) }, new KeyValueProcessor()]);
        var state = new PipelineEvent(Plain("k=v"));
        var counters = new PipelineCounters(2);
        var trace = new List<StepTrace>();

        Assert.False(pipeline.Run(state, counters, trace, deadline: 0));
        Assert.False(state.Event.Attributes.ContainsKey("a"));
        Assert.Equal("global[0]: time budget exceeded, it and later processors didn't run", Attr(state.Event, Pipeline.ErrorAttribute).GetString());
        Assert.Equal(1, counters.OutOfTime);
        Assert.Equal([0, 0], counters.Runs);
        Assert.All(trace, s => Assert.Equal((StepOutcome.Skipped, "time budget exceeded"), (s.Outcome, s.Error)));
        Assert.Equal(2, trace.Count);

        Assert.True(pipeline.Run(new PipelineEvent(Plain("k=v")), deadline: long.MaxValue));

        // A pipeline after one that ran out of time (a key's after the global) is traced as skipped, for the same reason.
        var after = new List<StepTrace>();
        new CompiledPipeline("key", [.. pipeline.Processors]).TraceOutOfTime(after);
        Assert.Equal([("key", 0, StepOutcome.Skipped, CompiledPipeline.OutOfTimeError), ("key", 1, StepOutcome.Skipped, CompiledPipeline.OutOfTimeError)],
            after.Select(s => (s.Pipeline, s.Index, s.Outcome, s.Error)));
    }

    [Fact]
    public void A_pattern_that_times_out_is_counted()
    {
        var counters = new PipelineCounters(1);
        var pipeline = new CompiledPipeline("global", [new CompiledProcessor(0, "extract", new ThrowingStep(), null, false)]);
        var state = new PipelineEvent(Plain("m"));

        pipeline.Run(state, counters);

        Assert.Equal(1, counters.Timeouts[0]);
        Assert.Equal(1, counters.Failures[0]);
        Assert.Equal("global[0] extract: the pattern took too long", Attr(state.Event, Pipeline.ErrorAttribute).GetString());
    }

    [Fact]
    public void An_extract_pattern_runs_within_the_services_match_timeout()
    {
        // A long text the pattern reads to its end (a fresh regex builds its states as it goes, so each run is slow).
        var text = string.Concat(Enumerable.Range(0, PipelineCompiler.MaxExtractInput / 8).Select(i => $"a{i % 1000:000}b-c "));
        var extract = new ExtractProcessor { Pattern = @"(?<word>(?:[a-z]\d+[a-z]-[a-z]\s)+)!" };

        string? Error(PipelineServices services)
        {
            var state = new PipelineEvent(Plain(text));
            new CompiledPipeline("global", [new CompiledProcessor(0, "extract", PipelineCompiler.Compile(extract, services: services), null, false)])
                .Run(state);
            return state.Event.Attributes.TryGetValue(Pipeline.ErrorAttribute, out var error) ? error.GetString() : null;
        }

        // The limit is checked against a coarse clock, so a run times out once that clock ticks during it.
        var tiny = new PipelineServices(matchTimeout: TimeSpan.FromTicks(1));
        var started = Stopwatch.GetTimestamp();
        string? timedOut;
        do
        {
            timedOut = Error(tiny);
        }
        while (timedOut != "global[0] extract: the pattern took too long" && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(20));

        Assert.Equal("global[0] extract: the pattern took too long", timedOut);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal("global[0] extract: the pattern didn't match", Error(Generous));
        }
    }

    private sealed class ThrowingStep : ProcessorStep
    {
        public override string? Apply(PipelineEvent e, out bool applied) =>
            throw new System.Text.RegularExpressions.RegexMatchTimeoutException("m", "p", TimeSpan.FromMilliseconds(100));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static CompiledPipeline Compile(IReadOnlyList<PipelineProcessor> processors, Func<string, Func<LogEvent, bool>?>? condition = null) =>
        new("global", [.. processors.Select((p, i) => new CompiledProcessor(
            i, p.Type, PipelineCompiler.Compile(p, services: Generous), p.Condition is null ? null : condition!(p.Condition), p.IgnoreFailure))]);

    private static LogEvent Run(LogEvent e, params PipelineProcessor[] processors)
    {
        var state = new PipelineEvent(e);
        Compile(processors).Run(state);
        return state.Event;
    }

    private static JsonElement Attr(LogEvent e, string name) => e.Attributes[name];

    private static LogEvent Plain(string message, params (string Name, object Value)[] attributes) => new()
    {
        Id = Guid.CreateVersion7(Now),
        Timestamp = Now,
        IngestedAt = Now,
        Level = LogLevels.Information,
        MessageTemplate = message,
        Message = message,
        TemplateHash = MessageTemplates.Hash(message),
        Exception = "boom",
        Attributes = attributes.ToDictionary(a => a.Name, a => JsonSerializer.SerializeToElement(a.Value)),
    };
}
