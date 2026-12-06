using System.Text;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Ingest.Gelf;

namespace TellTail.Ingest.Tests;

public sealed class GelfParserTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Spec_example_maps_every_field()
    {
        var e = Parse("""
            {
              "version": "1.1",
              "host": "example.org",
              "short_message": "A short message that helps you identify what is going on",
              "full_message": "Backtrace here\n\nmore stuff",
              "timestamp": 1385053862.3072,
              "level": 1,
              "_user_id": 9001,
              "_some_info": "foo",
              "_some_env_var": "bar"
            }
            """);

        Assert.Equal("A short message that helps you identify what is going on", e.Message);
        Assert.Equal(e.Message, e.MessageTemplate);
        Assert.Equal(MessageTemplates.Hash(e.Message), e.TemplateHash);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1385053862307).AddTicks(2000), e.Timestamp);
        Assert.Equal(Now, e.IngestedAt);
        Assert.Equal(LogLevels.Fatal, e.Level);
        Assert.Equal("alert", e.Attributes["severity"].GetString());
        Assert.Equal("example.org", e.Resource["host.name"]);
        Assert.Equal("Backtrace here\n\nmore stuff", e.Attributes["full_message"].GetString());
        Assert.Equal(JsonValueKind.Number, e.Attributes["user_id"].ValueKind);
        Assert.Equal(9001, e.Attributes["user_id"].GetInt32());
        Assert.Equal("foo", e.Attributes["some_info"].GetString());
        Assert.Equal("bar", e.Attributes["some_env_var"].GetString());
        Assert.Null(e.Service);
        Assert.Null(e.Exception);
    }

    [Theory]
    [InlineData("0", "Fatal", "emerg")]
    [InlineData("2", "Fatal", "crit")]
    [InlineData("3", "Error", "err")]
    [InlineData("4", "Warning", "warning")]
    [InlineData("5", "Information", "notice")]
    [InlineData("6", "Information", "info")]
    [InlineData("7", "Debug", "debug")]
    [InlineData("\"3\"", "Error", "err")]
    [InlineData("3.0", "Error", "err")]
    [InlineData("3e0", "Error", "err")]
    [InlineData("\" 6 \"", "Information", "info")]
    [InlineData("\"4.0\"", "Warning", "warning")]
    public void Level_is_a_syslog_severity(string level, string expected, string severity)
    {
        var e = Parse($$"""{"short_message":"m","level":{{level}}}""");

        Assert.Equal(expected, e.Level);
        Assert.Equal(severity, e.Attributes["severity"].GetString());
    }

    [Theory]
    [InlineData("", "Information")]
    [InlineData(",\"level\":\"WARN\"", "Warning")]
    [InlineData(",\"level\":\"critical\"", "Fatal")]
    [InlineData(",\"level\":9", "Debug")]
    [InlineData(",\"level\":1e5", "Debug")]
    [InlineData(",\"level\":\"100\"", "Debug")]
    [InlineData(",\"level\":-1", "Fatal")]
    [InlineData(",\"level\":\"-3\"", "Fatal")]
    [InlineData(",\"level\":null", "Information")]
    [InlineData(",\"level\":\" \"", "Information")]
    public void Other_levels_are_normalized_without_a_severity(string level, string expected)
    {
        var e = Parse($$"""{"short_message":"m"{{level}}}""");

        Assert.Equal(expected, e.Level);
        Assert.False(e.Attributes.ContainsKey("severity"));
        Assert.False(e.Attributes.ContainsKey(GelfParser.LevelProperty));
    }

    [Theory]
    [InlineData("3.5", "3.5")]
    [InlineData("\"3.5\"", "3.5")]
    [InlineData("1e400", "1e400")]
    [InlineData("\"NaN\"", "NaN")]
    [InlineData("123456789012345678901", "123456789012345678901")]
    [InlineData("\"loud\"", "loud")]
    public void Level_that_maps_to_no_level_is_information_and_kept_as_sent(string level, string kept)
    {
        var e = Parse($$"""{"short_message":"m","level":{{level}}}""");

        Assert.Equal(LogLevels.Information, e.Level);
        Assert.Equal(kept, e.Attributes[GelfParser.LevelProperty].GetString());
        Assert.False(e.Attributes.ContainsKey("severity"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Huge_level_is_kept_cut_to_64_characters(bool quoted)
    {
        var digits = new string('9', 1_000_000);
        var e = Parse($$"""{"short_message":"m","level":{{(quoted ? $"\"{digits}\"" : digits)}}}""");

        Assert.Equal(LogLevels.Information, e.Level);
        Assert.Equal(new string('9', GelfParser.MaxRawLevel), e.Attributes[GelfParser.LevelProperty].GetString());
    }

    [Theory]
    [InlineData("true", "true")]
    [InlineData("{\"a\":1}", "{\"a\":1}")]
    [InlineData("[3]", "[3]")]
    public void Level_of_another_type_is_information_and_kept(string level, string kept)
    {
        var e = Parse($$"""{"short_message":"m","level":{{level}}}""");

        Assert.Equal(LogLevels.Information, e.Level);
        Assert.Equal(kept, e.Attributes[GelfParser.LevelProperty].GetString());
    }

    [Fact]
    public void Null_level_is_information_with_nothing_kept()
    {
        var e = Parse("""{"short_message":"m","level":null}""");

        Assert.Equal(LogLevels.Information, e.Level);
        Assert.False(e.Attributes.ContainsKey(GelfParser.LevelProperty));
    }

    [Fact]
    public void Kept_level_is_not_cut_inside_a_surrogate_pair()
    {
        var e = Parse($$"""{"short_message":"m","level":"{{new string('x', GelfParser.MaxRawLevel - 1)}}😀"}""");

        Assert.Equal(new string('x', GelfParser.MaxRawLevel - 1), e.Attributes[GelfParser.LevelProperty].GetString());
    }

    [Theory]
    [InlineData("1385053862", 1385053862000)]
    [InlineData("1385053862.5", 1385053862500)]
    [InlineData("1.385053862E9", 1385053862000)]
    [InlineData("\"1385053862.25\"", 1385053862250)]
    [InlineData("\"2013-11-21T17:11:02.25Z\"", 1385053862250)]
    public void Timestamp_is_seconds_since_the_epoch(string timestamp, long milliseconds)
    {
        var e = Parse($$"""{"short_message":"m","timestamp":{{timestamp}}}""");

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(milliseconds), e.Timestamp);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"timestamp\":-1")]
    [InlineData(",\"timestamp\":1e300")]
    [InlineData(",\"timestamp\":1700000000000")]
    [InlineData(",\"timestamp\":\"soon\"")]
    [InlineData(",\"timestamp\":true")]
    public void Missing_or_unreadable_timestamp_is_the_arrival_time(string timestamp)
    {
        Assert.Equal(Now, Parse($$"""{"short_message":"m"{{timestamp}}}""").Timestamp);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"version\":\"1.0\"")]
    [InlineData(",\"version\":\"1.1\"")]
    [InlineData(",\"version\":1.1")]
    [InlineData(",\"version\":\"1\"")]
    [InlineData(",\"version\":\"2.0\"")]
    [InlineData(",\"version\":null")]
    public void Version_is_not_checked(string version)
    {
        Assert.True(GelfParser.TryParse(Json($$"""{"short_message":"m"{{version}}}"""), Now, out _, out _));
    }

    [Theory]
    [InlineData("""{"host":"h"}""", "short_message")]
    [InlineData("""{"short_message":null}""", "short_message")]
    [InlineData("""{"short_message":{"a":1}}""", "short_message")]
    [InlineData("""["short_message"]""", "object")]
    [InlineData("""{"short_message":"m" """, "JSON")]
    [InlineData("""{"short_message":"\ud800"}""", "Unicode")]
    [InlineData("not json", "JSON")]
    [InlineData("", "JSON")]
    public void Invalid_messages_are_refused_with_a_reason(string json, string reason)
    {
        Assert.False(GelfParser.TryParse(Json(json), Now, out var e, out var error));
        Assert.Null(e);
        Assert.Contains(reason, error, StringComparison.Ordinal);
    }

    [Fact]
    public void Reason_never_quotes_the_message()
    {
        Assert.False(GelfParser.TryParse(Json("""{"secret-token-123": 1"""), Now, out _, out var error));
        Assert.DoesNotContain("secret-token-123", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Id_is_skipped_and_other_fields_kept_typed()
    {
        var e = Parse("""
            {"short_message":"m","_id":"x","_ok":true,"_ratio":0.5,"_tags":["a","b"],"_nested":{"k":1},"_nothing":null,
             "custom":"not in the spec","_custom":"additional wins","facility":"billing","line":42,"file":"app.cs"}
            """);

        Assert.False(e.Attributes.ContainsKey("id"));
        Assert.False(e.Attributes.ContainsKey("_id"));
        Assert.True(e.Attributes["ok"].GetBoolean());
        Assert.Equal(0.5, e.Attributes["ratio"].GetDouble());
        Assert.Equal(["a", "b"], e.Attributes["tags"].EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(1, e.Attributes["nested"].GetProperty("k").GetInt32());
        Assert.Equal(JsonValueKind.Null, e.Attributes["nothing"].ValueKind);
        Assert.Equal("additional wins", e.Attributes["custom"].GetString());
        Assert.Equal("billing", e.Attributes["facility"].GetString());
        Assert.Equal(42, e.Attributes["line"].GetInt32());
        Assert.Equal("app.cs", e.Attributes["file"].GetString());
    }

    [Fact]
    public void Spec_fields_win_over_additional_fields_of_the_same_name()
    {
        var e = Parse("""{"short_message":"m","_facility":"mine","facility":"spec","_severity":"mine","level":3}""");

        Assert.Equal("spec", e.Attributes["facility"].GetString());
        Assert.Equal("err", e.Attributes["severity"].GetString());
    }

    [Fact]
    public void Values_outlive_the_buffer_they_were_parsed_from()
    {
        var buffer = Json("""{"short_message":"m","_a":"value","_n":[1,2]}""");
        Assert.True(GelfParser.TryParse(buffer, Now, out var e, out _));
        Array.Clear(buffer);

        Assert.Equal("value", e.Attributes["a"].GetString());
        Assert.Equal(2, e.Attributes["n"].GetArrayLength());
    }

    [Fact]
    public void Numbers_are_stored_alike_on_every_backend()
    {
        var e = Parse("""{"short_message":"m","_huge":1e400,"_whole":1.2e17,"_exact":9007199254740993}""");

        Assert.Equal("1.7976931348623157E+308", e.Attributes["huge"].GetRawText());
        Assert.Equal("120000000000000000", e.Attributes["whole"].GetRawText());
        Assert.Equal("9007199254740993", e.Attributes["exact"].GetRawText());
    }

    [Theory]
    [InlineData("""{"short_message":"m","_service":"svc","_app":"app","_application_name":"name","_container_name":"/web-1"}""", "svc")]
    [InlineData("""{"short_message":"m","_app":"app","_application_name":"name","_container_name":"/web-1"}""", "name")]
    [InlineData("""{"short_message":"m","_app":"app","_container_name":"/web-1"}""", "app")]
    [InlineData("""{"short_message":"m","_container_name":"/web-1","_service":""}""", "/web-1")]
    [InlineData("""{"short_message":"m","_service":42}""", null)]
    [InlineData("""{"short_message":"m","service":"not additional"}""", null)]
    public void Service_is_the_first_of_service_application_name_app_and_container_name(string json, string? service)
    {
        var e = Parse(json);

        Assert.Equal(service, e.Service);
    }

    [Fact]
    public void Container_log_driver_message_maps_its_fields()
    {
        var e = Parse("""
            {"version":"1.0","host":"node-7","short_message":"GET / 200","timestamp":1765022400.123,"level":6,
             "_command":"nginx -g daemon off;","_container_id":"3b0f7c1e9a2d","_container_name":"web-1",
             "_created":"2026-12-06T11:00:00.000000000Z","_image_id":"sha256:abc","_image_name":"nginx:1.27","_tag":"3b0f7c1e9a2d"}
            """);

        Assert.Equal("web-1", e.Service);
        Assert.Equal("node-7", e.Resource["host.name"]);
        Assert.Equal(LogLevels.Information, e.Level);
        Assert.Equal("web-1", e.Attributes["container_name"].GetString());
        Assert.Equal("nginx:1.27", e.Attributes["image_name"].GetString());
        Assert.Equal("3b0f7c1e9a2d", e.Attributes["tag"].GetString());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1765022400123), e.Timestamp);
    }

    [Fact]
    public void Missing_host_is_the_default_host()
    {
        Assert.Equal("10.0.0.9", Parse("""{"short_message":"m"}""", "10.0.0.9").Resource["host.name"]);
        Assert.Equal("10.0.0.9", Parse("""{"short_message":"m","host":""}""", "10.0.0.9").Resource["host.name"]);
        Assert.Empty(Parse("""{"short_message":"m"}""").Resource);
    }

    [Fact]
    public void Nul_characters_in_text_become_replacement_characters()
    {
        var e = Parse("""{"short_message":"a\u0000b","host":"h\u0000","_service":"s\u0000"}""");

        Assert.Equal("a�b", e.Message);
        Assert.Equal("h�", e.Resource["host.name"]);
        Assert.Equal("s�", e.Service);
    }

    [Fact]
    public void Byte_order_mark_is_skipped()
    {
        Assert.True(GelfParser.TryParse((byte[])[0xEF, 0xBB, 0xBF, .. Json("""{"short_message":"m"}""")], Now, out _, out _));
    }

    [Fact]
    public void Fields_past_the_limit_are_skipped_and_flagged()
    {
        var fields = string.Concat(Enumerable.Range(0, GelfParser.MaxProperties + 10).Select(i => $",\"_f{i}\":{i}"));
        var e = Parse($$"""{"short_message":"m"{{fields}},"level":3}""");

        Assert.Equal(GelfParser.MaxProperties, e.Attributes.Keys.Count(k => k.StartsWith('f')));
        Assert.True(e.Attributes["f0"].GetInt32() == 0);
        Assert.False(e.Attributes.ContainsKey($"f{GelfParser.MaxProperties}"));
        Assert.True(e.Attributes[GelfParser.TruncatedProperty].GetBoolean());
        Assert.Equal("Error", e.Level);
    }

    [Fact]
    public void Repeated_field_names_count_once()
    {
        var fields = string.Concat(Enumerable.Repeat(",\"_same\":1", GelfParser.MaxProperties + 10));
        var e = Parse($$"""{"short_message":"m"{{fields}}}""");

        Assert.False(e.Attributes.ContainsKey(GelfParser.TruncatedProperty));
    }

    [Fact]
    public void Long_or_empty_names_are_skipped_and_flagged()
    {
        var e = Parse($$"""{"short_message":"m","_":1,"_{{new string('n', GelfParser.MaxFieldName + 1)}}":1,"_{{new string('k', GelfParser.MaxFieldName)}}":1}""");

        Assert.Equal(1, e.Attributes.Keys.Count(k => k.StartsWith('n') || k.StartsWith('k')));
        Assert.True(e.Attributes.ContainsKey(new string('k', GelfParser.MaxFieldName)));
        Assert.True(e.Attributes[GelfParser.TruncatedProperty].GetBoolean());
    }

    [Fact]
    public void Nesting_deeper_than_the_limit_is_invalid()
    {
        string Nested(int depth) => $$"""{"short_message":"m","_a":{{new string('[', depth - 1)}}{{new string(']', depth - 1)}}}""";

        Assert.True(GelfParser.TryParse(Json(Nested(GelfParser.MaxDepth)), Now, out _, out _));
        Assert.False(GelfParser.TryParse(Json(Nested(GelfParser.MaxDepth + 1)), Now, out _, out _));
    }

    [Fact]
    public void Numeric_short_message_is_kept_as_text()
    {
        Assert.Equal("404", Parse("""{"short_message":404}""").Message);
    }

    private static byte[] Json(string json) => Encoding.UTF8.GetBytes(json);

    private static LogEvent Parse(string json, string? defaultHost = null)
    {
        Assert.True(GelfParser.TryParse(Json(json), Now, out var e, out var error, defaultHost), error);
        return e;
    }
}
