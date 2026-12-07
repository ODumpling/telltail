using System.Diagnostics;
using System.Text;
using TellTail.Core.Events;
using TellTail.Ingest.Text;

namespace TellTail.Ingest.Tests;

public sealed class MessageMaskerTests
{
    [Theory]
    // Numbers, also inside words and with separators.
    [InlineData("User 42 signed in", "User <n> signed in")]
    [InlineData("Took 1.5s, retried 3 times", "Took <n>s, retried <n> times")]
    [InlineData("Wrote 1,048,576 bytes", "Wrote <n> bytes")]
    [InlineData("worker-12 picked job 7", "worker-<n> picked job <n>")]
    [InlineData("Running v2.3.1 on http2", "Running v<n> on http<n>")]
    [InlineData("Balance is -42.10 EUR", "Balance is -<n> EUR")]
    // Dates and times.
    [InlineData("Started at 2026-12-07T10:00:00Z", "Started at <ts>")]
    [InlineData("Started at 2026-12-07T10:00:00.123456+02:00 ok", "Started at <ts> ok")]
    [InlineData("2026-12-07 10:00:00,123 INFO Ready", "<ts> INFO Ready")]
    [InlineData("[2026/12/07 10:00:00] Ready", "[<ts>] Ready")]
    [InlineData("Backup of 2026-12-07 done", "Backup of <ts> done")]
    [InlineData("Dec  7 10:00:01 host sshd[812]: Accepted publickey", "<ts> host sshd[<n>]: Accepted publickey")]
    [InlineData("10.0.0.1 - - [07/Dec/2026:10:00:00 +0000] ok", "<ip> - - [<ts>] ok")]
    [InlineData("[Mon Dec 07 10:00:00.123456 2026] [core:error] boom", "[<ts>] [core:error] boom")]
    [InlineData("Expires Mon, 07 Dec 2026 10:00:00 GMT now", "Expires <ts> now")]
    [InlineData("Since 7 Dec 2026", "Since <ts>")]
    [InlineData("Wed Jan  1 00:00:01 2025 ok", "<ts> ok")]
    [InlineData("May the force be with you", "May the force be with you")]
    [InlineData("Mon Dec 07 is not a time", "Mon Dec <n> is not a time")]
    [InlineData("Elapsed 00:00:01.250", "Elapsed <ts>")]
    [InlineData("Meeting at 12:30", "Meeting at <n>:<n>")]
    // Addresses.
    [InlineData("Connection from 10.0.0.7:51234 closed", "Connection from <ip>:<n> closed")]
    [InlineData("Allow 192.168.0.0/16", "Allow <ip>")]
    [InlineData("Listening on [::1]:8080 and fe80::1ff:fe23:4567:890a", "Listening on [<ip>]:<n> and <ip>")]
    [InlineData("Peer 2001:0db8:85a3:0000:0000:8a2e:0370:7334 joined", "Peer <ip> joined")]
    [InlineData("Mapped ::ffff:10.0.0.1 ok", "Mapped <ip> ok")]
    [InlineData("Version 1.2.3.4.5 is not an address", "Version <n> is not an address")]
    [InlineData("Address 999.1.1.1 is not either", "Address <n> is not either")]
    [InlineData("Lease for 00:1a:2b:3c:4d:5e renewed", "Lease for <mac> renewed")]
    [InlineData("Lease for 00-1A-2B-3C-4D-5E renewed", "Lease for <mac> renewed")]
    [InlineData("Mail to ada.lovelace+logs@example.co.uk bounced", "Mail to <email> bounced")]
    [InlineData("<root@localhost.localdomain> rejected", "<<email>> rejected")]
    [InlineData("user@host has no domain", "user@host has no domain")]
    // URLs and paths.
    [InlineData("GET https://api.example.com/v1/users/42?expand=true failed", "GET https://api.example.com/<path> failed")]
    [InlineData("Fetched http://10.0.0.5:9200/_cluster/health.", "Fetched http://<ip>:<n>/<path>.")]
    [InlineData("See https://example.com for help", "See https://example.com for help")]
    [InlineData("Proxy http://user:secret@proxy.local:3128 used", "Proxy http://<*>@proxy.local:<n> used")]
    [InlineData("Opened /var/log/app/2026-12-07.log for writing", "Opened <path> for writing")]
    [InlineData("Loaded ~/config/app.yaml and ./data/seed.json", "Loaded <path> and <path>")]
    [InlineData("GET /health 200", "GET /health <n>")]
    [InlineData("GET /api/orders/1042 200 12ms", "GET <path> <n> <n>ms")]
    [InlineData(@"Saved C:\Users\ada\report.pdf.", "Saved <path>.")]
    [InlineData(@"Share \\fileserver\drop\x.zip mounted", "Share <path> mounted")]
    [InlineData("Ratio 3/4 kept", "Ratio <n>/<n> kept")]
    // Ids.
    [InlineData("Order 3f2504e0-4f89-11d3-9a0c-0305e82c3301 shipped", "Order <guid> shipped")]
    [InlineData("Order {3F2504E0-4F89-11D3-9A0C-0305E82C3301} shipped", "Order {<guid>} shipped")]
    [InlineData("Commit a3f9b2c1d4e5 merged", "Commit <hex> merged")]
    [InlineData("Pointer 0x7ffd5e8c3a10 freed", "Pointer <hex> freed")]
    [InlineData("Trace 4bf92f3577b34da6a3ce929d0e0e4736 sampled", "Trace <hex> sampled")]
    [InlineData("Words deadbeef and cafebabe stay", "Words deadbeef and cafebabe stay")]
    [InlineData("Request Xk9aQ2LmZ0pR7t done", "Request <id> done")]
    [InlineData("ULID 01ARZ3NDEKTSV4RRFFQ69G5FAV seen", "ULID <id> seen")]
    [InlineData("Uses x509Certificate and utf8mb4", "Uses x509Certificate and utf<n>mb<n>")]
    [InlineData("Deployed to k8s.io with i18n and log4j", "Deployed to k8s.io with i18n and log4j")]
    [InlineData("Nodes a1b2c3 and nvme0n1 and user42", "Nodes a<n>b<n>c<n> and nvme<n>n<n> and user<n>")]
    [InlineData("Commit 4f3a9b2 merged", "Commit <hex> merged")]
    [InlineData("Words facade1 and decaf stay", "Words <hex> and decaf stay")]
    [InlineData("Token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl expired", "Token <jwt> expired")]
    [InlineData("Pod payments-7d9f8c6b5-x2k4p restarted", "Pod payments-<pod> restarted")]
    [InlineData("Pod web-0 restarted", "Pod web-<n> restarted")]
    [InlineData("Cert check-in-bookkeeper-zebra stays", "Cert check-in-bookkeeper-zebra stays")]
    // Quoted text.
    [InlineData("Unknown command \"deploy --force\"", "Unknown command <str>")]
    [InlineData("Can't open 'report final.pdf': not found", "Can't open <str>: not found")]
    [InlineData("It's the user's call, isn't it", "It's the user's call, isn't it")]
    [InlineData("Payload {\"id\":42,\"name\":\"Ada\"}", "Payload {\"id\":<n>,\"name\":\"Ada\"}")]
    [InlineData("{\"level\": \"info\", \"user\": \"u-42\", \"tags\": [\"a b\"]}", "{\"level\": \"info\", \"user\": \"u-<n>\", \"tags\": [<str>]}")]
    [InlineData("{'retries': 3, 'host': '10.0.0.1'}", "{'retries': <n>, 'host': '<ip>'}")]
    [InlineData("Said “hello there” and ‘bye’", "Said <str> and <str>")]
    [InlineData("Escaped \"a \\\"b\\\" c\" ok", "Escaped <str> ok")]
    [InlineData("Unclosed \"quote here", "Unclosed \"quote here")]
    // key=value pairs.
    [InlineData("status=ok method=GET user=ada", "status=ok method=GET user=ada")]
    [InlineData("status=500 took=12ms id=abc123 host=10.0.0.1:443", "status=<n> took=<*> id=<*> host=<ip>:<n>")]
    [InlineData("msg=\"request done\" path=/api/v1/x", "msg=\"request done\" path=<path>")]
    [InlineData("msg=\"user 42 signed in from 10.0.0.1\"", "msg=\"user <n> signed in from <ip>\"")]
    [InlineData("a=b=c x==y z!=1", "a=b=c x==y z!=<n>")]
    [InlineData("url=https://example.com/a?b=1 ok", "url=https://example.com/<path> ok")]
    [InlineData("when=2026-12-07T10:00:00Z", "when=<ts>")]
    [InlineData("ids=1,2,3 next", "ids=<n> next")]
    // Whitespace.
    [InlineData("  Several   spaces\tand\r\nlines  ", "Several spaces and lines")]
    [InlineData("", "")]
    public void Masks_what_varies(string message, string expected)
    {
        Assert.Equal(expected, MessageMasker.Mask(message));
    }

