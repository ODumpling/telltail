using System.Text.Json;
using TellTail.Core.Events;

namespace TellTail.Ingest.Tests;

public sealed class EventNormalizerTests
{
    private static readonly DateTimeOffset IngestedAt = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Clef_fields_map_to_the_event_and_other_fields_become_attributes()
    {
        var e = Clef("""
            {
              "@t": "2026-12-03T10:00:00.1234567+02:00",
              "@mt": "Paid {Amount:0.00} by {User}",
              "@r": ["12.35"],
              "@l": "Warning",
              "@x": "System.Exception: boom",
              "@i": "a1b2c3d4",
              "@tr": "4bf92f3577b34da6a3ce929d0e0e4736",
              "@sp": "00f067aa0ba902b7",
              "@@escaped": "at",
              "@sk": "Server",
              "Amount": 12.345,
              "User": "ada"
            }
            """);

        Assert.Equal(new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero).AddTicks(1234567), e.Timestamp);
        Assert.Equal(7, e.Id.Version);
        Assert.Equal("Paid {Amount:0.00} by {User}", e.MessageTemplate);
        Assert.Equal("Paid 12.35 by ada", e.Message);
        Assert.Equal(LogLevels.Warning, e.Level);
        Assert.Equal("System.Exception: boom", e.Exception);
        Assert.Equal(0xa1b2c3d4u, e.TemplateHash);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", e.TraceId);
        Assert.Equal("00f067aa0ba902b7", e.SpanId);
        Assert.Equal(["@escaped", "@sk", "Amount", "User"], e.Attributes.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("at", e.Attributes["@escaped"].GetString());
    }

    [Fact]
    public void Clef_defaults_the_level_and_prefers_the_rendered_message()
    {
        var e = Clef("""{"@t":"2026-12-03T10:00:00Z","@m":"Already rendered","@mt":"Already {Kind}","Kind":"x"}""");

        Assert.Equal(LogLevels.Information, e.Level);
        Assert.Equal("Already rendered", e.Message);
        Assert.Equal(MessageTemplates.Hash("Already {Kind}"), e.TemplateHash);
    }

    [Theory]
    [InlineData("""{"@t":"2026-12-03T10:00:00Z","@m":"x","@i":1234}""", 1234u)]
    [InlineData("""{"@t":"2026-12-03T10:00:00Z","@m":"x","@i":"ff"}""", 255u)]
    public void Clef_event_id_sets_the_event_type(string json, uint expected)
    {
        Assert.Equal(expected, Clef(json).TemplateHash);
    }

    [Fact]
    public void Non_numeric_clef_event_id_is_hashed()
    {
        Assert.Equal(MessageTemplates.Hash("OrderPlaced"), Clef("""{"@t":"2026-12-03T10:00:00Z","@m":"x","@i":"OrderPlaced"}""").TemplateHash);
    }

    [Theory]
    [InlineData("""{"@t":"2026-12-03T10:00:00Z"}""")]
    [InlineData("""{"@m":"no timestamp"}""")]
    [InlineData("""{"@m":"x","@t":"10:30"}""")]
    [InlineData("""{"@m":"x","@t":"yesterday"}""")]
    [InlineData("""{"@m":"x","@t":"2026-12-03 Thursday"}""")]
    [InlineData("""{"@m":"x","@t":1764756000}""")]
    [InlineData("""{"@t":"2026-12-03T10:00:00Z","@m":"x","@l":3}""")]
    [InlineData("""{"@t":"2026-12-03T10:00:00Z","@m":"x","@r":"12.35"}""")]
    [InlineData("""{"@t":"2026-12-03T10:00:00Z","@m":"x","@r":[1]}""")]
    [InlineData("""{"@t":"2026-12-03T10:00:00Z","@m":"x","@i":true}""")]
    [InlineData("""{"@t":"2026-12-03T10:00:00Z","@m":"x","@i":-1}""")]
    [InlineData("""{"@t":"2026-12-03T10:00:00Z","@m":"bad \ud800"}""")]
    [InlineData("""{"@t":"2026-12-03T10:00:00Z","@m":"x","p":{"q":["\udc00"]}}""")]
    [InlineData("""{"@t":"2026-12-03T10:00:00Z","@m":"x","\ud800":1}""")]
    [InlineData("""["@m"]""")]
    public void Invalid_clef_events_are_rejected(string json)
    {
        Assert.Throws<InvalidEventException>(() => Clef(json));
    }

