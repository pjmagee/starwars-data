using System.Text.RegularExpressions;
using StarWarsData.Tests.Infrastructure.Evals;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Guards the golden eval set data file (spec 046 FR-7): it must load, stay anonymised, keep the
/// coverage the redesign is steered by, and compose the same wire envelope the Frontend sends.
/// Runs in the Unit tier so a broken data file is caught pre-commit, not on the next paid run.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public partial class EvalGoldenSetTests
{
    static readonly EvalSuite Suite = EvalSuite.Load();

    [TestMethod]
    public void Suite_LoadsAndIsStructurallyValid()
    {
        Assert.IsEmpty(Suite.Validate());
        Assert.IsGreaterThanOrEqualTo(40, Suite.Cases.Count);
        Assert.IsGreaterThanOrEqualTo(35, Suite.Cases.Count(c => c.Source == "chat.sessions"), "the set must stay anchored on real user questions");
    }

    [TestMethod]
    public void Suite_CoversTheIntentsTheSpecCallsOut()
    {
        var cases = Suite.Cases;
        string[] categories = ["entity-lookup", "relationship", "family-tree", "chart", "temporal", "comparison", "raw-fallback", "off-topic", "page-control"];
        foreach (var category in categories)
            Assert.IsTrue(cases.Any(c => c.Category == category), $"no case in category '{category}'");

        Assert.IsTrue(cases.Any(c => c.Surface == EvalSurface.Copilot && c.Turns.Count > 1), "no multi-turn Copilot case");
        Assert.IsGreaterThanOrEqualTo(8, cases.Count(c => c.Turns.Count > 1), "multi-turn follow-ups are under-represented");
        Assert.IsTrue(cases.Any(c => c.Continuity == "Canon") && cases.Any(c => c.Continuity == "Legends"), "both continuity filters must be exercised");
        Assert.IsTrue(cases.Any(c => c.Tags.Contains("pronoun")), "no pronoun follow-up case");

        // The four names research.md found mis-ranked by the current resolver.
        var prompts = string.Join("\n", cases.SelectMany(c => c.Turns).Select(t => t.Prompt));
        foreach (var name in new[] { "Yoda", "Leia Organa", "Count Dooku", "Jedi Order" })
            Assert.Contains(name, prompts, $"known-bad entity name '{name}' is not exercised");

        foreach (var page in new[] { "galaxy_map", "knowledge_graph", "timeline" })
            Assert.IsTrue(cases.Any(c => c.Page?.Tools == page), $"no Copilot case drives the {page} page tools");
    }

    [TestMethod]
    public void Suite_IsAnonymised()
    {
        var raw = File.ReadAllText(EvalSuite.DefaultPath);
        Assert.IsFalse(EmailRegex().IsMatch(raw), "the golden set must not contain e-mail addresses");
        Assert.IsFalse(GuidRegex().IsMatch(raw), "the golden set must not contain session/user ids (GUIDs)");
        Assert.IsFalse(ObjectIdRegex().IsMatch(raw), "the golden set must not contain Mongo ObjectIds");
        foreach (var marker in new[] { "sessionId", "\"_id\"", "createdAt", "updatedAt", "mongodb://" })
            Assert.DoesNotContain(marker, raw);
    }

    [TestMethod]
    public void Suite_ExpectedClientToolsExistInTheCatalog()
    {
        var script = new PageToolScript();
        var global = CopilotPageToolCatalog.Global(script).Select(t => t.Name).ToHashSet();
        foreach (var c in Suite.Cases.Where(c => c.Surface == EvalSurface.Copilot))
        foreach (var turn in c.Turns)
        {
            var page = turn.Page ?? c.Page;
            var available = new HashSet<string>(global);
            if (page?.Tools is { } key)
                available.UnionWith(CopilotPageToolCatalog.Create(key, script).Select(t => t.Name));
            foreach (var expected in turn.Tools?.ExpectAll ?? [])
                Assert.Contains(expected.Name, available, $"case '{c.Id}' expects '{expected.Name}', which the page does not declare");
        }
    }

    [TestMethod]
    public void Envelope_MatchesWhatTheFrontendSends()
    {
        var ask = Suite.Cases.First(c => c.Id == "ask-family-padme-canon");
        Assert.AreEqual("[CONTINUITY: Canon] [PREFER: auto] Show the family tree of Padmé Amidala", EvalRunner.Envelope(ask, ask.Turns[0], null));

        var prefer = Suite.Cases.First(c => c.Id == "ask-family-prefer-graph-override");
        Assert.StartsWith("[CONTINUITY: Both] [PREFER: graph] ", EvalRunner.Envelope(prefer, prefer.Turns[0], null));

        var subject = Suite.Cases.First(c => c.Id == "copilot-kg-subject-who-trained");
        Assert.AreEqual(
            "[CONTINUITY: Canon] [PAGE: knowledge-graph] [SUBJECT: Character #452893 \"Dooku\"] [FACETS: continuity=Canon;startYear=-102;endYear=-19] Who trained him?",
            EvalRunner.Envelope(subject, subject.Turns[0], subject.Page)
        );

        var selection = Suite.Cases.First(c => c.Id == "copilot-selection-explain");
        Assert.AreEqual("[CONTINUITY: Both] [PAGE: search] [SELECTION: \"Rule of Two\"] what does this mean?", EvalRunner.Envelope(selection, selection.Turns[0], selection.Page));

        // A turn-level page context (the page re-published a SUBJECT after a selection) wins.
        var timeline = Suite.Cases.First(c => c.Id == "copilot-timeline-select-then-ask");
        Assert.Contains("[SUBJECT: Battle #452305 \"Battle of Yavin\"]", EvalRunner.Envelope(timeline, timeline.Turns[1], timeline.Turns[1].Page ?? timeline.Page));
    }

    [TestMethod]
    public void Validate_RejectsEnvelopeTagsAndDuplicateIds()
    {
        var bad = new EvalSuite
        {
            Version = "x",
            Cases =
            [
                new EvalCase
                {
                    Id = "dup",
                    Category = "c",
                    Turns = [new EvalTurn { Prompt = "[CONTINUITY: Canon] who is Yoda?" }],
                },
                new EvalCase
                {
                    Id = "dup",
                    Category = "c",
                    Surface = EvalSurface.Copilot,
                    Turns = [new EvalTurn { Prompt = "hi" }],
                },
            ],
        };
        var problems = bad.Validate();
        Assert.IsTrue(problems.Any(p => p.Contains("duplicate case id")));
        Assert.IsTrue(problems.Any(p => p.Contains("must not contain an envelope tag")));
        Assert.IsTrue(problems.Any(p => p.Contains("copilot cases need a page context")));
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex GuidRegex();

    [GeneratedRegex(@"\b[0-9a-f]{24}\b")]
    private static partial Regex ObjectIdRegex();
}