    [Fact]
    public void Lines_that_differ_only_in_values_mask_the_same()
    {
        string[][] same =
        [
            ["User 42 signed in from 10.0.0.7", "User 7 signed in from 192.168.1.20"],
            ["Disk 91% full on /dev/sda1", "Disk 97% full on /dev/nvme0n1"],
            ["Request 3f2504e0-4f89-11d3-9a0c-0305e82c3301 took 12 ms", "Request 9b1deb4d-3b7d-4bad-9bdd-2b0d7b3dcb6d took 340 ms"],
            ["Login failed for 'ada' from 10.1.1.1", "Login failed for 'grace hopper' from 10.1.1.2"],
            ["GET https://shop.example.com/cart/1 -> 200", "GET https://shop.example.com/checkout?step=2 -> 200"],
            ["Pod api-5d8f9c7b6d-q8w2z OOMKilled", "Pod api-6c4b9f8d7c-m4n7p OOMKilled"],
            ["2026-12-07 10:00:00,001 job=81 done", "2026-12-08 23:59:59,999 job=82 done"],
        ];

        foreach (var lines in same)
        {
            Assert.Single(lines.Select(MessageMasker.Mask).Distinct());
        }

        Assert.NotEqual(MessageMasker.Mask("Cache hit for user 1"), MessageMasker.Mask("Cache miss for user 1"));
        Assert.NotEqual(MessageMasker.Mask("status=ok"), MessageMasker.Mask("status=failed"));
    }

