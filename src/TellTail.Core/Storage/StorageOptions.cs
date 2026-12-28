namespace TellTail.Core.Storage;

/// <summary>Storage settings, bound from the <c>Storage</c> configuration section.</summary>
public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    public const string EmbeddedProvider = "Embedded";
    public const string ClickHouseProvider = "ClickHouse";

    /// <summary>Event store: <see cref="EmbeddedProvider"/> (DuckDB + Parquet under <see cref="DataPath"/>) or <see cref="ClickHouseProvider"/>.</summary>
    public string Provider { get; set; } = EmbeddedProvider;

    /// <summary>Data folder; relative paths resolve against the server's content root.</summary>
    public string DataPath { get; set; } = "data";

    /// <summary>When hot events are sealed into Parquet segments.</summary>
    public SealOptions Seal { get; set; } = new();

    /// <summary>When the retention policy is applied.</summary>
    public RetentionOptions Retention { get; set; } = new();

    /// <summary>When small segments are merged (embedded store).</summary>
    public CompactionOptions Compaction { get; set; } = new();

    public const int DefaultShreddedProperties = 16;

    /// <summary>
    /// Embedded store: each segment written (seal, compaction, retention rewrite) also stores its most frequent attribute
    /// paths (top-level, or keys of nested objects up to four keys deep), up to this many, as typed columns that filters
    /// on them read instead of the JSON; 0 = off.
    /// </summary>
    public int ShreddedProperties { get; set; } = DefaultShreddedProperties;

    /// <summary>Token bloom sidecars that let text searches skip segments (embedded store).</summary>
    public BloomOptions Bloom { get; set; } = new();

    /// <summary>Moving old sealed segments to S3-compatible object storage (embedded store); off by default.</summary>
    public ArchiveOptions Archive { get; set; } = new();

    /// <summary>
    /// How far back reads for a caller an access policy applies to see in the embedded store: <see cref="ArchiveOptions.After"/>
    /// while archiving is on and such reads leave archived segments out (<see cref="ArchiveOptions.RestrictedReads"/> off, #430);
    /// null when they see as far back as what stays local (archiving off: what is local grows again) or as anyone.
    /// </summary>
    public TimeSpan? RestrictedHistory() =>
        !Archive.RestrictedReads && Archive.Enabled && !string.IsNullOrWhiteSpace(Archive.Bucket) && Provider.Equals(EmbeddedProvider, StringComparison.OrdinalIgnoreCase)
            ? Archive.After
            : null;

    /// <summary>Fewest bytes <see cref="MemoryBytes"/> may be: sealing the default million rows needs about this much.</summary>
    public const long MinMemoryBytes = 640L * 1024 * 1024;

    /// <summary>
    /// Most memory the embedded store's DuckDB takes (queries, seals and merges past it spill to disk or fail), at least
    /// <see cref="MinMemoryBytes"/>. Unset: 80% of the machine's (DuckDB's default), or less beside tenants.
    /// </summary>
    public long? MemoryBytes { get; set; }

    /// <summary>Threads the embedded store's DuckDB runs queries on; unset: one per core.</summary>
    public int? Threads { get; set; }

    /// <summary>
    /// Most bytes stored (events, spans, metrics and profiles, as Settings › Storage counts them): past it, ingest is refused
    /// until retention or a higher limit makes room. Checked every 30 seconds, so it can be passed by what arrives
    /// meanwhile. Unset: no limit.
    /// </summary>
    public long? MaxBytes { get; set; }
}

/// <summary>
/// Tiered storage for the embedded store: sealed segments whose newest row is older than <see cref="After"/> move to a
/// bucket of an S3-compatible object store; queries over them download them into a bounded local cache. Configuration
/// only (no API changes it), so only whoever configures the server can point it at an endpoint.
/// </summary>
public sealed class ArchiveOptions
{
    public const long DefaultCacheBytes = 10L * 1024 * 1024 * 1024;

