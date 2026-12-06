namespace TellTail.Shipping;

/// <summary>
/// A secret kept in a file (a backup passphrase file): its first line, without the line ending. The server and the
/// command-line client read such files the same way, so a file that works for one works for the other.
/// </summary>
public static class SecretFile
{
    public static string FirstLine(string text) => text.Split('\n', 2)[0].TrimEnd('\r');
}
