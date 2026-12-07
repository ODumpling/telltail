using System.Net;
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
                new S3BucketOptions { Name = "third", Bucket = "other", MoveToPrefix = "done/", MaxObjectBytes = 0 },

                // logs/app moving to logs/ would take logs/appapp.log to logs/app.log, under its own prefix.
                new S3BucketOptions { Name = "own", Bucket = "own", Prefix = "logs/app", AfterRead = S3AfterRead.Move, MoveToPrefix = "logs/" },

                // Credentials belong in AccessKeyId and SecretAccessKey, not the saved URL.
                new S3BucketOptions { Name = "userinfo", Bucket = "logs", ServiceUrl = "https://user:secret@minio.internal:9000" },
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
                "Ingest:S3:Buckets:1:MoveToPrefix must not overlap Prefix ('app/'): neither may start with the other, or moved objects could be read again.",
                "Ingest:S3:Buckets:1:MaxLineBytes must be 1 to 16777216.",
                "Ingest:S3:Buckets:2:MoveToPrefix is only used with AfterRead Move.",
                "Ingest:S3:Buckets:2:MaxObjectBytes must be positive.",
                "Ingest:S3:Buckets:3:MoveToPrefix must not overlap Prefix ('logs/app'): neither may start with the other, or moved objects could be read again.",
                "Ingest:S3:Buckets:4:ServiceUrl must not hold a user name or password; set AccessKeyId and SecretAccessKey.",
            ],
            result.Failures);
    }

    [Fact]
    public void Object_storage_inputs_on_one_bucket_must_not_overlap()
    {
        var options = new S3InputOptions
        {
            Buckets =
            [
                new S3BucketOptions { Name = "app", Bucket = "logs", Prefix = "app/" },
                new S3BucketOptions { Name = "app-web", Bucket = "logs", Prefix = "app/web/", AfterRead = S3AfterRead.Delete },
                new S3BucketOptions { Name = "db", Bucket = "logs", Prefix = "db/", AfterRead = S3AfterRead.Move, MoveToPrefix = "app/done/" },
                new S3BucketOptions { Name = "elsewhere", Bucket = "logs", Prefix = "app/", ServiceUrl = "http://minio:9000" },
                new S3BucketOptions { Name = "same-service", Bucket = "logs", Prefix = "app", ServiceUrl = "HTTP://minio:9000/" },
                new S3BucketOptions { Name = "other-bucket", Bucket = "logs2", Prefix = "" },

                // Moving in/x to done/x, under the other's prefix (done/ starts with done).
                new S3BucketOptions { Name = "in", Bucket = "moves", Prefix = "in", AfterRead = S3AfterRead.Move, MoveToPrefix = "done" },
                new S3BucketOptions { Name = "done", Bucket = "moves", Prefix = "done/" },

                // The same service written two ways.
                new S3BucketOptions { Name = "norm-a", Bucket = "norm", Prefix = "x/", ServiceUrl = "https://s3.example.com" },
                new S3BucketOptions { Name = "norm-b", Bucket = "norm", Prefix = "x/", ServiceUrl = "HTTPS://S3.Example.com:443/" },

                // AWS unset and AWS by a regional endpoint: one bucket.
                new S3BucketOptions { Name = "aws-a", Bucket = "shared", Prefix = "a/" },
                new S3BucketOptions { Name = "aws-b", Bucket = "shared", Prefix = "a/", ServiceUrl = "https://s3.eu-west-1.amazonaws.com" },

                // a/x.log and b/x.log would both be moved to archive/x.log.
                new S3BucketOptions { Name = "move-a", Bucket = "arch", Prefix = "a/", AfterRead = S3AfterRead.Move, MoveToPrefix = "archive/" },
                new S3BucketOptions { Name = "move-b", Bucket = "arch", Prefix = "b/", AfterRead = S3AfterRead.Move, MoveToPrefix = "archive/" },

                // The AWS European Sovereign Cloud (amazonaws.eu) is AWS too: refused rather than missed.
                new S3BucketOptions { Name = "aws-eu", Bucket = "shared", Prefix = "a/", ServiceUrl = "https://s3.eusc-de-east-1.amazonaws.eu" },
            ],
        };

        var result = new S3InputOptionsValidator().Validate(null, options);

        Assert.Equal(
            [
                "Ingest:S3:Buckets:1:Prefix 'app/web/' overlaps the prefix 'app/' of input 'app' on the same bucket: both would read (and store) the same objects.",
                "Ingest:S3:Buckets:2:MoveToPrefix 'app/done/' overlaps the prefix 'app/' of input 'app' (one starts with the other): it could read the moved objects again.",
                "Ingest:S3:Buckets:4:Prefix 'app' overlaps the prefix 'app/' of input 'elsewhere' on the same bucket: both would read (and store) the same objects.",
                "Ingest:S3:Buckets:6:MoveToPrefix 'done' overlaps the prefix 'done/' of input 'done' (one starts with the other): it could read the moved objects again.",
                "Ingest:S3:Buckets:9:Prefix 'x/' overlaps the prefix 'x/' of input 'norm-a' on the same bucket: both would read (and store) the same objects.",
                "Ingest:S3:Buckets:11:Prefix 'a/' overlaps the prefix 'a/' of input 'aws-a' on the same bucket: both would read (and store) the same objects.",
                "Ingest:S3:Buckets:13:MoveToPrefix 'archive/' overlaps the MoveToPrefix 'archive/' of input 'move-a' on the same bucket (one starts with the other): objects moved by both could get the same key, one overwriting the other.",
                "Ingest:S3:Buckets:14:Prefix 'a/' overlaps the prefix 'a/' of input 'aws-a' on the same bucket: both would read (and store) the same objects.",
                "Ingest:S3:Buckets:14:Prefix 'a/' overlaps the prefix 'a/' of input 'aws-b' on the same bucket: both would read (and store) the same objects.",
            ],
            result.Failures);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData(" ", "")]
    [InlineData("http://minio:9000", "http://minio:9000")]
    [InlineData(" HTTP://MinIO:9000/ ", "http://minio:9000")]
    [InlineData("http://minio:80/", "http://minio")]
    [InlineData("https://S3.Example.com:443", "https://s3.example.com")]
    [InlineData("https://gateway.example.com/S3/", "https://gateway.example.com/S3")]
    public void A_service_url_is_normalised(string? serviceUrl, string expected) =>
        Assert.Equal(expected, S3BucketOptions.NormalizeEndpoint(serviceUrl));

    [Fact]
    public async Task The_line_reader_stops_after_its_byte_limit_however_the_lines_run()
    {
        // A newline-free stream with no end: reading stops at the limit, and what the limit cuts isn't a line.
        await using var endless = new BoundedLineReader(new EndlessStream(), maxLineBytes: 100, maxBytes: 1_000_000);
        Assert.Null(await endless.ReadLineAsync(Ct));
        Assert.True(endless.TooLarge);

        // Lines up to the limit are read (one ending right at it too); the rest isn't.
        await using var reader = new BoundedLineReader(new MemoryStream("one\ntwo\nthree\n"u8.ToArray()), maxLineBytes: 100, maxBytes: 8);
        Assert.Equal(("one", false), await reader.ReadLineAsync(Ct));
        Assert.Equal(("two", false), await reader.ReadLineAsync(Ct));
        Assert.Null(await reader.ReadLineAsync(Ct));
        Assert.True(reader.TooLarge);
        Assert.Equal(8, reader.Position);

        await using var cut = new BoundedLineReader(new MemoryStream("one\ntwo\nthree\n"u8.ToArray()), maxLineBytes: 100, maxBytes: 10);
        Assert.Equal(("one", false), await cut.ReadLineAsync(Ct));
        Assert.Equal(("two", false), await cut.ReadLineAsync(Ct));
        Assert.Null(await cut.ReadLineAsync(Ct));
        Assert.True(cut.TooLarge);

        // Exactly the limit: not too large.
        await using var exact = new BoundedLineReader(new MemoryStream("one\ntwo"u8.ToArray()), maxLineBytes: 100, maxBytes: 7);
        Assert.Equal(("one", false), await exact.ReadLineAsync(Ct));
        Assert.Equal(("two", false), await exact.ReadLineAsync(Ct));
        Assert.Null(await exact.ReadLineAsync(Ct));
        Assert.False(exact.TooLarge);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "NoSuchKey", true, false, false)]
    [InlineData(HttpStatusCode.PreconditionFailed, "PreconditionFailed", true, false, false)]
    [InlineData(HttpStatusCode.Forbidden, "AccessDenied", false, true, false)]
    [InlineData(HttpStatusCode.Forbidden, "InvalidObjectState", false, true, false)]
    [InlineData(HttpStatusCode.Forbidden, "RequestTimeTooSkewed", false, false, false)]
    [InlineData(HttpStatusCode.NotImplemented, "NotImplemented", false, false, true)]
    [InlineData(HttpStatusCode.NotImplemented, null, false, false, true)]
    [InlineData(HttpStatusCode.BadRequest, "InvalidArgument", false, false, true)]
    [InlineData(HttpStatusCode.InternalServerError, "InternalError", false, false, false)]
    public void Object_storage_errors_are_told_apart(HttpStatusCode status, string? code, bool gone, bool permanent, bool noConditionalDelete)
    {
        var error = new Amazon.S3.AmazonS3Exception("refused") { StatusCode = status, ErrorCode = code };
        Assert.Equal(
            (gone, permanent, noConditionalDelete),
            (AwsObjectStoreFactory.IsGone(error), AwsObjectStoreFactory.IsPermanent(error), AwsObjectStoreFactory.RefusesConditionalDelete(error)));
    }

    [Fact]
    public void Kafka_consumers_get_a_group_of_their_own_and_share_one_only_without_common_topics()
    {
        var options = new KafkaInputOptions
        {
            Consumers =
            [
                new KafkaConsumerOptions { Name = "orders", BootstrapServers = "kafka:9092", Topics = "orders" },
                new KafkaConsumerOptions { Name = "payments", BootstrapServers = "kafka:9092", Topics = "orders", GroupId = "telltail-orders" },
                new KafkaConsumerOptions { Name = "a", BootstrapServers = "kafka:9092", Topics = "logs-a", GroupId = "shared" },
                new KafkaConsumerOptions { Name = "b", BootstrapServers = "kafka:9092", Topics = "logs-b", GroupId = "shared" },
                new KafkaConsumerOptions { Name = "c", BootstrapServers = "kafka:9092", Topics = "^logs-[ab]$", GroupId = "shared" },
                new KafkaConsumerOptions { Name = "d", BootstrapServers = "kafka:9092", Topics = "^metrics-.*", GroupId = "patterns" },
                new KafkaConsumerOptions { Name = "e", BootstrapServers = "kafka:9092", Topics = "^traces-.*", GroupId = "patterns" },
                new KafkaConsumerOptions { Name = "f", BootstrapServers = "kafka:9092", Topics = "logs-f", GroupId = " " },
            ],
        };

        var result = new KafkaInputOptionsValidator(new Environment()).Validate(null, options);

        Assert.Equal("telltail-orders", options.Consumers[0].EffectiveGroupId);
        Assert.Equal("shared", options.Consumers[2].EffectiveGroupId);
        Assert.Equal(
            [
                "Ingest:Kafka:Consumers:7:GroupId must not be empty (leave it unset for telltail-<Name>).",
                "Ingest:Kafka:Consumers:1:GroupId 'telltail-orders' is also the group of consumer 'orders', whose topics may overlap: give each its own group.",
                "Ingest:Kafka:Consumers:4:GroupId 'shared' is also the group of consumer 'a', whose topics may overlap: give each its own group.",
                "Ingest:Kafka:Consumers:6:GroupId 'patterns' is also the group of consumer 'd', whose topics may overlap: give each its own group.",
            ],
            result.Failures);
    }

    [Fact]
    public void Kafka_client_settings_are_checked_by_the_client_at_startup()
    {
        var options = new KafkaInputOptions
        {
            Consumers =
            [
                new KafkaConsumerOptions { Name = "unknown", BootstrapServers = "kafka:9092", Topics = "a", Settings = { ["no.such.setting"] = "1" } },
                new KafkaConsumerOptions { Name = "invalid", BootstrapServers = "kafka:9092", Topics = "b", Settings = { ["fetch.wait.max.ms"] = "soon" } },
                new KafkaConsumerOptions
                {
                    Name = "managed",
                    BootstrapServers = "kafka:9092",
                    Topics = "c",
                    Settings = { ["group.instance.id"] = "node-1", ["partition.assignment.strategy"] = "range" },
                },
                new KafkaConsumerOptions { Name = "small", BootstrapServers = "kafka:9092", Topics = "d", Settings = { ["receive.message.max.bytes"] = "1000000" } },
                new KafkaConsumerOptions { Name = "fine", BootstrapServers = "kafka:9092", Topics = "e", Settings = { ["client.rack"] = "a", ["fetch.wait.max.ms"] = "100" } },
            ],
        };

        var failures = new KafkaInputOptionsValidator(new Environment()).Validate(null, options).Failures!.ToList();

        Assert.Equal(5, failures.Count);
        Assert.StartsWith("Ingest:Kafka:Consumers:0:Settings were refused by the Kafka client: ", failures[0], StringComparison.Ordinal);
        Assert.Contains("no.such.setting", failures[0], StringComparison.Ordinal);
        Assert.StartsWith("Ingest:Kafka:Consumers:1:Settings were refused by the Kafka client: ", failures[1], StringComparison.Ordinal);
        Assert.Contains("fetch.wait.max.ms", failures[1], StringComparison.Ordinal);
        Assert.Equal("Ingest:Kafka:Consumers:2:Settings:group.instance.id is set by the consumer itself; use its own setting, if it has one.", failures[2]);
        Assert.Equal("Ingest:Kafka:Consumers:2:Settings:partition.assignment.strategy is set by the consumer itself; use its own setting, if it has one.", failures[3]);
        Assert.Equal(
            "Ingest:Kafka:Consumers:3:Settings:receive.message.max.bytes must be at least MaxMessageBytes + 1048576 (5242880), or larger messages couldn't be fetched to be skipped.",
            failures[4]);
    }

    [Fact]
    public void The_kafka_client_can_fetch_messages_up_to_max_message_bytes()
    {
        var consumer = new KafkaConsumerOptions { Name = "big", BootstrapServers = "kafka:9092", Topics = "a", MaxMessageBytes = 200 * 1024 * 1024 };
        var config = ConfluentKafkaClientFactory.Config(consumer, "telltail-test", AppContext.BaseDirectory);
        Assert.Equal(201 * 1024 * 1024, config.ReceiveMessageMaxBytes);
        Assert.Equal("telltail-big", config.GroupId);

        consumer.MaxMessageBytes = 1024;
        Assert.Equal(100_000_000, ConfluentKafkaClientFactory.Config(consumer, "telltail-test", AppContext.BaseDirectory).ReceiveMessageMaxBytes);

        consumer.Settings["receive.message.max.bytes"] = "300000000";
        Assert.Equal(300_000_000, ConfluentKafkaClientFactory.Config(consumer, "telltail-test", AppContext.BaseDirectory).ReceiveMessageMaxBytes);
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

    /// <summary>An endless stream of <c>x</c>, never a newline.</summary>
    private sealed class EndlessStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            buffer.AsSpan(offset, count).Fill((byte)'x');
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
