using System.Globalization;
using System.Text.RegularExpressions;
using Confluent.Kafka;
using Microsoft.Extensions.Options;

namespace TellTail.Server;

/// <summary>Kafka consumers, bound from <c>Ingest:Kafka</c>: none (off) by default.</summary>
public sealed class KafkaInputOptions
{
    public const string SectionName = "Ingest:Kafka";

    /// <summary>The consumers (<c>Ingest:Kafka:Consumers:&lt;n&gt;</c>); read at startup.</summary>
    public List<KafkaConsumerOptions> Consumers { get; set; } = [];
}

/// <summary>Where a consumer starts on a partition its group has no committed offset for.</summary>
public enum KafkaStartOffset
{
    /// <summary>Only messages written from now on.</summary>
    Latest,

    /// <summary>Every message the topic still holds.</summary>
    Earliest,
}

public enum KafkaSecurityProtocol
{
    Plaintext,
    Ssl,
    SaslPlaintext,
    SaslSsl,
}

public enum KafkaSaslMechanism
{
    Plain,
    ScramSha256,
    ScramSha512,
}

/// <summary>
/// One Kafka consumer (<c>Ingest:Kafka:Consumers:&lt;n&gt;</c>): reads <see cref="Topics"/> as a member of the consumer
/// group <see cref="GroupId"/> (every node runs it, so the group spreads the partitions over them) and stores what it
/// reads as HTTP ingest with <see cref="ApiKey"/> would.
/// </summary>
public sealed class KafkaConsumerOptions
{
    public const int DefaultMaxBatchMessages = 1000;
    public const int DefaultMaxMessageBytes = 4 * 1024 * 1024;

    /// <summary>Without a <see cref="GroupId"/>, the group is this followed by the consumer's <see cref="Name"/>.</summary>
    public const string DefaultGroupIdPrefix = "telltail-";

    /// <summary>Required: names the consumer in logs, metrics (the <c>input</c> tag) and health. Unique among the consumers.</summary>
    public string? Name { get; set; }

    /// <summary>Required: <c>host:port</c> of one or more brokers, comma-separated.</summary>
    public string? BootstrapServers { get; set; }

    /// <summary>Required: the topics, comma-separated; one starting with <c>^</c> is a regular expression of topic names.</summary>
    public string? Topics { get; set; }

    /// <summary>
    /// The consumer group, whose committed offsets say where reading resumes. Every node joins it. Unset:
    /// <c>telltail-&lt;Name&gt;</c>, a group of its own. Two consumers can share one only when their topics can't overlap.
    /// </summary>
    public string? GroupId { get; set; }

    public InputFormat Format { get; set; } = InputFormat.Json;

    /// <summary>
    /// The token of an API key with ingest permission: its minimum level, applied properties, parsing pipeline, ingest
    /// filters and redaction rules apply, as for HTTP ingest with it. Unset: the global ones only (as for syslog).
    /// </summary>
    public string? ApiKey { get; set; }

    public KafkaStartOffset StartOffset { get; set; } = KafkaStartOffset.Latest;

    /// <summary>A batch is stored (then its offsets committed) once it has this many messages...</summary>
    public int MaxBatchMessages { get; set; } = DefaultMaxBatchMessages;

    /// <summary>...or this long after its first message.</summary>
    public TimeSpan MaxBatchDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Larger messages are skipped (counted as malformed). The client's <c>receive.message.max.bytes</c> is raised to at
    /// least this plus <see cref="KafkaInputOptionsValidator.ReceiveOverheadBytes"/>, so it can still fetch them to skip them.
    /// </summary>
    public int MaxMessageBytes { get; set; } = DefaultMaxMessageBytes;

    public KafkaSecurityProtocol SecurityProtocol { get; set; } = KafkaSecurityProtocol.Plaintext;

    /// <summary>With <c>SaslPlaintext</c> or <c>SaslSsl</c>.</summary>
    public KafkaSaslMechanism SaslMechanism { get; set; } = KafkaSaslMechanism.Plain;

    public string? SaslUsername { get; set; }

    public string? SaslPassword { get; set; }

