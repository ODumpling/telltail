using System.Text;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// <see cref="ForwardingQueue"/>: FIFO across segments, the cursor across restarts, the size limit, and torn or corrupt records
/// (skipped, never wedging the queue).
/// </summary>
public sealed class ForwardingQueueTests : IDisposable
{
    private const long Unlimited = long.MaxValue;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "telltail-fq-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Events_come_out_in_order_across_segments_and_read_segments_are_deleted()
    {
        using var queue = ForwardingQueue.Open(_directory, Unlimited, segmentBytes: 60);
        for (var i = 0; i < 20; i++)
        {
            queue.Append([Payload(i)], 1000 + i);
        }

        Assert.Equal(20, queue.Events);
        Assert.True(Segments().Length > 3, "segments roll over");
        Assert.Equal(1000, queue.OldestEnqueuedAt);

        var read = new List<string>();
        while (queue.Peek(maxEvents: 3, maxBytes: Unlimited) is { } batch)
        {
            Assert.InRange(batch.Records.Count, 1, 3);
            read.AddRange(batch.Records.Select(r => Encoding.UTF8.GetString(r.Payload)));
            Assert.Equal(0, queue.Commit(batch, batch.Records.Count));
        }

        Assert.Equal(Enumerable.Range(0, 20).Select(Text), read);
        Assert.Equal(0, queue.Events);
        Assert.Null(queue.OldestEnqueuedAt);
        Assert.True(Segments().Length <= 1, "read segments are deleted");
    }

    [Fact]
    public void Peek_stops_at_the_byte_limit_but_always_returns_one_event()
    {
        using var queue = ForwardingQueue.Open(_directory, Unlimited);
        queue.Append([new byte[100], new byte[100], new byte[100]], 1);

        Assert.Equal(2, queue.Peek(10, maxBytes: 250)!.Records.Count);
        Assert.Single(queue.Peek(10, maxBytes: 10)!.Records);
    }

    [Fact]
    public void The_cursor_survives_a_restart_and_appends_start_a_new_segment()
    {
        using (var queue = ForwardingQueue.Open(_directory, Unlimited))
        {
            queue.Append([.. Enumerable.Range(0, 10).Select(Payload)], 1);
            var batch = queue.Peek(4, Unlimited)!;
            queue.Commit(batch, 3);
        }

        var before = Segments();
        using (var queue = ForwardingQueue.Open(_directory, Unlimited))
        {
            Assert.Equal(7, queue.Events);
            queue.Append([Payload(10)], 2);
            Assert.Equal(before.Length + 1, Segments().Length);
            Assert.Equal(Enumerable.Range(3, 8).Select(Text), Drain(queue));
        }
    }

    [Fact]
    public void A_torn_record_at_the_end_of_a_segment_is_skipped_after_a_restart()
    {
        using (var queue = ForwardingQueue.Open(_directory, Unlimited))
        {
            queue.Append([Payload(0), Payload(1)], 1);
        }

        // A crash mid-append: a record header promising more than was written.
        using (var file = new FileStream(Segments().Single(), FileMode.Append))
        {
            var header = new byte[ForwardingQueue.RecordHeaderBytes];
            BitConverter.TryWriteBytes(header, 500);
            file.Write(header);
            file.Write(new byte[10]);
        }

        using (var queue = ForwardingQueue.Open(_directory, Unlimited))
        {
            Assert.Equal(2, queue.Events);
            queue.Append([Payload(2)], 2);
            Assert.Equal(["0", "1", "2"], Drain(queue));
        }
    }

    [Fact]
    public void A_corrupt_record_skips_the_rest_of_its_segment_and_counts_what_was_skipped()
    {
        using (var queue = ForwardingQueue.Open(_directory, Unlimited))
        {
            queue.Append([Payload(0), Payload(1), Payload(2)], 1);
        }

        // Flip a byte of the second record's payload: its checksum no longer matches.
        var segment = Segments().Single();
        var bytes = File.ReadAllBytes(segment);
        var second = ForwardingQueue.FileHeaderBytes + ForwardingQueue.RecordHeaderBytes + 1 + ForwardingQueue.RecordHeaderBytes;
        bytes[second] ^= 0xFF;
        File.WriteAllBytes(segment, bytes);

        using var reopened = ForwardingQueue.Open(_directory, Unlimited);
        reopened.Append([Payload(3)], 2);
        var batch = reopened.Peek(10, Unlimited)!;
        Assert.Equal(["0"], batch.Records.Select(r => Encoding.UTF8.GetString(r.Payload)));
        Assert.True(batch.Damaged);
        Assert.Equal(2, reopened.Commit(batch, 1));
        Assert.Equal(["3"], Drain(reopened));
    }

