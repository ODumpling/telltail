using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Core.Traces;
using TellTail.Ingest.Errors;

namespace TellTail.Ingest.Tests;

public sealed class ErrorFingerprintTests
{
    private const string DotNet =
        """
        System.InvalidOperationException: Order 42 has no lines
           at Orders.OrderService.<PlaceAsync>d__4.MoveNext() in C:\src\Orders\OrderService.cs:line 42
        --- End of stack trace from previous location ---
           at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
           at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
           at Orders.OrderService.<>c__DisplayClass5_0.<Validate>b__0(OrderLine line) in C:\src\Orders\OrderService.cs:line 61
           at System.Collections.Generic.List`1.ForEach(Action`1 action)
           at Orders.Program.<Main>g__Run|0_0[T](T input) in C:\src\Orders\Program.cs:line 12
           at Orders.Program.Main(String[] args)
        """;

    [Fact]
    public void Dotnet_frames_drop_lines_async_noise_lambdas_and_generics()
    {
        var parsed = ErrorFingerprints.Parse(DotNet);

        Assert.Equal("System.InvalidOperationException", parsed.Type);
        Assert.Equal("Order 42 has no lines", parsed.Message);
        Assert.Equal(
            ["Orders.OrderService.PlaceAsync", "Orders.OrderService.Validate.lambda", "System.Collections.Generic.List.ForEach", "Orders.Program.Main.Run", "Orders.Program.Main"],
            parsed.Frames);
    }

    [Fact]
    public void The_same_exception_elsewhere_in_the_build_groups_together()
    {
        // Other line numbers, another path, another state machine number, another message: same group.
        var moved = DotNet
            .Replace("line 42", "line 57", StringComparison.Ordinal)
            .Replace(@"C:\src", "/build/src", StringComparison.Ordinal)
            .Replace("d__4", "d__7", StringComparison.Ordinal)
            .Replace("DisplayClass5_0", "DisplayClass9_1", StringComparison.Ordinal)
            .Replace("Order 42", "Order 43", StringComparison.Ordinal);

        Assert.Equal(Fingerprint(DotNet), Fingerprint(moved));
        Assert.NotEqual(Fingerprint(DotNet), Fingerprint(DotNet.Replace("InvalidOperationException", "ArgumentException", StringComparison.Ordinal)));
        Assert.NotEqual(Fingerprint(DotNet), Fingerprint(DotNet.Replace("<PlaceAsync>", "<CancelAsync>", StringComparison.Ordinal)));
    }

    [Fact]
    public void Java_frames_drop_modules_lambda_classes_and_anonymous_class_numbers()
    {
        var parsed = ErrorFingerprints.Parse(
            """
            Exception in thread "main" java.lang.IllegalStateException: boom 17
            	at com.example.Foo.bar(Foo.java:42)
            	at com.example.Foo$$Lambda$14/0x0000000800c03000.accept(Unknown Source)
            	at com.example.Foo.lambda$main$0(Foo.java:10)
            	at java.base/java.util.ArrayList.forEach(ArrayList.java:1541)
            	at com.example.Foo$1.run(Foo.java:30) ~[app.jar:1.0]
            	at com.example.Foo.main(Foo.java:8)
            Caused by: java.io.IOException: disk
            	... 5 more
            """);

        Assert.Equal("java.lang.IllegalStateException", parsed.Type);
        Assert.Equal("boom 17", parsed.Message);
        Assert.Equal(
            ["com.example.Foo.bar", "com.example.Foo$$Lambda.accept", "com.example.Foo.lambda$main", "java.util.ArrayList.forEach", "com.example.Foo$.run"],
            parsed.Frames);
    }

    [Fact]
    public void Python_frames_are_read_innermost_first_from_the_last_traceback()
    {
        var parsed = ErrorFingerprints.Parse(
            """
            Traceback (most recent call last):
              File "/app/orders/db.py", line 3, in get
                return rows[key]
            KeyError: 'abc'

            During handling of the above exception, another exception occurred:

            Traceback (most recent call last):
              File "/app/main.py", line 20, in <module>
                main()
              File "/app/orders/service.py", line 42, in place_order
                total = compute(order)
              File "/usr/lib/python3.12/site-packages/pricing/__init__.py", line 10, in compute
                raise ValueError(f"bad order {order.id}")
            ValueError: bad order 17
            """);

        Assert.Equal("ValueError", parsed.Type);
        Assert.Equal("bad order 17", parsed.Message);
        Assert.Equal(["pricing.compute", "orders.service.place_order", "app.main.<module>"], parsed.Frames);
    }

