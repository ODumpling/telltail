using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>The newest-first segment early stop and cursor validation. Paging itself is <see cref="StorageConformanceTests{TBackend}"/>.</summary>
public sealed class PagingTests : IDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-03T10:00:00Z");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-paging-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Newest_first_page_stops_reading_segments_once_full()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var segments = new List<SegmentInfo>();
        for (var s = 0; s < 10; s++)
        {
            await store.AppendAsync(Enumerable.Range(0, 5).Select(i => Event(T0.AddMinutes(s).AddSeconds(i), Guid.CreateVersion7())).ToList(), Ct);
            segments.Add((await store.SealAsync(Ct))!);
        }

        var hot = new[] { Event(T0.AddHours(1), Guid.CreateVersion7()), Event(T0.AddHours(1).AddSeconds(1), Guid.CreateVersion7()) };
        await store.AppendAsync(hot, Ct);

        // Reading a segment whose file is gone fails, so a successful query proves it was skipped.
        foreach (var segment in segments[..9])
        {
            File.Delete(Path.Combine(_dataPath, segment.Path));
        }

        var page = await store.SearchAsync(new EventSearch { Limit = 5 }, Ct);
        Assert.Equal(T0.AddHours(1).AddSeconds(1), page[0].Timestamp);
        Assert.Equal(T0.AddMinutes(9).AddSeconds(2), page[^1].Timestamp);

        // Sanity: a search the newest segment can't fill does reach the deleted files.
        await Assert.ThrowsAnyAsync<Exception>(() => store.SearchAsync(new EventSearch { Limit = 8 }, Ct));
    }

    [Fact]
    public async Task A_batch_stops_at_the_first_segment_older_than_a_full_page()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        async Task<SegmentInfo> Seal(params double[] seconds)
        {
            await store.AppendAsync(seconds.Select(s => Event(T0.AddSeconds(s), Guid.CreateVersion7())).ToList(), Ct);
            return (await store.SealAsync(Ct))!;
        }

        var old = await Seal(1, 2);
        await Seal(103.5);
        await Seal(100, 101, 102, 103, 104);

        // Page fills from the newest segment; the next batch is [overlapping, old] and must stop before old.
        File.Delete(Path.Combine(_dataPath, old.Path));
        var page = await store.SearchAsync(new EventSearch { Limit = 5 }, Ct);

        Assert.Equal([104, 103.5, 103, 102, 101], page.Select(e => (e.Timestamp - T0).TotalSeconds));
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("")]
    [InlineData("version")]
    [InlineData("ticks")]
    [InlineData("padding")]
    [InlineData("long")]
    public async Task Api_rejects_a_malformed_cursor(string kind)
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath);
        var valid = new EventCursor(T0, Guid.CreateVersion7()).ToString();
        var bytes = Convert.FromBase64String(valid.Replace('-', '+').Replace('_', '/') + "==");
        var after = kind switch
        {
            "version" => Token(bytes, b => b[0] = 2),
            "ticks" => Token(bytes, b => b.AsSpan(1, 8).Fill(0xFF)),
            "padding" => valid[..^1] + (char)(valid[^1] + 1), // stray low bits in the last character
            "long" => valid + "AA",
            _ => kind,
        };

        var response = await server.CreateAuthenticatedClient().GetAsync($"/api/events?after={Uri.EscapeDataString(after)}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(problem.GetProperty("errors").TryGetProperty("after", out _));
    }

    private static string Token(byte[] bytes, Action<byte[]> tamper)
    {
        var copy = bytes.ToArray();
        tamper(copy);
        return Convert.ToBase64String(copy).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    [Fact]
    public void Cursor_round_trips_as_a_url_safe_token()
    {
        var cursor = new EventCursor(T0.AddTicks(1234567), Guid.CreateVersion7());

        var token = cursor.ToString();

        Assert.Matches("^[A-Za-z0-9_-]{34}$", token);
        Assert.True(EventCursor.TryParse(token, out var parsed));
        Assert.Equal(cursor, parsed);
    }

    private static LogEvent Event(DateTimeOffset timestamp, Guid id) => new()
    {
        Id = id,
        Timestamp = timestamp,
        IngestedAt = T0,
        Level = LogLevels.Information,
        MessageTemplate = "m",
        Message = "m",
        TemplateHash = 1,
    };
}