    /// <summary>With <c>Ssl</c> or <c>SaslSsl</c>: a PEM file of the CA certificates to trust (relative to the content root); unset trusts the system's.</summary>
    public string? CaPath { get; set; }

    /// <summary>Added to every event (as text), overriding properties of the same name.</summary>
    public Dictionary<string, string> Properties { get; set; } = [];

    /// <summary>
    /// Other client settings, by their librdkafka names (<c>ssl.certificate.location</c>, <c>client.rack</c>, ...). The
    /// settings above, and how offsets are committed, can't be changed here.
    /// </summary>
    public Dictionary<string, string> Settings { get; set; } = [];

    /// <summary>The configuration key (<c>&lt;n&gt;</c>), for messages.</summary>
    internal string? Key { get; set; }

    internal string Setting(int index) => $"{KafkaInputOptions.SectionName}:Consumers:{Key ?? index.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The group the consumer joins: <see cref="GroupId"/>, or <c>telltail-&lt;Name&gt;</c>.</summary>
    internal string EffectiveGroupId => string.IsNullOrWhiteSpace(GroupId) ? DefaultGroupIdPrefix + Name : GroupId.Trim();

    /// <summary>The <see cref="Topics"/>, trimmed.</summary>
    internal IReadOnlyList<string> TopicList =>
        [.. (Topics ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
}

/// <summary>Checks <see cref="KafkaInputOptions"/> at startup, naming the consumer and setting at fault.</summary>
internal sealed class KafkaInputOptionsValidator(IHostEnvironment environment) : IValidateOptions<KafkaInputOptions>
{
    internal const int MaxBatchMessagesLimit = 100_000;
    internal const int MaxMessageBytesLimit = 256 * 1024 * 1024;

    /// <summary>The client's own default <c>receive.message.max.bytes</c>.</summary>
    internal const int DefaultReceiveMessageMaxBytes = 100_000_000;

    /// <summary>Room for the protocol around a message (its batch and the fetch response) in <c>receive.message.max.bytes</c>.</summary>
    internal const int ReceiveOverheadBytes = 1024 * 1024;

    internal const string ReceiveMessageMaxBytes = "receive.message.max.bytes";

    /// <summary>
    /// Client settings the consumer sets itself (from the options above, for its offset handling, or because its batching
    /// relies on them: one member per node with a generated id, and cooperative rebalances).
    /// </summary>
    internal static readonly HashSet<string> ManagedSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "bootstrap.servers", "metadata.broker.list", "group.id", "client.id", "enable.auto.commit", "enable.auto.offset.store",
        "auto.offset.reset", "security.protocol", "sasl.mechanism", "sasl.mechanisms", "sasl.username", "sasl.password",
        "ssl.ca.location", "enable.partition.eof", "group.instance.id", "partition.assignment.strategy",
    };

    public ValidateOptionsResult Validate(string? name, KafkaInputOptions options)
    {
        var errors = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < options.Consumers.Count; i++)
        {
            var consumer = options.Consumers[i];
            var at = consumer.Setting(i);
            var before = errors.Count;
            InputValidation.CheckName(errors, at, consumer.Name, names);
            if (string.IsNullOrWhiteSpace(consumer.BootstrapServers))
            {
                errors.Add($"{at}:BootstrapServers is required.");
            }

            if (consumer.TopicList.Count == 0)
            {
                errors.Add($"{at}:Topics is required (comma-separated topic names).");
            }

            if (consumer.GroupId is { } groupId && string.IsNullOrWhiteSpace(groupId))
            {
                errors.Add($"{at}:GroupId must not be empty (leave it unset for telltail-<Name>).");
            }

            if (!Enum.IsDefined(consumer.Format))
            {
                errors.Add($"{at}:Format must be Json, Clef, Text, OtlpProtobuf or OtlpJson.");
            }

            if (!Enum.IsDefined(consumer.StartOffset))
            {
                errors.Add($"{at}:StartOffset must be Latest or Earliest.");
            }

            if (consumer.MaxBatchMessages < 1 || consumer.MaxBatchMessages > MaxBatchMessagesLimit)
            {
                errors.Add($"{at}:MaxBatchMessages must be 1 to {MaxBatchMessagesLimit}.");
            }

            if (consumer.MaxBatchDelay <= TimeSpan.Zero || consumer.MaxBatchDelay > TimeSpan.FromMinutes(1))
            {
                errors.Add($"{at}:MaxBatchDelay must be positive and at most 00:01:00.");
            }

            if (consumer.MaxMessageBytes < 1 || consumer.MaxMessageBytes > MaxMessageBytesLimit)
            {
                errors.Add($"{at}:MaxMessageBytes must be 1 to {MaxMessageBytesLimit}.");
            }

            var sasl = consumer.SecurityProtocol is KafkaSecurityProtocol.SaslPlaintext or KafkaSecurityProtocol.SaslSsl;
            var tls = consumer.SecurityProtocol is KafkaSecurityProtocol.Ssl or KafkaSecurityProtocol.SaslSsl;
            if (!Enum.IsDefined(consumer.SecurityProtocol))
            {
                errors.Add($"{at}:SecurityProtocol must be Plaintext, Ssl, SaslPlaintext or SaslSsl.");
            }
            else if (sasl)
            {
                if (!Enum.IsDefined(consumer.SaslMechanism))
                {
                    errors.Add($"{at}:SaslMechanism must be Plain, ScramSha256 or ScramSha512.");
                }

                if (string.IsNullOrEmpty(consumer.SaslUsername) || string.IsNullOrEmpty(consumer.SaslPassword))
                {
                    errors.Add($"{at}:SaslUsername and SaslPassword are required with SecurityProtocol {consumer.SecurityProtocol}.");
                }
            }
            else if (!string.IsNullOrEmpty(consumer.SaslUsername) || !string.IsNullOrEmpty(consumer.SaslPassword))
            {
                errors.Add($"{at}:SaslUsername and SaslPassword are only used with SecurityProtocol SaslPlaintext or SaslSsl.");
            }

            if (!string.IsNullOrWhiteSpace(consumer.CaPath))
            {
                if (!tls)
                {
                    errors.Add($"{at}:CaPath is only used with SecurityProtocol Ssl or SaslSsl.");
                }
                else if (!File.Exists(ListenerValidation.ResolvePath(environment, consumer.CaPath)))
                {
                    errors.Add($"{at}:CaPath '{consumer.CaPath}' does not exist.");
                }
            }

            InputValidation.CheckProperties(errors, at, consumer.Properties);
            foreach (var (setting, value) in consumer.Settings)
            {
                if (ManagedSettings.Contains(setting.Trim()))
                {
                    errors.Add($"{at}:Settings:{setting} is set by the consumer itself; use its own setting, if it has one.");
                }
                else if (string.Equals(setting.Trim(), ReceiveMessageMaxBytes, StringComparison.OrdinalIgnoreCase)
                    && (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var receive) || receive < (long)consumer.MaxMessageBytes + ReceiveOverheadBytes))
                {
                    errors.Add($"{at}:Settings:{setting} must be at least MaxMessageBytes + {ReceiveOverheadBytes} ({(long)consumer.MaxMessageBytes + ReceiveOverheadBytes}), or larger messages couldn't be fetched to be skipped.");
                }
            }

            // The client checks the settings passed through when it's created: refused ones fail startup rather than every
            // start of the consumer.
            if (errors.Count == before && consumer.Settings.Count > 0 && CheckClientSettings(consumer) is { } refused)
            {
                errors.Add(refused.LibraryMissing
                    ? $"{at}: the Kafka client's native library (librdkafka) couldn't be loaded: {refused.Message}"
                    : $"{at}:Settings were refused by the Kafka client: {refused.Message}");
            }
        }