    [Fact]
    public void Structured_messages_keep_their_keys_and_what_their_values_say()
    {
        // JSON and logfmt: the keys stay, and a quoted value is masked like any text rather than replaced whole, so
        // messages that say different things don't share a pattern...
        Assert.NotEqual(
            MessageMasker.Mask("{\"level\":\"info\",\"msg\":\"request done\"}"),
            MessageMasker.Mask("{\"level\":\"warn\",\"msg\":\"cache miss\",\"key\":\"user:42\"}"));
        Assert.NotEqual(MessageMasker.Mask("{\"msg\":\"request done\"}"), MessageMasker.Mask("{\"msg\":\"cache miss\"}"));
        Assert.NotEqual(MessageMasker.Mask("msg=\"starting server\""), MessageMasker.Mask("msg=\"request failed\""));
        Assert.Equal("{\"level\":\"warn\",\"msg\":\"cache miss\",\"key\":\"user:<n>\"}", MessageMasker.Mask("{\"level\":\"warn\",\"msg\":\"cache miss\",\"key\":\"user:42\"}"));

        // ... while the numbers, ids and addresses in them still vary.
        string[][] same =
        [
            ["{\"msg\":\"user 42 signed in\",\"id\":\"3f2504e0-4f89-11d3-9a0c-0305e82c3301\"}", "{\"msg\":\"user 7 signed in\",\"id\":\"9b1deb4d-3b7d-4bad-9bdd-2b0d7b3dcb6d\"}"],
            ["msg=\"took 12ms\" peer=\"10.0.0.1:443\"", "msg=\"took 340ms\" peer=\"10.0.0.2:8443\""],
            ["10.0.0.1 - - [07/Dec/2026:10:00:00 +0000] \"GET / HTTP/1.1\" 200", "10.0.0.9 - - [21/Jan/2027:23:59:59 -0500] \"GET /x HTTP/1.1\" 404"],
            ["Dec  7 10:00:00 web-01 cron[1]: ok", "Jan 21 23:59:59 web-02 cron[22]: ok"],
        ];

        foreach (var lines in same)
        {
            Assert.Single(lines.Select(MessageMasker.Mask).Distinct());
        }
    }

