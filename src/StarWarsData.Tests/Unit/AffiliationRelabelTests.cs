using StarWarsData.Models.Entities;
using StarWarsData.Services.KnowledgeGraph.Definitions;
using StarWarsData.Services.KnowledgeGraph.NodeBuilders;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Issue #75: the generic infobox <c>Affiliation</c> field is relabelled by source and target
/// class (<see cref="AffiliationRelabel"/>) after the per-type refinements run.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class AffiliationRelabelTests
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
    [DataRow(KgNodeTypes.Weapon, "Boba Fett", KgNodeTypes.Character, "used_by")]
    [DataRow("Lightsaber", "Ajunta Pall", KgNodeTypes.Character, "used_by")]
    [DataRow("Armor", "Mirta Gev", KgNodeTypes.Character, "used_by")]
    [DataRow("RepulsorliftVehicle", "Durge", KgNodeTypes.Character, "used_by")]
    [DataRow(KgNodeTypes.Weapon, "Akwin", KgNodeTypes.Species, "used_by")]
    [DataRow("AquaticVehicle", "Kaminoans", KgNodeTypes.Species, "used_by")]
    [DataRow("Structure", "Yoda", KgNodeTypes.Character, "owned_by")]
    [DataRow("Location", "Sturg Ganna", KgNodeTypes.Character, "owned_by")]
    [DataRow(KgNodeTypes.Weapon, "Hunters of the Outer Rim", KgNodeTypes.Event, "involved_in_event")]
    [DataRow(KgNodeTypes.Character, "Hunters of the Outer Rim", KgNodeTypes.Event, "involved_in_event")]
    [DataRow(KgNodeTypes.Food, "Feast of Prosperity", "Holiday", "involved_in_event")]
    [DataRow(KgNodeTypes.Food, "Oga's Cantina", "Structure", "served_at")]
    [DataRow(KgNodeTypes.Food, "Docking Bay 7", "Store", "served_at")]
    [DataRow(KgNodeTypes.Character, "Korriban Sith Academy", "Structure", "based_at")]
    [DataRow(KgNodeTypes.Droid, "Mos Eisley Cantina", "Store", "based_at")]
    [DataRow(KgNodeTypes.Character, "Peragus Mining Facility", KgNodeTypes.SpaceStation, "based_at")]
    [DataRow("Family", "Royal Imperial Academy", "Structure", "based_at")]
    [DataRow(KgNodeTypes.Character, "FarStar", KgNodeTypes.IndividualShip, "serves_aboard")]
    [DataRow(KgNodeTypes.Droid, "FarStar", KgNodeTypes.IndividualShip, "serves_aboard")]
    [DataRow(KgNodeTypes.Food, "Tuggs' Grub", KgNodeTypes.IndividualShip, "served_at")]
    [DataRow(KgNodeTypes.Weapon, "Millennium Falcon", KgNodeTypes.IndividualShip, "located_aboard")]
    [DataRow(KgNodeTypes.IndividualShip, "FarStar", KgNodeTypes.IndividualShip, "located_aboard")]
    [DataRow("Band", "Aurorient Express", KgNodeTypes.IndividualShip, "located_aboard")]
    [DataRow("DroidSeries", "Star of Empire", KgNodeTypes.IndividualShip, "located_aboard")]
    public void Affiliation_is_relabelled_by_source_and_target(string sourceType, string target, string targetType, string expected)
    {
        // The Character template spells the field "Affiliation(s)".
        var field = sourceType == KgNodeTypes.Character ? "Affiliation(s)" : "Affiliation";
        var edge = SingleEdge(sourceType, field, target, targetType);

        Assert.AreEqual(expected, edge.Label);
        Assert.AreEqual(field, edge.Meta?.SourceFieldLabel, "The source field is kept for audit.");
    }

    [TestMethod]
    [DataRow(KgNodeTypes.Character, "Affiliation(s)", "Jabba Desilijic Tiure", KgNodeTypes.Character)]
    [DataRow(KgNodeTypes.Organization, "Affiliation", "Odion", KgNodeTypes.Character)]
    [DataRow("City", "Affiliation", "Wookiees", KgNodeTypes.Species)]
    [DataRow("Deity", "Affiliation", "Ewoks", KgNodeTypes.Species)]
    [DataRow(KgNodeTypes.CelestialBody, "Affiliation", "Corporate Sector", "Sector")]
    [DataRow(KgNodeTypes.Character, "Affiliation(s)", "Naboo", KgNodeTypes.CelestialBody)]
    [DataRow(KgNodeTypes.Weapon, "Affiliation", "Galactic Empire", KgNodeTypes.Government)]
    public void Genuine_allegiances_keep_affiliated_with(string sourceType, string field, string target, string targetType) =>
        Assert.AreEqual("affiliated_with", SingleEdge(sourceType, field, target, targetType).Label);

    [TestMethod]
    public void Per_type_refinements_run_first()
    {
        Assert.AreEqual("has_ethnicity", SingleEdge(KgNodeTypes.Character, "Affiliation(s)", "Mandalorians", KgNodeTypes.Species).Label, "Character → Species stays has_ethnicity.");
        Assert.AreEqual("from_city", SingleEdge(KgNodeTypes.Character, "Affiliation(s)", "Theed", "City").Label, "Character → City stays from_city.");
        Assert.AreEqual("owned_by", SingleEdge(KgNodeTypes.Droid, "Affiliation", "Luke Skywalker", KgNodeTypes.Character).Label, "Droid → Character stays owned_by.");
        Assert.AreEqual("designed_for", SingleEdge(KgNodeTypes.StarshipClass, "Affiliation", "Yuuzhan Vong", KgNodeTypes.Species).Label, "StarshipClass → Species stays designed_for.");
    }

    [TestMethod]
    public void Other_fields_and_unresolved_targets_are_left_alone()
    {
        var edges = new List<RelationshipEdge>
        {
            new()
            {
                ToId = 0,
                Label = "affiliated_with",
                Meta = new EdgeMeta { SourceFieldLabel = "Affiliation" },
            },
            new()
            {
                ToId = 200,
                Label = "affiliated_with",
                Meta = new EdgeMeta { SourceFieldLabel = "Affiliations involved" },
            },
        };
        var ctx = NodeBuilderContexts.SingleLinkedField(KgNodeTypes.Weapon, "Affiliation", "X", "Structure");

        AffiliationRelabel.Apply(ctx, edges);

        Assert.IsTrue(edges.All(e => e.Label == "affiliated_with"));
    }

    [TestMethod]
    [DataRow("apprentice_of", null, true)]
    [DataRow("apprentice_of", "Jedi Master Yoda", true)]
    [DataRow("affiliated_with", null, false)]
    [DataRow("affiliated_with", "General Grievous", true)]
    [DataRow("armed_with", null, false)]
    public void Title_is_a_qualifier_on_person_labels_unless_it_is_a_whole_value_on_a_label_that_accepts_groups(string label, string? rawValue, bool expected) =>
        Assert.AreEqual(expected, InfoboxDefinitionRegistry.IsTitleQualifier(label, rawValue));

    [TestMethod]
    public void Every_new_label_is_declared_and_covers_what_it_receives()
    {
        var declared = FieldSemantics.Relationships.Values.ToLookup(d => d.Label, StringComparer.OrdinalIgnoreCase);
        foreach (
            var label in new[]
            {
                AffiliationRelabel.UsedBy,
                AffiliationRelabel.OwnedBy,
                AffiliationRelabel.InvolvedInEvent,
                AffiliationRelabel.ServedAt,
                AffiliationRelabel.BasedAt,
                AffiliationRelabel.ServesAboard,
                AffiliationRelabel.LocatedAboard,
            }
        )
            Assert.AreNotEqual(0, declared[label].Count(), $"{label} has no FieldSemantics entry.");

        var affiliated = declared["affiliated_with"].SelectMany(d => d.ExpectedTargetTypes).ToHashSet();
        foreach (var kept in new[] { KgNodeTypes.Character, KgNodeTypes.Species, KgNodeTypes.CelestialBody })
            Assert.IsTrue(affiliated.Contains(kept), $"affiliated_with keeps {kept} targets, so its range must declare it.");

        foreach (var vesselLabel in new[] { AffiliationRelabel.ServesAboard, AffiliationRelabel.ServedAt, AffiliationRelabel.LocatedAboard })
            Assert.IsTrue(
                declared[vesselLabel].SelectMany(d => d.ExpectedTargetTypes).Contains(KgNodeTypes.IndividualShip),
                $"{vesselLabel} receives ship targets from Affiliation, so its range must declare IndividualShip."
            );
    }
}