        CheckGroups(errors, options.Consumers);
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    /// <summary>
    /// Two consumers in one group would split their topics' partitions between them (each reading some with its own format
    /// and key): they may share a group only when no topic can be read by both. A <c>^</c> pattern overlaps a topic name
    /// it matches, and any other pattern (which topics two patterns share can't be told).
    /// </summary>
    private static void CheckGroups(List<string> errors, List<KafkaConsumerOptions> consumers)
    {
        for (var i = 0; i < consumers.Count; i++)
        {
            for (var j = 0; j < i; j++)
            {
                if (string.IsNullOrWhiteSpace(consumers[i].Name) || string.IsNullOrWhiteSpace(consumers[j].Name)
                    || consumers[i].EffectiveGroupId != consumers[j].EffectiveGroupId || !Overlap(consumers[i].TopicList, consumers[j].TopicList))
                {
                    continue;
                }

                errors.Add($"{consumers[i].Setting(i)}:GroupId '{consumers[i].EffectiveGroupId}' is also the group of consumer '{consumers[j].Name}', "
                    + "whose topics may overlap: give each its own group.");
                break;
            }
        }
    }

    private static bool Overlap(IReadOnlyList<string> a, IReadOnlyList<string> b) =>
        a.Any(x => b.Any(y => (x.StartsWith('^'), y.StartsWith('^')) switch
        {
            (false, false) => x == y,
            (true, false) => Matches(x, y),
            (false, true) => Matches(y, x),
            _ => true,
        }));

