using System.Text;

namespace TellTail.Ingest.Tests;

public sealed class ClefReaderTests
{
    [Fact]
    public async Task Valid_lines_are_read_and_malformed_lines_counted_with_their_line_numbers()
    {
        var batch = await Read(
            """
            {"@t":"2026-12-03T10:00:00Z","@mt":"First {N}","N":1}

            not json
            {"@t":"10:30","@m":"time only"}
            {"@t":"2026-12-03T10:00:00Z","@m":"Second"}
            {"@t":"2026-12-03T10:00:00Z","@l":"Error"}
            """);

        Assert.Equal(["First 1", "Second"], batch.Events.Select(e => e.Message));
        Assert.Equal(3, batch.Rejected);
        Assert.Equal([3, 4, 6], batch.Errors.Select(e => e.Line));
        Assert.StartsWith("Invalid JSON", batch.Errors[0].Error);
    }

    [Fact]
    public async Task Crlf_line_endings_and_a_trailing_newline_are_accepted()
    {
        var batch = await Read("{\"@t\":\"2026-12-03T10:00:00Z\",\"@m\":\"a\"}\r\n{\"@t\":\"2026-12-03T10:00:00Z\",\"@m\":\"b\"}\r\n");

        Assert.Equal(["a", "b"], batch.Events.Select(e => e.Message));
        Assert.Equal(0, batch.Rejected);
    }

    [Fact]
    public async Task Invalid_utf8_is_replaced_rather_than_failing()
    {
        byte[] body = [.. "{\"@t\":\"2026-12-03T10:00:00Z\",\"@m\":\"bad "u8, 0xC3, 0x28, .. "\"}"u8];

        var batch = await ClefReader.ReadAsync(new MemoryStream(body), DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);

        Assert.Equal("bad �(", Assert.Single(batch.Events).Message);
    }

    [Fact]
    public async Task Only_the_first_errors_are_reported_but_all_are_counted()
    {
        var batch = await Read(string.Join('\n', Enumerable.Repeat("{", ClefReader.MaxReportedErrors + 5)));

        Assert.Equal(ClefReader.MaxReportedErrors + 5, batch.Rejected);
        Assert.Equal(ClefReader.MaxReportedErrors, batch.Errors.Count);
    }

    private static Task<ClefBatch> Read(string body) =>
        ClefReader.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(body)), DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
}