    [Fact]
    public void Javascript_frames_keep_the_function_and_the_module()
    {
        var parsed = ErrorFingerprints.Parse(
            """
            TypeError: Cannot read properties of undefined (reading 'id')
                at OrderService.place (/app/dist/orders.js:42:17)
                at async Promise.all (index 0)
                at Layer.handle [as handle_request] (/app/node_modules/express/lib/router/layer.js:95:5)
                at new Cart (file:///app/dist/cart-3f2a1b9c.mjs:5:9)
                at /app/dist/server.js:10:5
                at process.processTicksAndRejections (node:internal/process/task_queues:95:5)
            """);

        Assert.Equal("TypeError", parsed.Type);
        Assert.Equal(["orders:OrderService.place", "Promise.all", "layer:Layer.handle", "cart:Cart", "server:<anonymous>"], parsed.Frames);

        var gecko = ErrorFingerprints.Parse(
            """
            Error: nope
            place@https://shop.example.com/assets/index-BkJ3xY9z.js:1:2345
            @https://shop.example.com/assets/index-BkJ3xY9z.js:1:99
            """);
        Assert.Equal(["index:place", "index:<anonymous>"], gecko.Frames);
    }

    [Fact]
    public void Go_frames_drop_the_runtime_closures_and_arguments()
    {
        var parsed = ErrorFingerprints.Parse(
            """
            panic: runtime error: index out of range [5] with length 3

            goroutine 1 [running]:
            runtime/debug.Stack()
            	/usr/local/go/src/runtime/debug/stack.go:24 +0x5e
            main.(*Server).handle(0xc000010000, {0x4b2e60, 0xc00001c030})
            	/app/server.go:12 +0x1d
            main.main.func1(...)
            	/app/main.go:8
            main.Map[...](...)
            	/app/main.go:30 +0x2b
            created by main.main in goroutine 1
            	/app/main.go:5 +0x25
            exit status 2
            """);

        Assert.Equal("panic", parsed.Type);
        Assert.Equal(["main.(*Server).handle", "main.main.func", "main.Map"], parsed.Frames);
    }

    [Fact]
    public void Without_frames_the_type_and_the_normalized_message_group()
    {
        var a = Event("System.TimeoutException: Request 1234 to 'orders-7' timed out after 30.5s (id 3f2504e0-4f89-11d3-9a0c-0305e82c3301, ptr 0x7ffe12ab)");
        var b = Event("System.TimeoutException: Request 99 to 'billing' timed out after 2s (id 6ba7b810-9dad-11d1-80b4-00c04fd430c8, ptr 0xdeadbeef)");
        var other = Event("System.TimeoutException: Lock on 'orders' timed out");

        Assert.Equal(ErrorFingerprints.Of(a)!.Fingerprint, ErrorFingerprints.Of(b)!.Fingerprint);
        Assert.NotEqual(ErrorFingerprints.Of(a)!.Fingerprint, ErrorFingerprints.Of(other)!.Fingerprint);
        Assert.Equal(
            "Request <n> to <str> timed out after <n>s (id <guid>, ptr <hex>)",
            ErrorFingerprints.NormalizeMessage("Request 1234 to 'orders-7' timed out after 30.5s (id 3f2504e0-4f89-11d3-9a0c-0305e82c3301, ptr 0x7ffe12ab)"));
        Assert.Equal("token <hex> rejected for <str>", ErrorFingerprints.NormalizeMessage("token  a3f9c2e81b4d rejected for \"user\""));
    }

    [Fact]
    public void An_event_signature_has_a_title_and_culprit_and_ignores_the_service()
    {
        var signature = ErrorFingerprints.Of(Event(DotNet, service: "orders"))!;

        Assert.Equal(ErrorSource.Event, signature.Source);
        Assert.Equal("System.InvalidOperationException: Order 42 has no lines", signature.Title);
        Assert.Equal("Orders.OrderService.PlaceAsync", signature.Culprit);
        Assert.True(ErrorFingerprints.IsFingerprint(signature.Fingerprint));
        Assert.Equal(signature.Fingerprint, ErrorFingerprints.Of(Event(DotNet, service: "billing"))!.Fingerprint);
        Assert.Null(ErrorFingerprints.Of(Event(null)));
        Assert.Null(ErrorFingerprints.Of(Event("  ")));
    }

    [Fact]
    public void Otlp_exception_type_and_message_attributes_win()
    {
        var e = Event("Traceback (most recent call last):\n  File \"/app/a.py\", line 1, in f\nboom") with
        {
            Attributes = new Dictionary<string, JsonElement>
            {
                ["exception.type"] = JsonSerializer.SerializeToElement("ValueError"),
                ["exception.message"] = JsonSerializer.SerializeToElement("bad"),
            },
        };

        Assert.Equal("ValueError: bad", ErrorFingerprints.Of(e)!.Title);
    }