    [Fact]
    public void A_cursor_off_a_record_boundary_reads_the_segment_again()
    {
        using (var queue = ForwardingQueue.Open(_directory, Unlimited))
        {
            queue.Append([Payload(0), Payload(1)], 1);
            queue.Commit(queue.Peek(1, Unlimited)!, 1);
        }

        var cursor = Path.Combine(_directory, "cursor");
        var data = File.ReadAllBytes(cursor);
        BitConverter.TryWriteBytes(data.AsSpan(8), 9L);
        BitConverter.TryWriteBytes(data.AsSpan(16), Crc32.Compute(data.AsSpan(0, 16)));
        File.WriteAllBytes(cursor, data);

        using var reopened = ForwardingQueue.Open(_directory, Unlimited);
        Assert.Equal(["0", "1"], Drain(reopened));
    }

    [Fact]
    public void Over_the_size_limit_the_oldest_segments_are_dropped_and_counted()
    {
        using var queue = ForwardingQueue.Open(_directory, maxBytes: 1000, segmentBytes: 300);
        long dropped = 0;
        for (var i = 0; i < 50; i++)
        {
            dropped += queue.Append([new byte[50]], i);
        }

        Assert.True(dropped > 0);
        Assert.InRange(queue.Bytes, 1, 1000);
        Assert.Equal(50, dropped + queue.Events);

        // The newest events are the ones kept.
        long newest = -1;
        while (queue.Peek(100, Unlimited) is { } batch)
        {
            newest = batch.Records[^1].EnqueuedAt;
            queue.Commit(batch, batch.Records.Count);
        }

        Assert.Equal(49, newest);
    }

    [Fact]
    public void A_batch_whose_segment_was_dropped_meanwhile_commits_nothing()
    {
        using var queue = ForwardingQueue.Open(_directory, maxBytes: 400, segmentBytes: 150);
        queue.Append([Payload(0), Payload(1)], 1);
        var inFlight = queue.Peek(10, Unlimited)!;
        for (var i = 2; i < 40; i++)
        {
            queue.Append([Payload(i)], 1);
        }

        var events = queue.Events;
        Assert.Equal(0, queue.Commit(inFlight, inFlight.Records.Count));
        Assert.Equal(events, queue.Events);
        Assert.Equal("39", Drain(queue)[^1]);
    }

    [Fact]
    public void Events_queued_after_the_queue_emptied_and_restarted_survive_the_next_restart()
    {
        using (var queue = ForwardingQueue.Open(_directory, Unlimited, segmentBytes: 60))
        {
            for (var i = 0; i < 10; i++)
            {
                queue.Append([Payload(i)], 1);
            }

            Assert.Equal(10, Drain(queue).Count);
        }

        var drained = Segments();
        using (var queue = ForwardingQueue.Open(_directory, Unlimited, segmentBytes: 60))
        {
            Assert.Equal(0, queue.Events);
            queue.Append([Payload(10), Payload(11), Payload(12)], 2);
        }

        // New segments are numbered after the old ones, never from 1 again (the saved cursor would drop them).
        Assert.True(string.CompareOrdinal(Path.GetFileName(Segments()[0]), Path.GetFileName(drained[^1])) > 0);
        using (var queue = ForwardingQueue.Open(_directory, Unlimited, segmentBytes: 60))
        {
            Assert.Equal(3, queue.Events);
            Assert.Equal(["10", "11", "12"], Drain(queue));
        }
    }

    [Fact]
    public void A_new_segment_never_gets_the_old_cursors_offset()
    {
        using (var queue = ForwardingQueue.Open(_directory, Unlimited))
        {
            queue.Append([Payload(0)], 1);
            Assert.Equal(["0"], Drain(queue));
        }

        using (var queue = ForwardingQueue.Open(_directory, Unlimited))
        {
            // Same sizes as before: had the segment number been reused, the old cursor would land on the second record.
            queue.Append([Payload(1), Payload(2), Payload(3)], 2);
        }

        using (var queue = ForwardingQueue.Open(_directory, Unlimited))
        {
            Assert.Equal(["1", "2", "3"], Drain(queue));
        }
    }

    [Fact]
    public void A_segment_deleted_by_something_else_is_skipped_and_counted()
    {
        using (var queue = ForwardingQueue.Open(_directory, Unlimited, segmentBytes: 4096))
        {
            for (var i = 0; i < 2000; i++)
            {
                queue.Append([Payload(i)], 1);
            }
        }

        using var reopened = ForwardingQueue.Open(_directory, Unlimited, segmentBytes: 4096);
        Assert.True(Segments().Length > 2, "several segments");
        File.Delete(Segments()[0]);

        var damaged = reopened.Peek(100, Unlimited)!;
        Assert.True(damaged.Damaged);
        Assert.Empty(damaged.Records);
        var skipped = reopened.Commit(damaged, 0);
        Assert.InRange(skipped, 1, 1999);

        // Reading goes on with the next segment, in order, and later appends are delivered.
        var rest = Drain(reopened);
        Assert.Equal(Enumerable.Range((int)skipped, 2000 - (int)skipped).Select(Text), rest);
        reopened.Append([Payload(2000)], 2);
        Assert.Equal(["2000"], Drain(reopened));
    }

