namespace TellTail.Core;

/// <summary>
/// What users are told of a failure inside the server: a store that can't be read, a backup that can't be written. Such
/// messages may name the server's files, hosts and databases. That is fine for an install's own users; a tenant's container
/// has another one, which keeps them in the server's log.
/// </summary>
public class FailureText
{
    /// <summary>What to show for <paramref name="exception"/>, wherever it is shown or kept (a status, an error, an audit entry).</summary>
    public virtual string Of(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Message;
    }
}
