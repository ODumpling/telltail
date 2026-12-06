using System.Text;
using TellTail.Ingest.Syslog;

namespace TellTail.Ingest.Tests;

public sealed class SyslogFrameReaderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Octet_counted_frames_are_split_by_length(bool trickle)
    {
        var frames = await Read(Octets("<13>1 - - - - - - first") + Octets("<13>1 - - - - - - second\nwith a line feed") + Octets("x"), trickle);

        Assert.Equal(["<13>1 - - - - - - first", "<13>1 - - - - - - second\nwith a line feed", "x"], frames.Select(f => f.Text));
        Assert.All(frames, f => Assert.False(f.Truncated));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Non_transparent_frames_end_at_lf_crlf_or_nul_and_empty_ones_are_skipped(bool trickle)
    {
        var frames = await Read("<13>one\n<13>two\r\n\n\r\n<13>three\0<13>four\n", trickle);

        Assert.Equal(["<13>one", "<13>two", "<13>three", "<13>four"], frames.Select(f => f.Text));
    }

    [Fact]
    public async Task Framing_is_chosen_per_frame()
    {
        var frames = await Read(Octets("<13>counted") + "<13>delimited\n" + Octets("<13>counted again") + "2026-12-01 starts with digits\n123\n");

        Assert.Equal(["<13>counted", "<13>delimited", "<13>counted again", "2026-12-01 starts with digits", "123"], frames.Select(f => f.Text));
    }

    [Fact]
    public async Task Unterminated_last_frame_is_returned_at_the_end()
    {
        Assert.Equal(["<13>a", "<13>tail"], (await Read("<13>a\n<13>tail")).Select(f => f.Text));
        Assert.Equal(["12"], (await Read("12")).Select(f => f.Text));
        Assert.Equal(["short"], (await Read("10 short")).Select(f => f.Text));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Oversized_octet_counted_frame_is_cut_and_the_stream_stays_in_step(bool trickle)
    {
        var big = new string('a', 2000);

        var frames = await Read(Octets(big) + Octets("<13>next"), trickle, maxMessageSize: 500);

        Assert.Equal([new string('a', 500), "<13>next"], frames.Select(f => f.Text));
        Assert.Equal([true, false], frames.Select(f => f.Truncated));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Oversized_delimited_frame_is_cut_and_the_rest_of_its_line_skipped(bool trickle)
    {
        var big = new string('b', 2000);

        var frames = await Read($"{big}\n<13>next\n{new string('c', 500)}\n", trickle, maxMessageSize: 500);

        Assert.Equal([new string('b', 500), "<13>next", new string('c', 500)], frames.Select(f => f.Text));
        Assert.Equal([true, false, false], frames.Select(f => f.Truncated));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delimited_frame_of_exactly_the_limit_ending_in_crlf_is_not_cut(bool trickle)
    {
        var exact = new string('e', 500);

        var frames = await Read($"{exact}\r\n<13>next\r\n{exact}\r", trickle, maxMessageSize: 500);

        Assert.Equal([exact, "<13>next", exact], frames.Select(f => f.Text));
        Assert.Equal([false, false, false], frames.Select(f => f.Truncated));
    }

    [Fact]
    public async Task Frames_larger_than_the_initial_buffer_are_read_whole()
    {
        var big = new string('d', 100_000);

        var frames = await Read(Octets(big) + big + "\n", maxMessageSize: 200_000);

        Assert.Equal([big, big], frames.Select(f => f.Text));
    }

    [Fact]
    public async Task Long_digit_run_without_a_space_is_delimited()
    {
        var digits = new string('9', 12);

        Assert.Equal([digits + " x"], (await Read(digits + " x\n")).Select(f => f.Text));
    }

    [Fact]
    public async Task Small_frames_after_large_ones_are_read_whole()
    {
        // Large frames grow the buffer, which is swapped for a small one after them.
        var big = new string('x', 200_000);
        var frames = await Read($"a\n{Octets(big)}b\n{big}\n{Octets("c")}", maxMessageSize: 1024 * 1024);

        Assert.Equal(["a", big, "b", big, "c"], frames.Select(f => f.Text));
        Assert.All(frames, f => Assert.False(f.Truncated));
    }

    private static string Octets(string message) => $"{Encoding.UTF8.GetByteCount(message)} {message}";

    private static async Task<List<(string Text, bool Truncated)>> Read(string stream, bool trickle = false, int maxMessageSize = 64 * 1024)
    {
        var bytes = Encoding.UTF8.GetBytes(stream);
        using var reader = new SyslogFrameReader(trickle ? new TrickleStream(bytes) : new MemoryStream(bytes), maxMessageSize);
        var frames = new List<(string, bool)>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken) is { } frame)
        {
            frames.Add((Encoding.UTF8.GetString(frame.Data.Span), frame.Truncated));
        }

        return frames;
    }

    /// <summary>Returns at most 7 bytes per read, so frames and lengths straddle reads.</summary>
    private sealed class TrickleStream(byte[] data) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 7));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 7)]);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 7)], cancellationToken);
    }
}