    [Fact]
    public void The_segment_being_written_deleted_by_something_else_is_skipped_and_writing_goes_on_in_a_new_one()
    {
        using var queue = ForwardingQueue.Open(_directory, Unlimited);
        queue.Append([Payload(0), Payload(1)], 1);
        File.Delete(Segments().Single());

        var damaged = queue.Peek(100, Unlimited)!;
        Assert.True(damaged.Damaged);
        Assert.Equal(2, queue.Commit(damaged, 0));
        Assert.Null(queue.Peek(100, Unlimited));

        queue.Append([Payload(2)], 2);
        Assert.Equal(["2"], Drain(queue));
    }

    [Fact]
    public void After_the_folder_is_deleted_its_segments_are_skipped_and_the_next_append_creates_it_again()
    {
        using (var queue = ForwardingQueue.Open(_directory, Unlimited, segmentBytes: 60))
        {
            for (var i = 0; i < 10; i++)
            {
                queue.Append([Payload(i)], 1);
            }
        }

        using var reopened = ForwardingQueue.Open(_directory, Unlimited, segmentBytes: 60);
        Directory.Delete(_directory, recursive: true);
        long skipped = 0;
        while (reopened.Peek(100, Unlimited) is { } batch)
        {
            Assert.True(batch.Damaged);
            skipped += reopened.Commit(batch, 0);
        }

        Assert.Equal(10, skipped);
        reopened.Append([Payload(10)], 2);
        Assert.True(Directory.Exists(_directory));
        Assert.Equal(["10"], Drain(reopened));
    }

    [Fact]
    public void A_cursor_that_cannot_be_read_fails_the_open_rather_than_numbering_segments_from_one()
    {
        using (var queue = ForwardingQueue.Open(_directory, Unlimited))
        {
            queue.Append([Payload(0)], 1);
            Assert.Equal(["0"], Drain(queue));
        }

        // Only the cursor is left, pointing past the drained segment.
        using (new FileStream(Path.Combine(_directory, "cursor"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => ForwardingQueue.Open(_directory, Unlimited));
        }

        using (var queue = ForwardingQueue.Open(_directory, Unlimited))
        {
            queue.Append([Payload(1)], 2);
        }

        using var reopened = ForwardingQueue.Open(_directory, Unlimited);
        Assert.Equal(["1"], Drain(reopened));
    }

    [Fact]
    public void A_segment_that_cannot_be_read_fails_the_open_and_is_kept()
    {
        using (var queue = ForwardingQueue.Open(_directory, Unlimited))
        {
            queue.Append([Payload(0), Payload(1)], 1);
        }

        var segment = Segments().Single();
        using (new FileStream(segment, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => ForwardingQueue.Open(_directory, Unlimited));
        }

        Assert.True(File.Exists(segment));
        using var reopened = ForwardingQueue.Open(_directory, Unlimited);
        Assert.Equal(["0", "1"], Drain(reopened));
    }

    [Fact]
    public void A_file_that_is_not_a_segment_is_deleted()
    {
        Directory.CreateDirectory(_directory);
        var foreign = Path.Combine(_directory, "0000000000000001.seg");
        File.WriteAllText(foreign, "not a segment");

        using var queue = ForwardingQueue.Open(_directory, Unlimited);
        Assert.False(File.Exists(foreign));
        queue.Append([Payload(0)], 1);
        Assert.Equal(["0"], Drain(queue));
    }

    [Fact]
    public void After_a_restart_the_lag_is_measured_from_the_first_event_not_sent()
    {
        using (var queue = ForwardingQueue.Open(_directory, Unlimited))
        {
            queue.Append([Payload(0)], 1000);
            queue.Append([Payload(1)], 2000);
            queue.Commit(queue.Peek(1, Unlimited)!, 1);
        }

        using var reopened = ForwardingQueue.Open(_directory, Unlimited);
        Assert.Equal(2000, reopened.OldestEnqueuedAt);
    }

    [Fact]
    public void Delete_removes_the_folder()
    {
        var queue = ForwardingQueue.Open(_directory, Unlimited);
        queue.Append([Payload(0)], 1);
        queue.Delete();
        Assert.False(Directory.Exists(_directory));
        Assert.Throws<ObjectDisposedException>(() => queue.Append([Payload(1)], 1));
    }

    private static string Text(int i) => i.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static byte[] Payload(int i) => Encoding.UTF8.GetBytes(Text(i));

    private static List<string> Drain(ForwardingQueue queue)
    {
        var read = new List<string>();
        while (queue.Peek(100, Unlimited) is { } batch)
        {
            read.AddRange(batch.Records.Select(r => Encoding.UTF8.GetString(r.Payload)));
            queue.Commit(batch, batch.Records.Count);
        }

        return read;
    }

    private string[] Segments() => [.. Directory.GetFiles(_directory, "*.seg").Order()];
}