    /// <summary>Whether the topic pattern matches <paramref name="topic"/> (an invalid pattern is taken to: the client refuses it anyway).</summary>
    private static bool Matches(string pattern, string topic)
    {
        try
        {
            return Regex.IsMatch(topic, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
        {
            return true;
        }
    }

    /// <summary>
    /// Builds (and drops) a client with the consumer's settings, without its brokers, so it connects to none; returns why
    /// the client refused them (or that its native library is missing, as from a build without it), or null.
    /// </summary>
    private (string Message, bool LibraryMissing)? CheckClientSettings(KafkaConsumerOptions consumer)
    {
        try
        {
            var config = ConfluentKafkaClientFactory.Config(consumer, "telltail-check", environment.ContentRootPath)
                .Where(s => !string.Equals(s.Key, "bootstrap.servers", StringComparison.Ordinal));
            using var client = new ConsumerBuilder<Ignore, byte[]>(new ConsumerConfig(config.ToDictionary(s => s.Key, s => s.Value)))
                .SetLogHandler((_, _) => { })
                .SetErrorHandler((_, _) => { })
                .Build();
            return null;
        }
        catch (Exception ex) when (ex is DllNotFoundException || ex.InnerException is DllNotFoundException)
        {
            return ((ex as DllNotFoundException ?? ex.InnerException)!.Message, true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KafkaException)
        {
            return (ex.Message, false);
        }
    }
}

/// <summary>Startup checks and binding shared by the pull inputs (Kafka consumers, object storage inputs).</summary>
internal static class InputValidation
{
    public const int MaxNameLength = 100;

    /// <summary>Requires a name of letters, digits, <c>.</c>, <c>_</c> and <c>-</c>, unique in <paramref name="names"/> (ignoring case).</summary>
    public static void CheckName(List<string> errors, string at, string? name, HashSet<string> names)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            errors.Add($"{at}:Name is required.");
        }
        else if (name.Length > MaxNameLength || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
        {
            errors.Add($"{at}:Name '{name}' must be at most {MaxNameLength} letters, digits, '.', '_' or '-'.");
        }
        else if (!names.Add(name))
        {
            errors.Add($"{at}:Name '{name}' is used by another one.");
        }
    }

    public static void CheckProperties(List<string> errors, string at, Dictionary<string, string> properties)
    {
        if (properties.Keys.Any(string.IsNullOrWhiteSpace))
        {
            errors.Add($"{at}:Properties names must not be empty.");
        }
    }

    /// <summary>
    /// Binds each item of <c>&lt;section&gt;:&lt;list&gt;</c> on its own (as <see cref="ListenerValidation.Bind{T}"/> does):
    /// the list binder skips an item with a value it can't convert, which would drop that input silently.
    /// </summary>
    public static List<T> Bind<T>(IConfiguration configuration, string section, Action<T, string> setKey)
        where T : new() =>
    [
        .. configuration.GetSection(section).GetChildren().Select(child =>
        {
            var item = child.Get<T>() ?? new();
            setKey(item, child.Key);
            return item;
        }),
    ];
}
