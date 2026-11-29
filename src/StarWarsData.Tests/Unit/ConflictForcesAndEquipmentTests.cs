using StarWarsData.Models.Entities;
using StarWarsData.Services.KnowledgeGraph.Definitions;
using StarWarsData.Services.KnowledgeGraph.NodeBuilders;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Issue #76: Mission <c>ppl</c> forces, possessive belligerent sides
/// (<see cref="ConflictSideEncoder"/>) and equipment links to the component's maker
/// (<see cref="EquipmentMakerRelabel"/>).
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class ConflictForcesAndEquipmentTests
{
    static IReadOnlyList<RelationshipEdge> Build(NodeBuilderContext ctx)
    {
        var builders = NodeBuilderRegistry.CreateBuilders();
        var builder = builders.TryGetValue(ctx.Type, out var b) ? b : new DefaultNodeBuilder(ctx.Type);
        return builder.Build(ctx).Edges;
    }

    // ── Mission ppl fields ──

    [TestMethod]
    [DataRow(KgNodeTypes.StarshipClass)]
    [DataRow(KgNodeTypes.IndividualShip)]
    [DataRow("GroundVehicle")]
    [DataRow("DroidSeries")]
    [DataRow(KgNodeTypes.Organization)]
    [DataRow("Religion")]
    [DataRow(KgNodeTypes.MilitaryUnit)]
    [DataRow(KgNodeTypes.Species)]
    [DataRow("")]
    public void Mission_ppl_target_that_is_not_a_person_becomes_forces_involved(string targetType)
    {
        var edge = Build(NodeBuilderContexts.SingleLinkedField(KgNodeTypes.Mission, "ppl2", "T-65 X-wing starfighters", targetType)).Single();

        Assert.AreEqual("forces_involved", edge.Label);
        Assert.AreEqual(2, edge.Meta?.SideIndex, "The side index is kept.");
    }

    [TestMethod]
    [DataRow(KgNodeTypes.Character)]
    [DataRow(KgNodeTypes.Droid)]
    [DataRow(KgNodeTypes.CelestialBody)]
    public void Mission_ppl_people_and_other_targets_stay_participants(string targetType) =>
        Assert.AreEqual("participants", Build(NodeBuilderContexts.SingleLinkedField(KgNodeTypes.Mission, "ppl1", "Ezra Bridger", targetType)).Single().Label);

    [TestMethod]
    [DataRow("Captain Bolvan", "Captain", "Bolvan")]
    [DataRow("Jedi youngling Kildo", "youngling", "Kildo")]
    [DataRow("Ogomoor, majordomo for Soergg the Hutt", "majordomo", "Ogomoor")]
    public void Mission_ppl_title_or_role_of_a_named_person_is_dropped(string value, string title, string person)
    {
        var ctx = NodeBuilderContexts.MultiLinkField(KgNodeTypes.Mission, "ppl1", value, (title, ""), (person, KgNodeTypes.Character));

        var edge = Build(ctx).Single();

        Assert.AreEqual(person, edge.ToName);
        Assert.AreEqual("participants", edge.Label);
        Assert.AreEqual(1, edge.Meta?.SideIndex);
    }

    [TestMethod]
    public void Mission_ppl_generic_links_without_a_person_stay_forces()
    {
        var ctx = NodeBuilderContexts.MultiLinkField(KgNodeTypes.Mission, "ppl2", "2 Black Sun transports", ("Black Sun", KgNodeTypes.Organization), ("transports", ""));

        var labels = Build(ctx).ToDictionary(e => e.ToName, e => e.Label);

        Assert.AreEqual("forces_involved", labels["Black Sun"]);
        Assert.AreEqual("forces_involved", labels["transports"], "A link that is not a node is a generic force when no person is named.");
    }

    // ── Possessive belligerent sides ──

    [TestMethod]
    [DataRow("Revan's", "Darth Revan's Sith Empire")]
    [DataRow("Darth Malak", "Darth Malak's Sith Empire")]
    [DataRow("Gault Rennow", "Gault Rennow's crew")]
    [DataRow("Arcann", "Arcann’s loyalists")]
    [DataRow("Jabba Desilijic Tiure", "Jabba Desilijic Tiure' forces")]
    [DataRow("Beilert Valance's", null)]
    public void Possessive_side_names_are_detected(string linkText, string? raw) => Assert.IsTrue(ConflictSideEncoder.IsPossessive(linkText, raw));

    [TestMethod]
    [DataRow("Gaen Drommel", "Admiral Gaen Drommel")]
    [DataRow("Mahk'khar", "Mahk'khar")]
    [DataRow("Anakin Skywalker", null)]
    [DataRow("Rogoe", "Boss Rogoe")]
    public void Plain_side_names_are_not_possessive(string linkText, string? raw) => Assert.IsFalse(ConflictSideEncoder.IsPossessive(linkText, raw));

    [TestMethod]
    public void Possessive_person_side_becomes_commanded_by_with_its_side_index()
    {
        var ctx = NodeBuilderContexts.MultiLinkField(KgNodeTypes.Battle, "side2", "Darth Malak's Sith Empire", ("Darth Malak", KgNodeTypes.Character), ("Sith Empire", KgNodeTypes.Government));

        var edges = Build(ctx).ToDictionary(e => e.ToName);

        Assert.AreEqual("commanded_by", edges["Darth Malak"].Label);
        Assert.AreEqual(2, edges["Darth Malak"].Meta?.SideIndex);
        Assert.AreEqual("belligerent", edges["Sith Empire"].Label, "The group on the same side stays a belligerent.");
    }

    [TestMethod]
    public void Person_listed_plainly_as_a_side_stays_belligerent()
    {
        var edge = Build(NodeBuilderContexts.SingleLinkedField(KgNodeTypes.Duel, "side1", "X-7", KgNodeTypes.Character)).Single();

        Assert.AreEqual("belligerent", edge.Label);
        Assert.IsTrue(FieldSemantics.Relationships["side1"].ExpectedTargetTypes.Contains(KgNodeTypes.Character), "belligerent's range declares people.");
    }

    [TestMethod]
    [DataRow(null, false)]
    [DataRow("Darth Gravid", true)]
    [DataRow("Padawan Luke Skywalker", true)]
    public void Belligerent_title_is_kept_when_it_is_the_whole_side(string? rawValue, bool qualifier) =>
        // "Dark Jedi" / "Bounty hunters" as a whole side are groups; "Darth" inside "Darth Gravid" is a qualifier.
        Assert.AreEqual(qualifier, InfoboxDefinitionRegistry.IsTitleQualifier("belligerent", rawValue));

    // ── Equipment makers ──

    [TestMethod]
    [DataRow("Armament", "armed_with")]
    [DataRow("Engine unit(s)", "has_engine")]
    [DataRow("Shielding", "has_shielding")]
    [DataRow("Sensor systems", "has_sensors")]
    [DataRow("Hyperdrive system", "has_hyperdrive")]
    public void Equipment_link_to_a_company_becomes_component_made_by(string field, string equipmentLabel)
    {
        var ctx = NodeBuilderContexts.MultiLinkField(KgNodeTypes.StarshipClass, field, "ArMek SW-7 ion cannons (36)", ("ArMek", "Company"), ("SW-7 ion cannon", KgNodeTypes.Weapon));

        var edges = Build(ctx).ToDictionary(e => e.ToName);

        Assert.AreEqual("component_made_by", edges["ArMek"].Label);
        Assert.AreEqual(field, edges["ArMek"].Meta?.SourceFieldLabel, "The source field records which part the company made.");
        Assert.AreEqual(equipmentLabel, edges["SW-7 ion cannon"].Label, "The equipment link keeps its label.");
    }

    [TestMethod]
    [DataRow("armed_with", KgNodeTypes.Weapon)]
    [DataRow("has_engine", "Device")]
    [DataRow("manufactured_by", "Company")]
    [DataRow("armed_with", "")]
    public void Other_labels_and_targets_are_left_alone(string label, string targetType) => Assert.IsNull(EquipmentMakerRelabel.For(label, targetType));

    [TestMethod]
    public void New_labels_are_declared()
    {
        var declared = FieldSemantics.Relationships.Values.Select(d => d.Label).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.IsTrue(declared.Contains(ConflictSideEncoder.ForcesInvolved));
        Assert.IsTrue(declared.Contains(EquipmentMakerRelabel.ComponentMadeBy));
        foreach (var equipment in EquipmentMakerRelabel.EquipmentLabels)
            Assert.IsTrue(declared.Contains(equipment), $"{equipment} is not a FieldSemantics label: the relabel would never fire.");
    }
}
