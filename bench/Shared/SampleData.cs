using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Resource.V1;
using OpenTelemetry.Proto.Trace.V1;
using TellTail.Ingest.Otlp;

namespace TellTail.Bench;

/// <summary>
/// Synthetic but realistic telemetry shared by the benchmarks and the load generator: HTTP request logs with a handful
/// of typed properties, a nested object, occasional warnings/errors with an exception, and server spans.
/// </summary>
public static class SampleData
{
    public const string Template = "HTTP {Method} {Path} responded {StatusCode} in {Elapsed:0.0000} ms";

    /// <summary>Same request log, but also naming a secret the default redaction rules mask (and scrub from the message).</summary>
    public const string SecretTemplate = "HTTP {Method} {Path} responded {StatusCode} in {Elapsed:0.0000} ms with token {ApiToken}";

    private static readonly string[] Services = ["orders", "payments", "catalog", "gateway"];
    private static readonly string[] Methods = ["GET", "GET", "GET", "POST", "PUT", "DELETE"];
    private static readonly string[] Paths = ["/api/orders", "/api/orders/{id}", "/api/payments", "/api/catalog/items", "/health"];

    /// <summary>One newline-delimited CLEF payload of <paramref name="count"/> events timestamped just before <paramref name="now"/>.</summary>
    public static byte[] ClefBatch(Random rng, int count, DateTimeOffset now, bool withSecrets = false)
    {
        using var buffer = new MemoryStream(count * 400);
        for (var i = 0; i < count; i++)
        {
            WriteClef(buffer, rng, now.AddMilliseconds(-rng.Next(1000)), withSecrets);
            buffer.WriteByte((byte)'\n');
        }

        return buffer.ToArray();
    }

    public static ExportLogsServiceRequest OtlpLogs(Random rng, int count, DateTimeOffset now)
    {
        var scope = new ScopeLogs { Scope = new InstrumentationScope { Name = "Shop.Api", Version = "1.0.0" } };
        for (var i = 0; i < count; i++)
        {
            var r = Request.Next(rng);
            var level = Level(rng);
            var record = new LogRecord
            {
                TimeUnixNano = UnixNanos(now.AddMilliseconds(-rng.Next(1000))),
                SeverityNumber = level switch
                {
                    "Error" => SeverityNumber.Error,
                    "Warning" => SeverityNumber.Warn,
                    _ => SeverityNumber.Info,
                },
                SeverityText = level,
                Body = Str(r.Message),
                TraceId = ByteString.CopyFrom(RandomBytes(rng, 16)),
                SpanId = ByteString.CopyFrom(RandomBytes(rng, 8)),
                Attributes =
                {
                    Kv(OtlpLogNormalizer.OriginalFormatAttribute, Str(Template)),
                    Kv("Method", Str(r.Method)),
                    Kv("Path", Str(r.Path)),
                    Kv("StatusCode", new AnyValue { IntValue = r.StatusCode }),
                    Kv("Elapsed", new AnyValue { DoubleValue = r.Elapsed }),
                    Kv("RequestId", Str(r.RequestId)),
                    Kv("UserId", new AnyValue { IntValue = r.UserId }),
                },
            };
            scope.LogRecords.Add(record);
        }

        return new ExportLogsServiceRequest
        {
            ResourceLogs = { new ResourceLogs { Resource = Resource(rng), ScopeLogs = { scope } } },
        };
    }