    [Fact]
    public void Numbers_beyond_the_double_range_are_clamped_and_large_whole_doubles_become_integers()
    {
        using var json = JsonDocument.Parse("""
            {"message":"x","big":1e400,"neg":-1E+999,"nested":{"a":[1,2e308,1.2345678901234567e17],"t":"Zürich <a&b>"},
             "ok":123456789012345678901234567890,"tiny":1e-400,"top":9223372036854775808.0,"low":-9.223372036854775808e18,
             "small":1e15,"huge":1e20,"half":1.5,"exact":9007199254740993,"under":-9223372036854775809}
            """);

        var e = EventNormalizer.NormalizeJson(json.RootElement, IngestedAt);

        Assert.Equal(
            [
                "1.7976931348623157E+308", "-1.7976931348623157E+308", """{"a":[1,1.7976931348623157E+308,123456789012345664],"t":"Zürich <a&b>"}""",
                "123456789012345678901234567890", "1e-400", "9223372036854775808", "-9223372036854775808", "1e15", "1e20", "1.5", "9007199254740993", "-9223372036854775809",
            ],
            new[] { "big", "neg", "nested", "ok", "tiny", "top", "low", "small", "huge", "half", "exact", "under" }.Select(name => e.Attributes[name].GetRawText()));
    }

    [Theory]
    [InlineData("10:30")]
    [InlineData("10:30:00Z")]
    [InlineData("12/03/2026")]
    [InlineData("2026-12-03X10:00")]
    [InlineData("2026-12-03 Thursday")]
    [InlineData("2026-12-03T10:00:00Z trailing")]
    [InlineData("2026-12-03T10:00 PM")]
    [InlineData("2026-12-03T10")]
    [InlineData("2026-12-03Z")]
    [InlineData(" 2026-12-03T10:00:00Z")]
    [InlineData("2026-12-03T10:00:00+1")]
    [InlineData("2026-12-03T10:00:00 GMT")]
    [InlineData("2026-12-03T10:00:00.Z")]
    [InlineData("２０２６-12-03")]
    [InlineData("1969-12-31T23:59:59Z")]
    [InlineData("2149-06-07")]
    [InlineData("2149-06-06T23:00:00-01:00")]
    [InlineData("2300-01-01T00:00:00Z")]
    public void Json_rejects_timestamps_without_an_iso_date(string timestamp)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { message = "x", timestamp }));

        Assert.Throws<InvalidEventException>(() => EventNormalizer.NormalizeJson(json.RootElement, IngestedAt));
    }

    [Theory]
    [InlineData("2026-12-03", "2026-12-03T00:00:00Z")]
    [InlineData("2026-12-03T10:30:00", "2026-12-03T10:30:00Z")]
    [InlineData("2026-12-03 10:30:00+01:00", "2026-12-03T09:30:00Z")]
    [InlineData("2026-12-03T10:30", "2026-12-03T10:30:00Z")]
    [InlineData("2026-12-03t10:30:00z", "2026-12-03T10:30:00Z")]
    [InlineData("2026-12-03T10:30:00.123456789Z", "2026-12-03T10:30:00.1234568Z")]
    [InlineData("2026-12-03T10:30:00-05", "2026-12-03T15:30:00Z")]
    [InlineData("2026-12-03T10:30:00+0530", "2026-12-03T05:00:00Z")]
    [InlineData("2149-06-06T23:59:59.9999999Z", "2149-06-06T23:59:59.9999999Z")]
    public void Json_accepts_iso_dates_and_date_times(string timestamp, string expected)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { message = "x", timestamp }));

        Assert.Equal(DateTimeOffset.Parse(expected), EventNormalizer.NormalizeJson(json.RootElement, IngestedAt).Timestamp);
    }

    [Fact]
    public void Json_rejects_lone_surrogates_anywhere_in_the_event()
    {
        using var json = JsonDocument.Parse("""{"message":"x","properties":{"p":"\ud800"}}""");

        Assert.Throws<InvalidEventException>(() => EventNormalizer.NormalizeJson(json.RootElement, IngestedAt));
    }

    private static LogEvent Clef(string line)
    {
        using var json = JsonDocument.Parse(line);
        return EventNormalizer.NormalizeClef(json.RootElement, IngestedAt);
    }
}
