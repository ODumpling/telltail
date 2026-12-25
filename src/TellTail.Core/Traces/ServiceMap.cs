using TellTail.Query;

namespace TellTail.Core.Traces;

/// <summary>
/// Parameters for <see cref="ITraceQuery.GetServiceMapAsync"/>: the services that handled spans starting in
/// [<see cref="From"/>, <see cref="To"/>), and the calls between them.
/// </summary>
/// <remarks>
/// <para>
/// A span is an <em>entry</em> into its service when it has no parent (or names itself as its parent), its parent isn't
/// stored, its parent belongs to another service, or it is a <see cref="SpanKinds.Server"/> or
/// <see cref="SpanKinds.Consumer"/> span whose parent is a <see cref="SpanKinds.Client"/> or
/// <see cref="SpanKinds.Producer"/> span (a service calling itself). A service node counts its entry spans; an entry
/// span whose parent is stored is also a call on the edge parent service → child service (an edge from a service to
/// itself for a call within it). Requests, errors and latency are the entry span's (on a typical client → server pair,
/// the server span's).
/// </para>
/// <para>
/// A <see cref="SpanKinds.Client"/> or <see cref="SpanKinds.Producer"/> span none of whose stored children answers a
/// call (a server or consumer span), makes one to a target it names (a client or producer span with one of the
/// attributes below) or belongs to another service is a call to something that sends no spans: internal (or
/// unspecified) children in its own service or without a service, such as a connection or DNS lookup, and client or
/// producer children naming no target leave the call standing, and of nested client or producer spans the innermost
/// that names a target counts (a span without a service is in another service only as a server or consumer span, and
/// is otherwise no entry either). Some shapes still count one call twice, by the outer client span and by what is
/// inside it: a client span under an internal span under a client span (a retry); a server span of another service
/// under an internal span under a client span; and a server or consumer span under a client or producer span naming
/// no target under one naming a target. It is named by the
/// first string attribute it has of <c>peer.service</c> (a
/// <see cref="ServiceMapNodeKinds.Service"/>), <c>db.system.name</c> or <c>db.system</c> (a
/// <see cref="ServiceMapNodeKinds.Database"/>), <c>messaging.system</c> (<see cref="ServiceMapNodeKinds.Messaging"/>),
/// then <c>server.address</c> or <c>net.peer.name</c> (<see cref="ServiceMapNodeKinds.External"/>); one named only
/// by an address whose parent is a client or producer span naming <c>peer.service</c> is a call to that service when it
/// has no service or is in its parent's, and one without a service is a call from its parent's service (only as such a
/// call: a server span under a client span without a service is a call from no service, and a span under one in the
/// client's parent's service, answering no call, hides its call and is an entry from no service). Those
/// calls are measured by the client span, and are the target node's own numbers when it sends no spans.
/// </para>
/// <para>
/// Parents and children are looked up <see cref="Margin"/> either side of the range (a call starting just before the
/// range, a child starting just after it); a span sent more than once counts once, as its first stored copy among the
/// copies starting in that lookup window.
/// </para>
/// </remarks>
public sealed record ServiceMapQuery
{
    /// <summary>Most nodes, and most edges, a map returns (the API takes at most <c>Query:MaxRows</c>).</summary>
    public const int DefaultLimit = 1000;

    /// <summary>The range the API maps when the request gives no <c>from</c>: this long before <c>to</c>.</summary>
    public static readonly TimeSpan DefaultRange = TimeSpan.FromHours(1);

    /// <summary>How far either side of the range parents and children are looked up.</summary>
    public static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);

    public required DateTimeOffset From { get; init; }

    public required DateTimeOffset To { get; init; }

    /// <summary>Most nodes and most edges, the busiest first.</summary>
    public int Limit { get; init; } = DefaultLimit;

    /// <summary>
    /// A TQL filter parsed for <see cref="TqlTarget.Spans"/> (a caller's access policy) that every span the map reads must
    /// match, before its copies are told apart: a span outside it is neither counted nor anyone's parent or child, so a
    /// span whose parent is outside it counts as one whose parent isn't stored (an entry). Null for every span.
    /// </summary>
    public Predicate? Scope { get; init; }

    /// <summary>Where parents and children are looked up: the range widened by <see cref="Margin"/>, within the representable times.</summary>
    public (DateTimeOffset From, DateTimeOffset To) LookupWindow =>
        (From - DateTimeOffset.MinValue > Margin ? From - Margin : DateTimeOffset.MinValue,
         DateTimeOffset.MaxValue - To > Margin ? To + Margin : DateTimeOffset.MaxValue);
}

