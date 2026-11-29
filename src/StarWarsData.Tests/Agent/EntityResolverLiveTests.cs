using Microsoft.Extensions.Options;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Services;
using StarWarsData.Services.KnowledgeGraph;

namespace StarWarsData.Tests.Agent;

/// <summary>
/// Read-only verification of the entity resolver (spec 046 FR-4) against the real
/// knowledge graph: each name must resolve to the expected entity on the FIRST candidate.
/// The first four rows are the lookups the previous "regex, sort alphabetically, limit"
/// search got wrong; the rest are the names users actually type — including redirect-style
/// names ("Rebel Alliance", "Separatists") that only link anchor text can resolve.
///
/// Agent tier (manual/nightly): needs <c>MDB_MCP_CONNECTION_STRING</c> but no OpenAI key.
/// Always targets <c>starwars-dev</c> and only issues reads (Principle II).
/// The ranking logic itself is covered offline by <c>EntityResolverTests</c>.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Agent)]
public class EntityResolverLiveTests
{
    const string Database = "starwars-dev";
    static KnowledgeGraphQueryService? _kg;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        var connectionString = Environment.GetEnvironmentVariable("MDB_MCP_CONNECTION_STRING")?.Trim();
        if (!string.IsNullOrEmpty(connectionString))
            _kg = new KnowledgeGraphQueryService(new MongoClient(connectionString), Options.Create(new SettingsOptions { DatabaseName = Database }));
    }

    [TestMethod]
    // The four known-bad lookups, with and without a Canon site filter.
    [DataRow("Yoda", "Yoda", null)]
    [DataRow("Leia Organa", "Leia Skywalker Organa Solo", null)]
    [DataRow("Count Dooku", "Dooku", null)]
    [DataRow("Jedi Order", "Jedi Order", null)]
    [DataRow("Yoda", "Yoda", "Canon")]
    [DataRow("Leia Organa", "Leia Skywalker Organa Solo", "Canon")]
    [DataRow("Count Dooku", "Dooku", "Canon")]
    [DataRow("Jedi Order", "Jedi Order", "Canon")]
    // Exact names.
    [DataRow("Luke Skywalker", "Luke Skywalker", null)]
    [DataRow("Anakin Skywalker", "Anakin Skywalker", null)]
    [DataRow("Obi-Wan Kenobi", "Obi-Wan Kenobi", null)]
    [DataRow("Han Solo", "Han Solo", null)]
    [DataRow("Ahsoka Tano", "Ahsoka Tano", null)]
    [DataRow("Mace Windu", "Mace Windu", null)]
    [DataRow("Boba Fett", "Boba Fett", null)]
    [DataRow("Chewbacca", "Chewbacca", null)]
    [DataRow("Qui-Gon Jinn", "Qui-Gon Jinn", null)]
    [DataRow("Tatooine", "Tatooine", null)]
    [DataRow("Coruscant", "Coruscant", null)]
    [DataRow("Death Star", "Death Star", null)]
    [DataRow("Millennium Falcon", "Millennium Falcon", null)]
    [DataRow("Clone Wars", "Clone Wars", null)]
    [DataRow("Galactic Empire", "Galactic Empire", null)]
    [DataRow("Galactic Republic", "Galactic Republic", null)]
    [DataRow("Battle of Yavin", "Battle of Yavin", null)]
    [DataRow("Battle of Endor", "Battle of Endor", null)]
    [DataRow("Battle of Hoth", "Battle of Hoth", null)]
    // Case, diacritics and punctuation.
    [DataRow("obi wan kenobi", "Obi-Wan Kenobi", null)]
    [DataRow("Padme Amidala", "Padmé Amidala", null)]
    [DataRow("c3po", "C-3PO", null)]
    [DataRow("R2-D2", "R2-D2", null)]
    // Aliases, titles and honorifics.
    [DataRow("Darth Vader", "Anakin Skywalker", null)]
    [DataRow("Vader", "Anakin Skywalker", null)]
    [DataRow("Palpatine", "Darth Sidious", null)]
    [DataRow("Emperor Palpatine", "Darth Sidious", null)]
    [DataRow("Sheev Palpatine", "Darth Sidious", null)]
    [DataRow("Darth Maul", "Maul", null)]
    [DataRow("General Grievous", "Grievous", null)]
    [DataRow("Princess Leia", "Leia Skywalker Organa Solo", null)]
    [DataRow("Kylo Ren", "Ben Solo", null)]
    [DataRow("Jabba the Hutt", "Jabba Desilijic Tiure", null)]
    [DataRow("Grand Admiral Thrawn", "Mitth'raw'nuruodo", null)]
    // Redirect-style names: resolvable only through link anchor text.
    [DataRow("Rebel Alliance", "Alliance to Restore the Republic", null)]
    [DataRow("Rebel Alliance", "Alliance to Restore the Republic", "Canon")]
    [DataRow("Separatists", "Confederacy of Independent Systems", null)]
    [DataRow("Old Republic", "Galactic Republic", null)]
    [DataRow("Jedi Council", "Jedi High Council", null)]
    // First names and mononyms: popularity decides.
    [DataRow("Luke", "Luke Skywalker", null)]
    [DataRow("Leia", "Leia Skywalker Organa Solo", null)]
    [DataRow("Padmé", "Padmé Amidala", null)]
    [DataRow("Ahsoka", "Ahsoka Tano", null)]
    [DataRow("Rey", "Rey Skywalker", null)]
    public async Task Name_ResolvesToTheExpectedEntity_OnTheFirstCandidate(string name, string expected, string? continuity)
    {
        if (_kg is null)
            Assert.Inconclusive("MDB_MCP_CONNECTION_STRING is not set.");

        Continuity? filter = continuity is null ? null : Enum.Parse<Continuity>(continuity);
        var resolution = await _kg.ResolveEntitiesAsync(name, null, filter, null, 5);

        var shown = string.Join(" | ", resolution.Candidates.Take(3).Select(c => $"{c.Candidate.Name} [{EntityResolver.MatchLabel(c.Match)}, {c.Degree} edges, {c.Score:F1}]"));
        Assert.IsTrue(resolution.Candidates.Count > 0, $"'{name}' resolved to nothing");
        Assert.AreEqual(expected, resolution.Candidates[0].Candidate.Name, $"'{name}'{(continuity is null ? "" : $" [{continuity}]")} → {shown}");
    }

    [TestMethod]
    public async Task WrongTypeGuess_StillFindsTheExactEntity_AndSaysWhy()
    {
        if (_kg is null)
            Assert.Inconclusive("MDB_MCP_CONNECTION_STRING is not set.");

        // The Jedi Order is a Religion in the KG; models routinely guess Organization.
        var resolution = await _kg.ResolveEntitiesAsync("Jedi Order", "Organization", null, null, 5);
        Assert.AreEqual("Jedi Order", resolution.Candidates[0].Candidate.Name);
        Assert.IsTrue(resolution.Notes.Any(n => n.Contains("Religion")), string.Join(" ", resolution.Notes));

        // "Planet" is CelestialBody.
        var planet = await _kg.ResolveEntitiesAsync("Tatooine", "Planet", null, null, 5);
        Assert.AreEqual("Tatooine", planet.Candidates[0].Candidate.Name);
        Assert.AreEqual("CelestialBody", planet.Candidates[0].Candidate.Type);
    }

    [TestMethod]
    public async Task NothingInTheActiveContinuity_BroadensWithAnExplicitNote()
    {
        if (_kg is null)
            Assert.Inconclusive("MDB_MCP_CONNECTION_STRING is not set.");

        // Mara Jade exists only in Legends.
        var resolution = await _kg.ResolveEntitiesAsync("Mara Jade", null, Continuity.Canon, null, 5);
        Assert.AreEqual("Mara Jade Skywalker", resolution.Candidates[0].Candidate.Name);
        Assert.AreEqual(Continuity.Legends, resolution.Candidates[0].Candidate.Continuity);
        Assert.IsTrue(resolution.Notes.Any(n => n.Contains("other continuities")), "the broadening must be stated");
    }
}
