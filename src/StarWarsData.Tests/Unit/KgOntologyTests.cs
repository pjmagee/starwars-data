using System.Reflection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using StarWarsData.Models.Entities;
using StarWarsData.Services;
using StarWarsData.Services.KnowledgeGraph.Definitions;
using StarWarsData.Services.KnowledgeGraph.NodeBuilders;
using StarWarsData.Services.KnowledgeGraph.Ontology;

namespace StarWarsData.Tests.Unit;

/// <summary>Spec 048 research prototype: the pure ontology builder, relation resolution and hop validation.</summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class KgOntologyTests
{
    static readonly DateTime BuiltAt = new(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc);

    static KgOntology Sample() =>
        KgOntologyBuilder.Build(
            [
                new("Character", "Canon", "Starwars", 100),
                new("Character", "Legends", "Starwars", 50),
                new("CelestialBody", "Canon", "Starwars", 40),
                new("System", "Canon", "Starwars", 30),
                new("Region", "Canon", "Starwars", 5),
                new("Government", "Canon", "Starwars", 10),
                new("Book", "Unknown", "Real", 7),
                new("BrandNewTemplate", "Canon", "Starwars", 3),
            ],
            [
                new("apprentice_of", "master_of", "Character", "Character", 60, 40, 0),
                new("master_of", "apprentice_of", "Character", "Character", 60, 40, 0),
                new("homeworld", "homeworld_of", "Character", "CelestialBody", 80, 50, 0),
                new("in_system", "has_celestial_body", "CelestialBody", "System", 35, 35, 0),
                new("in_region", "has_location", "System", "Region", 30, 30, 0),
                new("in_region", "has_location", "System", "Government", 26, 26, 0),
                new("sibling_of", "sibling_of", "Character", "Character", 20, 10, 0),
                new("affiliated_with", "has_affiliate", "CelestialBody", "Government", 30, 30, 12),
                new("affiliated_with", "has_affiliate", "CelestialBody", null, 30, 30, 0),
                new("crewmembers", null, "Character", "Character", 40, 0, 0),
            ],
            BuiltAt
        );

    [TestMethod]
    public void Classes_GroupTypesUnderAbstractClasses_AndRollUpCounts()
    {
        var o = Sample();
        Assert.AreEqual("Agent", o.Class("Character")!.Parent);
        Assert.AreEqual("AstronomicalPlace", o.Class("Region")!.Parent);
        Assert.IsTrue(o.IsA("Region", "Place"), "AstronomicalPlace ⊂ Place");
        Assert.AreEqual(150, o.Class("Agent")!.Nodes);
        Assert.AreEqual(100, o.Class("Character")!.Canon);
        Assert.AreEqual("real-world", o.Class("Book")!.Realm);
    }

    [TestMethod]
    public void UnknownType_IsAttachedToRoot_AndReported()
    {
        var o = Sample();
        Assert.AreEqual(OntologyCuration.Root, o.Class("BrandNewTemplate")!.Parent);
        Assert.IsTrue(o.Issues.Any(i => i.Kind == "unclassified-type" && i.Label == "BrandNewTemplate"));
    }

    [TestMethod]
    public void Relations_CarryDomainRangeInverseAndFlags()
    {
        var o = Sample();
        var apprentice = o.Relation("apprentice_of")!;
        Assert.AreEqual("master_of", apprentice.Inverse);
        Assert.AreEqual("mentorship", apprentice.Category);
        Assert.IsTrue(apprentice.Transitive);
        Assert.IsTrue(o.Relation("sibling_of")!.Symmetric);
        Assert.AreEqual("CelestialBody", o.Relation("homeworld")!.Range.Single().Type);
        Assert.AreEqual(0.2, o.Relation("affiliated_with")!.DatedShare);
        Assert.AreEqual(0.5, o.Relation("affiliated_with")!.UnresolvedShare);
    }

    [TestMethod]
    public void Issues_FlagUndeclaredLabels_UnresolvedTargets_AndRangeViolationsOutsideTheClass()
    {
        var o = Sample();
        Assert.IsTrue(o.Issues.Any(i => i.Kind == "undeclared-label" && i.Label == "crewmembers"));
        Assert.IsTrue(o.Issues.Any(i => i.Kind == "unresolved-target" && i.Label == "affiliated_with"));
        // in_region is declared → Location; Region is a Place like Location, Government is not.
        Assert.IsFalse(o.Issues.Any(i => i.Kind == "range-violation" && i.Label == "in_region" && i.ToType == "Region"));
        Assert.IsTrue(o.Issues.Any(i => i.Kind == "range-violation" && i.Label == "in_region" && i.ToType == "Government"));
    }

    [TestMethod]
    [DataRow("apprentice_of", "apprentice_of", false)]
    [DataRow("master_of", "master_of", false)]
    [DataRow("trained", "apprentice_of", true)]
    [DataRow("Trained by", "apprentice_of", false)]
    [DataRow("apprentices", "apprentice_of", true)]
    [DataRow("home planet", "homeworld", false)]
    [DataRow("has_celestial_body", "in_system", true)]
    [DataRow("brother", "sibling_of", false)]
    public void ResolveRelation_AcceptsLabelsReversesAndSynonyms(string asked, string label, bool inverse)
    {
        var hit = Sample().ResolveRelation(asked);
        Assert.IsNotNull(hit, asked);
        Assert.AreEqual(label, hit.Value.Relation.Label);
        Assert.AreEqual(inverse, hit.Value.Inverse);
    }

    [TestMethod]
    public void ResolveRelation_UnknownPhrase_IsNull() => Assert.IsNull(Sample().ResolveRelation("favourite colour"));

    [TestMethod]
    public void CanStartFrom_ChecksTheDomainOfTheWalkedDirection()
    {
        var o = Sample();
        var homeworld = o.Relation("homeworld")!;
        Assert.IsTrue(OntologyToolkit.CanStartFrom(o, homeworld, inverse: false, ["Character"]));
        Assert.IsFalse(OntologyToolkit.CanStartFrom(o, homeworld, inverse: false, ["System"]), "systems have no homeworld");
        Assert.IsTrue(OntologyToolkit.CanStartFrom(o, homeworld, inverse: true, ["CelestialBody"]), "homeworld_of starts from a planet");
        // A sibling type under the same abstract class is accepted (domain lists only the top 95 %).
        Assert.IsTrue(OntologyToolkit.CanStartFrom(o, o.Relation("in_system")!, inverse: false, ["Region"]));
    }

    [TestMethod]
    public void RelationsFrom_RanksBothDirections()
    {
        var spellings = Sample().RelationsFrom(["CelestialBody"]).Select(r => r.Spelling).ToList();
        CollectionAssert.Contains(spellings, "homeworld_of");
        CollectionAssert.Contains(spellings, "in_system");
        CollectionAssert.Contains(spellings, "affiliated_with");
    }

    [TestMethod]
    public void Card_IsCompact_AndListsClassesAndRelations()
    {
        var card = OntologyCard.Render(Sample());
        StringAssert.Contains(card, "Agent: Character");
        StringAssert.Contains(card, "apprentice_of*: Character → Character [master_of]");
        Assert.IsTrue(card.Length < 8_000);
    }

    [TestMethod]
    public void Curation_HasNoTypeInTwoClasses_AndNoClassNamedLikeAType()
    {
        var all = OntologyCuration.AbstractClasses.SelectMany(kv => kv.Value.Types).ToList();
        Assert.AreEqual(all.Count, all.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "a node type sits under one abstract class");
        foreach (var cls in OntologyCuration.AbstractClasses.Keys)
            Assert.IsFalse(all.Contains(cls, StringComparer.OrdinalIgnoreCase), $"{cls} collides with a node type");
    }

    /// <summary>
    /// Drift guard (spec 048 phase 1, issue #62): every node type the KG build can produce must
    /// have a class in <see cref="OntologyCuration.AbstractClasses"/>. A node's type is its infobox
    /// template (<c>ctx.Type</c>), so the producible types are the registered NodeBuilders, the
    /// <see cref="KgNodeTypes"/> constants and every template in <see cref="TemplateFields.ByTemplate"/>.
    /// <c>Unknown</c> is the fallback for an unresolved template, not a type to classify.
    /// </summary>
    [TestMethod]
    public void Every_producible_node_type_has_an_ontology_class()
    {
        var produced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        produced.UnionWith(NodeBuilderRegistry.CreateBuilders().Values.Select(b => b.NodeType));
        produced.UnionWith(
            typeof(KgNodeTypes).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!)
        );
        produced.UnionWith(TemplateFields.ByTemplate.Keys);
        produced.Remove(KgNodeTypes.Unknown);

        var classified = OntologyCuration.AbstractClasses.Values.SelectMany(v => v.Types).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = produced.Where(t => !classified.Contains(t)).Order(StringComparer.Ordinal).ToList();

        Assert.IsEmpty(missing, $"Node types with no ontology class: {string.Join(", ", missing)}. Add each to an abstract class in OntologyCuration.AbstractClasses.");
    }

    [TestMethod]
    public void Issue_stored_without_examples_still_deserializes()
    {
        // Documents written before issue #62 have no Examples element.
        var doc = new BsonDocument
        {
            { "Kind", "range-violation" },
            { "Label", "homeworld" },
            { "FromType", "Character" },
            { "ToType", "Government" },
            { "Edges", 30L },
            { "Detail", "d" },
        };
        var issue = BsonSerializer.Deserialize<OntologyIssue>(doc);
        Assert.AreEqual("homeworld", issue.Label);
        Assert.IsNull(issue.Examples);

        var withExamples = issue with { Examples = [new OntologyIssueExample(1, "Luke", "Character", 2, "Empire", "Government")] };
        var roundTrip = BsonSerializer.Deserialize<OntologyIssue>(withExamples.ToBsonDocument());
        Assert.AreEqual("Empire", roundTrip.Examples![0].ToName);
    }
}