    [Fact]
    public void Masks_real_world_lines()
    {
        (string Line, string Masked)[] lines =
        [
            ("127.0.0.1 - frank [10/Oct/2026:13:55:36 -0700] \"GET /apache_pb.gif HTTP/1.0\" 200 2326",
                "<ip> - frank [<ts>] <str> <n> <n>"),
            ("Dec  7 10:15:01 web-01 CRON[4321]: (root) CMD (/usr/lib/php/sessionclean)",
                "<ts> web-<n> CRON[<n>]: (root) CMD (<path>)"),
            ("level=info ts=2026-12-07T10:00:00.000Z caller=main.go:42 msg=\"Server listening\" addr=0.0.0.0:9090",
                "level=info ts=<ts> caller=<*> msg=\"Server listening\" addr=<ip>:<n>"),
            ("Exception in thread \"main\" java.lang.NullPointerException at com.acme.Orders.place(Orders.java:88)",
                "Exception in thread <str> java.lang.NullPointerException at com.acme.Orders.place(Orders.java:<n>)"),
            ("Npgsql.NpgsqlException (0x80004005): Failed to connect to 10.0.3.4:5432",
                "Npgsql.NpgsqlException (<hex>): Failed to connect to <ip>:<n>"),
            ("upstream timed out (110: Connection timed out) while reading response header from upstream, client: 203.0.113.9, server: shop.example.com, request: \"POST /api/pay HTTP/1.1\"",
                "upstream timed out (<n>: Connection timed out) while reading response header from upstream, client: <ip>, server: shop.example.com, request: <str>"),
            ("Started GET \"/users/42/edit\" for 172.16.0.3 at 2026-12-07 10:00:00 +0000",
                "Started GET <str> for <ip> at <ts> +<n>"),
            ("Completed 200 OK in 35ms (Views: 20.1ms | ActiveRecord: 3.2ms | Allocations: 4417)",
                "Completed <n> OK in <n>ms (Views: <n>ms | ActiveRecord: <n>ms | Allocations: <n>)"),
            ("kernel: [ 1234.567890] eth0: renamed from veth3a9f2c1",
                "kernel: [ <n>] eth<n>: renamed from veth<n>a<n>f<n>c<n>"),
            ("Accepted password for deploy from 198.51.100.4 port 52114 ssh2",
                "Accepted password for deploy from <ip> port <n> ssh<n>"),
            ("Slow query (1532 ms): SELECT * FROM orders WHERE id = 'a1b2' AND tenant = \"t-9\"",
                "Slow query (<n> ms): SELECT * FROM orders WHERE id = <str> AND tenant = <str>"),
            ("Batch 17/120 written to s3://logs-bucket/2026/12/07/part-0017.parquet",
                "Batch <n>/<n> written to s3://logs-bucket/<path>"),
            ("Health check of http://payments.svc.cluster.local:8080/healthz failed: connection refused",
                "Health check of http://payments.svc.cluster.local:<n>/<path> failed: connection refused"),
            ("Pulled image registry.example.com/team/api@sha256:9b2c3d4e5f60718293a4b5c6d7e8f9012345678901234567890abcdef0123456",
                "Pulled image registry.example.com/team/api@sha<n>:<hex>"),
        ];

        foreach (var (line, masked) in lines)
        {
            Assert.Equal(masked, MessageMasker.Mask(line));
        }
    }

    [Fact]
    public void Cuts_long_results_without_splitting_a_placeholder_or_a_surrogate_pair()
    {
        var masked = MessageMasker.Mask(string.Concat(Enumerable.Repeat("id 1234 ", 200)));
        Assert.InRange(masked.Length - 1, MessageMasker.MaxLength - 3, MessageMasker.MaxLength);
        Assert.EndsWith(MessageMasker.Cut.ToString(), masked, StringComparison.Ordinal);
        Assert.Matches(@"^(id <n> )*(id <n>|id|id )?…$", masked);

        var emoji = MessageMasker.Mask("a" + string.Concat(Enumerable.Repeat("😀", 300)));
        Assert.False(char.IsHighSurrogate(emoji[^2]));
        // The pair that would cross the limit is left out whole.
        Assert.Equal(MessageMasker.MaxLength - 1, emoji.Length - 1);

        // Past MaxInputLength the rest is cut, even when the result is short.
        Assert.Equal("<n>…", MessageMasker.Mask(new string('7', MessageMasker.MaxInputLength + 10)));
    }

