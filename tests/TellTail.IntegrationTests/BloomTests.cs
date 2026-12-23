using System.Text;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Query;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Token bloom sidecars in the embedded store: text searches skip segments that cannot match, never one that can
/// (random Unicode text, compared with a plain scan), and missing or corrupt sidecars only cost a scan.
/// Compaction and retention keeping sidecars in step with segments: <see cref="CompactionTests"/>, <see cref="RetentionStoreTests"/>.
/// </summary>
public sealed class BloomTests : IDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-03T10:00:00Z");

    // Code points whose case mapping is unusual: Turkish dotted/dotless i, sharp s and its capital, final sigma, Kelvin
    // and Ohm signs, titlecase digraphs, ligatures, Cherokee, Georgian Mtavruli, astral (Deseret, emoji), combining marks.
    private static readonly string[] Alphabet =
    [
        "a", "A", "b", "B", "k", "K", "s", "S", "i", "I", "z", "0", "9", " ", "-", "_", "%", ".", "/",
        "İ", "ı", "ß", "ẞ", "Σ", "σ", "ς", "Ο", "ο", "Δ", "δ", "K", "Ω", "ω", "ǅ", "ǆ", "Ǆ", "ǈ", "ﬀ", "ﬓ", "ŉ",
        "Ꭰ", "ꭰ", "Ა", "ა", "Ж", "ж", "Ё", "ё", "日", "本", "😀", "～", "€", "é", "É", "𐐀", "𐐨", " ",
    ];

    // Spellings the store lower-cases alike (İ, I and i all become i; the Kelvin sign becomes k): a term may use any.
    private static readonly string[][] SameLowerCase =
    [
        ["a", "A"], ["b", "B"], ["k", "K", "K"], ["s", "S"], ["i", "I", "İ"], ["ß", "ẞ"], ["σ", "Σ"], ["ο", "Ο"], ["δ", "Δ"],
        ["ω", "Ω", "Ω"], ["ǆ", "ǅ", "Ǆ"], ["Ꭰ", "ꭰ"], ["Ა", "ა"], ["ж", "Ж"], ["ё", "Ё"], ["𐐀", "𐐨"],
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-bloom-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public void The_recent_gram_cache_only_skips_a_hash_it_holds()
    {
        var recent = new RecentGrams();
        const ulong A = 0x0123_4567_89ab_cdefUL;
        const ulong SameSlot = 0x0123_4000_0000_0001UL; // same top bits: the same slot as A

        Assert.True(recent.Add(A));
        Assert.False(recent.Add(A));
        Assert.True(recent.Add(SameSlot));
        Assert.True(recent.Add(A)); // evicted by SameSlot, so added again
        // 0 is what an empty slot holds: never taken as seen.
        Assert.True(recent.Add(0));
        Assert.True(recent.Add(0));
    }

    [Fact]
    public async Task A_sidecar_built_through_the_recent_gram_cache_holds_every_gram()
    {
        // Many messages sharing most grams (the cache skips repeats), plus random ids (cache misses and evictions).
        var random = new Random(7);
        var messages = Enumerable.Range(0, 5_000)
            .Select(i => $"order {i % 37} for customer {random.Next(1000)} took {random.NextDouble():0.0000} ms {Guid.NewGuid():N}")
            .ToList();
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, T0, [.. messages]);

        foreach (var message in messages.Where((_, i) => i % 97 == 0))
        {
            var term = message[^32..];
            var found = await store.SearchAsync(new EventSearch { Filter = TqlParser.Parse($"'{term}'") }, Ct);
            Assert.Equal(message, Assert.Single(found).Message);
        }

        Assert.Equal(0, store.SegmentsSkippedByBloom);
    }

    [Fact]
    public async Task Text_search_skips_segments_whose_sidecar_rules_the_term_out()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var declined = await Seal(store, T0, "Payment DECLINED for order 7", "Payment declined for order 8");
        var cache = await Seal(store, T0.AddHours(1), "Cache warmed");
        var timeout = await Seal(store, T0.AddHours(2), "Timeout after 30s");
        Assert.All([declined, cache, timeout], s => Assert.True(File.Exists(Path.Combine(_dataPath, s.Bloom!))));

        // Prove the skips: the other segments' files are gone, so reading them would fail.
        File.Delete(Path.Combine(_dataPath, cache.Path));
        File.Delete(Path.Combine(_dataPath, timeout.Path));

        Assert.Equal(2, (await Search(store, "'declined'")).Count);
        Assert.Single(await Search(store, "'payment declined' and @Message ci_contains 'order 7'"));
        Assert.Equal(2, (await Search(store, "'declined' or 'no such text'")).Count);
        Assert.Empty(await Search(store, "'no such text'"));
        var count = await store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select count(*) where 'DECLINED'") }, Ct);
        Assert.Equal(2.0, count.Rows[0][0]);
        Assert.Equal(11, store.SegmentsSkippedByBloom);

        // A page the hot table fills never reaches the segments, nor their sidecars.
        await store.AppendAsync([Event(T0.AddHours(3), "Payment declined again")], Ct);
        var tail = await store.SearchAsync(new EventSearch { Filter = TqlParser.Parse("'declined'"), Limit = 1 }, Ct);
        Assert.Equal("Payment declined again", Assert.Single(tail).Message);
        Assert.Equal(11, store.SegmentsSkippedByBloom);

        // Terms that can't rule a segment out read every segment: too short for a gram, negated, case-sensitive like.
        foreach (var filter in new[] { "'dec'", "not 'declined'", "@Message like '%declined%'", "'declined' or @Level = 'Error'" })
        {
            await Assert.ThrowsAnyAsync<Exception>(() => Search(store, filter));
        }
    }

    [Fact]
    public async Task Word_search_skips_segments_whose_sidecar_rules_its_words_out()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, T0, "Payment DECLINED for order 7", "card-declined by issuer");
        var cache = await Seal(store, T0.AddHours(1), "Cache warmed");
        var timeout = await Seal(store, T0.AddHours(2), "Timeout after 30s");
        File.Delete(Path.Combine(_dataPath, cache.Path));
        File.Delete(Path.Combine(_dataPath, timeout.Path));

        // Each word of 4 characters or more of each term (not fuzzy), the prefix too, must be in a segment's messages.
        Assert.Equal(2, (await Search(store, "@Message search 'declined'")).Count);
        Assert.Single(await Search(store, "@Message search '\"payment declined\" 7'"));
        Assert.Single(await Search(store, "@Message search 'CARD-DECLINED issu*'"));
        Assert.Single(await Search(store, "@Message search 'declined~ order'"));
        Assert.Equal(2, (await Search(store, "@Message search 'decl*' or @Message ci_contains 'no such text'")).Count);
        Assert.Empty(await Search(store, "@Message search 'nosuchword'"));
        Assert.Equal((5 * 2) + 3, store.SegmentsSkippedByBloom);

        // What can't rule a segment out reads every segment: a fuzzy word alone, words under 4 characters, not, a
        // search of another property.
        foreach (var filter in new[] { "@Message search 'declined~'", "@Message search 'dec*'", "not @Message search 'declined'", "Note search 'declined'" })
        {
            await Assert.ThrowsAnyAsync<Exception>(() => Search(store, filter));
        }
    }

    [Fact]
    public async Task Where_stages_before_stats_skip_segments_like_the_filter()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, T0, "Payment DECLINED for order 7", "Payment declined for order 8");
        var cache = await Seal(store, T0.AddHours(1), "Cache warmed");
        var timeout = await Seal(store, T0.AddHours(2), "Timeout after 30s");
        File.Delete(Path.Combine(_dataPath, cache.Path));
        File.Delete(Path.Combine(_dataPath, timeout.Path));

        // ANDed with the filter (and each other), the where stages pick the events, so their searches rule segments out
        // as the filter's do: in any stage before stats, after eval, beside conditions on fields, without stats.
        Assert.Equal(2.0, await Count(store, "| where 'declined' | stats count(*)"));
        Assert.Equal(2.0, await Count(store, "| where @Message search 'declined' | stats count(*)"));
        Assert.Equal(1.0, await Count(store, "@Level = 'Information' | where @Message ci_contains 'payment' | eval n = 1 | where 'order 7' and n = 1 | stats count(*)"));
        Assert.Equal(2.0, await Count(store, "| where 'declined' or @Message search 'no such text' | stats count(*) by @Level | fields count(*)"));
        Assert.Equal(2, (await Aggregate(store, "| where 'declined' | fields @Message")).Rows.Count);
        Assert.Equal(5 * 2, store.SegmentsSkippedByBloom);

        // What can't rule a segment out reads every segment, as in the filter: so it fails on a deleted file.
        foreach (var query in new[] { "| where not 'declined' | stats count(*)", "| where 'declined' or @Level = 'Error' | stats count(*)" })
        {
            var parsed = TqlParser.ParseAggregate(query);
            var error = await Assert.ThrowsAnyAsync<Exception>(() => store.AggregateAsync(new EventAggregation { Query = parsed }, Ct));
            Assert.True(
                new[] { cache, timeout }.Any(s => error.ToString().Contains(Path.GetFileNameWithoutExtension(s.Path), StringComparison.Ordinal)),
                $"{query}: {error}");
        }

        Assert.Equal(5 * 2, store.SegmentsSkippedByBloom);
    }

    [Fact]
    public async Task Conditions_on_fields_never_skip_a_segment()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, T0, "Payment declined for order 7");
        await Seal(store, T0.AddHours(1), "Cache warmed");
        await Seal(store, T0.AddHours(2), "Timeout after 30s");
        var lookups = new QueryLookups().Add("levels", ["level", "note"], [["Information", "declined everywhere"]]);

        // A field (of eval, parse or lookup) holds what it is defined as, not @Message, even under a name like its own or
        // defined again after one made of @Message: a search of it says nothing of the segments' messages.
        (string Query, double Count)[] queries =
        [
            ("| eval Message = 'declined' | where Message ci_contains 'declined' | stats count(*)", 3),
            ("| eval m = @Message | eval m = 'card declined' | where m search 'declined' | stats count(*)", 3),
            ("| eval m = @Message | where m ci_contains 'cache' | stats count(*)", 1),
            (@"| parse @Message '^(\w+)' as first | where first ci_contains 'timeout' | stats count(*)", 1),
            ("| lookup levels on level = @Level | where note ci_contains 'declined' | stats count(*)", 3),
            ("| lookup levels on level = @Level | where 'no such text' or note search 'declined' | stats count(*)", 3),
        ];

        foreach (var (query, count) in queries)
        {
            store.Bloom = new BloomOptions { Enabled = false };
            Assert.Equal(count, await Count(store, query, lookups));
            store.Bloom = new BloomOptions();
            Assert.Equal(count, await Count(store, query, lookups));
        }

        Assert.Equal(0, store.SegmentsSkippedByBloom);

        // Beside a search of @Message, a condition on a field neither rules out nor keeps a segment.
        Assert.Equal(1.0, await Count(store, "| lookup levels on level = @Level | where note ci_contains 'declined' and 'cache' | stats count(*)", lookups));
        Assert.Equal(2, store.SegmentsSkippedByBloom);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public async Task Word_search_never_skips_a_segment_holding_a_match(int seed)
    {
        var rng = new Random(seed);
        using var store = DuckDbEventStore.Open(_dataPath);
        var messages = new List<string>();
        for (var segment = 0; segment < 8; segment++)
        {
            var batch = Enumerable.Range(0, 100).Select(_ => RandomText(rng, rng.Next(0, 24))).ToArray();
            messages.AddRange(batch);
            await Seal(store, T0.AddHours(segment), batch);
        }

        var filters = new List<string>();
        while (filters.Count < 150)
        {
            var text = rng.Next(4) == 0 ? RandomText(rng, rng.Next(1, 9)) : ChangeCase(rng, Substring(rng, messages[rng.Next(messages.Count)]));
            var term = rng.Next(3) switch { 0 => $"\"{text.Replace("\"", "", StringComparison.Ordinal)}\"", 1 => text + "*", _ => text };
            var filter = $"@Message search '{term.Replace("'", "''", StringComparison.Ordinal)}'";
            try
            {
                _ = TqlParser.Parse(filter);
                filters.Add(filter);
            }
            catch (TqlException)
            {
                // No word in it, or a quote inside a word: not a search.
            }
        }

        foreach (var filter in filters)
        {
            store.Bloom = new BloomOptions { Enabled = false };
            var scanned = Ids(await Search(store, filter));
            store.Bloom = new BloomOptions();
            Assert.True(scanned.SequenceEqual(Ids(await Search(store, filter))), $"Seed {seed}, filter {filter}");
        }

        Assert.True(store.SegmentsSkippedByBloom > 50, $"Only {store.SegmentsSkippedByBloom} segments skipped.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Never_skips_a_segment_holding_a_match(int seed)
    {
        var rng = new Random(seed);
        using var store = DuckDbEventStore.Open(_dataPath);
        store.Bloom = new BloomOptions { FalsePositiveRate = 0.0001 };
        var messages = new List<string>();
        for (var segment = 0; segment < 8; segment++)
        {
            var batch = Enumerable.Range(0, 100).Select(_ => RandomText(rng, rng.Next(0, 24))).ToArray();
            messages.AddRange(batch);
            await Seal(store, T0.AddHours(segment), batch);
        }

        var terms = new List<string>
        {
            "strasse", "STRAßE", "istanbul", "οδοσ", "οδος", "kelvin k", "ǆ", "connection", "50%_off", "%", "_", "",
        };
        for (var i = 0; i < 150; i++)
        {
            var message = messages[rng.Next(messages.Count)];
            terms.Add(rng.Next(4) == 0 ? RandomText(rng, rng.Next(1, 7)) : ChangeCase(rng, Substring(rng, message)));
        }

        var filters = terms.Select(Term).ToList();
        for (var i = 0; i < 50; i++)
        {
            var (a, b) = (Term(terms[rng.Next(terms.Count)]), Term(terms[rng.Next(terms.Count)]));
            filters.Add(rng.Next(3) switch { 0 => $"{a} and {b}", 1 => $"{a} or {b}", _ => $"not {a} and {b}" });
        }

        foreach (var filter in filters)
        {
            store.Bloom = new BloomOptions { Enabled = false };
            var scanned = Ids(await Search(store, filter));
            store.Bloom = new BloomOptions { FalsePositiveRate = 0.0001 };
            Assert.True(scanned.SequenceEqual(Ids(await Search(store, filter))), $"Seed {seed}, filter {filter}");
        }

        // Not vacuous: plenty of segments were skipped.
        Assert.True(store.SegmentsSkippedByBloom > 100, $"Only {store.SegmentsSkippedByBloom} segments skipped.");
    }

    [Fact]
    public async Task Missing_or_corrupt_sidecars_are_scanned()
    {
        var segments = new List<SegmentInfo>();
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            for (var i = 0; i < 5; i++)
            {
                segments.Add(await Seal(store, T0.AddHours(i), $"needle{i} in segment"));
            }
        }

        string Sidecar(int i) => Path.Combine(_dataPath, segments[i].Bloom!);
        File.Delete(Sidecar(0));
        File.WriteAllBytes(Sidecar(1), []);
        var bytes = File.ReadAllBytes(Sidecar(2));
        bytes[^1] ^= 0x40; // a flipped bit: checksum fails
        File.WriteAllBytes(Sidecar(2), bytes);
        File.WriteAllBytes(Sidecar(3), File.ReadAllBytes(Sidecar(3))[..20]); // truncated

        using var reopened = DuckDbEventStore.Open(_dataPath);
        for (var i = 0; i < 5; i++)
        {
            Assert.Single(await Search(reopened, $"'needle{i}'"));
        }

        // Only segment 4's intact sidecar rules anything out (each time a term of another segment is searched).
        Assert.Equal(4, reopened.SegmentsSkippedByBloom);
        Assert.Equal(5, (await Search(reopened, "'in segment'")).Count);
    }

    [Fact]
    public async Task When_off_no_sidecars_are_written_and_every_segment_is_scanned()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.Bloom = new BloomOptions { Enabled = false };
        var segment = await Seal(store, T0, "Cache warmed");

        Assert.Null(segment.Bloom);
        Assert.Empty(Directory.EnumerateFiles(_dataPath, "*" + DuckDbEventStore.BloomExtension, SearchOption.AllDirectories));
        Assert.Empty(await Search(store, "'no such text'"));
        Assert.Equal(0, store.SegmentsSkippedByBloom);

        // Turned on later: older segments without a sidecar are still scanned; new ones get one.
        store.Bloom = new BloomOptions();
        var next = await Seal(store, T0.AddHours(1), "Timeout after 30s");
        Assert.NotNull(next.Bloom);
        Assert.Single(await Search(store, "'cache warmed'"));
        Assert.Equal(1, store.SegmentsSkippedByBloom);
    }

    private static string Term(string text) => $"@Message ci_contains '{text.Replace("'", "''", StringComparison.Ordinal)}'";

    private static string RandomText(Random rng, int length)
    {
        var text = new StringBuilder();
        for (var i = 0; i < length; i++)
        {
            text.Append(Alphabet[rng.Next(Alphabet.Length)]);
        }

        return text.ToString();
    }

    // A substring on text element boundaries (never half a surrogate pair).
    private static string Substring(Random rng, string text)
    {
        var elements = System.Globalization.StringInfo.ParseCombiningCharacters(text);
        if (elements.Length == 0)
        {
            return "";
        }

        var start = rng.Next(elements.Length);
        var end = rng.Next(start, elements.Length + 1);
        var from = elements[start];
        var to = end == elements.Length ? text.Length : elements[end];
        return text[from..to];
    }

    // Per character: as it is, upper- or lower-cased by .NET, or another spelling the store lower-cases the same.
    private static string ChangeCase(Random rng, string text)
    {
        var changed = new StringBuilder();
        var elements = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            var same = SameLowerCase.FirstOrDefault(g => g.Contains(element, StringComparer.Ordinal));
            changed.Append(rng.Next(4) switch
            {
                0 => element.ToUpperInvariant(),
                1 => element.ToLowerInvariant(),
                2 when same is not null => same[rng.Next(same.Length)],
                _ => element,
            });
        }

        return changed.ToString();
    }

    private static List<Guid> Ids(IReadOnlyList<LogEvent> events) => [.. events.Select(e => e.Id)];

    private static Task<IReadOnlyList<LogEvent>> Search(DuckDbEventStore store, string filter) =>
        store.SearchAsync(new EventSearch { Filter = TqlParser.Parse(filter), Limit = EventSearch.MaxLimit }, Ct);

    private static Task<AggregateResult> Aggregate(DuckDbEventStore store, string query, QueryLookups? lookups = null) =>
        store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate(query, lookups: lookups) }, Ct);

    private static async Task<double> Count(DuckDbEventStore store, string query, QueryLookups? lookups = null) =>
        Assert.IsType<double>((await Aggregate(store, query, lookups)).Rows[0][0]);

    private static async Task<SegmentInfo> Seal(DuckDbEventStore store, DateTimeOffset at, params string[] messages)
    {
        await store.AppendAsync([.. messages.Select((m, i) => Event(at.AddSeconds(i), m))], Ct);
        return (await store.SealAsync(Ct))!;
    }

    private static LogEvent Event(DateTimeOffset timestamp, string message) => new()
    {
        Id = Guid.CreateVersion7(timestamp),
        Timestamp = timestamp,
        IngestedAt = timestamp,
        Level = LogLevels.Information,
        MessageTemplate = message,
        Message = message,
        TemplateHash = 1,
        Attributes = new Dictionary<string, JsonElement>(),
    };
}