    public static ExportTraceServiceRequest OtlpTraces(Random rng, int count, DateTimeOffset now)
    {
        var scope = new ScopeSpans { Scope = new InstrumentationScope { Name = "Shop.Api", Version = "1.0.0" } };
        var traceId = ByteString.CopyFrom(RandomBytes(rng, 16));
        ByteString? parent = null;
        for (var i = 0; i < count; i++)
        {
            // A few spans per trace, each a child of the previous one.
            if (i % 5 == 0)
            {
                traceId = ByteString.CopyFrom(RandomBytes(rng, 16));
                parent = null;
            }

            var r = Request.Next(rng);
            var spanId = ByteString.CopyFrom(RandomBytes(rng, 8));
            var start = now.AddMilliseconds(-rng.Next(1000));
            var span = new Span
            {
                TraceId = traceId,
                SpanId = spanId,
                ParentSpanId = parent ?? ByteString.Empty,
                Name = $"{r.Method} {r.Path}",
                Kind = Span.Types.SpanKind.Server,
                StartTimeUnixNano = UnixNanos(start),
                EndTimeUnixNano = UnixNanos(start) + (ulong)(r.Elapsed * 1_000_000),
                Status = new Status { Code = r.StatusCode >= 500 ? Status.Types.StatusCode.Error : Status.Types.StatusCode.Unset },
                Attributes =
                {
                    Kv("http.request.method", Str(r.Method)),
                    Kv("http.route", Str(r.Path)),
                    Kv("http.response.status_code", new AnyValue { IntValue = r.StatusCode }),
                },
            };
            scope.Spans.Add(span);
            parent = spanId;
        }

        return new ExportTraceServiceRequest
        {
            ResourceSpans = { new ResourceSpans { Resource = Resource(rng), ScopeSpans = { scope } } },
        };
    }

    private static void WriteClef(Stream stream, Random rng, DateTimeOffset timestamp, bool withSecret)
    {
        var r = Request.Next(rng);
        var level = Level(rng);
        using var json = new Utf8JsonWriter(stream);
        json.WriteStartObject();
        json.WriteString("@t", timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        json.WriteString("@mt", withSecret ? SecretTemplate : Template);
        if (level != "Information")
        {
            json.WriteString("@l", level);
        }

        if (level == "Error")
        {
            json.WriteString("@x", "System.TimeoutException: The operation has timed out.\n   at Shop.Api.Orders.Handle()");
        }

        json.WriteString("@tr", Convert.ToHexStringLower(RandomBytes(rng, 16)));
        json.WriteString("@sp", Convert.ToHexStringLower(RandomBytes(rng, 8)));
        json.WriteString("Method", r.Method);
        json.WriteString("Path", r.Path);
        json.WriteNumber("StatusCode", r.StatusCode);
        json.WriteNumber("Elapsed", r.Elapsed);
        json.WriteString("RequestId", r.RequestId);
        json.WriteNumber("UserId", r.UserId);
        json.WriteString("Application", Services[rng.Next(Services.Length)]);
        json.WriteStartObject("Client");
        json.WriteString("Ip", $"10.0.{rng.Next(256)}.{rng.Next(256)}");
        json.WriteString("Agent", "Mozilla/5.0");
        json.WriteEndObject();
        if (withSecret)
        {
            json.WriteString("ApiToken", Convert.ToHexStringLower(RandomBytes(rng, 16)));
        }

        json.WriteEndObject();
    }

    private static string Level(Random rng) => rng.Next(100) switch
    {
        < 2 => "Error",
        < 7 => "Warning",
        _ => "Information",
    };

    private static Resource Resource(Random rng) => new()
    {
        Attributes =
        {
            Kv("service.name", Str(Services[rng.Next(Services.Length)])),
            Kv("deployment.environment.name", Str("production")),
            Kv("host.name", Str($"node-{rng.Next(8)}")),
        },
    };

    private static ulong UnixNanos(DateTimeOffset t) => (ulong)(t.ToUnixTimeMilliseconds() * 1_000_000);

    private static byte[] RandomBytes(Random rng, int length)
    {
        var bytes = new byte[length];
        rng.NextBytes(bytes);
        return bytes;
    }

    private static AnyValue Str(string value) => new() { StringValue = value };

    private static KeyValue Kv(string key, AnyValue value) => new() { Key = key, Value = value };

    private sealed record Request(string Method, string Path, int StatusCode, double Elapsed, string RequestId, int UserId)
    {
        public string Message => string.Create(
            CultureInfo.InvariantCulture, $"HTTP {Method} {Path} responded {StatusCode} in {Elapsed:0.0000} ms");

        public static Request Next(Random rng) => new(
            Methods[rng.Next(Methods.Length)],
            Paths[rng.Next(Paths.Length)],
            rng.Next(100) switch
            {
                < 3 => 500,
                < 10 => 404,
                _ => 200,
            },
            Math.Round(rng.NextDouble() * 250, 3),
            Guid.NewGuid().ToString("N"),
            rng.Next(1, 10_000));
    }
}