    public static TheoryData<string, string> Hostile => new()
    {
        { "digits", new string('1', 100_000) },
        { "dots", string.Concat(Enumerable.Repeat("1.", 50_000)) },
        { "colons", string.Concat(Enumerable.Repeat("a:", 50_000)) },
        { "double colons", string.Concat(Enumerable.Repeat("::1", 30_000)) },
        { "quotes", string.Concat(Enumerable.Repeat(" \"", 50_000)) },
        { "curly quotes", string.Concat(Enumerable.Repeat(" “", 50_000)) },
        { "curly singles", string.Concat(Enumerable.Repeat(" ‘a", 30_000)) },
        { "escaped quotes", " \"" + string.Concat(Enumerable.Repeat("\\\"", 50_000)) },
        { "quotes followed by letters", string.Concat(Enumerable.Repeat("='a", 30_000)) },
        { "at signs", string.Concat(Enumerable.Repeat("a.", 30_000)) + "@" },
        { "local parts", string.Concat(Enumerable.Repeat("a@", 50_000)) },
        { "schemes", string.Concat(Enumerable.Repeat("a://", 30_000)) },
        { "jwt starts", string.Concat(Enumerable.Repeat(" eyJ", 30_000)) },
        { "jwt parts", "eyJ" + string.Concat(Enumerable.Repeat("a.", 50_000)) },
        { "paths", string.Concat(Enumerable.Repeat("/a", 50_000)) },
        { "path starts", string.Concat(Enumerable.Repeat(" /a", 30_000)) },
        { "windows paths", string.Concat(Enumerable.Repeat("C:\\", 30_000)) },
        { "pairs", string.Concat(Enumerable.Repeat("a=", 50_000)) },
        { "pair values", "k=" + string.Concat(Enumerable.Repeat("1:", 50_000)) },
        { "pair urls", string.Concat(Enumerable.Repeat("k=a://", 683)) + ":" },
        { "pair windows paths", string.Concat(Enumerable.Repeat("k=C:\a", 683)) + "." },
        { "pair url punctuation", string.Concat(Enumerable.Repeat("k=a://", 300)) + new string('.', 2000) + "x" },
        { "keys", string.Concat(Enumerable.Repeat("{\"a\":", 20_000)) },
        { "keyed values", string.Concat(Enumerable.Repeat("\"a\": \"", 20_000)) },
        { "name digits", string.Concat(Enumerable.Repeat("ab1", 30_000)) },
        { "month dates", string.Concat(Enumerable.Repeat("Mon Dec  7 ", 10_000)) },
        { "day month dates", string.Concat(Enumerable.Repeat("07/Dec/2026:", 10_000)) },
        { "pods", string.Concat(Enumerable.Repeat("a-bcdfgh2-", 10_000)) },
        { "hex", string.Concat(Enumerable.Repeat("a1", 50_000)) },
        { "guid prefixes", string.Concat(Enumerable.Repeat("aaaaaaaa-aaaa-", 10_000)) },
        { "dates", string.Concat(Enumerable.Repeat("2026-12-", 10_000)) },
        { "whitespace", new string(' ', 100_000) + "x" },
        { "lone surrogates", new string('\uD800', 100_000) },
    };

    [Theory]
    [MemberData(nameof(Hostile))]
    public void Hostile_input_takes_linear_time(string name, string message)
    {
        // Every input is cut to MaxInputLength. A plain message as long is the yardstick: a hostile one may take a few
        // times as long (more matchers try at each position), never the hundred times a superlinear matcher takes. The
        // floor keeps a fast machine's noise from failing it.
        var plain = string.Concat(Enumerable.Repeat("User 42 signed in from 10.0.0.7 at 2026-12-07T10:00:00Z ", 80))[..MessageMasker.MaxInputLength];
        var yardstick = Math.Max(PerMask(plain), 0.05);
        var took = PerMask(message);
        Assert.True(took <= 5 * yardstick, $"{name}: {took:0.000} ms a mask, a plain message {yardstick:0.000} ms");
    }

    [Fact]
    public void Every_position_is_read_a_bounded_number_of_times()
    {
        // Doubling the input (below the cap) about doubles the time, for the worst inputs above.
        foreach (var unit in new[] { " “", " ‘a", "a.", "='a", "1.", "/a", " eyJ", "a=" })
        {
            var small = string.Concat(Enumerable.Repeat(unit, MessageMasker.MaxInputLength / unit.Length / 4));
            var large = string.Concat(Enumerable.Repeat(unit, MessageMasker.MaxInputLength / unit.Length));
            var ratio = Time(large) / Time(small);
            Assert.True(ratio < 12, $"'{unit}': 4x the input took {ratio:0.0}x as long");
        }
    }

