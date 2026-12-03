namespace TellTail.Core.Cluster;

/// <summary>
/// Decides which node runs singleton background jobs (alerts, retention). One node: always this one. Scaled mode:
/// whichever node holds the cluster lock; the term ends (its token is cancelled) as soon as the lock may be lost.
/// </summary>
public interface ILeaderElection
{
    /// <summary>Waits until this node leads; returns a token that is cancelled when that leadership term ends.</summary>
    ValueTask<CancellationToken> WaitForLeadershipAsync(CancellationToken cancellationToken);
}

/// <summary>The single-node default: this node leads from the start, for good.</summary>
public sealed class SingleNodeLeaderElection : ILeaderElection
{
    public ValueTask<CancellationToken> WaitForLeadershipAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(CancellationToken.None);
}

public static class LeaderElectionExtensions
{
    /// <summary>
    /// Runs <paramref name="job"/> once per leadership term, with a token cancelled when the term ends or
    /// <paramref name="stoppingToken"/> fires, so a node that loses the lock stops at once. Returns (by throwing
    /// <see cref="OperationCanceledException"/>) only when stopping.
    /// </summary>
    public static async Task RunWhileLeaderAsync(this ILeaderElection election, Func<CancellationToken, Task> job, CancellationToken stoppingToken)
    {
        while (true)
        {
            var term = await election.WaitForLeadershipAsync(stoppingToken);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, term);
            try
            {
                await job(linked.Token);
                // A job that finishes early still owns the term: wait it out rather than restart it.
                await Task.Delay(Timeout.Infinite, linked.Token);
            }
            catch (OperationCanceledException) when (term.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
            {
            }
        }
    }
}
