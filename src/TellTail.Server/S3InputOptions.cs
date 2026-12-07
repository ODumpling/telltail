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
    public const long DefaultMaxObjectBytes = 10L * 1024 * 1024 * 1024;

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

    /// <summary>
    /// Applies when the input first starts, or starts over. <c>Now</c> is the service's time (the <c>Date</c> of its
    /// listing), so the server's clock being off doesn't skip or read objects it shouldn't; when the service gives none,
    /// the server's time less <see cref="S3BucketReader.ClockMargin"/>.
    /// </summary>
    public S3StartFrom StartFrom { get; set; } = S3StartFrom.Now;

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(1);

    public S3AfterRead AfterRead { get; set; } = S3AfterRead.Keep;

    /// <summary>With <c>AfterRead=Move</c>: where read objects go; neither it nor <see cref="Prefix"/> may start with the other.</summary>
    public string? MoveToPrefix { get; set; }

    /// <summary>Longer lines are cut to this many bytes (a cut JSON or CLEF line is skipped as malformed).</summary>
    public int MaxLineBytes { get; set; } = DefaultMaxLineBytes;

    /// <summary>
    /// An object is read up to this many bytes (decompressed): the lines up to there are stored, and the object is given
    /// up as unreadable, so a runaway (or malicious) compressed object can't be read forever.
    /// </summary>
    public long MaxObjectBytes { get; set; } = DefaultMaxObjectBytes;

    /// <summary>Added to every event (as text), overriding properties of the same name.</summary>
    public Dictionary<string, string> Properties { get; set; } = [];

    /// <summary>The configuration key (<c>&lt;n&gt;</c>), for messages.</summary>
    internal string? Key { get; set; }

    internal string Setting(int index) => $"{S3InputOptions.SectionName}:Buckets:{Key ?? index.ToString(CultureInfo.InvariantCulture)}";

    internal string PrefixOrEmpty => Prefix ?? "";

    /// <summary>The service URL normalised (<see cref="NormalizeEndpoint"/>): empty for AWS.</summary>
    internal string Endpoint => NormalizeEndpoint(ServiceUrl);

    /// <summary>
    /// Where the bucket is, for telling two inputs on one bucket apart: the normalised service URL and the bucket. Any AWS
    /// endpoint (a host under <c>amazonaws.com</c>, as <c>https://s3.eu-west-1.amazonaws.com</c>, <c>amazonaws.com.cn</c> or
    /// <c>amazonaws.eu</c>) is AWS, as unset is: a bucket name is partition-wide, whatever the region or endpoint it is reached
    /// by, and counting the partitions as one can only refuse more.
    /// </summary>
    internal (string Endpoint, string Bucket) Location => (IsAws(Endpoint) ? "" : Endpoint, Bucket?.Trim() ?? "");

    private static bool IsAws(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
        && (uri.Host.EndsWith(".amazonaws.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".amazonaws.com.cn", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".amazonaws.eu", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A service URL as saved and compared, so writing it another way (the scheme's or host's case, the default port, a
    /// final <c>/</c>) doesn't start the input over: <c>HTTP://MinIO:80/</c> is <c>http://minio</c>. Empty for none.
    /// </summary>
    internal static string NormalizeEndpoint(string? serviceUrl)
    {
        var url = serviceUrl?.Trim() ?? "";
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath.TrimEnd('/')
            : url;
    }
}

/// <summary>Checks <see cref="S3InputOptions"/> at startup, naming the input and setting at fault.</summary>
/// <remarks>
/// Two inputs on one bucket with overlapping prefixes (one starts with the other) would both read the objects under the
/// longer one, storing them twice, and one deleting or moving them would take them from the other: refused. So is an
/// input whose <see cref="S3BucketOptions.MoveToPrefix"/> overlaps its own prefix or another's (either starting with the
/// other), since it could move objects where they are read again, and two inputs whose <c>MoveToPrefix</c> overlap, since
/// objects moved by both could get the same key. Inputs are on one bucket when their bucket and service URL match, any AWS
/// endpoint counting as AWS (<see cref="S3BucketOptions.Location"/>).
/// </remarks>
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
            else if (Uri.TryCreate(input.ServiceUrl?.Trim(), UriKind.Absolute, out var withUser) && withUser.UserInfo.Length > 0)
            {
                // It would be saved (and logged) with the URL: credentials go in AccessKeyId and SecretAccessKey.
                errors.Add($"{at}:ServiceUrl must not hold a user name or password; set AccessKeyId and SecretAccessKey.");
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
                else if (Overlap(input.MoveToPrefix, input.PrefixOrEmpty))
                {
                    // Moved objects could be listed (and read) again: logs/app moving to logs/ takes logs/appapp.log to logs/app.log.
                    errors.Add($"{at}:MoveToPrefix must not overlap Prefix ('{input.PrefixOrEmpty}'): neither may start with the other, or moved objects could be read again.");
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

            if (input.MaxObjectBytes < 1)
            {
                errors.Add($"{at}:MaxObjectBytes must be positive.");
            }

            InputValidation.CheckProperties(errors, at, input.Properties);
        }

        CheckOverlaps(errors, options.Buckets);

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void CheckOverlaps(List<string> errors, List<S3BucketOptions> inputs)
    {
        for (var i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            if (string.IsNullOrWhiteSpace(input.Bucket))
            {
                continue;
            }

            for (var j = 0; j < inputs.Count; j++)
            {
                var other = inputs[j];
                if (i == j || string.IsNullOrWhiteSpace(other.Bucket) || input.Location != other.Location)
                {
                    continue;
                }

                if (j < i && Overlap(input.PrefixOrEmpty, other.PrefixOrEmpty))
                {
                    errors.Add($"{input.Setting(i)}:Prefix '{input.PrefixOrEmpty}' overlaps the prefix '{other.PrefixOrEmpty}' of input '{other.Name}' "
                        + "on the same bucket: both would read (and store) the same objects.");
                }

                if (Moves(input) && Overlap(input.MoveToPrefix!, other.PrefixOrEmpty))
                {
                    errors.Add($"{input.Setting(i)}:MoveToPrefix '{input.MoveToPrefix}' overlaps the prefix '{other.PrefixOrEmpty}' of input '{other.Name}' "
                        + "(one starts with the other): it could read the moved objects again.");
                }

                if (j < i && Moves(input) && Moves(other) && Overlap(input.MoveToPrefix!, other.MoveToPrefix!))
                {
                    // a/x.log and b/x.log, both moved to archive/, would both be archive/x.log: the second move overwrites the first.
                    errors.Add($"{input.Setting(i)}:MoveToPrefix '{input.MoveToPrefix}' overlaps the MoveToPrefix '{other.MoveToPrefix}' of input '{other.Name}' "
                        + "on the same bucket (one starts with the other): objects moved by both could get the same key, one overwriting the other.");
                }
            }
        }
    }

    private static bool Moves(S3BucketOptions input) => input.AfterRead == S3AfterRead.Move && !string.IsNullOrEmpty(input.MoveToPrefix);

    /// <summary>One prefix starts with the other: some key can be under both.</summary>
    private static bool Overlap(string a, string b) => a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal);
}
