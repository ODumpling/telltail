using System.Text.Json;

namespace TellTail.Ingest.Tests;

public sealed class MessageTemplatesTests
{
    [Theory]
    [InlineData("User {UserId} from {Ip}", "User 42 from 10.0.0.1")]
    [InlineData("Paid {Amount:0.00}", "Paid 12.35")]
    [InlineData("Count {Big:N0}", "Count 1,234,567")]
    [InlineData("Ratio {Ratio:P0}", "Ratio 91 %")]
    [InlineData("On {When:yyyy-MM-dd HH:mm}", "On 2026-12-03 10:30")]
    [InlineData("[{Name,8}]", "[     Ada]")]
    [InlineData("[{Name,-8}]", "[Ada     ]")]
    [InlineData("[{Amount,8:0.0}]", "[    12.3]")]
    [InlineData("Hi {@Name} {$Name}", "Hi Ada Ada")]
    [InlineData("Order {@Order}", "Order Order { Id: 7, Tags: [\"a\", \"b\"], Paid: true }")]
    [InlineData("Plain {Plain}", "Plain { A: 1 }")]
    [InlineData("Json {Name:j} {Big:j}", "Json \"Ada\" 1234567")]
    [InlineData("Bad format {Amount:X} {Name:l}", "Bad format 12.345 Ada")]
    [InlineData("Missing {Nope} {Nope:0.0}", "Missing {Nope} {Nope:0.0}")]
    [InlineData("Escaped {{Name}} }}", "Escaped {Name} }")]
    [InlineData("Not a token {Name,x} { Name }", "Not a token {Name,x} { Name }")]
    [InlineData("Brace {a {Name}", "Brace {a Ada")]
    [InlineData("Unclosed {Name", "Unclosed {Name")]
    [InlineData("Not a date {Name:yyyy} {Time:HH}", "Not a date Ada 10:30")]
    [InlineData("Empty format {Amount:}", "Empty format 12.345")]
    [InlineData("Huge {Name,1001} {Name,-2147483648} {Name,99999999999}", "Huge Ada Ada {Name,99999999999}")]
    public void Renders_properties_with_formats_alignment_and_capture_hints(string template, string expected)
    {
        Assert.Equal(expected, MessageTemplates.Render(template, Properties));
    }

    [Fact]
    public void Client_renderings_replace_formatted_tokens_in_order()
    {
        var rendered = MessageTemplates.Render("{Amount:0.00} {Name} {When:d} {Missing:x}", Properties, ["12,35", "03.12.2026", "{Missing:x}"]);

        Assert.Equal("12,35 Ada 03.12.2026 {Missing:x}", rendered);
    }

    [Fact]
    public void Client_renderings_skip_tokens_without_a_format()
    {
        var rendered = MessageTemplates.Render("{Amount:} {http.duration:0.0} {Name,2000:l} {Big:D3} {Name}", Properties, ["1.5", "Ada!", "1234567!"]);

        Assert.Equal("12.345 1.5 Ada! 1234567! Ada", rendered);
    }

    [Fact]
    public void Client_renderings_that_do_not_match_the_formatted_tokens_are_ignored()
    {
        Assert.Equal("12.35 / 12.3", MessageTemplates.Render("{Amount:0.00} / {Amount:0.0}", Properties, ["x"]));
        Assert.Equal("12.35", MessageTemplates.Render("{Amount:0.00}", Properties, ["x", "y"]));
    }

    [Fact]
    public void Hash_is_stable_and_distinguishes_templates()
    {
        Assert.Equal(MessageTemplates.Hash("User {UserId}"), MessageTemplates.Hash("User {UserId}"));
        Assert.NotEqual(MessageTemplates.Hash("User {UserId}"), MessageTemplates.Hash("User {Id}"));
        Assert.Equal(2166136261u, MessageTemplates.Hash(""));
    }

    private static readonly Dictionary<string, JsonElement> Properties = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
        """
        {
          "UserId": 42,
          "Ip": "10.0.0.1",
          "Amount": 12.345,
          "Big": 1234567,
          "Ratio": 0.91,
          "When": "2026-12-03T10:30:00Z",
          "Time": "10:30",
          "Name": "Ada",
          "Order": { "$type": "Order", "Id": 7, "Tags": ["a", "b"], "Paid": true },
          "Plain": { "A": 1 }
        }
        """)!;
}