    [Fact]
    public void Span_errors_group_by_service_name_and_exception_type()
    {
        var span = Span("GET /orders/{id}", "orders", "InvalidOperationException", "Order 42 missing");
        var signature = ErrorFingerprints.Of(span)!;

        Assert.Equal(ErrorSource.Span, signature.Source);
        Assert.Equal("InvalidOperationException: Order 42 missing", signature.Title);
        Assert.Equal("GET /orders/{id}", signature.Culprit);
        Assert.Equal(signature.Fingerprint, ErrorFingerprints.Of(Span("GET /orders/{id}", "orders", "InvalidOperationException", "Order 7 missing"))!.Fingerprint);
        Assert.NotEqual(signature.Fingerprint, ErrorFingerprints.Of(Span("GET /orders/{id}", "billing", "InvalidOperationException", "x"))!.Fingerprint);
        Assert.NotEqual(signature.Fingerprint, ErrorFingerprints.Of(Span("GET /orders/{id}", "orders", "TimeoutException", "x"))!.Fingerprint);
        // Numbers in a span name don't split groups.
        Assert.Equal(
            ErrorFingerprints.Of(Span("GET /orders/17", "orders", null, null))!.Fingerprint,
            ErrorFingerprints.Of(Span("GET /orders/18", "orders", null, null))!.Fingerprint);

        // Status Error alone: titled by the status message.
        Assert.Equal("upstream reset", ErrorFingerprints.Of(Span("GET /", "web", null, null) with { StatusMessage = "upstream reset" })!.Title);
        Assert.Equal("Error", ErrorFingerprints.Of(Span("GET /", "web", null, null))!.Title);
        Assert.Null(ErrorFingerprints.Of(Span("GET /", "web", "X", "y") with { Status = SpanStatuses.Ok }));
    }

    [Fact]
    public void Assign_sets_groups_and_returns_the_same_list_when_nothing_changes()
    {
        IReadOnlyList<LogEvent> plain = [Event(null), Event(null)];
        Assert.Same(plain, ErrorFingerprints.Assign(plain));

        var assigned = ErrorFingerprints.Assign([Event(null), Event(DotNet), Event(null) with { ErrorGroup = "0123456789abcdef" }]);
        Assert.Null(assigned[0].ErrorGroup);
        Assert.Equal(Fingerprint(DotNet), assigned[1].ErrorGroup);
        Assert.Null(assigned[2].ErrorGroup);

        var spans = ErrorFingerprints.Assign([Span("a", "s", null, null), Span("b", "s", null, null) with { Status = SpanStatuses.Ok }]);
        Assert.NotNull(spans[0].ErrorGroup);
        Assert.Null(spans[1].ErrorGroup);
    }

    [Fact]
    public void Huge_and_hostile_text_is_read_in_bounded_time()
    {
        var text = "System.Exception: " + new string('a', 200_000) + "\n" + string.Concat(Enumerable.Repeat("   at " + new string('(', 5000) + "\n", 2000));
        var started = System.Diagnostics.Stopwatch.StartNew();

        Assert.NotNull(ErrorFingerprints.Of(Event(text)));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5));
        Assert.True(ErrorFingerprints.Of(Event(text))!.Title.Length <= ErrorFingerprints.MaxTitleLength);
    }

    private static string Fingerprint(string exception) => ErrorFingerprints.Of(Event(exception))!.Fingerprint;

    private static LogEvent Event(string? exception, string? service = null) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = DateTimeOffset.UnixEpoch,
        IngestedAt = DateTimeOffset.UnixEpoch,
        Level = "Error",
        MessageTemplate = "Failed",
        Message = "Failed",
        TemplateHash = 1,
        Exception = exception,
        Service = service,
    };

    private static Span Span(string name, string? service, string? type, string? message) => new()
    {
        TraceId = "4bf92f3577b34da6a3ce929d0e0e4736",
        SpanId = "00f067aa0ba902b7",
        Name = name,
        Kind = SpanKinds.Server,
        Start = DateTimeOffset.UnixEpoch,
        DurationNs = 1,
        Status = SpanStatuses.Error,
        IngestedAt = DateTimeOffset.UnixEpoch,
        Service = service,
        Events = type is null && message is null
            ? []
            :
            [
                new SpanEvent("exception", DateTimeOffset.UnixEpoch, new Dictionary<string, JsonElement>
                {
                    ["exception.type"] = JsonSerializer.SerializeToElement(type),
                    ["exception.message"] = JsonSerializer.SerializeToElement(message),
                }),
            ],
    };
}
