using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;

namespace TellTail.Storage.ClickHouse;

// Spilling to disk: sorts that spill at their byte limit alone, whatever the server's free memory (see
// ReadSpillingSortAsync), and the tests' two-level aggregations.
public sealed partial class ClickHouseEventStore
{
    /// <summary>
    /// The setting that makes a query's sorts spill at their byte limit alone (see <see cref="ReadSpillingSortAsync"/>).
    /// A server before ClickHouse 24.12 (24.8 LTS among them) doesn't know it, and a settings profile may forbid changing
    /// it: such a server rejects the query, which then runs again without it.
    /// </summary>
    internal const string SortRatioSetting = "max_bytes_ratio_before_external_sort";

    /// <summary>
    /// The setting that sets the size of the blocks a spilled sort writes (see <see cref="SpilledSortBlockBytes"/>). A
    /// server before ClickHouse 24.5 doesn't know it, and a settings profile may forbid changing it: such a server rejects
    /// the query, which then runs again without it.
    /// </summary>
    internal const string SortBlockSetting = "prefer_external_sort_block_bytes";

    /// <summary>
    /// The setting that runs a trace search with a heavy filter that reads a few paths over and over on ClickHouse's old
    /// analyzer (0; see <see cref="OldAnalyzerPaths"/>). ClickHouse 26.9 refuses to turn the analyzer off (SETTING_CONSTRAINT_VIOLATION,
    /// naming it or its alias <c>enable_analyzer</c>), and so may a settings profile: such a server gets the query again
    /// without it, as for the spill settings. From 26.10 the old analyzer is gone and the setting is taken but ignored.
    /// </summary>
    internal const string OldAnalyzerSetting = "allow_experimental_analyzer";

    /// <summary>
    /// The setting that has every read of a table in one query see the same parts (1): a flame graph reads its samples
    /// three times (the top stacks with the total, then the top again and the frames of its stacks, #320), and without it
    /// rows inserted between the reads can leave a top stack without frames. Off by default (ClickHouse 25.8); a server before it doesn't know it, and a
    /// settings profile may forbid it: such a server gets the query again without it, as for the spill settings.
    /// </summary>
    internal const string SharedSnapshotSetting = "enable_shared_storage_snapshot_in_query";

    /// <summary>Tests: false sends flame graphs without <see cref="SharedSnapshotSetting"/>, as to a server that refuses it.</summary>
    internal bool AskForSharedSnapshot { get; set; } = true;

