using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Text;
using TellTail.Ingest.Gelf;

namespace TellTail.Ingest.Tests;

public sealed class GelfPayloadTests
{
    private static readonly byte[] Message = Encoding.UTF8.GetBytes("""{"short_message":"hello"}""");

    [Fact]
    public void Uncompressed_json_is_returned_as_it_is()
    {
        Assert.Equal(GelfPayloadError.None, GelfPayload.TryDecode(Message, 1024, out var json));
        Assert.Equal(Message, json.ToArray());
    }

    [Fact]
    public void Gzip_is_decompressed()
    {
        Assert.Equal(GelfPayloadError.None, GelfPayload.TryDecode(Gzip(Message), 1024, out var json));
        Assert.Equal(Message, json.ToArray());
    }

    [Fact]
    public void Zlib_is_decompressed()
    {
        var zlib = Zlib(Message);
        Assert.Equal(0x78, zlib[0]);

        Assert.Equal(GelfPayloadError.None, GelfPayload.TryDecode(zlib, 1024, out var json));
        Assert.Equal(Message, json.ToArray());
    }

    [Fact]
    public void Decompression_stops_at_the_limit()
    {
        // 64 MiB of spaces compress to a few KB.
        var bomb = Gzip(Enumerable.Repeat((byte)' ', 64 * 1024 * 1024).ToArray());
        Assert.True(bomb.Length < 256 * 1024);

        Assert.Equal(GelfPayloadError.TooLarge, GelfPayload.TryDecode(bomb, 1024 * 1024, out _));
        Assert.Equal(GelfPayloadError.TooLarge, GelfPayload.TryDecode(Zlib(new byte[1025]), 1024, out _));
        Assert.Equal(GelfPayloadError.None, GelfPayload.TryDecode(Zlib(new byte[1024]), 1024, out var exact));
        Assert.Equal(1024, exact.Length);
    }

    [Fact]
    public void Uncompressed_payload_past_the_limit_is_too_large()
    {
        Assert.Equal(GelfPayloadError.TooLarge, GelfPayload.TryDecode(Message, Message.Length - 1, out _));
    }

    [Fact]
    public void Broken_compressed_data_is_invalid()
    {
        var gzip = Gzip(Message);
        gzip[^5] ^= 0xff; // the length in the trailer

        Assert.Equal(GelfPayloadError.Invalid, GelfPayload.TryDecode(gzip, 1024, out _));
        Assert.Equal(GelfPayloadError.Invalid, GelfPayload.TryDecode((byte[])[0x78, 0x9c, 0xff, 0xff, 0xff], 1024, out _));
    }

    [Fact]
    public void Json_never_looks_compressed()
    {
        Assert.False(GelfPayload.IsGzip("{\""u8));
        Assert.False(GelfPayload.IsZlib("{\""u8));
        Assert.False(GelfPayload.IsZlib("x{"u8)); // 0x78 0x7b fails the header check
    }

    internal static byte[] Gzip(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
        {
            gzip.Write(data);
        }

        return output.ToArray();
    }

    internal static byte[] Zlib(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }
}

public sealed class GelfChunkAssemblerTests
{
    private static readonly IPAddress Sender = IPAddress.Parse("10.0.0.1");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void Chunks_in_any_order_make_the_message()
    {
        var assembler = new GelfChunkAssembler(1024, 10, 1 << 20, Timeout);
        var chunks = Chunks(1, "abcdefghij"u8.ToArray(), 4);

        Assert.Equal(GelfChunkOutcome.Pending, assembler.Add(chunks[2], Sender, T(0), out var message, out _));
        Assert.Null(message);
        Assert.Equal(GelfChunkOutcome.Pending, assembler.Add(chunks[0], Sender, T(1), out _, out _));
        Assert.Equal(GelfChunkOutcome.Pending, assembler.Add(chunks[3], Sender, T(1), out _, out _));
        Assert.Equal(GelfChunkOutcome.Complete, assembler.Add(chunks[1], Sender, T(2), out message, out _));

        Assert.Equal("abcdefghij", Encoding.ASCII.GetString(message!));
        Assert.Equal(0, assembler.PendingBytes);
    }

    [Fact]
    public void Single_chunk_message_is_complete_at_once()
    {
        var assembler = new GelfChunkAssembler(1024, 10, 1 << 20, Timeout);

        Assert.Equal(GelfChunkOutcome.Complete, assembler.Add(Chunks(7, "x"u8.ToArray(), 1)[0], Sender, T(0), out var message, out _));
        Assert.Equal("x"u8.ToArray(), message);
    }

