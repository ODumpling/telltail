using System.Collections.Concurrent;
using MimeKit;
using TellTail.Alerts;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>Records the report email it is given instead of sending it; fails the destinations <see cref="Failing"/> names, and waits for <see cref="Held"/> first.</summary>
public sealed class FakeReportMailer : IReportMailer
{
    public ConcurrentQueue<MimeMessage> Messages { get; } = new();

    /// <summary>Destinations (as the runner names them, e.g. <c>recipients</c>) whose sends fail.</summary>
    public ConcurrentDictionary<string, string> Failing { get; } = new();

    /// <summary>Set to hold sends back until it completes.</summary>
    public Task Held { get; set; } = Task.CompletedTask;

    public (MailboxAddress? From, string? Error) Sender() => (MailboxAddress.Parse("TellTail <reports@telltail.test>"), null);

    public async Task<DeliveryResult> SendAsync(MimeMessage message, string destination, CancellationToken cancellationToken)
    {
        await Held.WaitAsync(cancellationToken);
        foreach (var (name, error) in Failing)
        {
            if (destination.Contains(name, StringComparison.Ordinal))
            {
                return new DeliveryResult(1, error);
            }
        }

        Messages.Enqueue(message);
        return new DeliveryResult(1, null);
    }

    /// <summary>A message's attachment: its file name and bytes.</summary>
    public static (string Name, byte[] Content) Attachment(MimeMessage message)
    {
        var part = Assert.Single(message.Attachments.OfType<MimePart>());
        using var stream = new MemoryStream();
        part.Content!.DecodeTo(stream);
        return (part.FileName ?? "", stream.ToArray());
    }
}
