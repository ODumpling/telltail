using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Core.Redaction;
using TellTail.Core.Traces;
using TellTail.Ingest.Redaction;

namespace TellTail.Ingest.Tests;

public sealed class RedactorTests
{
    private const string Masked = RedactionRule.MaskText;

    private static readonly Redactor Defaults = new(RedactionRuleSet.Empty, new RedactionRuleSet(RedactionRule.Defaults));

    [Theory]
    [InlineData("*password*", "Password", true)]
    [InlineData("*password*", "db.PASSWORD.value", true)]
    [InlineData("*token", "access_token", true)]
    [InlineData("*token", "gen_ai.usage.input_tokens", false)]
    [InlineData("api?key", "api-key", true)]
    [InlineData("api?key", "apikey", false)]
    [InlineData("a.b", "axb", false)]
    [InlineData("a.b", "A.B", true)]
    [InlineData("(x)+", "(x)+", true)]
    [InlineData("pwd", "pwds", false)]
    public void Globs_match_whole_names_case_insensitively(string pattern, string name, bool matches)
    {
        var set = new RedactionRuleSet([new RedactionRule(pattern, RedactionAction.Mask)]);

        Assert.Equal(matches ? RedactionAction.Mask : null, set.Match(name));
    }

    [Fact]
    public void Untouched_batch_is_returned_as_is()
    {
        IReadOnlyList<LogEvent> events = [Event("Hello {Name}", "Hello Ada", ("Name", "Ada"), ("Order", new { Id = 1, Lines = new[] { new { Sku = "x" } } }))];

        Assert.Same(events, Defaults.Apply(events));
    }

    [Fact]
    public void Mask_replaces_the_value_and_drop_removes_the_property_at_any_depth()
    {
        var redactor = new Redactor(RedactionRuleSet.Empty, new RedactionRuleSet([new("*password*", RedactionAction.Mask), new("cookie", RedactionAction.Drop)]));
        var e = Event(
            "Request",
            "Request",
            ("Password", "hunter22"),
            ("Cookie", "a=b"),
            ("Request", new { Headers = new { Cookie = "sid=1", Accept = "*/*" }, Users = new[] { new { Name = "ada", DbPassword = "s3cret!" } } }),
            ("Kept", 1));

        var redacted = redactor.Apply([e]).Single();

        Assert.Equal(Masked, redacted.Attributes["Password"].GetString());
        Assert.False(redacted.Attributes.ContainsKey("Cookie"));
        Assert.Equal(
            $$"""{"Headers":{"Accept":"*/*"},"Users":[{"Name":"ada","DbPassword":"{{Masked}}"}]}""",
            redacted.Attributes["Request"].GetRawText());
        Assert.Equal(1, redacted.Attributes["Kept"].GetInt32());
        Assert.Equal("hunter22", e.Attributes["Password"].GetString()); // the input is not changed
    }

    [Fact]
    public void Rendered_message_is_rendered_again_without_the_values()
    {
        var redactor = new Redactor(RedactionRuleSet.Empty, new RedactionRuleSet([new("password", RedactionAction.Mask), new("token", RedactionAction.Drop)]));
        // A client rendering of a formatted token would otherwise keep the secret.
        var e = Event("Login {User} with {Password:l} and {Token}", "Login ada with hunter22 and tok-123", ("User", "ada"), ("Password", "hunter22"), ("Token", "tok-123"));

        var redacted = redactor.Redact(e);

        Assert.Equal($"Login ada with {Masked} and {{Token}}", redacted.Message);
        Assert.Equal(e.MessageTemplate, redacted.MessageTemplate);
    }

    [Fact]
    public void Values_are_scrubbed_from_a_plain_message_the_exception_and_other_string_properties()
    {
        var e = Event("connect failed: password=hunter22", "connect failed: password=hunter22", ("Password", "hunter22"), ("Detail", "tried hunter22 twice"), ("Pin", "12"), ("Cvv", 4321))
            with
        { Exception = "System.Exception: bad password hunter22 (cvv 4321)\n   at Db.Open()" };
        var redactor = new Redactor(RedactionRuleSet.Empty, new RedactionRuleSet([new("password", RedactionAction.Drop), new("pin", RedactionAction.Mask), new("cvv", RedactionAction.Mask)]));

        var redacted = redactor.Redact(e);

        Assert.Equal($"connect failed: password={Masked}", redacted.Message);
        Assert.Equal($"connect failed: password={Masked}", redacted.MessageTemplate);
        Assert.Equal($"System.Exception: bad password {Masked} (cvv {Masked})\n   at Db.Open()", redacted.Exception);
        Assert.Equal($"tried {Masked} twice", redacted.Attributes["Detail"].GetString());
        Assert.Equal(Masked, redacted.Attributes["Pin"].GetString()); // too short to scrub elsewhere, still masked
    }

    [Fact]
    public void Key_rules_override_the_defaults_for_the_names_they_match()
    {
        var key = new RedactionRuleSet([new("password", RedactionAction.Keep), new("*token*", RedactionAction.Drop), new("email", RedactionAction.Mask)]);
        var redactor = new Redactor(key, new RedactionRuleSet(RedactionRule.Defaults));
        var e = Event("x", "x", ("Password", "hunter22"), ("DbPassword", "other"), ("access_token", "t-1"), ("Email", "a@b.c"));

        var redacted = redactor.Redact(e);

        Assert.Equal("hunter22", redacted.Attributes["Password"].GetString());
        Assert.Equal(Masked, redacted.Attributes["DbPassword"].GetString());
        Assert.False(redacted.Attributes.ContainsKey("access_token"));
        Assert.Equal(Masked, redacted.Attributes["Email"].GetString());
    }

    [Fact]
    public void Span_attributes_event_attributes_and_status_message_are_redacted()
    {
        var span = new Span
        {
            TraceId = new string('a', 32),
            SpanId = new string('b', 16),
            Name = "POST /login",
            Kind = SpanKinds.Server,
            Start = DateTimeOffset.UnixEpoch,
            DurationNs = 1,
            Status = SpanStatuses.Error,
            StatusMessage = "bad header Bearer sk-live-1",
            IngestedAt = DateTimeOffset.UnixEpoch,
            Attributes = Attributes(("http.request.header.authorization", "Bearer sk-live-1"), ("http.route", "/login")),
            Events = [new SpanEvent("exception", DateTimeOffset.UnixEpoch, Attributes(("exception.message", "header Bearer sk-live-1 rejected"), ("client_secret", "cs-9")))],
        };

        var redacted = Defaults.Apply([span]).Single();

        Assert.Equal(Masked, redacted.Attributes["http.request.header.authorization"].GetString());
        Assert.Equal("/login", redacted.Attributes["http.route"].GetString());
        Assert.Equal($"bad header {Masked}", redacted.StatusMessage);
        var exception = Assert.Single(redacted.Events).Attributes;
        Assert.Equal($"header {Masked} rejected", exception["exception.message"].GetString());
        Assert.Equal(Masked, exception["client_secret"].GetString());
    }

    private static LogEvent Event(string template, string message, params (string Name, object Value)[] properties) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = DateTimeOffset.UnixEpoch,
        IngestedAt = DateTimeOffset.UnixEpoch,
        Level = LogLevels.Information,
        MessageTemplate = template,
        Message = message,
        TemplateHash = MessageTemplates.Hash(template),
        Attributes = Attributes(properties),
    };

    private static Dictionary<string, JsonElement> Attributes(params (string Name, object Value)[] properties) =>
        properties.ToDictionary(p => p.Name, p => JsonSerializer.SerializeToElement(p.Value));
}