/// <summary>What a service map node stands for.</summary>
public static class ServiceMapNodeKinds
{
    /// <summary>A service: one that sends spans (<c>service.name</c>), or one named by its callers' <c>peer.service</c>.</summary>
    public const string Service = "service";

    /// <summary>A database named by its callers' <c>db.system.name</c> / <c>db.system</c>.</summary>
    public const string Database = "database";

    /// <summary>A messaging system named by its producers' <c>messaging.system</c>.</summary>
    public const string Messaging = "messaging";

    /// <summary>A host named by its callers' <c>server.address</c> / <c>net.peer.name</c>.</summary>
    public const string External = "external";
}

/// <summary>
/// Calls in the range: how many, how many failed (status <see cref="SpanStatuses.Error"/>), and the 50th, 95th and 99th
/// percentile durations in nanoseconds (interpolated linearly between the closest ranks).
/// </summary>
public sealed record ServiceMapStats(long Requests, long Errors, double P50Ns, double P95Ns, double P99Ns);

/// <summary>
/// A node: a service (<paramref name="Name"/> null for spans without one) or something its calls reach. A node added
/// for an end of a kept edge has null <paramref name="Stats"/>: when <paramref name="Truncated"/>, the map has more
/// nodes than its limit and this one isn't among the busiest (its calls, if any, are left out); otherwise it has no
/// calls of its own in the range (it only calls others).
/// </summary>
public sealed record ServiceMapNode(string? Name, string Kind, ServiceMapStats? Stats, bool Truncated = false);

/// <summary>Calls from service <paramref name="Source"/> to node (<paramref name="TargetKind"/>, <paramref name="Target"/>).</summary>
public sealed record ServiceMapEdge(string? Source, string? Target, string TargetKind, ServiceMapStats Stats);

/// <summary>
/// A service map: nodes and edges, each busiest first. <paramref name="Truncated"/> when the limit left out nodes or
/// edges with calls.
/// </summary>
public sealed record ServiceMap(IReadOnlyList<ServiceMapNode> Nodes, IReadOnlyList<ServiceMapEdge> Edges, bool Truncated)
{
    /// <summary>
    /// The map of the first <paramref name="limit"/> of <paramref name="nodes"/> (those with calls, busiest first) and of
    /// <paramref name="edges"/> (busiest first), truncated when either has more; plus, after the nodes, one without
    /// <see cref="ServiceMapNode.Stats"/> for every end of a kept edge that isn't among them: a service that only called
    /// others in the range, or, when there are more nodes than the limit, possibly a node the limit left out
    /// (<see cref="ServiceMapNode.Truncated"/>; the stores return one node past the limit, so which isn't known). An end
    /// that is one of the nodes past the limit is added with its numbers.
    /// </summary>
    public static ServiceMap Create(IReadOnlyList<ServiceMapNode> nodes, IReadOnlyList<ServiceMapEdge> edges, int limit)
    {
        var keptEdges = edges.Take(limit).ToList();
        var all = nodes.Take(limit).ToList();
        var nodesTruncated = nodes.Count > limit;
        var past = nodes.Skip(limit).ToDictionary(n => (n.Kind, n.Name));
        var known = all.Select(n => (n.Kind, n.Name)).ToHashSet();
        foreach (var edge in keptEdges)
        {
            foreach (var (kind, name) in new[] { (ServiceMapNodeKinds.Service, edge.Source), (edge.TargetKind, edge.Target) })
            {
                if (known.Add((kind, name)))
                {
                    all.Add(past.GetValueOrDefault((kind, name)) ?? new ServiceMapNode(name, kind, null, nodesTruncated));
                }
            }
        }

        return new ServiceMap(all, keptEdges, nodes.Count > limit || edges.Count > limit);
    }
}