using StarWarsData.Models.Entities;
using StarWarsData.Services.KnowledgeGraph.Definitions;
using StarWarsData.Services.KnowledgeGraph.NodeBuilders;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Issue #67: a place-ranged infobox field whose value is a vessel (Yuuzhan Vong
/// <c>Homeworld = Koros-Strohna</c>, an object <c>Location</c>-ed on a ship, …) gets the
/// <c>…_aboard</c> label instead of the place label, for every node type.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class VesselTargetRelabelTests
{
    static RelationshipEdge SingleEdge(string sourceType, string field, string targetTitle, string targetType)
    {
        var ctx = NodeBuilderContexts.SingleLinkedField(sourceType, field, targetTitle, targetType, sourceTitle: "Source");
        var builders = NodeBuilderRegistry.CreateBuilders();
        var builder = builders.TryGetValue(sourceType, out var b) ? b : new DefaultNodeBuilder(sourceType);
        var edges = builder.Build(ctx).Edges;
        Assert.AreEqual(1, edges.Count, $"{sourceType}.{field} should emit one edge.");
        return edges[0];
    }

    [TestMethod]
    [DataRow(KgNodeTypes.StarshipClass)]
    [DataRow(KgNodeTypes.IndividualShip)]
    public void Character_homeworld_on_a_vessel_becomes_home_vessel(string vesselType)
    {
        var edge = SingleEdge(KgNodeTypes.Character, "Homeworld", "Koros-Strohna", vesselType);

        Assert.AreEqual("home_vessel", edge.Label);
        Assert.AreEqual("Homeworld", edge.Meta?.SourceFieldLabel, "The source field is kept for audit.");
    }

    [TestMethod]
    [DataRow(KgNodeTypes.CelestialBody)]
    [DataRow(KgNodeTypes.SpaceStation)]
    [DataRow(KgNodeTypes.System)]
    public void Character_homeworld_on_a_place_keeps_homeworld(string placeType)
    {
        var edge = SingleEdge(KgNodeTypes.Character, "Homeworld", "Yuuzhan'tar", placeType);

        Assert.AreEqual("homeworld", edge.Label, $"A {placeType} is a place: the label stays.");
    }

    [TestMethod]
    [DataRow("located_at", KgNodeTypes.IndividualShip, "located_aboard")]
    [DataRow("located_at", KgNodeTypes.StarshipClass, "located_aboard")]
    [DataRow("headquartered_at", KgNodeTypes.IndividualShip, "headquartered_aboard")]
    [DataRow("took_place_at", KgNodeTypes.IndividualShip, "took_place_aboard")]
    [DataRow("took_place_at", "SpaceStationClass", "took_place_aboard")]
    [DataRow("found_at", KgNodeTypes.IndividualShip, "found_aboard")]
    [DataRow("found_at", "RepulsorliftVehicle", "found_aboard")]
    [DataRow("homeworld", KgNodeTypes.StarshipClass, "home_vessel")]
    public void Place_label_on_a_vessel_maps_to_its_aboard_label(string label, string targetType, string expected) => Assert.AreEqual(expected, VesselTargetRelabel.For(label, targetType));

    [TestMethod]
    [DataRow("located_at", KgNodeTypes.CelestialBody)]
    [DataRow("located_at", KgNodeTypes.SpaceStation)]
    [DataRow("took_place_at", KgNodeTypes.City)]
    [DataRow("affiliated_with", KgNodeTypes.IndividualShip)]
    [DataRow("participants", KgNodeTypes.StarshipClass)]
    [DataRow("homeworld", "")]
    public void Other_labels_and_place_targets_are_left_alone(string label, string targetType) => Assert.IsNull(VesselTargetRelabel.For(label, targetType));

    [TestMethod]
    public void Unresolved_targets_are_left_alone()
    {
        var edges = new List<RelationshipEdge>
        {
            new() { ToId = 0, Label = "homeworld" },
        };
        var ctx = NodeBuilderContexts.SingleLinkedField(KgNodeTypes.Character, "Homeworld", "X", KgNodeTypes.StarshipClass, targetPageId: 0);

        VesselTargetRelabel.Apply(ctx, edges);

        Assert.AreEqual("homeworld", edges[0].Label);
    }

    [TestMethod]
    public void Every_aboard_label_is_declared_with_the_vessel_range()
    {
        var declared = FieldSemantics.Relationships.Values.ToLookup(d => d.Label, StringComparer.OrdinalIgnoreCase);
        foreach (var aboard in VesselTargetRelabel.Labels.Values.Distinct())
        {
            var defs = declared[aboard].ToList();
            Assert.AreNotEqual(0, defs.Count, $"{aboard} has no FieldSemantics entry: the ontology would report it as undeclared.");
            foreach (var def in defs)
                CollectionAssert.AreEquivalent(VesselTargetRelabel.VesselTypes.ToList(), def.ExpectedTargetTypes.ToList(), $"{aboard}'s declared range drifted from the Craft class.");
        }
    }
}
