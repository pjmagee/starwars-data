using StarWarsData.Models.Queries;

namespace StarWarsData.Tests.Unit.Frontend;

[TestClass]
[TestCategory(TestTiers.Unit)]
public class GraphNodeCapTests
{
    static RelationshipGraphNode N(int id) => new() { Id = id, Name = $"n{id}" };

    static RelationshipGraphEdge E(int from, int to, double weight = 0.5, string label = "rel") =>
        new()
        {
            FromId = from,
            ToId = to,
            Weight = weight,
            Label = label,
        };

    /// <summary>A hub (id 1) with <paramref name="spokes"/> neighbours (ids 2..spokes+1).</summary>
    static RelationshipGraphResult Star(int spokes) =>
        new()
        {
            RootId = 1,
            RootName = "Coruscant",
            Nodes = [N(1), .. Enumerable.Range(2, spokes).Select(N)],
            Edges = [.. Enumerable.Range(2, spokes).Select(i => E(1, i, label: "hosted_battle"))],
        };

    [TestMethod]
    public void Apply_GraphFits_ReturnsSameInstance()
    {
        var g = Star(10);
        Assert.AreSame(g, GraphNodeCap.Apply(g, 50));
        Assert.AreSame(g, GraphNodeCap.Apply(g, 0), "0 means All");
    }

    [TestMethod]
    public void Apply_LargeStar_KeepsRootAndCapsNodesAndEdges()
    {
        var g = Star(150);
        var capped = GraphNodeCap.Apply(g, 25);

        Assert.AreEqual(25, capped.Nodes.Count);
        Assert.IsTrue(capped.Nodes.Any(n => n.Id == 1), "root is always kept");
        Assert.AreEqual(24, capped.Edges.Count);
        var kept = capped.Nodes.Select(n => n.Id).ToHashSet();
        Assert.IsTrue(capped.Edges.All(e => kept.Contains(e.FromId) && kept.Contains(e.ToId)), "no edge may reference a dropped node");
        Assert.AreEqual(1, capped.RootId);
        Assert.AreEqual(151, g.Nodes.Count, "the input is not mutated");
    }

    [TestMethod]
    public void SelectNodeIds_PrefersHigherDegreeNeighbours()
    {
        // Root 1 → 2..10. Node 5 and 7 also link to extra leaves 20..24 / 30..31.
        var g = Star(9);
        var nodes = g.Nodes.ToList();
        var edges = g.Edges.ToList();
        foreach (var leaf in Enumerable.Range(20, 5))
        {
            nodes.Add(N(leaf));
            edges.Add(E(5, leaf));
        }
        foreach (var leaf in Enumerable.Range(30, 2))
        {
            nodes.Add(N(leaf));
            edges.Add(E(7, leaf));
        }
        g = new RelationshipGraphResult
        {
            RootId = 1,
            Nodes = nodes,
            Edges = edges,
        };

        var keep = GraphNodeCap.SelectNodeIds(g, 3);

        CollectionAssert.AreEquivalent(new[] { 1, 5, 7 }, keep.ToArray());
    }

    [TestMethod]
    public void SelectNodeIds_EdgeWeightBreaksDegreeTies()
    {
        var g = new RelationshipGraphResult
        {
            RootId = 1,
            Nodes = [N(1), N(2), N(3), N(4)],
            Edges = [E(1, 2, 0.2), E(1, 3, 0.9), E(1, 4, 0.5)],
        };

        CollectionAssert.AreEquivalent(new[] { 1, 3 }, GraphNodeCap.SelectNodeIds(g, 2).ToArray());
    }

    [TestMethod]
    public void SelectNodeIds_KeepsSubgraphConnectedToRoot()
    {
        // A dense clique 10..14 hangs off root 1 only through node 2. A high-degree node far
        // from the root must not be picked before the bridge that connects it.
        var nodes = new List<RelationshipGraphNode> { N(1), N(2), N(3) };
        var edges = new List<RelationshipGraphEdge> { E(1, 2), E(1, 3), E(2, 10) };
        for (var a = 10; a <= 14; a++)
        {
            nodes.Add(N(a));
            for (var b = a + 1; b <= 14; b++)
                edges.Add(E(a, b));
        }
        var g = new RelationshipGraphResult
        {
            RootId = 1,
            Nodes = nodes,
            Edges = edges,
        };

        var keep = GraphNodeCap.SelectNodeIds(g, 3);

        Assert.IsTrue(keep.Contains(1));
        Assert.IsTrue(keep.Contains(2), "the bridge to the clique is taken first");
        Assert.IsTrue(keep.Contains(10), "then the clique node reachable through it");
    }

    [TestMethod]
    public void SelectNodeIds_IsDeterministic()
    {
        var g = Star(150);
        var a = GraphNodeCap.SelectNodeIds(g, 50).Order().ToArray();
        var b = GraphNodeCap.SelectNodeIds(g, 50).Order().ToArray();
        CollectionAssert.AreEqual(a, b);
        // Equal rank → lowest ids win.
        CollectionAssert.AreEqual(Enumerable.Range(1, 50).ToArray(), a);
    }

    [TestMethod]
    public void SelectNodeIds_TiedNeighbours_RoundRobinAcrossLabels()
    {
        // One-hop star from Coruscant: homeworld_of neighbours have the lowest ids, but a
        // cap must still keep some hosted battles and headquarters (each label chip stays visible).
        var nodes = new List<RelationshipGraphNode> { N(1) };
        var edges = new List<RelationshipGraphEdge>();
        void Add(int from, int count, string label)
        {
            foreach (var id in Enumerable.Range(from, count))
            {
                nodes.Add(N(id));
                edges.Add(E(1, id, 0.7, label));
            }
        }
        Add(10, 30, "homeworld_of");
        Add(100, 30, "hosts_headquarters");
        Add(1000, 30, "hosted_battle");
        var g = new RelationshipGraphResult
        {
            RootId = 1,
            Nodes = nodes,
            Edges = edges,
        };

        var keep = GraphNodeCap.SelectNodeIds(g, 10);

        Assert.AreEqual(10, keep.Count);
        Assert.AreEqual(3, keep.Count(id => id is >= 10 and < 40));
        Assert.AreEqual(3, keep.Count(id => id is >= 100 and < 130));
        Assert.AreEqual(3, keep.Count(id => id >= 1000));
    }

    [TestMethod]
    public void SelectNodeIds_DisconnectedNodesFillRemainingSlots()
    {
        var g = new RelationshipGraphResult
        {
            RootId = 1,
            Nodes = [N(1), N(2), N(3), N(4), N(5)],
            Edges = [E(1, 2), E(3, 4), E(3, 5)],
        };

        var keep = GraphNodeCap.SelectNodeIds(g, 3);

        CollectionAssert.AreEquivalent(new[] { 1, 2, 3 }, keep.ToArray());
    }

    [TestMethod]
    public void InitialCap_OnlyCapsLargeGraphs()
    {
        Assert.AreEqual(0, GraphNodeCap.InitialCap(40));
        Assert.AreEqual(0, GraphNodeCap.InitialCap(GraphNodeCap.LargeGraphThreshold));
        Assert.AreEqual(GraphNodeCap.DefaultCap, GraphNodeCap.InitialCap(151));
    }
}