    /// <summary>
    /// How long the queries leave out <see cref="SortRatioSetting"/> or <see cref="SortBlockSetting"/> after the server
    /// rejected it, before one query sends it again: an upgrade, a changed profile or another replica may take it by then.
    /// Each setting has its own: a server from 24.5 to 24.11 takes the block size but not the ratio. (Behind a load
    /// balancer over servers of mixed versions, one rejection leaves the setting out on every replica for that long.)
    /// </summary>
    internal static readonly TimeSpan SpillSettingsRetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The size of the blocks a spilled sort writes (prefer_external_sort_block_bytes; 16 MiB by default, and at least
    /// 128 rows a block either way) in the queries that ask for small ones (trace search and waterfall, the service map
    /// (#321), the ranked service performance lists, metric queries; <see cref="ClickHouseOptions.SpilledSortBlockBytes"/>,
    /// 1 MiB by default; 0 sends none). Its merge of the files back holds one block per file, which is the whole file
    /// when its share of the limit (the limit divided among the query's threads) is under the block size: at 16 MiB, a
    /// trace search spilling at 32 MiB on four threads peaked above the same search without spilling (444 against 361
    /// MiB; 287 MiB in 1 MiB blocks, #317). Smaller blocks cost little time of their own: what made such a search 2.8
    /// times as slow on ClickHouse 25.8 (#317) was the aggregation after the sort writing a file per block it received,
    /// which <see cref="SpillAggregationsByKeys"/> ends (#321). A sort that doesn't spill is left as it is. Settable so
    /// tests compare block sizes.
    /// </summary>
    internal long SpilledSortBlockBytes { get; set; } = ClickHouseOptions.DefaultSpilledSortBlockBytes;

    /// <summary>
    /// The setting with which ClickHouse keeps the first rows of each key of a LIMIT BY over rows sorted by its keys
    /// without remembering every key it saw (on by default where it exists: 26.8 LTS has it, 26.3 LTS doesn't). Without
    /// it, LIMIT 1 BY keeps a hash entry per key until the query ends: a trace search over 10 million spans held about
    /// 800 MiB for it on ClickHouse 25.8, whether its sort spilled or not (#321).
    /// </summary>
    internal const string LimitByInOrderSetting = "optimize_limit_by_in_order";

    /// <summary>
    /// The setting with which an aggregation compares its own size, rather than the whole query's growth since it began,
    /// with <c>group_by_two_level_threshold_bytes</c> (26.8 LTS has it, off; on from 26.9). Without it, once a query is
    /// over <c>max_bytes_before_external_group_by</c>, an aggregation that follows a spilled sort or another aggregation
    /// spills after every block it receives, and merging those files back holds part of each (#321).
    /// </summary>
    internal const string AggregationMemoryTrackerSetting = "use_aggregation_memory_tracker";

    /// <summary>
    /// How many keys an aggregation holds before it spills them, once the query is over its limit, on a server whose
    /// aggregations don't measure their own size (<see cref="SpillAggregationsByKeys"/>): <c>group_by_two_level_threshold</c>
    /// (100,000 by default). Its files then hold this many keys each, rather than a block's. Measured on ClickHouse 25.8
    /// at a 32 MiB limit: 2,000 keys wrote 53 files from a trace search's 120,000 traces (162 MiB), 10,000 wrote 12
    /// (132 MiB), 20,000 wrote 6 (136 MiB); with 2 KiB root names, 254, 207 and 230 MiB. An aggregation reading the table
    /// spills after each block it reads either way (a block holds more keys than this).
    /// </summary>
    internal const int AggregationSpillKeys = 10_000;

    /// <summary>
    /// How far, as a multiple of its limit, a query whose aggregations spill by their keys may grow before they spill
    /// anyway (<c>group_by_two_level_threshold_bytes</c>). Before 26.9 that threshold is compared with the query's memory
    /// since its pipeline was built (a sort before the aggregation included), not the aggregation's own size: at its
    /// default (50 MB), once a query is over its limit and its spilled sort's merge alone holds more, an aggregation
    /// spills after every block it receives. At 0, the key count alone decided, and an aggregation of fewer, wider keys
    /// never became two-level, so never spilled: a few operations' or calls' quantile states over millions of requests,
    /// or a few thousand traces with long root names (council r1, #321). At twice the limit it spills by its keys until
    /// the query has grown to twice its limit, then after each block, as before #321; no further than the memory caps
    /// leave room for (<see cref="BatchRoom"/>), and with no batches at all where that is no further than the limit.
    /// Settable so tests compare.
    /// </summary>
    internal long AggregationSpillGrowth { get; set; } = 2;

    /// <summary>
    /// The setting that caps the bytes of a set a query builds for IN from a subquery (<c>max_bytes_in_set</c>; none by
    /// default): a trace search's candidate trace ids (#349). Sent at <see cref="TraceSpillBytes"/> (none at 0) with
    /// <see cref="CandidateSetOverflowSetting"/> at <c>throw</c>, so a search with more candidates than fit in memory fails
    /// with SET_SIZE_LIMIT_EXCEEDED, refused as too large (a 400), rather than holding a set that grows with the traces in
    /// its range: at 512 MiB, about 6 million candidate traces in memory on ClickHouse 26.11 (where it can't spill them)
    /// and 10 million on 25.8 (87 and 52 bytes a trace id, in a set of 120,000). It counts the set's memory while it is
    /// in memory: from ClickHouse 26.10 the set spills to disk before it reaches the cap (<see cref="ExternalSetSetting"/>),
    /// and a set spilled while it is built still counts 16 bytes an id against the cap as it merges its parts back (an
    /// accounting of ids on disk, not memory the query holds), so the cap refuses one of about 5 times as many (one
    /// spilled once built already fit, and isn't checked again). A server whose profile rejects either gets the query
    /// again without both, as for the spill settings.
    /// </summary>
    internal const string CandidateSetSetting = "max_bytes_in_set";

    /// <inheritdoc cref="CandidateSetSetting"/>
    internal const string CandidateSetOverflowSetting = "set_overflow_mode";

    /// <summary>
    /// The setting with which ClickHouse spills the set of an IN with a subquery to disk once the query holds more than
    /// this many bytes, or would: while the set is built, with its next block (its table's growth and what spilling
    /// takes); once built, while the query uses it, with what the set takes on disk (its Bloom filter and index)
    /// (<c>max_bytes_before_external_set</c>, from ClickHouse 26.10; a set smaller than this or 16 MiB, whichever is
    /// less, stays in memory): a trace search's candidate trace ids (#414). Sent at <see cref="ExternalSetThreshold"/> of
    /// the search's cap on them (<see cref="CandidateSetSetting"/>), so a set spills before its memory reaches the cap
    /// (the query's memory, which the threshold measures, holds the set and more), and while it is built as late as the
    /// threshold allows (<see cref="ExternalSetThreshold"/>), with a quarter of the cap each for the Bloom filter
    /// (<see cref="ExternalSetBloomFilterSetting"/>) and the cache of
    /// blocks (<see cref="ExternalSetCacheSetting"/>) a spilled set keeps in memory: at the default 512 MiB, those two at
    /// ClickHouse's own 128 MiB. A spilled set is slower to look up: over a day of 10 million spans (a million candidate
    /// traces of ten, of 20 million spans read) on 26.11, 0.8 to 1.1 s against 0.3 to 0.45 s in memory, at 215 to 275 MiB
    /// against 385 to 411. A set spilled while it is built gives up the trace id skip index, which 26.11 checks only
    /// against a set in memory (200 candidates among 20 million spans read all 2,442 granules against 565). It still
    /// counts 16 bytes an id against the cap (a 128-bit key; below 8 MiB, a block of distinct ids may pass it before the
    /// set spills): on 26.11, at a 64 MiB cap, 4 million
    /// trace ids passed and 5 million were refused (under a million in memory); at 8 MiB, 500,000 and 700,000 (60,000
    /// and 70,000); at 1 MiB, 50,000 and 80,000 (8,000 and 9,000). The budgets are limits, not allocations: 2 GiB each
    /// peaked as 8 MiB did. ClickHouse 25.8 and 26.9 don't know the settings (UNKNOWN_SETTING, naming the first), and a
    /// settings profile may forbid them: such a server gets the query again without all three, as for the spill
    /// settings, and the cap refuses a search whose set passes it.
    /// </summary>
    internal const string ExternalSetSetting = "max_bytes_before_external_set";

    /// <summary>
    /// The <see cref="ExternalSetSetting"/> sent for a candidate set capped at <paramref name="setBytes"/> (none at 0): the
    /// cap less 16 MiB (ClickHouse's own run of a spilled set, which it sorts in memory as it spills), and no less than
    /// half of it, as a set under the threshold or 16 MiB, whichever is less, never spills (32 MiB and under: half). As
    /// near the cap as that, so a set spills while it is built as late as it can (council r7): one spilled then gives up
    /// the trace id skip index, and the search's read of the candidates' spans has no time bound (whole traces), so it
    /// reads every span kept where a set in memory read the granules holding a candidate. ClickHouse spills it once its
    /// hash table's next growth, counted with both its old and new buffers, would take the query past the threshold, so
    /// well short of the cap (council r9): on 26.11 at a 512 MiB cap, from about 2.2 million ids at this threshold (a
    /// 278 MiB peak) against 1.5 million at half, where the cap refused about 6 million held in memory. A threshold
    /// above the cap (768 MiB) kept 4 million in memory and spilled 6 million, but at a 740 MiB peak, and at 1 GiB the
    /// cap refused 6 million first: that rides on the table's growth steps, so the threshold stays under the cap. With
    /// the threshold at the cap itself, sets past 32, 64 and 256 MiB caps (a million ids of 87 MiB, 12 million of 1 GiB)
    /// spilled before the cap refused them, and every search passed. A smaller set can still spill once built, when the
    /// search's sort and aggregation (spilling at the cap) take the query past the threshold (council r8): it keeps what
    /// the index skipped, and only its lookups slow.
    /// </summary>
    internal static long ExternalSetThreshold(long setBytes) => setBytes <= 0 ? 0 : Math.Max(setBytes / 2, setBytes - (16L << 20));

    /// <inheritdoc cref="ExternalSetSetting"/>
    internal const string ExternalSetBloomFilterSetting = "max_bytes_for_external_set_bloom_filter";

    /// <inheritdoc cref="ExternalSetSetting"/>
    internal const string ExternalSetCacheSetting = "max_bytes_for_external_set_cache";

    /// <summary>
    /// The setting that caps a query's threads (<c>max_threads</c>; by default one per core, shown as <c>auto(N)</c>).
    /// Read when the store opens (<see cref="ServerThreads"/>), and lowered for the reads that spill (see
    /// <see cref="SpillThreadCap"/>).
    /// </summary>
    internal const string ThreadsSetting = "max_threads";

    /// <summary>
    /// The threads a query of this user runs on, as its profile has it (<see cref="ThreadsSetting"/>: the server's cores
    /// by default), found when the store opens; 0 if unknown. Settable so tests set it: the streams a query runs, and so
    /// the files its spilled sort writes, follow the setting, not the cores, so a test can stand for a larger server.
    /// </summary>
    internal int ServerThreads { get; set; }

    /// <summary>
    /// The threads the reads that spill run on at most (<see cref="ClickHouseOptions.SpillThreads"/>): 0 for the rule of
    /// <see cref="SpillThreadCap"/>, otherwise that many.
    /// </summary>
    internal int SpillThreads { get; set; }

    /// <summary>The share of a spill limit each thread of a read that spills gets at least (64 MiB; #350).</summary>
    internal const long SpillBytesPerThread = 64L * 1024 * 1024;

    /// <summary>The fewest threads <see cref="SpillThreadCap"/> leaves a read that spills: four, as the docs' numbers were measured on.</summary>
    internal const int MinSpillThreads = 4;

    /// <summary>
    /// The most threads a read that spills at <paramref name="limit"/> runs on (#350): <see cref="SpillThreads"/> when
    /// set, otherwise as many as give each thread at least <see cref="SpillBytesPerThread"/> of the limit, but no fewer
    /// than <see cref="MinSpillThreads"/> (512 MiB: 8; 32 MiB: 4). A sort's limit is shared among the query's threads,
    /// each of which spills its own files, and merging them back holds a block and a read buffer per file (about 2 MiB
    /// with 1 MiB blocks): without a cap, more cores wrote more, smaller files at the same limit, and the query peaked
    /// higher. Spilling at 32 MiB on 16 cores, ClickHouse 25.8, ranking 250,000 operations with 2 KiB names peaked at
    /// 877 MiB in 256 sort files, and at 404 MiB in 64 on 4 threads; the service map over 1.2 million spans at 1,174 to
    /// 1,227 MiB, and at 663 to 667 (<c>ClickHouseSpillMemoryTests</c>). Fewer threads may take longer (the map took 1.2
    /// to 2.1 times as long), whether the read spills or not: the cap is sent with the limit, as whether a read will spill
    /// isn't known before it runs.
    /// </summary>
    internal int SpillThreadCap(long limit) =>
        SpillThreads > 0 ? SpillThreads : (int)Math.Max(MinSpillThreads, Math.Min(int.MaxValue, limit / SpillBytesPerThread));

    // The max_threads a read that spills at limit sends: its cap, where it has a limit (0: the server's settings decide)
    // and the user's queries would run on more threads (never more, and none where their threads are unknown).
    private int? ThreadsToSend(long limit) =>
        limit > 0 && SpillThreadCap(limit) is var cap && ServerThreads > cap ? cap : null;

    /// <summary>
    /// The settings that cap a query's memory: its own (<c>max_memory_usage</c>) and all of the user's queries' together
    /// (<c>max_memory_usage_for_user</c>); 0, none, by default. Read when the store opens (<see cref="QueryMemoryLimit"/>).
    /// </summary>
    internal const string QueryMemorySetting = "max_memory_usage";

    /// <inheritdoc cref="QueryMemorySetting"/>
    internal const string UserMemorySetting = "max_memory_usage_for_user";

    /// <summary>
    /// The server's memory limit, shared by all of its queries and caches (<c>max_server_memory_usage</c> in
    /// system.server_settings, which shows the limit in effect: 90% of the server's memory by default). Read when the
    /// store opens (<see cref="ServerMemoryLimit"/>).
    /// </summary>
    internal const string ServerMemorySetting = "max_server_memory_usage";

    /// <summary>
    /// The most memory one of this user's queries may use, as its profile has it, found when the store opens: the lower
    /// of <see cref="QueryMemorySetting"/> and <see cref="UserMemorySetting"/> set (the user's is shared with its other
    /// queries); 0 for none or unknown. Settable so tests set it.
    /// </summary>
    internal long QueryMemoryLimit { get; set; }

    /// <summary>
    /// The server's memory limit, found when the store opens: the lower of its <see cref="ServerMemorySetting"/> and nine
    /// tenths of its cgroup's memory (<see cref="CGroupMemory"/>), where each is known (<see cref="ServerLimit"/>); 0 if
    /// neither is (a user that may read neither). Settable so tests set it.
    /// </summary>
    internal long ServerMemoryLimit { get; set; }

    /// <summary>
    /// The metric that shows the memory of the server's cgroup (<c>CGroupMemoryTotal</c> in system.asynchronous_metrics):
    /// a container's memory limit (#357). ClickHouse 24.x in a memory-limited container may show its host's memory as its
    /// <see cref="ServerMemorySetting"/> (24.3 capped at 2 GiB showed 14.9 GB), so the store takes the lower of that and
    /// nine tenths of this, the share of its memory a server takes by default, as <see cref="ServerMemoryLimit"/>. Read
    /// when the store opens, in a read of its own: a release without it, a user that may not read it, or a read that
    /// fails or stalls leaves the setting as read.
    /// </summary>
    internal const string CGroupMemoryMetric = "CGroupMemoryTotal";

    /// <summary>
    /// The memory of the server's cgroup (<see cref="CGroupMemoryMetric"/>), found when the store opens; 0 if unknown.
    /// Settable so tests set it.
    /// </summary>
    internal long CGroupMemory { get; set; }

    /// <summary>
    /// The share of <see cref="ServerMemoryLimit"/> <see cref="BatchRoom"/> leaves key batches: the limit divided by this
    /// (#357). Settable so tests measure others.
    /// </summary>
    internal long ServerRoomDivisor { get; set; } = DefaultServerRoomDivisor;

    /// <inheritdoc cref="ServerRoomDivisor"/>
    internal const long DefaultServerRoomDivisor = 4;

    /// <summary>
    /// The server's memory limit from its <see cref="ServerMemorySetting"/> and its cgroup's memory
    /// (<see cref="CGroupMemoryMetric"/>), each 0 if unknown: the lower of the setting and nine tenths of the cgroup's
    /// memory, where they are known; 0 if neither is.
    /// </summary>
    internal static long ServerLimit(long serverMemory, long cgroupMemory) =>
        Lowest(serverMemory, cgroupMemory > 0 ? cgroupMemory / 10 * 9 + cgroupMemory % 10 * 9 / 10 : 0);

    /// <summary>
    /// How far a query may grow before key batches end, whatever <see cref="AggregationSpillGrowth"/>: half of
    /// <see cref="QueryMemoryLimit"/>, since an aggregation's memory grows in steps of up to as much again as it holds (a
    /// hash table doubles, an arena adds up to 128 MiB at a time), and <see cref="ServerMemoryLimit"/> over
    /// <see cref="ServerRoomDivisor"/> (a quarter), shared with every other query and cache (from 25.1 the server spills an
    /// aggregation itself at half the memory free, which batches mustn't pass); 0 for no cap known. Measured on ClickHouse
    /// 25.8 (4 cores), aggregating after a sort: 7,000 keys of 32 KiB at a 96 MiB limit under a 180 MiB
    /// <c>max_memory_usage</c> passed with the server's defaults (157 MiB) and failed at the cap with batches until twice
    /// the limit (council r2); so did 128 MiB under a 256 MiB cap once a hash table doubled past it, and 512 MiB under a
    /// 300 MB cap (council r3). On a server with 1 GiB (a 966 MB limit), 4,500 keys of 128 KiB at 512 MiB passed with the
    /// defaults (546 to 564 MiB) and failed with batches until twice the limit; until half the server's limit, 1 run of 2
    /// passed, until a quarter, 3 of 3.
    /// <para>
    /// The divisor (#357), measured at the default 512 MiB in containers of 4 cores (<c>ClickHouseSmallServerTests</c>,
    /// trace search unless named; each run from a server at rest, one data set at a time; a quarter, a third and half of
    /// the server's limit against no batches). A cell passes when every run finishes, with the result without batches, at
    /// a peak of at most 75% of the server's limit; "off" sends no batches (the room is under the limit). At 4 GiB, 5 runs
    /// a cell after one without batches; at 2 GiB, two passes of 5 runs of each, taking turns, the second starting each
    /// round one setting further on (and a later pass, below the table, with the harness as committed):
    /// </para>
    /// <list type="table">
    /// <listheader><term>Release, server, shape</term><description>No batches | ÷4 | ÷3 | ÷2</description></listheader>
    /// <item><term>25.8, 4 GiB, 4,500 keys of 128 KiB</term><description>878 MiB | 970 to 973 MiB | 1,853 to 1,857 MiB (÷3 and ÷2: until twice the limit), all passed</description></item>
    /// <item><term>25.8, 4 GiB, 3,500 keys of 128 KiB</term><description>1,146 MiB | 1,126 to 1,210 MiB at each, all passed</description></item>
    /// <item><term>25.8, 4 GiB, 10M spans</term><description>694 MiB in 8.8 s | 683 to 736 MiB in 3.3 to 4.8 s | 694 to 727 MiB in 3.0 to 3.5 s, all passed</description></item>
    /// <item><term>25.8, 4 GiB, operations ranking, 1M operations with 2 KiB names</term><description>704 MiB | 628 to 819 MiB | 625 to 651 MiB, all passed</description></item>
    /// <item><term>25.8, 4 GiB, service map, 10M spans</term><description>2,021 MiB in 40 s | 1,380 to 1,501 MiB in 21 to 25 s | 1,426 to 1,475 MiB, all passed</description></item>
    /// <item><term>25.8, 2 GiB, 4,500 keys of 128 KiB</term><description>1 run of 10 failed (241, the server's total), 839 to 885 MiB | off | 2 of 10 failed, 852 to 899 MiB | 1 of 10 failed, 966 to 974 MiB</description></item>
    /// <item><term>25.8, 2 GiB, 3,500 keys of 128 KiB</term><description>1 of 10 failed, 905 to 1,210 MiB | off | 1 of 10 failed, 999 to 1,210 MiB | 7 of 10 failed, 1,126 to 1,210 MiB</description></item>
    /// <item><term>25.8, 2 GiB, 10M spans</term><description>694 to 864 MiB in 6.4 to 16.8 s | off | 690 to 844 MiB in 3.0 to 4.2 s | 694 to 730 MiB in 3.1 to 3.8 s, all passed</description></item>
    /// <item><term>25.8, 2 GiB, operations ranking and service map</term><description>failed (241) without batches (19 runs of 20) and with them (every run)</description></item>
    /// <item><term>25.8, 1 GiB, every shape</term><description>not measured: the seeding inserts failed (241, at 920 MiB resident) | off | off | off</description></item>
    /// <item><term>24.8, 4 GiB, 4,500 keys of 128 KiB</term><description>1,434 MiB | 1,497 to 1,588 MiB | 1,501 to 1,588 MiB, all passed</description></item>
    /// <item><term>24.8, 4 GiB, 3,500 keys of 128 KiB</term><description>1,207 MiB | 1,123 to 1,207 MiB at each, all passed</description></item>
    /// <item><term>24.8, 4 GiB, 10M spans</term><description>2,203 MiB in 7.0 s | 2,246 to 2,354 MiB in 3.2 to 3.4 s | 2,241 to 2,355 MiB, all passed</description></item>
    /// <item><term>24.8, 4 GiB, service map, 10M spans</term><description>failed (241) | failed (241), then the server stopped answering | not measured</description></item>
    /// <item><term>24.8, 4 GiB, operations ranking</term><description>not measured (the server had stopped)</description></item>
    /// <item><term>24.8, 2 GiB, 4,500 keys of 128 KiB</term><description>1,470 MiB, 80% of the limit, past the bar | off | 3 of 5 failed (241), then the server stopped answering | not measured</description></item>
    /// <item><term>24.8, 2 GiB, the other shapes</term><description>not measured (the server had stopped) | off | not measured | not measured</description></item>
    /// <item><term>24.8, 1 GiB, 4,500 keys of 128 KiB</term><description>failed (241) | off | off | off; the other shapes not measured (a seeding failed, or the server stopped)</description></item>
    /// </list>
    /// <para>
    /// So the divisor stays 4, the rule's fallback: no share passed every cell. At 2 GiB a server with 25.8 is at the edge
    /// of its memory for wide keys with or without batches, a third no better than none (3 runs of 20 failed, against 2)
    /// and half worse (8 of 20). The ranking and the map fail there without batches too, so they tell the shares nothing
    /// (council r3). On the 10M-span search a third ran two to four times as fast as no batches, and nothing failed in
    /// those two passes; but a later pass at 2 GiB, 5 runs of each with the harness as committed (council r6), failed
    /// 1 run of 5 there with a third (241, the server's total), where no batches passed all 5 (6.3 to 24.6 s, 695 to 862
    /// MiB); on the wide keys it failed 1 of 5 at 3,500 with a third, and 1 at 4,500 and 2 at 3,500 with half, where no
    /// batches passed every run; the ranking and the map failed every run again. Three passes before those, each with one
    /// run without batches first, agreed (a third and half each failed runs of a wide-key search whose run without
    /// batches passed). At 1 GiB every divisor measured leaves no room (half of 921 MiB is under 512 MiB); there the
    /// seeding inserts themselves failed (241). 24.8 stopped
    /// answering mid-query (the connection closed) in its 4 GiB service map, with or without batches, and in its first
    /// 2 GiB search (4,500 keys: 1,470 MiB without batches, 80% of its limit), so most of its cells weren't measured;
    /// at 4 GiB its searches passed at every divisor (10M spans: 2,203 to 2,355 MiB). Two 10M-span searches at once at
    /// 2 GiB on 25.8 (reported, not gating): one or both failed (241) with no batches and with every share.
    /// </para>
    /// </summary>
    internal long BatchRoom => Lowest(QueryMemoryLimit / 2, ServerRoomDivisor > 0 ? ServerMemoryLimit / ServerRoomDivisor : 0);

    /// <summary>
    /// The spill limits (<see cref="ClickHouseOptions"/> names) whose key batches <see cref="BatchRoom"/> turns off, as
    /// found when the store opened: on a server whose aggregations spill by the query's memory
    /// (<see cref="SpillAggregationsByKeys"/>), a limit with no room above it (#357). Their queries run as before #321:
    /// on 25.8 with 2 GiB a 10M-span trace search took 6.4 to 16.8 s, against 3.0 to 4.2 s with batches until twice
    /// the limit. For the server's startup log, with <see cref="BatchesOnAtOrBelow"/>; empty where batches run, or
    /// aren't sent, or where no limit TellTail takes (at least <see cref="ClickHouseOptions.MinSpillBytes"/>) would turn
    /// them on; or where the user's settings weren't read, so the release may need no batches (26.9 and later; council
    /// r5).
    /// </summary>
    public IReadOnlyList<string> SpillLimitsWithoutBatches =>
        SpillAggregationsByKeys && ServerSpillingUnread is null && BatchesOnAtOrBelow >= ClickHouseOptions.MinSpillBytes
            ? [.. new (string Name, long Bytes)[]
                {
                    (nameof(ClickHouseOptions.TraceSpillBytes), TraceSpillBytes),
                    (nameof(ClickHouseOptions.ServicePerformanceSpillBytes), ServicePerformanceSpillBytes),
                    (nameof(ClickHouseOptions.ServiceMapSpillBytes), ServiceMapSpillBytes),
                }.Where(limit => limit.Bytes > 0 && !SendsBatches(limit.Bytes)).Select(limit => limit.Name)]
            : [];

    /// <summary>
    /// The spill limit at or below which key batches run, for the startup warning of
    /// <see cref="SpillLimitsWithoutBatches"/>: half of <see cref="BatchRoom"/> (the server's limit divided by twice
    /// <see cref="ServerRoomDivisor"/>, or a quarter of the user's cap where that is less), at or below which they run
    /// until twice the limit; where that is under <see cref="ClickHouseOptions.MinSpillBytes"/>, that least limit, if
    /// the room is above it (batches until the room, council r2); else 0, as with no cap known.
    /// </summary>
    public long BatchesOnAtOrBelow =>
        BatchRoom / BatchGrowth >= ClickHouseOptions.MinSpillBytes ? BatchRoom / BatchGrowth
        : BatchRoom > ClickHouseOptions.MinSpillBytes ? ClickHouseOptions.MinSpillBytes
        : 0;

    // How far batches run past their limit, as BatchesOnAtOrBelow counts it: AggregationSpillGrowth (2), at least 2.
    private long BatchGrowth => Math.Max(2, AggregationSpillGrowth);

    /// <summary>
    /// Whether the user's cap (half of <see cref="QueryMemoryLimit"/>) sets <see cref="BatchRoom"/> rather than the
    /// server's limit, so that the startup warning of <see cref="SpillLimitsWithoutBatches"/> names the one that leaves
    /// no room (council r2).
    /// </summary>
    public bool BatchRoomIsTheUsersCap =>
        QueryMemoryLimit > 0
        && (ServerRoomDivisor <= 0 || ServerMemoryLimit <= 0 || QueryMemoryLimit / 2 <= ServerMemoryLimit / ServerRoomDivisor);

    // The lower of two caps, 0 for none.
    private static long Lowest(long a, long b) => a > 0 && b > 0 ? Math.Min(a, b) : Math.Max(a, b);

    /// <summary>
    /// The settings that have an aggregation spill by its keys (<see cref="AggregationSpillKeys"/>): the key count, and
    /// the byte threshold at <see cref="AggregationSpillGrowth"/> times the query's limit (or <see cref="BatchRoom"/>, if
    /// less), so that the key count decides until the query has grown that far. They go together: the key count alone leaves the byte threshold at 50 MB, which
    /// the query's growth passes, and the byte threshold alone leaves the key count at 100,000. A server that rejects
    /// either gets the query again without both (<see cref="ReadSpillingSortAsync"/>).
    /// </summary>
    internal const string AggregationKeysSetting = "group_by_two_level_threshold";

    /// <inheritdoc cref="AggregationKeysSetting"/>
    internal const string AggregationBytesSetting = "group_by_two_level_threshold_bytes";

    /// <summary>
    /// The setting that runs what follows a window on its one stream (0; see <see cref="FirstCopies"/>). A server that
    /// rejects it gets the query again without it (<see cref="ReadSpillingSortAsync"/>): the same results, the aggregation
    /// after the window on several threads.
    /// </summary>
    internal const string AfterWindowThreadsSetting = "query_plan_enable_multithreading_after_window_functions";

    /// <summary>
    /// Whether the server keeps a LIMIT BY's first rows of sorted input as a stream (<see cref="LimitByInOrderSetting"/>
    /// on), found when the store opens. Then trace search keeps each span's first copy with LIMIT 1 BY over the sorted
    /// copies, as before (the waterfall always does); otherwise with a window over them that compares each copy with the
    /// one before it (#321). Settable so tests run both on any server.
    /// </summary>
    internal bool LimitByInOrder { get; set; }

    /// <summary>
    /// Whether the aggregations of the queries that spill (trace search, the ranked service performance lists, the
    /// service map) hold <see cref="AggregationSpillKeys"/> keys before they spill, on a server whose aggregations don't
    /// measure their own size (<see cref="AggregationMemoryTrackerSetting"/> unknown or off; found when the store opens),
    /// until the query has grown to <see cref="AggregationSpillGrowth"/> times its limit (or <see cref="BatchRoom"/>). Its
    /// trace search also runs the
    /// aggregation after the window that keeps the first copies on one thread, so it holds that many keys once, not once
    /// per thread. Settable so tests run both on any server.
    /// </summary>
    internal bool SpillAggregationsByKeys { get; set; } = true;

    // On a server whose aggregations don't measure their own size, has them spill by their keys (SpillAggregationsByKeys)
    // until the query has grown to AggregationSpillGrowth times its limit, or BatchRoom if that is less; none where that
    // is no further than the limit (the server's defaults, as before #321), nor without a limit (0: the server's settings
    // decide).
    private void AddAggregationSpill(Dictionary<string, object> settings, long limit)
    {
        if (!SpillAggregationsByKeys || limit <= 0 || !SendsBatches(limit))
        {
            return;
        }

        settings[AggregationKeysSetting] = AggregationSpillKeys;
        settings[AggregationBytesSetting] = BatchBytes(limit);
    }

    // The byte threshold of key batches at limit: AggregationSpillGrowth times it, or BatchRoom if that is less.
    private long BatchBytes(long limit)
    {
        var growth = AggregationSpillGrowth;
        var bytes = growth > 0 && limit > long.MaxValue / growth ? long.MaxValue : limit * growth;
        return BatchRoom is > 0 and var room ? Math.Min(bytes, room) : bytes;
    }

    // Whether key batches at limit have room above it (none where BatchRoom is no further: the server's defaults decide).
    private bool SendsBatches(long limit) => BatchRoom <= 0 || BatchBytes(limit) > limit;

    /// <summary>
    /// Finds whether the server keeps LIMIT BY's first rows of sorted input as a stream (<see cref="LimitByInOrder"/>) and
    /// whether its aggregations measure their own size (<see cref="SpillAggregationsByKeys"/>), and the most memory a query
    /// may use (<see cref="QueryMemoryLimit"/>), from its settings (as this user's profile has them, under the operator's
    /// <see cref="QuerySettings"/>, which may cap a read's memory or pick another profile); then, each on its own and
    /// whatever those came to, the server's memory limit (<see cref="ServerMemoryLimit"/>) and its cgroup's memory
    /// (<see cref="CGroupMemory"/>, of <see cref="CGroupMemoryMetric"/>: nine tenths of it caps the server's limit). Either
    /// is unknown to a user that may not read it, or if it fails, doesn't come within the deadline or finds it spent. A
    /// server that won't show its settings, doesn't answer within <see cref="ServerSpillingTimeout"/> or answers what
    /// can't be read gets the shapes that give the same results everywhere, with no cap of the user's known; a cancelled
    /// open is cancelled. Called when the store opens; internal for tests.
    /// </summary>
    internal async Task ReadServerSpillingAsync(CancellationToken cancellationToken)
    {
        var on = new HashSet<string>(StringComparer.Ordinal);
        long memory = 0;
        long serverMemory = 0;
        long cgroupMemory = 0;
        TimeSpan? executionTime = null;
        var threads = 0;
        string? unread = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ServerSpillingTimeout);
        try
        {
            // The driver reads the body with blocking reads, which only this reaches (ClickHouseHttp).
            ClickHouseHttp.ReadBodiesWith(deadline.Token);
            var parameters = new ClickHouseParameterCollection();
            parameters.AddParameter("limit_by", LimitByInOrderSetting);
            parameters.AddParameter("tracker", AggregationMemoryTrackerSetting);
            parameters.AddParameter("memory", QueryMemorySetting);
            parameters.AddParameter("user_memory", UserMemorySetting);
            parameters.AddParameter("execution_time", ExecutionTimeSetting);
            parameters.AddParameter("threads", ThreadsSetting);
            using var reader = await _client.ExecuteReaderAsync(
                "SELECT name, value FROM system.settings WHERE name IN ({limit_by:String}, {tracker:String}, {memory:String}, {user_memory:String}, {execution_time:String}, {threads:String})",
                parameters, new QueryOptions { CustomSettings = OperatorSettings() }, deadline.Token);
            while (await reader.ReadAsync(deadline.Token))
            {
                var (name, value) = (reader.GetString(0), reader.GetString(1));
                if (name is QueryMemorySetting or UserMemorySetting)
                {
                    memory = Lowest(memory, Bytes(value));
                }
                else if (name is ExecutionTimeSetting)
                {
                    executionTime = Seconds(value);
                }
                else if (name == ThreadsSetting)
                {
                    threads = Threads(value);
                }
                else if (value is "1" or "true")
                {
                    on.Add(name);
                }
            }
        }
        catch (Exception e)
        {
            // Such as a server that requires a grant to read system tables, a stalled answer (a store opening during
            // ingest, for a migration's dual writes, mustn't wait on it) or a body that can't be decoded: what runs
            // everywhere. A body read the open's own cancellation cut short fails as I/O: it ends the open all the same.
            cancellationToken.ThrowIfCancellationRequested();
            on.Clear();
            (memory, executionTime, threads) = (0, null, 0);
            unread = deadline.IsCancellationRequested
                ? string.Create(CultureInfo.InvariantCulture, $"no answer within {ServerSpillingTimeout.TotalSeconds:0.#} s")
                : $"{e.GetType().Name}: {e.Message.Split('\n')[0].Trim()}";
        }

        // The server's limit and its cgroup's memory, each on its own (council r3, r4): whatever the user's settings came
        // to, while the deadline lasts. A user that may not read one (select_from_system_db_requires_grant), or an
        // answer that stalls past what is left of the deadline (behind a load balancer, another server) or can't be
        // decoded, leaves it unknown; a cancelled open is cancelled (a body read it cut short fails as I/O).
        if (!deadline.IsCancellationRequested)
        {
            try
            {
                var server = new ClickHouseParameterCollection();
                server.AddParameter("server_memory", ServerMemorySetting);
                using var serverReader = await _client.ExecuteReaderAsync(
                    "SELECT name, value FROM system.server_settings WHERE name = {server_memory:String}", server, null, deadline.Token);
                var read = 0L;
                while (await serverReader.ReadAsync(deadline.Token))
                {
                    read = Bytes(serverReader.GetString(1));
                }

                serverMemory = read;
            }
            catch (Exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        if (!deadline.IsCancellationRequested)
        {
            try
            {
                var metric = new ClickHouseParameterCollection();
                metric.AddParameter("cgroup", CGroupMemoryMetric);
                using var metricReader = await _client.ExecuteReaderAsync(
                    "SELECT toString(value) FROM system.asynchronous_metrics WHERE metric = {cgroup:String}", metric, null, deadline.Token);
                var read = 0L;
                while (await metricReader.ReadAsync(deadline.Token))
                {
                    read = WholeBytes(metricReader.GetString(0));
                }

                // Only an answer read to its end: one that stalls after its row is no answer (council r2).
                cgroupMemory = read;
            }
            catch (Exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        LimitByInOrder = on.Contains(LimitByInOrderSetting);
        SpillAggregationsByKeys = !on.Contains(AggregationMemoryTrackerSetting);
        (QueryMemoryLimit, ServerMemoryLimit, CGroupMemory, ServerThreads) = (memory, ServerLimit(serverMemory, cgroupMemory), cgroupMemory, threads);
        QueryExecutionTimeLimit = executionTime;
        ServerSpillingUnread = unread;
    }

    internal const string ExecutionTimeSetting = "max_execution_time";

    /// <summary>
    /// The <c>max_execution_time</c> reads run under, as found when the store opened (from the user's profile, the
    /// connection string or <see cref="ClickHouseOptions.QuerySettings"/>); null for none or unknown. For the message of
    /// a read ClickHouse stops at it.
    /// </summary>
    internal TimeSpan? QueryExecutionTimeLimit { get; private set; }

    // A seconds setting's value (a number, maybe with a fraction) as a limit: null for 0 (none) or not a number.
    private static TimeSpan? Seconds(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and < 1e9
            ? TimeSpan.FromSeconds(seconds)
            : null;

    // max_threads as system.settings shows it: a number, or auto(N) when it follows the cores (quoted, 'auto(N)', on some
    // releases); 0 (unknown) for anything else, or more than an int holds.
    private static int Threads(string value) =>
        ThreadCount().Match(value) is { Success: true } match
            && int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var threads)
                ? threads
                : 0;

    [GeneratedRegex(@"^'?(?:auto\()?([0-9]+)\)?'?$", RegexOptions.CultureInvariant)]
    private static partial Regex ThreadCount();

    // A metric's value (a Float64, as text) as whole bytes: 0 (unknown) for less than a byte, more than a long holds, or not
    // a number.
    private static long WholeBytes(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var bytes) && bytes is >= 1 and < 9e18
            ? (long)bytes
            : 0;

    // A memory setting's value (bytes, a UInt64) as a cap: 0 (none) for 0, more than a long holds, or not a number of bytes.
    private static long Bytes(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) ? bytes : 0;

    /// <summary>
    /// Why the server's settings couldn't be read when the store opened (then its queries take the shapes that run
    /// everywhere: <see cref="ServerSpilling"/>), or null if they were; for the server's startup log.
    /// </summary>
    public string? ServerSpillingUnread { get; private set; }

    /// <summary>
    /// How the store's heavy queries spill on its server, as found when it opened: how trace search keeps first copies,
    /// whether aggregations spill in key batches, the memory caps known and the threads a query runs on. For the server's
    /// startup log.
    /// </summary>
    public string ServerSpilling => string.Create(CultureInfo.InvariantCulture,
        $"trace search keeps first copies with {(LimitByInOrder ? "LIMIT 1 BY" : "a window")}; aggregations spill " +
        $"{(SpillAggregationsByKeys ? "in key batches" : "by the server's settings")}; query memory cap " +
        $"{(QueryMemoryLimit > 0 ? QueryMemoryLimit.ToString(CultureInfo.InvariantCulture) : "none")}; server memory " +
        $"limit {(ServerMemoryLimit > 0 ? ServerMemoryLimit.ToString(CultureInfo.InvariantCulture) : "unknown")}; cgroup " +
        $"memory {(CGroupMemory > 0 ? CGroupMemory.ToString(CultureInfo.InvariantCulture) : "unknown")}; query " +
        $"threads {(ServerThreads > 0 ? ServerThreads.ToString(CultureInfo.InvariantCulture) : "unknown")}");

    /// <summary>
    /// The spill limits (<see cref="ClickHouseOptions"/> names) at or above the most memory a query may use, as found when
    /// the store opened (the lower of <see cref="QueryMemoryLimit"/> and <see cref="ServerMemoryLimit"/>): their queries
    /// reach it before they spill, and fail. For the server's startup log; empty with no cap known.
    /// </summary>
    public IReadOnlyList<string> SpillLimitsPastCap =>
        Lowest(QueryMemoryLimit, ServerMemoryLimit) is > 0 and var cap
            ? [.. new (string Name, long Bytes)[]
                {
                    (nameof(ClickHouseOptions.TraceSpillBytes), TraceSpillBytes),
                    (nameof(ClickHouseOptions.ServicePerformanceSpillBytes), ServicePerformanceSpillBytes),
                    (nameof(ClickHouseOptions.ServiceMapSpillBytes), ServiceMapSpillBytes),
                }.Where(limit => limit.Bytes >= cap).Select(limit => limit.Name)]
            : [];

    /// <summary>How long <see cref="ReadServerSpillingAsync"/> waits for the server's settings. Settable for tests.</summary>
    internal TimeSpan ServerSpillingTimeout { get; set; } = TimeSpan.FromSeconds(10);

    // The server errors that reject a query's setting, when they name it: UNKNOWN_SETTING (a server before 24.12 or 24.5),
    // SETTING_CONSTRAINT_VIOLATION (a profile's const or readonly, min, max or disallowed values) and READONLY (a readonly
    // user, or a profile that doesn't let this source set it; a readonly user whose profile makes the query's other
    // settings changeable in readonly mode is rejected for these alone, and the query runs without them).
    private static readonly int[] SettingRejections = [115, 452, 164];

    // An UNKNOWN_SETTING error ends with the settings its name is close to ("Maybe you meant [...]"), which may name one
    // of these when the unknown setting is another.
    private const string SettingHint = "Maybe you meant";

    // Whether the server takes each setting, for every query that sends it: whether it does depends on the server and
    // its profile, not on the query.
    private readonly SpillSetting _sortRatio = new(SortRatioSetting, SortRatioName());
    private readonly SpillSetting _sortBlocks = new(SortBlockSetting, SortBlockName());
    private readonly SpillSetting _oldAnalyzer = new(OldAnalyzerSetting, OldAnalyzerName());
    private readonly SpillSetting _sharedSnapshot = new(SharedSnapshotSetting, SharedSnapshotName());
    private readonly SpillSetting _threads = new(ThreadsSetting, ThreadsName());
    private readonly SpillSetting _candidateSet = new(CandidateSetSetting, CandidateSetName(), CandidateSetOverflowSetting);
    private readonly SpillSetting _externalSet = new(ExternalSetSetting, ExternalSetName(), ExternalSetBloomFilterSetting, ExternalSetCacheSetting);

    // The settings of the shapes #321 picks for the server, which a query sets among its own (AddAggregationSpill,
    // AddFirstCopySettings, and the tests' AddTwoLevelAggregation): ReadSpillingSortAsync sends each group with the same
    // fallback.
    private readonly SpillSetting[] _shapeSettings =
    [
        new(AggregationKeysSetting, AggregationBatchesName(), AggregationBytesSetting),
        new(AfterWindowThreadsSetting, AfterWindowThreadsName()),
    ];

    /// <summary>Tests: the clock (its monotonic timestamps) that times <see cref="SpillSettingsRetryAfter"/>.</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>
    /// Tests: makes the service map's, service performance's, the trace reads', the metric queries' and the flame graphs'
    /// aggregations two-level whatever their size. ClickHouse spills only a two-level aggregation, which a few rows never
    /// become, so the spill settings alone don't spill them.
    /// </summary>
    internal bool ForceTwoLevelAggregation { get; set; }

    // The settings that make an aggregation two-level from its first key when ForceTwoLevelAggregation is set.
    private void AddTwoLevelAggregation(Dictionary<string, object> settings)
    {
        if (ForceTwoLevelAggregation)
        {
            settings[AggregationKeysSetting] = 1;
            settings[AggregationBytesSetting] = 1;
        }
    }

    /// <summary>
    /// Reads a query whose sorts spill to disk at <c>max_bytes_before_external_sort</c> (in <paramref name="settings"/>),
    /// divided across the query's streams. From ClickHouse 24.12 a sort also waits until the query uses a share of the
    /// memory free when it starts (max_bytes_ratio_before_external_sort: 0 in 24.12, half from 25.1), which on a large
    /// server can come after max_memory_usage: <see cref="SortRatioSetting"/> at 0 turns that wait off, so the byte limit
    /// alone decides, as before 24.12. It applies to every sort of the query, and so, with
    /// <paramref name="smallSortBlocks"/>, do blocks of <see cref="SpilledSortBlockBytes"/>
    /// (<see cref="SortBlockSetting"/>; none when it is 0) for a sort that spills. A server that rejects either setting gets the query
    /// again without that one, and the queries leave it out for <see cref="SpillSettingsRetryAfter"/>; then one query tries
    /// it again. (An aggregation spills at the lower of its byte limit and that ratio's, so it needs no such setting.) With
    /// <paramref name="oldAnalyzer"/>, the query also asks for ClickHouse's old analyzer (<see cref="OldAnalyzerSetting"/>),
    /// with the same fallback, and with <paramref name="sharedSnapshot"/> for one snapshot of each table it reads
    /// (<see cref="SharedSnapshotSetting"/>). A query whose sorts aren't to spill by bytes (<paramref name="sortByBytes"/>
    /// false: no limit of TellTail's, so the server's own settings decide) doesn't send the ratio. The settings of the
    /// shapes #321 picks for the server that <paramref name="settings"/> holds (<see cref="AggregationKeysSetting"/> with
    /// <see cref="AggregationBytesSetting"/>, and <see cref="AfterWindowThreadsSetting"/>) are sent with the same fallback,
    /// the first two as one: a settings profile may forbid changing them. A read that spills at
    /// <paramref name="threadsFor"/> (its spill limit; 0 for none) runs on at most <see cref="SpillThreadCap"/> threads
    /// where the user's queries would run on more (<see cref="ThreadsSetting"/>), with the same fallback. A read whose IN
    /// set is capped (<paramref name="setBytes"/> above 0) sends <see cref="CandidateSetSetting"/> at it, and one whose IN
    /// set may spill (<paramref name="externalSetBytes"/> above 0) sends <see cref="ExternalSetSetting"/> at it with its
    /// Bloom filter's and cache's budgets at <paramref name="externalSetBudget"/> each (at least a byte), with the same
    /// fallback. Each query sent is announced to <paramref name="sending"/> (its id and settings) first.
    /// </summary>
    private async Task<T> ReadSpillingSortAsync<T>(
        string sql, ClickHouseParameterCollection parameters, Func<DbDataReader, Task<T>> read,
        Dictionary<string, object> settings, bool smallSortBlocks, CancellationToken cancellationToken,
        bool oldAnalyzer = false, Action<string, IReadOnlyDictionary<string, object>>? sending = null,
        bool sortByBytes = true, bool sharedSnapshot = false, long threadsFor = 0, long setBytes = 0, long externalSetBytes = 0,
        long externalSetBudget = 0)
    {
        // The settings this query sends that a server may reject, each with its values and the state it saw (see
        // SpillSetting.ToSend); the rest are always sent.
        var optional = new List<(SpillSetting Setting, (string Name, object Value)[] Values, long Seen)>(8);
        var always = new Dictionary<string, object>(settings);
        if (sortByBytes && _sortRatio.ToSend(Time) is { } ratio)
        {
            optional.Add((_sortRatio, [(SortRatioSetting, 0)], ratio));
        }

        if (sharedSnapshot && _sharedSnapshot.ToSend(Time) is { } snapshot)
        {
            optional.Add((_sharedSnapshot, [(SharedSnapshotSetting, 1)], snapshot));
        }

        if (smallSortBlocks && SpilledSortBlockBytes > 0 && _sortBlocks.ToSend(Time) is { } blocks)
        {
            optional.Add((_sortBlocks, [(SortBlockSetting, SpilledSortBlockBytes)], blocks));
        }

        if (oldAnalyzer && _oldAnalyzer.ToSend(Time) is { } analyzer)
        {
            optional.Add((_oldAnalyzer, [(OldAnalyzerSetting, 0)], analyzer));
        }

        if (ThreadsToSend(threadsFor) is { } cap && _threads.ToSend(Time) is { } threads)
        {
            optional.Add((_threads, [(ThreadsSetting, cap)], threads));
        }

        if (setBytes > 0 && _candidateSet.ToSend(Time) is { } set)
        {
            optional.Add((_candidateSet, [(CandidateSetSetting, setBytes), (CandidateSetOverflowSetting, "throw")], set));
        }

        if (externalSetBytes > 0 && _externalSet.ToSend(Time) is { } external)
        {
            // A budget of 0 would turn the filter or the cache off: at least a byte (tests spill an uncapped set).
            var budget = Math.Max(externalSetBudget, 1);
            optional.Add((_externalSet,
                [(ExternalSetSetting, externalSetBytes), (ExternalSetBloomFilterSetting, budget), (ExternalSetCacheSetting, budget)], external));
        }

        foreach (var shape in _shapeSettings)
        {
            (string Name, object Value)[] values = [.. shape.Names.Where(always.ContainsKey).Select(name => (name, always[name]))];
            foreach (var (name, _) in values)
            {
                always.Remove(name);
            }

            if (values.Length > 0 && shape.ToSend(Time) is { } seen)
            {
                optional.Add((shape, values, seen));
            }
        }

        while (true)
        {
            var sent = new Dictionary<string, object>(always);
            foreach (var (_, values, _) in optional)
            {
                foreach (var (name, value) in values)
                {
                    sent[name] = value;
                }
            }

            var settled = false;
            var rejected = -1;
            try
            {
                var id = Guid.NewGuid().ToString();
                sending?.Invoke(id, sent);
                var result = await ReadAsync(sql, parameters, read, cancellationToken, id, sent);
                settled = true;
                foreach (var (setting, _, seen) in optional)
                {
                    setting.Taken(seen);
                }

                return result;
            }
            catch (ClickHouseServerException e) when ((rejected = Rejected(e, optional)) >= 0)
            {
                // Without the ratio a sort spills only once the query also uses that share of the memory free when it
                // starts (or, before 24.12, at its byte limit alone); without the block size it merges its files back in
                // default blocks. The rejected query sent no rows.
                settled = true;
            }
            finally
            {
                // A probe that failed otherwise (or was cancelled) tells nothing: the next query tries again.
                if (!settled)
                {
                    foreach (var (setting, _, seen) in optional)
                    {
                        setting.Unsettled(seen, Time);
                    }
                }
            }

            // Run again without it (any other still sent, and still a probe if it was one).
            optional[rejected].Setting.Rejected(Time);
            optional.RemoveAt(rejected);

            // Not run again once cancelled (nor a kill sent for a query that never started). The others' probes got no
            // answer, so the next query tries them, as after any other failure (council r1, #414).
            if (cancellationToken.IsCancellationRequested)
            {
                foreach (var (setting, _, seen) in optional)
                {
                    setting.Unsettled(seen, Time);
                }

                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    // Which of the settings sent a rejection names (itself, not a setting whose name starts with it, before any hint), or
    // -1 for none.
    private static int Rejected(ClickHouseServerException e, List<(SpillSetting Setting, (string Name, object Value)[] Values, long Seen)> sending) =>
        sending.FindIndex(s => Rejects(e, s.Setting.Pattern));

    /// <summary>
    /// Tests: whether <paramref name="e"/> is a server's refusal of <see cref="OldAnalyzerSetting"/>, which the trace search
    /// then runs again without (checked against a real server's answer).
    /// </summary>
    internal static bool RejectsOldAnalyzer(ClickHouseServerException e) => Rejects(e, OldAnalyzerName());

    // Whether e is a rejection of the setting named by pattern (itself, before any hint).
    private static bool Rejects(ClickHouseServerException e, Regex pattern)
    {
        if (!SettingRejections.Contains(e.ErrorCode))
        {
            return false;
        }

        var message = e.Message;
        var hint = message.IndexOf(SettingHint, StringComparison.Ordinal);
        return pattern.IsMatch(hint < 0 ? message : message[..hint]);
    }

    [GeneratedRegex($"(?<![A-Za-z0-9_]){SortRatioSetting}(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex SortRatioName();

    [GeneratedRegex($"(?<![A-Za-z0-9_]){SortBlockSetting}(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex SortBlockName();

    [GeneratedRegex($"(?<![A-Za-z0-9_]){SharedSnapshotSetting}(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex SharedSnapshotName();

    [GeneratedRegex($"(?<![A-Za-z0-9_]){ThreadsSetting}(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex ThreadsName();

    // Either of the settings that cap the candidate trace ids' set.
    [GeneratedRegex($"(?<![A-Za-z0-9_])(?:{CandidateSetSetting}|{CandidateSetOverflowSetting})(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex CandidateSetName();

    // Any of the settings that spill the candidate trace ids' set.
    [GeneratedRegex($"(?<![A-Za-z0-9_])(?:{ExternalSetSetting}|{ExternalSetBloomFilterSetting}|{ExternalSetCacheSetting})(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex ExternalSetName();

    // Either of the settings that have an aggregation spill by its keys.
    [GeneratedRegex($"(?<![A-Za-z0-9_]){AggregationKeysSetting}(?:_bytes)?(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex AggregationBatchesName();

    [GeneratedRegex($"(?<![A-Za-z0-9_]){AfterWindowThreadsSetting}(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex AfterWindowThreadsName();

    // The old analyzer's setting under either of its names (enable_analyzer from ClickHouse 24.7).
    [GeneratedRegex($"(?<![A-Za-z0-9_])(?:{OldAnalyzerSetting}|enable_analyzer)(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex OldAnalyzerName();

    /// <summary>
    /// Whether the server takes a setting the queries send: <see cref="NeverRejected"/> while it does (every query sends
    /// it); otherwise when (the clock's monotonic timestamp) the server last rejected it, or when the one query trying it
    /// again (the probe) claimed that: the others leave it out until the probe settles. A monotonic timestamp: a wall
    /// clock set back would leave the setting out for as much longer.
    /// </summary>
    private sealed class SpillSetting(string name, Regex named, params string[] with)
    {
        public const long NeverRejected = long.MinValue;

        private long _rejectedAt = NeverRejected;

        // Its name, and those of the settings sent and left out with it.
        public string[] Names { get; } = [name, .. with];

        // Matches its name (or one of them) in an error message.
        public Regex Pattern => named;

        // Whether a query sends it: null to leave it out, else the state it saw, NeverRejected or, for the one query that
        // claimed the probe once the retry time passed, the timestamp it claimed it at.
        public long? ToSend(TimeProvider time)
        {
            var rejectedAt = Interlocked.Read(ref _rejectedAt);
            if (rejectedAt == NeverRejected)
            {
                return NeverRejected;
            }

            if (time.GetElapsedTime(rejectedAt) < SpillSettingsRetryAfter)
            {
                return null;
            }

            // Claimed by moving the timestamp to now: the other queries leave it out until this probe settles (or for
            // the retry time, should it never do so).
            var claimed = time.GetTimestamp();
            if (claimed == NeverRejected)
            {
                claimed++;
            }

            return Interlocked.CompareExchange(ref _rejectedAt, claimed, rejectedAt) == rejectedAt ? claimed : null;
        }

        // The query that sent it (having seen seen) ran: a probe's, the server takes it now.
        public void Taken(long seen)
        {
            if (seen != NeverRejected)
            {
                Interlocked.CompareExchange(ref _rejectedAt, NeverRejected, seen);
            }
        }

        // The server rejected it: left out for the retry time.
        public void Rejected(TimeProvider time) => Interlocked.Exchange(ref _rejectedAt, time.GetTimestamp());

        // The query that sent it failed otherwise, or was cancelled: a probe's leaves the next query to try (a rejection
        // time whose retry time has passed).
        public void Unsettled(long seen, TimeProvider time)
        {
            if (seen != NeverRejected)
            {
                var retryNow = time.GetTimestamp() - (long)(SpillSettingsRetryAfter.TotalSeconds * time.TimestampFrequency) - 1;
                Interlocked.CompareExchange(ref _rejectedAt, retryNow, seen);
            }
        }
    }
}
