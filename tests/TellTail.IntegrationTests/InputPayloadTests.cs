using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Resource.V1;
using TellTail.Core.Events;
using TellTail.Ingest.Otlp;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// What the pull inputs read (<see cref="InputPayloads"/>), the line reader of object storage inputs
/// (<see cref="BoundedLineReader"/>) and their settings' startup checks. No Docker, no server.
/// </summary>
public sealed class InputPayloadTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Json_messages_take_clef_and_generic_json_lines_and_count_the_rest()
    {
        var output = new List<LogEvent>();
        var payload = """
            {"@t":"2026-12-07T10:00:00Z","@mt":"Hello {Name}","Name":"Ada","@l":"Warning"}

            {"message":"generic","level":"error"}
            not json at all
            [1, 2]
            {"no":"message field"}
            """;

        var malformed = InputPayloads.DecodeMessage(Encoding.UTF8.GetBytes(payload.Replace("\n", "\r\n", StringComparison.Ordinal)), InputFormat.Json, Now, output);

        Assert.Equal(2, malformed);

        // The last object has no message field, so it is kept whole, as the agent keeps it.
        Assert.Collection(
            output,
            e =>
            {
                Assert.Equal("Hello Ada", e.Message);
                Assert.Equal(LogLevels.Warning, e.Level);
                Assert.Equal(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero), e.Timestamp);
            },
            e =>
            {
                Assert.Equal("generic", e.Message);
                Assert.Equal(LogLevels.Error, e.Level);
            },
            e => Assert.Equal("message field", e.Attributes["no"].GetString()));
    }

    [Fact]
    public void Clef_messages_skip_lines_clef_ingest_would_reject()
    {
        var output = new List<LogEvent>();
        var payload = "﻿{\"@t\":\"2026-12-07T10:00:00Z\",\"@m\":\"one\"}\n{\"@t\":\"yesterday\",\"@m\":\"bad time\"}\n{\"message\":\"not clef\"}\n";

        var malformed = InputPayloads.DecodeMessage(Encoding.UTF8.GetBytes(payload), InputFormat.Clef, Now, output);

        Assert.Equal(2, malformed);
        Assert.Equal(["one"], output.Select(e => e.Message));
    }

    [Fact]
    public void A_text_message_is_one_event_with_its_level_and_time()
    {
        var output = new List<LogEvent>();
        var payload = "2026-12-07T09:30:00Z ERROR boom\n   at Program.Main()\n";

        Assert.Equal(0, InputPayloads.DecodeMessage(Encoding.UTF8.GetBytes(payload), InputFormat.Text, Now, output));
        Assert.Equal(0, InputPayloads.DecodeMessage(Encoding.UTF8.GetBytes("  \n"), InputFormat.Text, Now, output));

        var e = Assert.Single(output);
        Assert.Equal("2026-12-07T09:30:00Z ERROR boom\n   at Program.Main()", e.Message);
        Assert.Equal(LogLevels.Error, e.Level);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 9, 30, 0, TimeSpan.Zero), e.Timestamp);
    }

    [Theory]
    [InlineData(InputFormat.OtlpProtobuf)]
    [InlineData(InputFormat.OtlpJson)]
    public void Otlp_messages_are_log_requests(InputFormat format)
    {
        var request = new ExportLogsServiceRequest
        {
            ResourceLogs =
            {
                new ResourceLogs
                {
                    Resource = new Resource { Attributes = { new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "checkout" } } } },
                    ScopeLogs =
                    {
                        new ScopeLogs
                        {
                            LogRecords =
                            {
                                new LogRecord { Body = new AnyValue { StringValue = "first" }, SeverityNumber = SeverityNumber.Info },
                                new LogRecord { Body = new AnyValue { StringValue = "second" }, SeverityNumber = SeverityNumber.Error },
                                new LogRecord { Body = new AnyValue { StringValue = "NUL \u0000 can't be stored" } },
                            },
                        },
                    },
                },
            },
        };
        var output = new List<LogEvent>();

        var malformed = InputPayloads.DecodeMessage(
            OtlpPayload.Encode(request, format == InputFormat.OtlpJson ? OtlpEncoding.Json : OtlpEncoding.Protobuf), format, Now, output);

        Assert.Equal(1, malformed);
        Assert.Equal(["first", "second"], output.Select(e => e.Message));
        Assert.All(output, e => Assert.Equal("checkout", e.Service));
        Assert.Equal(1, InputPayloads.DecodeMessage("\u0001not a request"u8.ToArray(), format, Now, output));
    }

    [Fact]
    public async Task The_line_reader_splits_lines_cuts_long_ones_and_drops_a_byte_order_mark()
    {
        var text = "﻿first\r\n\nsecond line that is far too long\nthird";
        await using var reader = new BoundedLineReader(new MemoryStream(Encoding.UTF8.GetBytes(text)), maxLineBytes: 12);
        var lines = new List<(string, bool)>();
        while (await reader.ReadLineAsync(Ct) is { } line)
        {
            lines.Add(line);
        }

        Assert.Equal([("first", false), ("", false), ("second line ", true), ("third", false)], lines);
    }

    [Fact]
    public async Task The_line_reader_skips_the_rest_of_a_long_line_across_reads()
    {
        // Longer than the reader's buffer, so the rest arrives in several reads.
        var line = new string('x', 200_000);
        await using var reader = new BoundedLineReader(new MemoryStream(Encoding.UTF8.GetBytes($"{line}\nnext\n{line}")), maxLineBytes: 100);

        Assert.Equal((new string('x', 100), true), await reader.ReadLineAsync(Ct));
        Assert.Equal(("next", false), await reader.ReadLineAsync(Ct));
        Assert.Equal((new string('x', 100), true), await reader.ReadLineAsync(Ct));
        Assert.Null(await reader.ReadLineAsync(Ct));
        Assert.Null(await reader.ReadLineAsync(Ct));
    }

    [Fact]
    public void Kafka_settings_are_checked_naming_the_consumer_and_setting()
    {
        var options = new KafkaInputOptions
        {
            Consumers =
            [
                new KafkaConsumerOptions { Name = "orders", BootstrapServers = "kafka:9092", Topics = "logs" },
                new KafkaConsumerOptions
                {
                    Name = "Orders",
                    Topics = " , ",
                    MaxBatchMessages = 0,
                    MaxBatchDelay = TimeSpan.FromMinutes(2),
                    SecurityProtocol = KafkaSecurityProtocol.SaslSsl,
                    CaPath = "missing-ca.pem",
                    Settings = { ["enable.auto.commit"] = "true", ["client.rack"] = "a" },
                },
                new KafkaConsumerOptions { Name = "bad name!", BootstrapServers = "k:9092", Topics = "t", SaslUsername = "u" },
            ],
        };

        var result = new KafkaInputOptionsValidator(new Environment()).Validate(null, options);

        Assert.Equal(
            [
                "Ingest:Kafka:Consumers:1:Name 'Orders' is used by another one.",
                "Ingest:Kafka:Consumers:1:BootstrapServers is required.",
                "Ingest:Kafka:Consumers:1:Topics is required (comma-separated topic names).",
                "Ingest:Kafka:Consumers:1:MaxBatchMessages must be 1 to 100000.",
                "Ingest:Kafka:Consumers:1:MaxBatchDelay must be positive and at most 00:01:00.",
                "Ingest:Kafka:Consumers:1:SaslUsername and SaslPassword are required with SecurityProtocol SaslSsl.",
                "Ingest:Kafka:Consumers:1:CaPath 'missing-ca.pem' does not exist.",
                "Ingest:Kafka:Consumers:1:Settings:enable.auto.commit is set by the consumer itself; use its own setting, if it has one.",
                "Ingest:Kafka:Consumers:2:Name 'bad name!' must be at most 100 letters, digits, '.', '_' or '-'.",
                "Ingest:Kafka:Consumers:2:SaslUsername and SaslPassword are only used with SecurityProtocol SaslPlaintext or SaslSsl.",
            ],
            result.Failures);
    }

    [Fact]
    public void Object_storage_settings_are_checked_naming_the_input_and_setting()
    {
        var options = new S3InputOptions
        {
            Buckets =
            [
                new S3BucketOptions { Name = "archive", Bucket = "logs", Prefix = "app/", AfterRead = S3AfterRead.Move, MoveToPrefix = "done/" },
                new S3BucketOptions
                {
                    Name = "second",
                    ServiceUrl = "minio:9000",
                    AccessKeyId = "id",
                    Format = InputFormat.OtlpJson,
                    PollInterval = TimeSpan.Zero,
                    AfterRead = S3AfterRead.Move,
                    MoveToPrefix = "app/done/",
                    Prefix = "app/",
                    MaxLineBytes = 0,
                },
                new S3BucketOptions { Name = "third", Bucket = "logs", MoveToPrefix = "done/" },
            ],
        };

        var result = new S3InputOptionsValidator().Validate(null, options);

        Assert.Equal(
            [
                "Ingest:S3:Buckets:1:Bucket is required.",
                "Ingest:S3:Buckets:1:ServiceUrl must be an http or https URL (at most 500 characters).",
                "Ingest:S3:Buckets:1:AccessKeyId and SecretAccessKey go together.",
                "Ingest:S3:Buckets:1:Format must be Json, Clef or Text.",
                "Ingest:S3:Buckets:1:PollInterval must be from 00:00:01 to 1.00:00:00.",
                "Ingest:S3:Buckets:1:MoveToPrefix must be outside Prefix ('app/'), or moved objects would be read again.",
                "Ingest:S3:Buckets:1:MaxLineBytes must be 1 to 16777216.",
                "Ingest:S3:Buckets:2:MoveToPrefix is only used with AfterRead Move.",
            ],
            result.Failures);
    }

    [Fact]
    public void An_invalid_kafka_value_fails_startup_naming_the_setting()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Testing" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ingest:Kafka:Consumers:0:Name"] = "orders",
            ["Ingest:Kafka:Consumers:0:BootstrapServers"] = "kafka:9092",
            ["Ingest:Kafka:Consumers:0:Topics"] = "logs",
            ["Ingest:Kafka:Consumers:0:Format"] = "Avro",
        });
        builder.Services.AddSingleton(TimeProvider.System);
        builder.AddIngestPipeline();
        builder.AddKafkaIngest();
        using var host = builder.Build();

        // The list binder would skip the consumer silently; binding each one names the value instead.
        var error = Assert.Throws<InvalidOperationException>(() => host.Services.GetRequiredService<IOptions<KafkaInputOptions>>().Value);
        Assert.Contains("Avro", error.Message, StringComparison.Ordinal);
    }

    private sealed class Environment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "TellTail.Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
