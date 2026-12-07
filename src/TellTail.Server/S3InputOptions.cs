using System.Globalization;
using Microsoft.Extensions.Options;
using TellTail.Data.Inputs;

namespace TellTail.Server;

/// <summary>Object storage inputs, bound from <c>Ingest:S3</c>: none (off) by default.</summary>
public sealed class S3InputOptions
{
    public const string SectionName = "Ingest:S3";

    /// <summary>The inputs (<c>Ingest:S3:Buckets:&lt;n&gt;</c>); read at startup.</summary>
    public List<S3BucketOptions> Buckets { get; set; } = [];
}

/// <summary>Which objects an input that starts (or starts over) reads.</summary>
public enum S3StartFrom
{
    /// <summary>Only objects written from now on: what the bucket already holds is skipped.</summary>
    Now,

    /// <summary>Every object under the prefix, the existing ones too.</summary>
    Beginning,
}

/// <summary>What happens to an object once it has been read.</summary>
public enum S3AfterRead
{
    Keep,
    Delete,

    /// <summary>Copied to <see cref="S3BucketOptions.MoveToPrefix"/> (the rest of its key kept), then deleted.</summary>
    Move,
}

public enum S3Compression
{
    /// <summary>Gzip when the key ends with <c>.gz</c> or the object's <c>Content-Encoding</c> or <c>Content-Type</c> says so.</summary>
    Auto,
    None,
    Gzip,
}

/// <summary>
/// One object storage input (<c>Ingest:S3:Buckets:&lt;n&gt;</c>): polls a bucket of an S3-compatible service for new
/// objects under <see cref="Prefix"/> and stores their lines as HTTP ingest with <see cref="ApiKey"/> would. Only the
/// leader reads; its progress is kept in the metadata store.
/// </summary>
public sealed class S3BucketOptions
{
    public const int DefaultMaxLineBytes = 1024 * 1024;

    /// <summary>
    /// Required: names the input in logs, metrics (the <c>input</c> tag), health and its saved progress. Unique among the
    /// inputs; renaming one starts it over.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>Required.</summary>
    public string? Bucket { get; set; }

    /// <summary>Only keys starting with this are read (e.g. <c>logs/</c>).</summary>
    public string? Prefix { get; set; }

    /// <summary>The service's URL for other S3-compatible services (MinIO, Ceph, R2, ...); unset is AWS.</summary>
    public string? ServiceUrl { get; set; }

    /// <summary>The region; unset: AWS's usual sources (<c>AWS_REGION</c>, the profile), or <c>us-east-1</c> with a <see cref="ServiceUrl"/>.</summary>
    public string? Region { get; set; }

    /// <summary>Addresses the bucket in the path (<c>http://host/bucket/key</c>) rather than the host name, as most self-hosted services need.</summary>
    public bool ForcePathStyle { get; set; }

    /// <summary>With <see cref="SecretAccessKey"/>; unset: AWS's usual sources (environment, profile, instance or pod role).</summary>
    public string? AccessKeyId { get; set; }

    public string? SecretAccessKey { get; set; }

    /// <summary><c>Json</c>, <c>Clef</c> or <c>Text</c> lines.</summary>
    public InputFormat Format { get; set; } = InputFormat.Json;

    public S3Compression Compression { get; set; } = S3Compression.Auto;

    /// <summary>
    /// The token of an API key with ingest permission: its minimum level, applied properties, parsing pipeline, ingest
    /// filters and redaction rules apply. Unset: the global ones only (as for syslog).
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>Applies when the input first starts, or starts over.</summary>
    public S3StartFrom StartFrom { get; set; } = S3StartFrom.Now;

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(1);

    public S3AfterRead AfterRead { get; set; } = S3AfterRead.Keep;

    /// <summary>With <c>AfterRead=Move</c>: where read objects go, outside <see cref="Prefix"/>.</summary>
    public string? MoveToPrefix { get; set; }

    /// <summary>Longer lines are cut to this many bytes (a cut JSON or CLEF line is skipped as malformed).</summary>
    public int MaxLineBytes { get; set; } = DefaultMaxLineBytes;

    /// <summary>Added to every event (as text), overriding properties of the same name.</summary>
    public Dictionary<string, string> Properties { get; set; } = [];

