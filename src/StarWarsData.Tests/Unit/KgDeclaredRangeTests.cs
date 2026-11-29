using StarWarsData.Models.Entities;
using StarWarsData.Services.KnowledgeGraph.Definitions;
using StarWarsData.Services.KnowledgeGraph.NodeBuilders;
using StarWarsData.Services.KnowledgeGraph.Ontology;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Issue #74: declared ranges in <see cref="FieldSemantics"/> that were narrower than correct
/// data, and Year <c>Events</c> links to non-events (<see cref="YearEventRelabel"/>).
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class KgDeclaredRangeTests
{
    static HashSet<string> DeclaredRange(string label) =>
        FieldSemantics.Relationships.Values.Where(d => d.Label.Equals(label, StringComparison.OrdinalIgnoreCase)).SelectMany(d => d.ExpectedTargetTypes).ToHashSet(StringComparer.OrdinalIgnoreCase);

    [TestMethod]
    [DataRow("part_of_series", "TelevisionSeries")]
    [DataRow("belligerent", "Species")]
    [DataRow("used_by", "Species")]
    [DataRow("concurrent_with", "Event")]
    [DataRow("built_by", "Species")]
    [DataRow("manufactured_by", "Species")]
    [DataRow("belligerent", "CelestialBody")]
    [DataRow("has_participant", "Organization")]
    [DataRow("has_participant", "Species")]
    public void Range_covers_the_correct_data(string label, string targetType) => Assert.IsTrue(DeclaredRange(label).Contains(targetType), $"{label} should accept {targetType}.");

    [TestMethod]
    public void Every_numbered_side_field_shares_one_range()
    {
        var sides = Enumerable.Range(1, 4).Select(i => FieldSemantics.Relationships[$"side{i}"].ExpectedTargetTypes.OrderBy(t => t).ToList()).ToList();
        foreach (var side in sides.Skip(1))
            CollectionAssert.AreEqual(sides[0], side);
    }

    [TestMethod]
    public void Year_event_sentence_keeps_has_event_for_the_event_and_relabels_the_people()
    {
        var ctx = NodeBuilderContexts.MultiLinkField(
            KgNodeTypes.Year,
            "Events",
            "The Battle of Exegol results in the deaths of Darth Sidious and Rey",
            ("Battle of Exegol", KgNodeTypes.Battle),
            ("Darth Sidious", KgNodeTypes.Character),
            ("Rey", KgNodeTypes.Character)
        );

        var edges = NodeBuilderRegistry.CreateBuilders()[KgNodeTypes.Year].Build(ctx).Edges.ToDictionary(e => e.ToName, e => e.Label);

        Assert.AreEqual("has_event", edges["Battle of Exegol"]);
        Assert.AreEqual("event_involves", edges["Darth Sidious"]);
        Assert.AreEqual("event_involves", edges["Rey"]);
    }

    [TestMethod]
    [DataRow(KgNodeTypes.Event, "has_event")]
    [DataRow(KgNodeTypes.War, "has_event")]
    [DataRow("Holiday", "has_event")]
    [DataRow("Election", "has_event")]
    [DataRow("", "event_involves")]
    [DataRow(KgNodeTypes.Character, "event_involves")]
    [DataRow(KgNodeTypes.CelestialBody, "event_involves")]
    [DataRow(KgNodeTypes.Government, "event_involves")]
    public void Year_event_label_depends_on_whether_the_target_is_an_occurrence(string targetType, string expected) => Assert.AreEqual(expected, YearEventRelabel.For(targetType));

    [TestMethod]
    public void Event_involves_is_declared_and_its_range_covers_every_non_event_class_it_receives()
    {
        var range = DeclaredRange(YearEventRelabel.EventInvolves);
        Assert.AreNotEqual(0, range.Count, "event_involves needs a FieldSemantics seed or the ontology reports it as undeclared.");
        foreach (var cls in new[] { "Agent", "Group", "Place", "Lifeform", "Craft", "Object" })
            Assert.IsTrue(OntologyCuration.TypesUnder(cls).Overlaps(range), $"event_involves's range has no {cls} type: those edges would be range violations.");
    }

    [TestMethod]
    public void TypesUnder_includes_subclasses()
    {
        var occurrence = OntologyCuration.TypesUnder("Occurrence");
        Assert.IsTrue(occurrence.Contains(KgNodeTypes.Event));
        Assert.IsTrue(occurrence.Contains(KgNodeTypes.Battle), "Conflict is under Occurrence.");
        Assert.IsTrue(OntologyCuration.TypesUnder("Place").Contains(KgNodeTypes.CelestialBody), "AstronomicalPlace is under Place.");
        Assert.IsFalse(OntologyCuration.TypesUnder("AstronomicalPlace").Contains("Structure"));
    }
}
