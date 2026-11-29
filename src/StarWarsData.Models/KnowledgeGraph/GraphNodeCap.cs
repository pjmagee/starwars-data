namespace StarWarsData.Models.Queries;

/// <summary>
/// Trims a <see cref="RelationshipGraphResult"/> to at most N nodes for display, so a hub
/// entity (Coruscant has ~150 "hosted battle" neighbours) does not render as an unreadable
/// hairball. Used by the shared GraphViewer's "Max nodes" control.
/// </summary>
/// <remarks>
/// Selection grows outward from the root: at each step the highest-ranked node adjacent to
/// the kept set is added, so the kept subgraph stays connected to the root. A node's rank is
/// its weighted degree in the full graph (sum of incident edge weights), then its plain
/// degree, then a round-robin over relationship labels (so a one-hop star with three label
/// chips keeps some of each instead of whichever label has the lowest page ids), then its id. Nodes that no edge connects to the kept set are
/// only taken once every connected node is in. Edges are kept when both endpoints are.
/// </remarks>
public static class GraphNodeCap
{
    /// <summary>Choices offered by the Max nodes control; 0 means "All".</summary>
    public static readonly IReadOnlyList<int> Options = [25, 50, 100, 0];

    /// <summary>Above this many nodes the viewer starts capped instead of showing all.</summary>
    public const int LargeGraphThreshold = 50;

    /// <summary>The cap a large graph starts with.</summary>
    public const int DefaultCap = 50;

    /// <summary>The cap to start with for a graph of <paramref name="nodeCount"/> nodes: 0 (all) for small graphs.</summary>
    public static int InitialCap(int nodeCount) => nodeCount > LargeGraphThreshold ? DefaultCap : 0;

    /// <summary>
    /// Returns <paramref name="graph"/> unchanged when it already fits (or <paramref name="maxNodes"/>
    /// is 0 or less), otherwise a copy holding the root plus the best-ranked <c>maxNodes - 1</c>
    /// other nodes and the edges among them.
    /// </summary>
    public static RelationshipGraphResult Apply(RelationshipGraphResult graph, int maxNodes)
    {
        if (maxNodes <= 0 || graph.Nodes.Count <= maxNodes)
            return graph;

        var keep = SelectNodeIds(graph, maxNodes);
        return new RelationshipGraphResult
        {
            RootId = graph.RootId,
            RootName = graph.RootName,
            Nodes = [.. graph.Nodes.Where(n => keep.Contains(n.Id))],
            Edges = [.. graph.Edges.Where(e => keep.Contains(e.FromId) && keep.Contains(e.ToId))],
            Truncated = graph.Truncated,
        };
    }

    /// <summary>The ids of the nodes <see cref="Apply"/> keeps.</summary>
    public static HashSet<int> SelectNodeIds(RelationshipGraphResult graph, int maxNodes)
    {
        var nodeIds = graph.Nodes.Select(n => n.Id).ToHashSet();
        if (maxNodes <= 0 || nodeIds.Count <= maxNodes)
            return nodeIds;

        var weighted = new Dictionary<int, double>();
        var degree = new Dictionary<int, int>();
        var adjacency = new Dictionary<int, List<int>>();
        var primaryEdge = new Dictionary<int, RelationshipGraphEdge>();
        foreach (var id in nodeIds)
        {
            weighted[id] = 0;
            degree[id] = 0;
            adjacency[id] = [];
        }

        foreach (var e in graph.Edges)
        {
            if (!nodeIds.Contains(e.FromId) || !nodeIds.Contains(e.ToId) || e.FromId == e.ToId)
                continue;
            var w = EdgeWeight(e);
            weighted[e.FromId] += w;
            weighted[e.ToId] += w;
            degree[e.FromId]++;
            degree[e.ToId]++;
            adjacency[e.FromId].Add(e.ToId);
            adjacency[e.ToId].Add(e.FromId);
            foreach (var end in (int[])[e.FromId, e.ToId])
                if (!primaryEdge.TryGetValue(end, out var p) || w > EdgeWeight(p) || (w == EdgeWeight(p) && string.CompareOrdinal(e.Label, p.Label) < 0))
                    primaryEdge[end] = e;
        }

        // Position of each node among nodes sharing its strongest edge's label, best first.
        var withinLabel = new Dictionary<int, int>();
        foreach (var group in nodeIds.GroupBy(id => primaryEdge.TryGetValue(id, out var p) ? p.Label : string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            var i = 0;
            foreach (var id in group.OrderByDescending(id => weighted[id]).ThenByDescending(id => degree[id]).ThenBy(id => id))
                withinLabel[id] = i++;
        }

        // Higher rank sorts first; PriorityQueue dequeues the smallest priority.
        var byRank = Comparer<int>.Create(
            (a, b) =>
            {
                var c = weighted[b].CompareTo(weighted[a]);
                if (c != 0)
                    return c;
                c = degree[b].CompareTo(degree[a]);
                if (c != 0)
                    return c;
                c = withinLabel[a].CompareTo(withinLabel[b]);
                return c != 0 ? c : a.CompareTo(b);
            }
        );

        var kept = new HashSet<int>();
        var frontier = new PriorityQueue<int, int>(byRank);
        var queued = new HashSet<int>();

        void Take(int id)
        {
            kept.Add(id);
            foreach (var next in adjacency[id])
                if (!kept.Contains(next) && queued.Add(next))
                    frontier.Enqueue(next, next);
        }

        // Root first (when it is in the graph), otherwise the best-ranked node seeds the growth.
        var remaining = nodeIds.OrderBy(id => id, byRank).ToList();
        Take(nodeIds.Contains(graph.RootId) ? graph.RootId : remaining[0]);

        while (kept.Count < maxNodes)
        {
            if (frontier.TryDequeue(out var id, out _))
            {
                if (!kept.Contains(id))
                    Take(id);
                continue;
            }

            // Disconnected from everything kept so far: start a new component at its best node.
            var seed = remaining.FindIndex(n => !kept.Contains(n));
            if (seed < 0)
                break;
            Take(remaining[seed]);
        }

        return kept;
    }

    static double EdgeWeight(RelationshipGraphEdge e) => e.Weight > 0 ? e.Weight : 0.5;
}
