using System.Text.Json;
using MongoDB.Driver;
using StarWarsData.Services.KnowledgeGraph.Ontology;

namespace StarWarsData.Tests.Agent;

/// <summary>
/// Spec 048 research prototype: builds the KG ontology from a live database and (optionally)
/// stores it in <c>kg.ontology</c>. Manual only — Agent tier, needs <c>MDB_MCP_CONNECTION_STRING</c>.
/// Database: <c>EVAL_DATABASE</c> (default <c>starwars-dev</c>); a name containing "prod" is
/// refused. <c>ONTOLOGY_SAVE=1</c> writes the document; <c>ONTOLOGY_OUT=dir</c> writes the JSON,
/// the schema card and a summary there.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Agent)]
public class KgOntologySnapshotTests
{
    [TestMethod]
    public async Task BuildFromDatabase()
    {
        var connection = Environment.GetEnvironmentVariable("MDB_MCP_CONNECTION_STRING");
        if (string.IsNullOrEmpty(connection))
            Assert.Inconclusive("MDB_MCP_CONNECTION_STRING is not set");
        var database = Environment.GetEnvironmentVariable("EVAL_DATABASE") ?? "starwars-dev";
        Assert.IsFalse(database.Contains("prod", StringComparison.OrdinalIgnoreCase), "never against production (Principle II)");

        var db = new MongoClient(connection).GetDatabase(database);
        var started = DateTime.UtcNow;
        var ontology = await KgOntologyBuilder.BuildFromDatabaseAsync(db);
        var elapsed = DateTime.UtcNow - started;

        Assert.IsTrue(ontology.Classes.Count > 100);
        Assert.IsTrue(ontology.Relations.Count > 100);
        var apprentice = ontology.ResolveRelation("trained");
        Assert.IsNotNull(apprentice);
        Assert.AreEqual("apprentice_of", apprentice.Value.Relation.Label);
        Assert.IsTrue(apprentice.Value.Inverse);

        if (Environment.GetEnvironmentVariable("ONTOLOGY_SAVE") == "1")
            await KgOntologyProvider.SaveAsync(db, ontology);

        var card = OntologyCard.Render(ontology);
        var json = JsonSerializer.Serialize(ontology, new JsonSerializerOptions(JsonSerializerOptions.Web) { WriteIndented = false });
        var summary =
            $"built in {elapsed.TotalSeconds:F1}s; nodes {ontology.Nodes}, edges {ontology.Edges}; classes {ontology.Classes.Count} "
            + $"({ontology.Classes.Count(c => c.Kind == "abstract")} abstract); relations {ontology.Relations.Count} ({ontology.Relations.Count(r => r.Declared)} declared, "
            + $"{ontology.Relations.Count(r => r.Symmetric)} symmetric, {ontology.Relations.Count(r => r.Transitive)} transitive, {ontology.Relations.Sum(r => r.Synonyms.Count + r.InverseSynonyms.Count)} synonyms); "
            + $"issues {ontology.Issues.Count}; json {json.Length} chars; card {card.Length} chars";
        Console.WriteLine(summary);
        Console.WriteLine(card);

        if (Environment.GetEnvironmentVariable("ONTOLOGY_OUT") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "ontology.json"), json);
            await File.WriteAllTextAsync(Path.Combine(dir, "card.txt"), card);
            await File.WriteAllTextAsync(Path.Combine(dir, "summary.txt"), summary);
        }
    }
}
