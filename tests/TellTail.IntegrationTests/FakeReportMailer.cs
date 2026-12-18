using System.Collections.Concurrent;
using MimeKit;
using TellTail.Alerts;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>Records the report email it is given instead of sending it; fails the destinations <see cref="Failing"/> names.</summary>
public sealed class FakeReportMailer : IReportMailer
{
    public ConcurrentQueue<MimeMessage> Messages { get; } = new();

    /// <summary>Destinations (as the runner names them, e.g. <c>recipients</c>) whose sends fail.</summary>
    public ConcurrentDictionary<string, string> Failing { get; } = new();

    public (MailboxAddress? From, string? Error) Sender() => (MailboxAddress.Parse("TellTail <reports@telltail.test>"), null);

    public Task<DeliveryResult> SendAsync(MimeMessage message, string destination, CancellationToken cancellationToken)
    {
        foreach (var (name, error) in Failing)
        {
            if (destination.Contains(name, StringComparison.Ordinal))
            {
                return Task.FromResult(new DeliveryResult(1, error));
            }
        }

        Messages.Enqueue(message);
        return Task.FromResult(new DeliveryResult(1, null));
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