    /// <summary>The configuration key (<c>&lt;n&gt;</c>), for messages.</summary>
    internal string? Key { get; set; }

    internal string Setting(int index) => $"{S3InputOptions.SectionName}:Buckets:{Key ?? index.ToString(CultureInfo.InvariantCulture)}";

    internal string PrefixOrEmpty => Prefix ?? "";

    internal string Endpoint => ServiceUrl?.Trim() ?? "";
}

/// <summary>Checks <see cref="S3InputOptions"/> at startup, naming the input and setting at fault.</summary>
internal sealed class S3InputOptionsValidator : IValidateOptions<S3InputOptions>
{
    internal const int MaxLineBytesLimit = 16 * 1024 * 1024;
    internal static readonly TimeSpan MinPollInterval = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan MaxPollInterval = TimeSpan.FromDays(1);

    public ValidateOptionsResult Validate(string? name, S3InputOptions options)
    {
        var errors = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < options.Buckets.Count; i++)
        {
            var input = options.Buckets[i];
            var at = input.Setting(i);
            InputValidation.CheckName(errors, at, input.Name, names);
            if (string.IsNullOrWhiteSpace(input.Bucket))
            {
                errors.Add($"{at}:Bucket is required.");
            }
            else if (input.Bucket.Length > S3InputState.MaxBucketLength)
            {
                errors.Add($"{at}:Bucket must be at most {S3InputState.MaxBucketLength} characters.");
            }

            if (input.PrefixOrEmpty.Length > S3InputState.MaxPrefixLength)
            {
                errors.Add($"{at}:Prefix must be at most {S3InputState.MaxPrefixLength} characters.");
            }

            if (!string.IsNullOrWhiteSpace(input.ServiceUrl)
                && (!Uri.TryCreate(input.ServiceUrl.Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")
                    || input.Endpoint.Length > S3InputState.MaxEndpointLength))
            {
                errors.Add($"{at}:ServiceUrl must be an http or https URL (at most {S3InputState.MaxEndpointLength} characters).");
            }

            if (string.IsNullOrEmpty(input.AccessKeyId) != string.IsNullOrEmpty(input.SecretAccessKey))
            {
                errors.Add($"{at}:AccessKeyId and SecretAccessKey go together.");
            }

            if (input.Format is not (InputFormat.Json or InputFormat.Clef or InputFormat.Text))
            {
                errors.Add($"{at}:Format must be Json, Clef or Text.");
            }

            if (!Enum.IsDefined(input.Compression))
            {
                errors.Add($"{at}:Compression must be Auto, None or Gzip.");
            }

            if (!Enum.IsDefined(input.StartFrom))
            {
                errors.Add($"{at}:StartFrom must be Now or Beginning.");
            }

            if (input.PollInterval < MinPollInterval || input.PollInterval > MaxPollInterval)
            {
                errors.Add($"{at}:PollInterval must be from 00:00:01 to 1.00:00:00.");
            }

            if (!Enum.IsDefined(input.AfterRead))
            {
                errors.Add($"{at}:AfterRead must be Keep, Delete or Move.");
            }
            else if (input.AfterRead == S3AfterRead.Move)
            {
                if (string.IsNullOrEmpty(input.MoveToPrefix))
                {
                    errors.Add($"{at}:MoveToPrefix is required with AfterRead Move.");
                }
                else if (input.MoveToPrefix.StartsWith(input.PrefixOrEmpty, StringComparison.Ordinal))
                {
                    // Moved objects would be listed (and read) again.
                    errors.Add($"{at}:MoveToPrefix must be outside Prefix ('{input.PrefixOrEmpty}'), or moved objects would be read again.");
                }
            }
            else if (!string.IsNullOrEmpty(input.MoveToPrefix))
            {
                errors.Add($"{at}:MoveToPrefix is only used with AfterRead Move.");
            }

            if (input.MaxLineBytes < 1 || input.MaxLineBytes > MaxLineBytesLimit)
            {
                errors.Add($"{at}:MaxLineBytes must be 1 to {MaxLineBytesLimit}.");
            }

            InputValidation.CheckProperties(errors, at, input.Properties);
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