    [Fact]
    public void Random_input_never_throws_and_is_deterministic()
    {
        var random = new Random(171);
        const string alphabet = "aZ09 .:/\\-_=@'\"`“”‘’<>[]{}(),;~+%x\n\t😀eyJ";
        for (var n = 0; n < 2000; n++)
        {
            var text = new StringBuilder();
            var length = random.Next(0, 200);
            for (var i = 0; i < length; i++)
            {
                text.Append(alphabet[random.Next(alphabet.Length)]);
            }

            var message = text.ToString();
            var masked = MessageMasker.Mask(message);
            Assert.Equal(masked, MessageMasker.Mask(message));
            Assert.True(masked.Length <= MessageMasker.MaxLength + 1);
        }
    }

    [Fact]
    public void Templated_events_take_their_template()
    {
        var a = EventPatterns.Of("User {UserId} signed in", "User 42 signed in");
        var b = EventPatterns.Of("User {UserId} signed in", "User 7 signed in");
        Assert.Equal(a, b);
        Assert.True(a.Templated);
        Assert.Equal("User {UserId} signed in", a.Text);
        Assert.True(EventPatterns.IsKey(a.Key));

        // Without a template (the template is the message), the message masked; a different key than the template's.
        var plain = EventPatterns.Of("User 42 signed in", "User 42 signed in");
        Assert.False(plain.Templated);
        Assert.Equal("User <n> signed in", plain.Text);
        Assert.Equal(plain, EventPatterns.Of("User 9 signed in", "User 9 signed in"));
        Assert.NotEqual(EventPatterns.Of("User <n> signed in", "x").Key, plain.Key);

        // Stable across releases: a change to masking must bump the version (a new key), never reuse one.
        Assert.Equal("9fe6f51291dbbd63", plain.Key);
    }

    [Theory]
    [InlineData("Value is {X}")]
    [InlineData("Took {Elapsed:0.0} ms on {@Host}")]
    [InlineData("Saw {{literal}} then {X}")]
    public void A_template_whose_properties_are_missing_keeps_its_pattern(string template)
    {
        // Rendered without its properties, the message is the template: still the template's pattern, not a masked one.
        var missing = EventPatterns.Of(template, template);
        Assert.True(missing.Templated);
        Assert.Equal(EventPatterns.Of(template, "rendered with them").Key, missing.Key);
    }

    [Theory]
    [InlineData("Got {} from { } and {{X}} and {a b}")]
    [InlineData("Payload {\"id\":42}")]
    [InlineData("{\"level\":\"info\",\"msg\":\"request done\"}")]
    [InlineData("Route /users/{user.id} hit")]
    [InlineData("Unclosed {X")]
    public void Plain_text_with_braces_but_no_property_is_masked(string message)
    {
        Assert.False(MessageTemplates.HasProperty(message));
        Assert.False(EventPatterns.Of(message, message).Templated);
    }

    [Fact]
    public void Long_templates_are_cut_for_display_but_keyed_whole()
    {
        var template = new string('x', 600) + "{A}";
        var a = EventPatterns.Of(template, "rendered");
        Assert.Equal(MessageMasker.MaxLength + 1, a.Text.Length);
        Assert.NotEqual(a.Key, EventPatterns.Of(new string('x', 600) + "{B}", "rendered").Key);
    }

    [Fact]
    public void Assigns_patterns_to_events()
    {
        var now = DateTimeOffset.UtcNow;
        LogEvent Event(string template, string message) => new()
        {
            Id = Guid.CreateVersion7(),
            Timestamp = now,
            IngestedAt = now,
            Level = "Information",
            MessageTemplate = template,
            Message = message,
            TemplateHash = MessageTemplates.Hash(template),
        };

        var assigned = EventPatterns.Assign([Event("Disk 91% full", "Disk 91% full"), Event("Hi {Name}", "Hi Ada")]);
        Assert.Equal(EventPatterns.Of("Disk 5% full", "Disk 5% full").Key, assigned[0].Pattern);
        Assert.Equal(EventPatterns.Of("Hi {Name}", "Hi Grace").Key, assigned[1].Pattern);
    }

    // Milliseconds a mask of message takes: the best of a few rounds, so a pause in one doesn't count.
    private static double PerMask(string message)
    {
        MessageMasker.Mask(message);
        var best = double.MaxValue;
        for (var round = 0; round < 5; round++)
        {
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < 20; i++)
            {
                MessageMasker.Mask(message);
            }

            best = Math.Min(best, watch.Elapsed.TotalMilliseconds / 20);
        }

        return best;
    }

    private static double Time(string message)
    {
        MessageMasker.Mask(message);
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 200; i++)
        {
            MessageMasker.Mask(message);
        }

        return Math.Max(watch.Elapsed.TotalMilliseconds, 0.05);
    }
}
