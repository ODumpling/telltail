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
            """);

        Assert.Equal("java.lang.IllegalStateException", parsed.Type);
        Assert.Equal("boom 17", parsed.Message);
        Assert.Equal(
            ["com.example.Foo.bar", "com.example.Foo$$Lambda.accept", "com.example.Foo.lambda$main", "java.util.ArrayList.forEach", "com.example.Foo$.run"],
            parsed.Frames);
        Assert.Empty(parsed.CallSite);
    }

    [Fact]
    public void Java_groups_by_the_root_cause_with_the_frames_it_shares()
    {
        var parsed = ErrorFingerprints.Parse(
            """
            org.springframework.web.util.NestedServletException: Request processing failed; nested exception is x
            	at org.springframework.web.servlet.FrameworkServlet.processRequest(FrameworkServlet.java:1014)
            	at com.example.web.OrderController.place(OrderController.java:40)
            	at com.example.Main.main(Main.java:8)
            	Suppressed: java.lang.IllegalStateException: cleanup
            		at com.example.Cleanup.run(Cleanup.java:3)
            		... 2 more
            Caused by: java.io.IOException: disk 3 full
            	at com.example.Store.write(Store.java:12)
            	... 2 more
            """);

        Assert.Equal("java.io.IOException", parsed.Type);
        Assert.Equal("disk 3 full", parsed.Message);
        Assert.Equal(["com.example.Store.write", "com.example.web.OrderController.place", "com.example.Main.main", "org.springframework.web.servlet.FrameworkServlet.processRequest"], parsed.Frames);

        // A chain's root cause wins over the outermost exception's OTLP attributes.
        var e = Event(
            """
            java.lang.RuntimeException: wrapped
            	at com.example.A.a(A.java:1)
            Caused by: java.sql.SQLException: locked
            	at com.example.B.b(B.java:2)
            """) with
        {
            Attributes = new Dictionary<string, JsonElement> { ["exception.type"] = JsonSerializer.SerializeToElement("java.lang.RuntimeException") },
        };
        Assert.Equal("java.sql.SQLException: locked", ErrorFingerprints.Of(e)!.Title);
    }

    [Fact]
    public void A_wrapper_with_different_causes_is_two_groups()
    {
        const string Wrapper =
            """
            org.springframework.dao.DataIntegrityViolationException: could not execute statement
            	at org.springframework.orm.jpa.vendor.HibernateJpaDialect.convertHibernateAccessException(HibernateJpaDialect.java:276)
            	at org.springframework.orm.jpa.EntityManagerFactoryUtils.convert(EntityManagerFactoryUtils.java:233)
            	at org.springframework.dao.support.PersistenceExceptionTranslationInterceptor.invoke(PersistenceExceptionTranslationInterceptor.java:137)
            	at org.springframework.aop.framework.ReflectiveMethodInvocation.proceed(ReflectiveMethodInvocation.java:184)
            	at org.springframework.aop.framework.JdkDynamicAopProxy.invoke(JdkDynamicAopProxy.java:215)
            	at jdk.proxy2.$Proxy143.save(Unknown Source)
            	at com.example.orders.OrderService.place(OrderService.java:42)
            Caused by: CAUSE
            	at org.postgresql.core.v3.QueryExecutorImpl.receiveErrorResponse(QueryExecutorImpl.java:2713)
            	... 7 more
            """;
        var unique = Wrapper.Replace("CAUSE", "org.postgresql.util.PSQLException: ERROR: duplicate key value violates unique constraint \"orders_pkey\"", StringComparison.Ordinal);
        var notNull = Wrapper.Replace("CAUSE", "org.hibernate.exception.ConstraintViolationException: null value in column \"total\"", StringComparison.Ordinal);

        Assert.NotEqual(Fingerprint(unique), Fingerprint(notNull));
        Assert.Equal(Fingerprint(unique), Fingerprint(unique.Replace("$Proxy143", "$Proxy87", StringComparison.Ordinal).Replace("2713", "2720", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_library_exception_is_grouped_by_its_call_site_in_the_application()
    {
        // .NET with symbols: the library's frames have no path, or SourceLink's `/_/` one.
        const string Npgsql =
            """
            Npgsql.PostgresException (0x80004005): 23505: duplicate key value violates unique constraint "users_pkey"
               at Npgsql.Internal.NpgsqlConnector.ReadMessageLong(Boolean async, DataRowLoadingMode dataRowLoadingMode, Boolean readingNotifications, Boolean isReadingPrependedMessage) in /_/src/Npgsql/Internal/NpgsqlConnector.cs:line 1386
               at System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder`1.StateMachineBox`1.System.Threading.Tasks.Sources.IValueTaskSource<TResult>.GetResult(Int16 token)
               at Npgsql.NpgsqlDataReader.NextResult(Boolean async, Boolean isConsuming, CancellationToken cancellationToken) in /_/src/Npgsql/NpgsqlDataReader.cs:line 505
               at Npgsql.NpgsqlCommand.ExecuteReader(Boolean async, CommandBehavior behavior, CancellationToken cancellationToken) in /_/src/Npgsql/NpgsqlCommand.cs:line 1527
               at Npgsql.NpgsqlCommand.ExecuteNonQuery(Boolean async, CancellationToken cancellationToken) in /_/src/Npgsql/NpgsqlCommand.cs:line 1192
               at Dapper.SqlMapper.ExecuteImplAsync(IDbConnection cnn, CommandDefinition command, Object param)
               at Shop.Data.Users.Insert(User user) in /src/Shop/Data/Users.cs:line 31
               at Shop.Api.UsersEndpoint.Create(User user) in /src/Shop/Api/UsersEndpoint.cs:line 12
            """;
        var users = ErrorFingerprints.Parse(Npgsql);
        Assert.Equal("Npgsql.PostgresException", users.Type);
        Assert.Equal("23505: duplicate key value violates unique constraint \"users_pkey\"", users.Message);
        Assert.Equal(["Shop.Data.Users.Insert", "Shop.Api.UsersEndpoint.Create"], users.CallSite);
        Assert.Equal("Shop.Data.Users.Insert", ErrorFingerprints.Of(Event(Npgsql))!.Culprit);
        var orders = Npgsql.Replace("Shop.Data.Users.Insert(User user) in /src/Shop/Data/Users.cs:line 31", "Shop.Data.Orders.Update(Order order) in /src/Shop/Data/Orders.cs:line 88", StringComparison.Ordinal)
            .Replace("UsersEndpoint", "OrdersEndpoint", StringComparison.Ordinal);
        Assert.NotEqual(Fingerprint(Npgsql), Fingerprint(orders));
        Assert.Equal(Fingerprint(Npgsql), Fingerprint(Npgsql.Replace("line 31", "line 40", StringComparison.Ordinal).Replace("users_pkey", "users_email_key", StringComparison.Ordinal)));

        // .NET without symbols: told by namespace.
        const string Http =
            """
            System.Net.Http.HttpRequestException: Connection refused (orders:80)
             ---> System.Net.Sockets.SocketException (111): Connection refused
               at System.Net.Sockets.Socket.AwaitableSocketAsyncEventArgs.ThrowException(SocketError error, CancellationToken cancellationToken)
               at System.Net.Sockets.Socket.AwaitableSocketAsyncEventArgs.System.Threading.Tasks.Sources.IValueTaskSource.GetResult(Int16 token)
               at System.Net.Http.HttpConnectionPool.ConnectToTcpHostAsync(String host, Int32 port, HttpRequestMessage initialRequest, Boolean async, CancellationToken cancellationToken)
               --- End of inner exception stack trace ---
               at System.Net.Http.HttpConnectionPool.ConnectToTcpHostAsync(String host, Int32 port, HttpRequestMessage initialRequest, Boolean async, CancellationToken cancellationToken)
               at System.Net.Http.HttpConnectionPool.ConnectAsync(HttpRequestMessage request, Boolean async, CancellationToken cancellationToken)
               at System.Net.Http.HttpClient.<SendAsync>g__Core|83_0(HttpRequestMessage request, HttpCompletionOption completionOption, CancellationTokenSource cts, Boolean disposeCts, CancellationTokenSource pendingRequestsCts, CancellationToken originalCancellationToken)
               at Shop.Clients.OrdersClient.GetAsync(Int32 id)
               at Shop.Api.Checkout.Run()
            """;
        var http = ErrorFingerprints.Parse(Http);
        Assert.Equal("System.Net.Sockets.SocketException", http.Type);
        Assert.Equal(["Shop.Clients.OrdersClient.GetAsync", "Shop.Api.Checkout.Run"], http.CallSite);
        Assert.NotEqual(Fingerprint(Http), Fingerprint(Http.Replace("OrdersClient", "PaymentsClient", StringComparison.Ordinal)));

        // Python: installed packages and the standard library are libraries; a `raise ... from` chain groups by its root
        // cause, its call site searched for in the tracebacks it caused.
        const string Requests =
            """
            Traceback (most recent call last):
              File "/usr/lib/python3.12/site-packages/urllib3/connection.py", line 198, in _new_conn
                sock = connection.create_connection(
              File "/usr/lib/python3.12/socket.py", line 829, in create_connection
                raise err
            ConnectionRefusedError: [Errno 111] Connection refused

            The above exception was the direct cause of the following exception:

            Traceback (most recent call last):
              File "/app/billing.py", line 12, in charge
                requests.post(url, json=payload)
              File "/usr/lib/python3.12/site-packages/requests/api.py", line 115, in post
                return request("post", url, data=data, json=json, **kwargs)
              File "/usr/lib/python3.12/site-packages/requests/adapters.py", line 700, in send
                raise ConnectionError(e, request=request)
            requests.exceptions.ConnectionError: HTTPConnectionPool(host='payments', port=80): Max retries exceeded
            """;
        var python = ErrorFingerprints.Parse(Requests);
        Assert.Equal("ConnectionRefusedError", python.Type);
        Assert.Equal(
            ["python3.12.socket.create_connection", "urllib3.connection._new_conn", "requests.adapters.send", "requests.api.post", "app.billing.charge"],
            python.Frames);
        Assert.NotEqual(Fingerprint(Requests), Fingerprint(Requests.Replace("/app/billing.py\", line 12, in charge", "/app/shipping.py\", line 30, in ship", StringComparison.Ordinal)));

        // JavaScript: `node_modules` and Node's own modules.
        const string Node =
            """
            Error: connect ECONNREFUSED 127.0.0.1:5432
                at TCPConnectWrap.afterConnect [as oncomplete] (node:net:1555:16)
                at Client._connectionCallback (/app/node_modules/pg/lib/client.js:132:24)
                at Connection.emit (node:events:517:28)
                at Socket.<anonymous> (/app/node_modules/pg/lib/connection.js:62:12)
                at Socket.emit (node:events:517:28)
                at Pool.connect (/app/node_modules/pg-pool/index.js:45:11)
                at OrderRepo.save (/app/dist/orders/repo.js:20:5)
            """;
        Assert.Equal(["repo:OrderRepo.save"], ErrorFingerprints.Parse(Node).CallSite);
        Assert.NotEqual(Fingerprint(Node), Fingerprint(Node.Replace("OrderRepo.save (/app/dist/orders/repo.js", "UserRepo.save (/app/dist/users/repo.js", StringComparison.Ordinal)));
    }

    [Fact]
    public void Dotnet_groups_by_the_innermost_exception()
    {
        var parsed = ErrorFingerprints.Parse(
            """
            Microsoft.EntityFrameworkCore.DbUpdateException: An error occurred while saving the entity changes. See the inner exception for details. ---> Npgsql.PostgresException: 23505: duplicate key
               at Npgsql.NpgsqlCommand.ExecuteReader()
               --- End of inner exception stack trace ---
               at Shop.Data.Orders.Save() in /src/Shop/Data/Orders.cs:line 3
            """,
            typeHint: "Microsoft.EntityFrameworkCore.DbUpdateException");

        Assert.Equal("Npgsql.PostgresException", parsed.Type);
        Assert.Equal("23505: duplicate key", parsed.Message);
        Assert.Equal(["Npgsql.NpgsqlCommand.ExecuteReader", "Shop.Data.Orders.Save"], parsed.Frames);
    }

    [Fact]
    public void Runtime_generated_names_are_normalized()
    {
        Assert.Equal(
            ["lambda_method", "Shop.Api.Run"],
            ErrorFingerprints.Parse("System.Exception: x\n   at lambda_method12(Closure, Object, Object[])\n   at Shop.Api.Run()").Frames);
        Assert.Equal(
            [
                "com.example.Repo$$Lambda.get", "jdk.internal.reflect.GeneratedMethodAccessor.invoke", "jdk.proxy.$Proxy.save",
                "com.sun.proxy.$Proxy.find", "com.example.User$HibernateProxy.getName",
            ],
            ErrorFingerprints.Parse(
                """
                java.lang.IllegalStateException: x
                	at com.example.Repo$$Lambda/0x000001b8a1003a00.get(Unknown Source)
                	at jdk.internal.reflect.GeneratedMethodAccessor12.invoke(Unknown Source)
                	at jdk.proxy2.$Proxy143.save(Unknown Source)
                	at com.sun.proxy.$Proxy12.find(Unknown Source)
                	at com.example.User$HibernateProxy$Ab12Cd34.getName(User.java)
                """).Frames);
        Assert.Equal(
            ["com.example.OrderService$$SpringCGLIB.place", "com.example.OrderService$$EnhancerBySpringCGLIB.place"],
            ErrorFingerprints.Parse(
                """
                java.lang.IllegalStateException: x
                	at com.example.OrderService$$SpringCGLIB$$0.place(<generated>)
                	at com.example.OrderService$$EnhancerBySpringCGLIB$$3f2a1b9c.place(<generated>)
                """.Replace("<generated>", "OrderService.java", StringComparison.Ordinal)).Frames);
    }

    [Theory]
    [InlineData("https://shop.example.com/assets/index-DiwrgTda.js:1:2345", "index")]
    [InlineData("https://shop.example.com/assets/index-B-x2_9Qz.js:1:2345", "index")]
    [InlineData("https://shop.example.com/assets/chunk-4KQ7ZT2M.js:1:9", "chunk")]
    [InlineData("https://shop.example.com/static/js/main.3f2a1b9c.chunk.js:2:10", "main.chunk")]
    [InlineData("https://shop.example.com/_next/static/chunks/pages/checkout-0b1c2d3e4f5a6b7c.js:1:1", "checkout")]
    [InlineData("https://shop.example.com/assets/admin-settings.js:1:1", "admin-settings")]
    [InlineData("https://shop.example.com/assets/date-fns.js:1:1", "date-fns")]
    [InlineData("https://shop.example.com/assets/facade.js:1:1", "facade")]
    [InlineData("https://shop.example.com/assets/user-decade.js:1:1", "user-decade")]
    [InlineData("https://shop.example.com/assets/react-dom.production.min.js:1:1", "react-dom.production.min")]
    public void Javascript_bundle_hashes_are_dropped_from_module_names(string location, string module) =>
        Assert.Equal([$"{module}:place"], ErrorFingerprints.Parse($"Error: x\n    at place ({location})").Frames);

    [Fact]
    public void Python_exception_groups_and_go_frames_without_arguments_are_read()
    {
        var group = ErrorFingerprints.Parse(
            """
              + Exception Group Traceback (most recent call last):
              |   File "/app/main.py", line 10, in <module>
              |     asyncio.run(main())
              | ExceptionGroup: unhandled errors in a TaskGroup (1 sub-exception)
              +-+---------------- 1 ----------------
                | Traceback (most recent call last):
                |   File "/app/worker.py", line 5, in work
                |     raise ValueError("boom")
                | ValueError: boom
                +------------------------------------
            """);
        Assert.Equal("ValueError", group.Type);
        Assert.Equal(["app.worker.work"], group.Frames);

        var go = ErrorFingerprints.Parse("open config.yaml: no such file\nmain.load\n\t/app/main.go:12\nmain.main\n\t/app/main.go:30\nruntime.main\n\t/usr/local/go/src/runtime/proc.go:271");
        Assert.Equal(["main.load", "main.main"], go.Frames);
    }

    [Fact]
    public void Frameless_messages_mask_emails_paths_and_urls()
    {
        Assert.Equal(
            "No user <email>; read <path> and <path> from https://api.example.com/<path> at http://localhost:<n>",
            ErrorFingerprints.NormalizeMessage(@"No user alice.smith+x@example.co.uk; read /var/data/users/17.json and C:\data\users\17.json from https://api.example.com/v1/users/17?full=1 at http://localhost:8080"));
        Assert.Equal("a/b and <n>/<n>/<n> stay", ErrorFingerprints.NormalizeMessage("a/b and 2026/12/07 stay"));
    }

    [Fact]
    public void Pod_names_and_jwts_are_masked_whole()
    {
        Assert.Equal("pod payments-<pod> evicted", ErrorFingerprints.NormalizeMessage("pod payments-7d9f8c6b5-x2k4p evicted"));
        Assert.Equal("pod order-api-<pod>: OOMKilled", ErrorFingerprints.NormalizeMessage("pod order-api-5b8c9d7f4-q9wzr: OOMKilled"));
        Assert.Equal(
            "token <jwt> expired",
            ErrorFingerprints.NormalizeMessage("token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U expired"));
        Assert.Equal("Bearer <jwt>", ErrorFingerprints.NormalizeMessage("Bearer eyJhbGciOiJub25lIn0.eyJzdWIiOiJ4In0."));

        // Words with dashes, and dotted names, aren't pods or tokens.
        Assert.Equal("connection-pool-timeout in order-service", ErrorFingerprints.NormalizeMessage("connection-pool-timeout in order-service"));
        Assert.Equal("eyJ.a.b", ErrorFingerprints.NormalizeMessage("eyJ.a.b"));
    }

    [Fact]
    public void Titles_are_normalized_so_they_keep_nothing_personal()
    {
        var signature = ErrorFingerprints.Of(Event("System.Exception: No user alice@example.com at /home/alice/data.json (session 3f2504e0-4f89-11d3-9a0c-0305e82c3301)\nsecond line"))!;
        Assert.Equal("System.Exception: No user <email> at <path> (session <guid>)", signature.Title);

        var span = ErrorFingerprints.Of(Span("GET /", "web", null, null) with { StatusMessage = "user bob@example.com denied" })!;
        Assert.Equal("user <email> denied", span.Title);
    }

    [Fact]
    public void A_long_chain_groups_by_its_root_cause()
    {
        var text = new System.Text.StringBuilder("java.lang.RuntimeException: outer\n\tat com.acme.Api.handle(Api.java:10)\n");
        for (var i = 0; i < 369; i++)
        {
            text.Append("Caused by: java.lang.IllegalStateException: wrap ").Append(i).Append("\n\t... 1 more\n");
        }

        text.Append("Caused by: java.sql.SQLException: root\n\tat org.postgresql.Driver.connect(Driver.java:5)\n\tat com.acme.Repo.load(Repo.java:3)\n");
        var parsed = ErrorFingerprints.Parse(text.ToString());

        Assert.Equal("java.sql.SQLException", parsed.Type);
        Assert.Equal("root", parsed.Message);
        Assert.Equal(["org.postgresql.Driver.connect", "com.acme.Repo.load"], parsed.Frames);
    }

    [Fact]
    public void Cut_never_splits_a_surrogate_pair()
    {
        Assert.Equal("ab", ErrorFingerprints.Cut("ab😀c", 3));
        Assert.Equal("ab😀", ErrorFingerprints.Cut("ab😀c", 4));
        var title = ErrorFingerprints.Of(Event("System.Exception: " + new string('a', ErrorFingerprints.MaxTitleLength - 19) + "😀😀"))!.Title;
        Assert.False(char.IsHighSurrogate(title[^1]));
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
        // The title is normalized: it outlives the occurrences.
        Assert.Equal("System.InvalidOperationException: Order <n> has no lines", signature.Title);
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
        Assert.Equal("InvalidOperationException: Order <n> missing", signature.Title);
        Assert.Equal("GET /orders/{id}", signature.Culprit);
        Assert.Equal(signature.Fingerprint, ErrorFingerprints.Of(Span("GET /orders/{id}", "orders", "InvalidOperationException", "Order 7 missing"))!.Fingerprint);
        Assert.NotEqual(signature.Fingerprint, ErrorFingerprints.Of(Span("GET /orders/{id}", "billing", "InvalidOperationException", "x"))!.Fingerprint);
        Assert.NotEqual(signature.Fingerprint, ErrorFingerprints.Of(Span("GET /orders/{id}", "orders", "TimeoutException", "x"))!.Fingerprint);
        // Numbers in a span name don't split groups.
        Assert.Equal(
            ErrorFingerprints.Of(Span("GET /orders/17", "orders", null, null))!.Fingerprint,
            ErrorFingerprints.Of(Span("GET /orders/18", "orders", null, null))!.Fingerprint);
        Assert.Equal(SpanFingerprint("GET /users/123"), SpanFingerprint("GET /users/456"));

        // The culprit is stored past retention too: the id is masked there as well.
        Assert.Equal("GET /users/<n>", ErrorFingerprints.Of(Span("GET /users/123", "web", null, null))!.Culprit);
        Assert.Equal(SpanFingerprint("GET /jobs/3f2504e0-4f89-11d3-9a0c-0305e82c3301"), SpanFingerprint("GET /jobs/6ba7b810-9dad-11d1-80b4-00c04fd430c8"));

        // Two routes, or two operations, are two groups: a span name's path isn't masked.
        Assert.NotEqual(SpanFingerprint("GET /api/users/{id}"), SpanFingerprint("GET /api/orders/{id}"));
        Assert.NotEqual(SpanFingerprint("GET /users/123"), SpanFingerprint("POST /checkout/cart"));
        Assert.NotEqual(SpanFingerprint("SELECT 'orders'"), SpanFingerprint("SELECT 'users'"));
        Assert.Equal("GET /api/users/{id} <n>", ErrorFingerprints.NormalizeSpanName("GET  /api/users/{id} 42"));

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

    public static TheoryData<string> Hostile => new(HostileTexts.Keys);

    public static TheoryData<string> HostileMessage => new(HostileMessages.Keys);

    // Hostile stack text at scale 1 or 16: each repeats what makes a pattern try hardest, its count a multiple of the
    // scale, and what is read grows with it: at 16 every line still fits in MaxLineLength (the rest of a line is cut
    // before anything reads it), and the frame parts cut to MaxFramePartLength ("aliases") fit within it.
    private static readonly Dictionary<string, Func<int, string>> HostileTexts = new()
    {
        ["v8 line and column"] = s => "Error: x\n" + Repeat("    at f (" + Repeat(":1", 56 * s) + "x)\n", 30),
        ["v8 bare location"] = s => "Error: x\n" + Repeat("    at " + Repeat(":1", 56 * s) + " 1\n", 30),
        ["padded function"] = s => "Error: x\n" + Repeat("    at f" + new string(' ', 112 * s) + " [as g] (/a.js:1:1)\n", 30),
        ["padded address"] = s => "Error: x\n" + Repeat("    at f" + new string(' ', 112 * s) + "x (/a.js:1:1)\n", 30),
        ["aliases"] = s => "Error: x\n" + Repeat("    at f " + Repeat("[as ", 6 * s) + " (/a.js:1:1)\n", 30),
        ["dotnet brackets"] = s => "System.Exception: x\n" + Repeat("   at a" + new string('[', 124 * s) + "\n", 30),
        ["go parentheses"] = s => "panic: x\n" + Repeat("a" + new string('(', 124 * s) + "\n\t/a.go:1\n", 30),
        ["java"] = s => "java.lang.Exception: x\n" + Repeat("\tat " + new string('a', 124 * s) + "(\n", 30),
        // Every line is visited: 62 lines at 1, 977 at 16 (of MaxLines), the frames that `... 256 more` shares growing too.
        ["caused by chain"] = s =>
            "java.lang.RuntimeException: outer\n"
            + string.Concat(Enumerable.Range(0, 15 * s).Select(i => $"\tat com.acme.A.f{i}(A.java:1)\n"))
            + Repeat("Caused by: java.lang.IllegalStateException: wrap\n\t... 256 more\n", 23 * s),
    };

    // Hostile messages by length: what makes a message pattern (NormalizeMessage) try hardest, repeated.
    private static readonly Dictionary<string, Func<int, string>> HostileMessages = new()
    {
        ["quotes"] = n => Fill("‘a", n),
        ["email"] = n => Fill("a.", n - 1) + "@",
        ["url"] = n => Fill("a://", n),
        ["unix paths"] = n => Fill("/a", n),
        ["windows paths"] = n => Fill(@"C:\a", n),
        ["hex"] = n => Fill("0123456789abcdef", n - 1) + "g",
        ["jwt"] = n => Fill("eyJa-", n),
        ["pods"] = n => Fill("a-bcdfgh2-", n),
    };

    [Theory]
    [MemberData(nameof(Hostile))]
    public void Hostile_text_is_read_in_linear_time(string name)
    {
        var input = HostileTexts[name];
        foreach (var scale in new[] { 1, 16 })
        {
            var signature = ErrorFingerprints.Of(Event(input(scale)));
            Assert.NotNull(signature);
            Assert.True(signature.Title.Length <= ErrorFingerprints.MaxTitleLength);
        }

        // Nothing is cut off before it's read (else the larger text would grow less than 16 times and hide superlinear work).
        var large = input(16);
        Assert.True(large.Length <= ErrorFingerprints.MaxTextLength, "the text is cut");
        Assert.True(large.Split('\n').Max(l => l.Length) <= ErrorFingerprints.MaxLineLength, "a line is cut");
        Assert.True(large.Split('\n').Length <= ErrorFingerprints.MaxLines, "lines are cut");

        // 16 times the text takes at most about 16 times as long (less with a fixed cost), or 256 if a pattern is
        // superlinear: by the ratio, so a slow or busy machine is much less likely to fail it (Growth). And 4 times from
        // 4 on, where superlinear work in a short part ("aliases") is more of the time than at 1.
        Growth.AssertLinear(name, text => ErrorFingerprints.Of(Event(text)), input, 1, 16);
        Growth.AssertLinear(name + " (from 4)", text => ErrorFingerprints.Of(Event(text)), input, 4, 16);
    }

    [Fact]
    public void Aliases_are_stripped_in_linear_time()
    {
        // Timed on its own: a JavaScript function is cut to MaxFramePartLength first, so in a whole fingerprint the rest
        // of the work hides most of a superlinear cost here.
        static string Aliases(int count) => "f " + Repeat("[as ", count);
        Assert.Equal("f ", ErrorFingerprints.WithoutJsAliases("f [as g]"));
        Assert.True(Aliases(96).Length <= ErrorFingerprints.MaxFramePartLength);
        Growth.AssertLinear("aliases (alone)", text => ErrorFingerprints.WithoutJsAliases(text), Aliases, 6, 96);
    }

    [Theory]
    [MemberData(nameof(HostileMessage))]
    public void Hostile_messages_are_read_in_linear_time(string name)
    {
        var message = HostileMessages[name];

        // In the text, the message is its first line's rest: at most MaxLineLength with the type before it.
        const string Header = "System.Exception: ";
        var largest = ErrorFingerprints.MaxLineLength - Header.Length - 50;
        Assert.True((Header + message(largest)).Length <= ErrorFingerprints.MaxLineLength);
        Growth.AssertLinear(name + " (text)", text => ErrorFingerprints.Of(Event(text)), n => Header + message(n), largest / 16, largest);

        // An exception.message attribute is a whole message, read up to MaxMessageLength.
        Assert.True(message(ErrorFingerprints.MaxMessageLength).Length <= ErrorFingerprints.MaxMessageLength);
        Assert.NotNull(ErrorFingerprints.Of(Event("System.Exception", message: message(ErrorFingerprints.MaxMessageLength))));
        Growth.AssertLinear(
            name + " (attribute)",
            text => ErrorFingerprints.Of(Event("System.Exception", message: text)),
            message,
            ErrorFingerprints.MaxMessageLength / 16,
            ErrorFingerprints.MaxMessageLength);
    }

    [Fact]
    public void Text_past_the_limit_is_cut()
    {
        // Past MaxTextLength the rest is cut: 25 times as much text takes about as long (if read: 25 times as long).
        var line = "   at " + new string('(', 5000) + "\n";
        var full = "System.Exception: x\n" + Repeat(line, ErrorFingerprints.MaxTextLength / line.Length + 1);
        var more = full + Repeat(line, 24 * (ErrorFingerprints.MaxTextLength / line.Length + 1));
        Assert.True(more.Split('\n').Length <= ErrorFingerprints.MaxLines);
        Assert.NotNull(ErrorFingerprints.Of(Event(more)));
        Growth.AssertAtMost("huge", text => ErrorFingerprints.Of(Event(text)), full, more, 8);
    }

    private static string Fingerprint(string exception) => ErrorFingerprints.Of(Event(exception))!.Fingerprint;

    private static string SpanFingerprint(string name) => ErrorFingerprints.Of(Span(name, "orders", null, null))!.Fingerprint;

    private static LogEvent Event(string? exception, string? service = null, string? message = null) => new()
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
        Attributes = message is null
            ? new Dictionary<string, JsonElement>()
            : new Dictionary<string, JsonElement> { ["exception.message"] = JsonSerializer.SerializeToElement(message) },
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

    private static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    // text repeated to exactly length characters.
    private static string Fill(string text, int length) => Repeat(text, (length + text.Length - 1) / text.Length)[..length];
}