    [Fact]
    public void Duplicates_are_ignored_also_after_completion()
    {
        var assembler = new GelfChunkAssembler(1024, 10, 1 << 20, Timeout);
        var chunks = Chunks(1, "abcd"u8.ToArray(), 2);

        Assert.Equal(GelfChunkOutcome.Pending, assembler.Add(chunks[0], Sender, T(0), out _, out _));
        Assert.Equal(GelfChunkOutcome.Duplicate, assembler.Add(chunks[0], Sender, T(0), out _, out _));
        Assert.Equal(GelfChunkOutcome.Complete, assembler.Add(chunks[1], Sender, T(0), out _, out _));
        Assert.Equal(GelfChunkOutcome.Duplicate, assembler.Add(chunks[1], Sender, T(1), out _, out _));

        // Forgotten after its timeout: the id may be used again.
        Assert.Equal(GelfChunkOutcome.Pending, assembler.Add(chunks[0], Sender, T(6), out _, out var expired));
        Assert.Equal(0, expired);
    }

    [Fact]
    public void Message_not_complete_within_the_timeout_is_dropped()
    {
        var assembler = new GelfChunkAssembler(1024, 10, 1 << 20, Timeout);
        var chunks = Chunks(1, "abcdef"u8.ToArray(), 3);
        assembler.Add(chunks[0], Sender, T(0), out _, out _);
        assembler.Add(chunks[1], Sender, T(4), out _, out _);
        Assert.Equal(4, assembler.PendingBytes);

        Assert.Equal(0, assembler.Expire(T(4.9)));
        Assert.Equal(1, assembler.Expire(T(5)));
        Assert.Equal(0, assembler.PendingBytes);
        Assert.Equal(0, assembler.PendingMessages);

        // The last chunk, too late: starts a new message that never completes.
        Assert.Equal(GelfChunkOutcome.Pending, assembler.Add(chunks[2], Sender, T(5.5), out _, out _));
        Assert.Equal(GelfChunkOutcome.Pending, assembler.Add(Chunks(2, "z"u8.ToArray(), 2)[0], Sender, T(11), out _, out var expired));
        Assert.Equal(1, expired);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 129)]
    [InlineData(3, 3)]
    [InlineData(200, 128)]
    public void Malformed_headers_are_invalid(int sequence, int count)
    {
        var assembler = new GelfChunkAssembler(1024, 10, 1 << 20, Timeout);

        Assert.Equal(GelfChunkOutcome.Invalid, assembler.Add(Chunk(1, sequence, count, "x"u8), Sender, T(0), out _, out _));
        Assert.Equal(GelfChunkOutcome.Invalid, assembler.Add([0x1e, 0x0f, 1, 2, 3], Sender, T(0), out _, out _));
        Assert.Equal(0, assembler.PendingMessages);
    }

    [Fact]
    public void Count_must_match_the_messages_other_chunks()
    {
        var assembler = new GelfChunkAssembler(1024, 10, 1 << 20, Timeout);
        assembler.Add(Chunk(1, 0, 3, "a"u8), Sender, T(0), out _, out _);

        Assert.Equal(GelfChunkOutcome.Invalid, assembler.Add(Chunk(1, 1, 2, "b"u8), Sender, T(0), out _, out _));
    }

    [Fact]
    public void Up_to_128_chunks_are_reassembled()
    {
        var assembler = new GelfChunkAssembler(1024, 10, 1 << 20, Timeout);
        var chunks = Chunks(1, Enumerable.Range(0, 128).Select(i => (byte)i).ToArray(), 128);
        byte[]? message = null;
        foreach (var chunk in chunks.Reverse())
        {
            assembler.Add(chunk, Sender, T(0), out message, out _);
        }

        Assert.Equal(Enumerable.Range(0, 128).Select(i => (byte)i), message!);
    }

    [Fact]
    public void Same_id_from_another_sender_is_another_message()
    {
        var assembler = new GelfChunkAssembler(1024, 10, 1 << 20, Timeout);
        var mine = Chunks(1, "aabb"u8.ToArray(), 2);
        var theirs = Chunks(1, "ccdd"u8.ToArray(), 2);

        assembler.Add(mine[0], Sender, T(0), out _, out _);
        assembler.Add(theirs[1], IPAddress.Parse("10.0.0.2"), T(0), out _, out _);
        Assert.Equal(GelfChunkOutcome.Complete, assembler.Add(mine[1], Sender, T(0), out var message, out _));
        Assert.Equal("aabb"u8.ToArray(), message);
    }

    [Fact]
    public void Message_larger_than_the_limit_is_dropped_once()
    {
        var assembler = new GelfChunkAssembler(10, 10, 1 << 20, Timeout);
        var chunks = Chunks(1, new byte[12], 3);

        Assert.Equal(GelfChunkOutcome.Pending, assembler.Add(chunks[0], Sender, T(0), out _, out _));
        Assert.Equal(GelfChunkOutcome.Pending, assembler.Add(chunks[1], Sender, T(0), out _, out _));
        Assert.Equal(GelfChunkOutcome.TooLarge, assembler.Add(chunks[2], Sender, T(0), out _, out _));
        Assert.Equal(0, assembler.PendingBytes);
        Assert.Equal(GelfChunkOutcome.Duplicate, assembler.Add(chunks[1], Sender, T(1), out _, out _));
        Assert.Equal(0, assembler.Expire(T(10)));
    }

    [Fact]
    public void Messages_and_bytes_in_flight_are_capped()
    {
        var byCount = new GelfChunkAssembler(1024, 2, 1 << 20, Timeout);
        byCount.Add(Chunk(1, 0, 2, "a"u8), Sender, T(0), out _, out _);
        byCount.Add(Chunk(2, 0, 2, "a"u8), Sender, T(0), out _, out _);
        Assert.Equal(GelfChunkOutcome.Full, byCount.Add(Chunk(3, 0, 2, "a"u8), Sender, T(0), out _, out _));
        Assert.Equal(GelfChunkOutcome.Complete, byCount.Add(Chunk(1, 1, 2, "b"u8), Sender, T(0), out _, out _));

        // Room again once the first ones time out.
        Assert.Equal(GelfChunkOutcome.Pending, byCount.Add(Chunk(3, 0, 2, "a"u8), Sender, T(5), out _, out var expired));
        Assert.Equal(1, expired);

        var byBytes = new GelfChunkAssembler(1024, 10, 6, Timeout);
        Assert.Equal(GelfChunkOutcome.Pending, byBytes.Add(Chunk(1, 0, 2, "aaaa"u8), Sender, T(0), out _, out _));
        Assert.Equal(GelfChunkOutcome.Full, byBytes.Add(Chunk(2, 0, 2, "bbb"u8), Sender, T(0), out _, out _));
        Assert.Equal(GelfChunkOutcome.Complete, byBytes.Add(Chunk(1, 1, 2, "aa"u8), Sender, T(0), out _, out _));
        Assert.Equal(0, byBytes.PendingBytes);
    }

    private static TimeSpan T(double seconds) => TimeSpan.FromSeconds(seconds);

    internal static byte[] Chunk(ulong id, int sequence, int count, ReadOnlySpan<byte> data)
    {
        var chunk = new byte[GelfChunkAssembler.HeaderLength + data.Length];
        chunk[0] = 0x1e;
        chunk[1] = 0x0f;
        BinaryPrimitives.WriteUInt64BigEndian(chunk.AsSpan(2), id);
        chunk[10] = (byte)sequence;
        chunk[11] = (byte)count;
        data.CopyTo(chunk.AsSpan(GelfChunkAssembler.HeaderLength));
        return chunk;
    }

    /// <summary>The message split into <paramref name="count"/> chunks of (nearly) equal size.</summary>
    internal static byte[][] Chunks(ulong id, byte[] message, int count)
    {
        var size = (message.Length + count - 1) / count;
        return [.. Enumerable.Range(0, count).Select(i => Chunk(id, i, count, message.AsSpan(Math.Min(i * size, message.Length), Math.Min(size, Math.Max(0, message.Length - (i * size))))))];
    }
}

