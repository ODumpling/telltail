using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Core.Pipelines;
using TellTail.Ingest.Pipelines;

namespace TellTail.Ingest.Tests;

public sealed class PipelineTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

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

    private static CompiledPipeline Compile(IReadOnlyList<PipelineProcessor> processors, Func<string, Func<LogEvent, bool>?>? condition = null) =>
        new("global", [.. processors.Select((p, i) => new CompiledProcessor(
            i, p.Type, PipelineCompiler.Compile(p), p.Condition is null ? null : condition!(p.Condition), p.IgnoreFailure))]);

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
