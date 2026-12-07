using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Core.Redaction;
using TellTail.Core.Traces;
using TellTail.Ingest.Redaction;
using TellTail.Ingest.Text;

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
    public void A_message_rendered_again_without_its_only_property_keeps_its_templates_pattern()
    {
        var redactor = new Redactor(RedactionRuleSet.Empty, new RedactionRuleSet([new("token", RedactionAction.Drop)]));
        var e = Event("Signed in with {Token}", "Signed in with tok-123", ("Token", "tok-123"));

        var redacted = redactor.Redact(e);

        Assert.Equal("Signed in with {Token}", redacted.Message);
        Assert.True(redacted.ExplicitTemplate);
        Assert.Equal(EventPatterns.Of(e), EventPatterns.Of(redacted));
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

    [Fact]
    public void Resource_attributes_are_masked_or_dropped_by_key_and_their_values_scrubbed()
    {
        var redactor = new Redactor(RedactionRuleSet.Empty, new RedactionRuleSet([new("*token*", RedactionAction.Mask), new("*secret*", RedactionAction.Drop)]));
        var e = Event("Started {Mode}", "Started with tok-123 and sec-456", ("Mode", "fast"), ("Args", "--key sec-456")) with
        {
            Resource = new Dictionary<string, string>
            {
                ["k8s.token"] = "tok-123",
                ["app.secret"] = "sec-456",
                ["process.command_line"] = "run tok-123",
                ["host.name"] = "web-1",
            },
        };

        var redacted = redactor.Apply([e]).Single();

        Assert.Equal(
            ["host.name=web-1", $"k8s.token={Masked}", $"process.command_line=run {Masked}"],
            redacted.Resource.Select(kv => $"{kv.Key}={kv.Value}").Order(StringComparer.Ordinal));
        Assert.Equal($"Started with {Masked} and {Masked}", redacted.Message); // a client message: kept, scrubbed
        Assert.Equal($"--key {Masked}", redacted.Attributes["Args"].GetString());
        Assert.Equal("fast", redacted.Attributes["Mode"].GetString());
    }

    [Fact]
    public void Attribute_values_are_scrubbed_from_resource_values_and_span_resources_are_redacted()
    {
        var e = Event("Login", "Login", ("password", "hunter22")) with
        {
            Resource = new Dictionary<string, string> { ["process.command_line"] = "app --password hunter22" },
        };
        var span = new Span
        {
            TraceId = new string('a', 32),
            SpanId = new string('b', 16),
            Name = "work",
            Kind = SpanKinds.Internal,
            Start = DateTimeOffset.UnixEpoch,
            DurationNs = 1,
            Status = SpanStatuses.Unset,
            IngestedAt = DateTimeOffset.UnixEpoch,
            Service = "Server=x;Password=p",
            Resource = new Dictionary<string, string> { ["db.connection_string"] = "Server=x;Password=p", ["host.name"] = "web-1" },
        };
        var masked = new Redactor(RedactionRuleSet.Empty, new RedactionRuleSet([new("service.name", RedactionAction.Mask)]));
        var named = Event("Order placed", "Order placed") with
        {
            Service = "billing-internal",
            Environment = "billing-internal-prod",
            Resource = new Dictionary<string, string> { ["service.name"] = "billing-internal" },
        };

        Assert.Equal($"app --password {Masked}", Defaults.Apply([e]).Single().Resource["process.command_line"]);
        var redactedSpan = Defaults.Apply([span]).Single();
        Assert.Equal(
            [$"db.connection_string={Masked}", "host.name=web-1"],
            redactedSpan.Resource.Select(kv => $"{kv.Key}={kv.Value}").Order(StringComparer.Ordinal));
        Assert.Equal(Masked, redactedSpan.Service);
        var redactedNamed = masked.Apply([named]).Single();
        Assert.Equal((Masked, $"{Masked}-prod"), (redactedNamed.Service, redactedNamed.Environment));
    }

    [Fact]
    public void Service_and_environment_follow_their_resource_attribute_however_short()
    {
        var redactor = new Redactor(
            RedactionRuleSet.Empty,
            new RedactionRuleSet([new("service.name", RedactionAction.Mask), new("deployment.environment*", RedactionAction.Drop)]));
        var e = Event("Order placed", "Order placed") with
        {
            Service = "db",
            Environment = "qa",
            Resource = new Dictionary<string, string> { ["service.name"] = "db", ["deployment.environment.name"] = "qa" },
        };
        var fromAttributes = Event("Order placed", "Order placed") with { Service = "db", Environment = "qa" };

        var redacted = redactor.Apply([e, fromAttributes]);

        Assert.Equal((Masked, (string?)null), (redacted[0].Service, redacted[0].Environment));
        Assert.Equal(("db", "qa"), (redacted[1].Service, redacted[1].Environment));
    }

    [Fact]
    public void Values_shorter_than_three_characters_are_not_scrubbed_from_text()
    {
        var e = Event("Pin {pin} for user 1", "Pin 12 for user 1", ("pin", "12")) with
        {
            Resource = new Dictionary<string, string> { ["api_key"] = "1" },
        };

        var redacted = Defaults.Apply([e]).Single();

        Assert.Equal("Pin 12 for user 1", redacted.Message);
        Assert.Equal(Masked, redacted.Resource["api_key"]);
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