public sealed class GelfFrameReaderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Frames_end_at_nul_and_line_ends_around_them_are_dropped(bool trickle)
    {
        var frames = await Read("{\"a\":1}\0{\"b\":2}\n\0\n{\"c\":3}\r\n\0\0\0{\"d\":4}", 1024, trickle);

        Assert.Equal(["{\"a\":1}", "{\"b\":2}", "{\"c\":3}", "{\"d\":4}"], frames.Select(f => f.Text));
        Assert.All(frames, f => Assert.False(f.Truncated));
    }

    [Fact]
    public async Task Line_feeds_inside_a_frame_are_kept()
    {
        Assert.Equal(["{\n\"a\": 1\n}"], (await Read("{\n\"a\": 1\n}\0", 1024)).Select(f => f.Text));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Oversized_frame_is_reported_empty_and_the_stream_stays_in_step(bool trickle)
    {
        var big = "{\"m\":\"" + new string('x', 5000) + "\"}";
        var frames = await Read($"{{\"a\":1}}\0{big}\0{{\"b\":2}}\0{big}", 100, trickle);

        Assert.Equal(["{\"a\":1}", "", "{\"b\":2}", ""], frames.Select(f => f.Text));
        Assert.Equal([false, true, false, true], frames.Select(f => f.Truncated));
    }

    [Fact]
    public async Task Frame_of_exactly_the_limit_is_kept()
    {
        var exact = new string('x', 100);
        var frames = await Read($"{exact}\r\n\0{exact}y\0", 100);

        Assert.Equal([exact, ""], frames.Select(f => f.Text));
        Assert.Equal([false, true], frames.Select(f => f.Truncated));
    }

    private static async Task<List<(string Text, bool Truncated)>> Read(string payload, int max, bool trickle = false)
    {
        var bytes = Encoding.UTF8.GetBytes(payload);
        using var reader = new GelfFrameReader(trickle ? new TrickleStream(bytes) : new MemoryStream(bytes), max);
        var frames = new List<(string, bool)>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken) is { } frame)
        {
            frames.Add((Encoding.UTF8.GetString(frame.Data.Span), frame.Truncated));
        }

        return frames;
    }

    /// <summary>Returns at most 3 bytes per read, so frames span reads.</summary>
    private sealed class TrickleStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(3, buffer.Length)], cancellationToken);
    }
}