    /// <summary>
    /// Moves segments to the bucket (leader node only). Off: nothing new is archived, but segments already archived are
    /// still read from (and deleted by retention in) <see cref="Bucket"/>, which must stay set while any are.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>A segment is archived once its newest row is older than this; at least one hour.</summary>
    public TimeSpan After { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Time between archive passes (one also runs at startup).</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The bucket; required while <see cref="Enabled"/>, and while any segment is archived.</summary>
    public string? Bucket { get; set; }

    /// <summary>Object keys start with this (e.g. <c>telltail/</c>), then the segment's path in the data folder.</summary>
    public string? Prefix { get; set; }

    /// <summary>The service's URL for S3-compatible services other than AWS; unset is AWS.</summary>
    public string? ServiceUrl { get; set; }

    /// <summary>The region; unset: the usual sources (<c>AWS_REGION</c>, the profile), or <c>us-east-1</c> with a <see cref="ServiceUrl"/>.</summary>
    public string? Region { get; set; }

    /// <summary>Addresses the bucket in the path (<c>http://host/bucket/key</c>), as most self-hosted services need.</summary>
    public bool ForcePathStyle { get; set; }

    /// <summary>With <see cref="SecretAccessKey"/>; unset: the usual sources (environment, profile, instance or pod role).</summary>
    public string? AccessKeyId { get; set; }

    public string? SecretAccessKey { get; set; }

    /// <summary>
    /// Archived segments downloaded for queries are kept in <c>&lt;data&gt;/archive-cache</c> up to this many bytes, the
    /// least recently used dropped first (segments a running query reads stay, even past it). Emptied at startup.
    /// </summary>
    public long CacheBytes { get; set; } = DefaultCacheBytes;

    /// <summary>
    /// Most bytes of archived segments one query may read (downloaded, or found in the cache); a query that needs more
    /// fails (a 400 saying so) rather than downloading it all. Unset: <see cref="CacheBytes"/>, but at least
    /// <see cref="DefaultCacheBytes"/> (so a small or zero cache doesn't refuse every query over archived data). Per-filter
    /// retention isn't limited by it: it works through archived segments in batches that fit in the cache.
    /// </summary>
    public long? MaxQueryBytes { get; set; }

    /// <summary>
    /// Whether callers an access policy applies to read archived segments (#430). <see cref="MaxQueryBytes"/> can't limit
    /// them: what a query lists is all that is archived in its range, before their scope narrows it, so a refusal (or how
    /// much it says the query needs) would tell them how much archived data they can't read. Off (default): their queries
    /// leave archived segments out, as if not stored. On: they read them, with no limit in bytes (only
    /// <c>Query:Timeout</c> and <c>Query:MaxRange</c> bound such a query). Callers no policy applies to are limited by
    /// <see cref="MaxQueryBytes"/> either way.
    /// </summary>
    public bool RestrictedReads { get; set; }

    /// <summary>The default of <see cref="StallTimeout"/>.</summary>
    public static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// An upload (a segment archived, a file of an event data snapshot, or a part of either) that sends nothing for this
    /// long is given up and sent again, up to 3 times in all: a connection that stalls without closing can't hold the
    /// archive job or a snapshot up for ever. A slow upload that keeps sending is never cut off. At least 10 seconds.
    /// </summary>
    public TimeSpan StallTimeout { get; set; } = DefaultStallTimeout;
}

/// <summary>Seal triggers: whichever fires first seals the whole hot table.</summary>
public sealed class SealOptions
{
    /// <summary>Seal once the oldest unsealed event has been waiting this long.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Seal once the hot table holds at least this many events.</summary>
    public long MaxRows { get; set; } = 1_000_000;

    /// <summary>
    /// Seal profile samples once their stacks' sizes (frame names' UTF-8 bytes plus 32 a frame) sum to at least this: a
    /// seal sorts the whole hot table (sealing 1 GiB of stacks can take a few GB of memory), and a few small requests can
    /// store many large stacks. 1 GiB; at least 1.
    /// </summary>
    public long MaxProfileStackBytes { get; set; } = 1L << 30;
}

/// <summary>Retention schedule; the policy itself is edited in Settings › Retention.</summary>
public sealed class RetentionOptions
{
    /// <summary>Time between retention passes (one also runs at startup).</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);
}

/// <summary>
/// Segment compaction (embedded store): segments of a finished hour are merged into one, then those of a finished day
/// (UTC, by each segment's newest row), dropping rows the retention policy has expired.
/// </summary>
public sealed class CompactionOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Time between compaction passes (one also runs at startup).</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>A merged segment holds at most this many rows; segments with half as many are left as they are.</summary>
    public long MaxRows { get; set; } = 10_000_000;

    /// <summary>The default <see cref="MaxProfileStackBytes"/>: 1 GiB.</summary>
    public const long DefaultMaxProfileStackBytes = 1L << 30;

    /// <summary>
    /// A merged profile segment's stacks' sizes (frame names' UTF-8 bytes plus 32 a frame) sum to at most this; profile
    /// segments with half as much are left as they are. A merge sorts all its rows, as a seal does
    /// (<see cref="SealOptions.MaxProfileStackBytes"/>), and <see cref="MaxRows"/> rows of large stacks could take many GB.
    /// Default <see cref="DefaultMaxProfileStackBytes"/>; at 0 or less, profile segments aren't merged.
    /// </summary>
    public long MaxProfileStackBytes { get; set; } = DefaultMaxProfileStackBytes;
}

/// <summary>
/// Token bloom sidecars (embedded store): each event segment written gets a bloom filter of its messages' 4-grams, so a
/// search for message text (<c>'text'</c>, <c>@Message ci_contains</c>) skips segments that cannot contain it.
/// </summary>
public sealed class BloomOptions
{
    /// <summary>Writes sidecars for new segments and uses them in searches; off = every segment is scanned.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Chance that a segment without a 4-gram of the term is still scanned. Lower = bigger sidecars (about 1.2 bytes per
    /// distinct 4-gram at 0.01, 1.8 at 0.001).
    /// </summary>
    public double FalsePositiveRate { get; set; } = 0.01;
}
