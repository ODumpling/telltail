namespace TellTail.Ingest;

/// <summary>An incoming event could not be normalized; the message says why.</summary>
public sealed class InvalidEventException(string message) : FormatException(message);
