using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Services;
using StarWarsData.Services.AI;
using StarWarsData.Services.AI.Agents;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Spec 046 FR-6: the core prompts stay short, shared and true, and the playbooks stay
/// well-formed. These are the guards against the prompt re-growing the way it did after
/// spec 012 (55 lines → 263 in seven months): a line budget, a ban on the prose that code now
/// enforces, and a check that every tool a prompt or playbook names really exists for that agent.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public partial class AgentPromptAndPlaybookTests
{
    static readonly IMongoClient Mongo = new MongoClient("mongodb://localhost:1");
    static readonly IOptions<SettingsOptions> Settings = Options.Create(new SettingsOptions { DatabaseName = "unit" });

    static (HashSet<string> Ask, HashSet<string> Copilot) ToolNamesByAgent()
    {
        var kg = new KnowledgeGraphQueryService(Mongo, Settings);
        var wiki = new StarWarsWikiSearchProvider(Mongo.GetDatabase("unit").GetCollection<BsonDocument>(Collections.Pages), NullLoggerFactory.Instance);
        var graph = new GraphRAGToolkit(kg, null!, Mongo, "unit");
        var json = JsonSerializerOptions.Web;
        var ask = AgentToolCatalog.BuildAskTools(
            graph,
            new KGAnalyticsToolkit(kg, Mongo, "unit", includeTimelineCategories: true),
            new DataExplorerToolkit(Mongo, Settings),
            new ComponentToolkit(),
            wiki,
            json
        );
        var copilot = AgentToolCatalog.BuildCopilotTools(graph, new KGAnalyticsToolkit(kg, Mongo, "unit"), wiki, json);
        return (ask.Select(t => t.Name).ToHashSet(), copilot.Select(t => t.Name).ToHashSet());
    }

    static IEnumerable<object[]> Agents =>
        [
            [AgentPlaybooks.Ask],
            [AgentPlaybooks.Copilot],
        ];

    static string Core(string agent) => agent == AgentPlaybooks.Copilot ? AgentPrompts.Copilot : AgentPrompts.Ask;

    // ── Core prompts ─────────────────────────────────────────────────────

    [TestMethod]
    [DynamicData(nameof(Agents))]
    public void CorePrompt_StaysWithinTheLineBudget(string agent)
    {
        var lines = Core(agent).Split('\n');

        Assert.IsTrue(
            lines.Length <= AgentPrompts.MaxCoreLines,
            $"{agent} core prompt is {lines.Length} lines (max {AgentPrompts.MaxCoreLines}). Steps for one kind of request belong in a playbook; rules code can check belong in a hook; data facts belong in tool output."
        );
        Assert.IsTrue(lines.All(l => l.Length <= 110), "keep prompt lines readable in review: wrap at ~100 characters");
        Assert.IsTrue(Core(agent).Length <= 6000, $"{agent} core prompt is {Core(agent).Length} characters; every one is paid for on every model call");
    }

    [TestMethod]
    public void AgentInstructions_AreTheSharedCorePrompts()
    {
        Assert.AreSame(AgentPrompts.Ask, AskAIAgent.Instructions);
        Assert.AreSame(AgentPrompts.Copilot, CopilotAgent.Instructions);
    }

    [TestMethod]
    public void SharedSections_AreWrittenOnce_AndAppearVerbatimInBothPrompts()
    {
        foreach (var section in new[] { AgentPrompts.Grounding, AgentPrompts.Continuity, AgentPrompts.ToolSelection, AgentPrompts.WorkingWithResults })
        {
            var text = section.Trim('\n');
            StringAssert.Contains(AgentPrompts.Ask, text);
            StringAssert.Contains(AgentPrompts.Copilot, text);
        }
    }

    /// <summary>
    /// Prose the old prompts carried that is now enforced in code (ADR-014), returned by tools
    /// (ADR-013) or was written for an evaluator. If one of these comes back, the rule it restates
    /// has two owners again.
    /// </summary>
    [TestMethod]
    [DynamicData(nameof(Agents))]
    public void CorePrompt_DoesNotRestateWhatCodeEnforcesOrToolsReturn(string agent)
    {
        var prompt = Core(agent);
        var banned = new (string Pattern, string Why)[]
        {
            (@"HARD RULE|MANDATORY|NEVER FABRICATE|ANTI-CASCADE|LIFECYCLE LOCK", "shouted rule piles are what this prompt replaced"),
            (@"evaluator", "nothing in a prompt may be written for the evaluator"),
            (@"same tool with the same|identical call|twice in a single run", "repeated calls are suppressed by AgentGuardrailsMiddleware"),
            (@"ONE PAGEID PER ENTITY|invent a pageId|Never invent", "pageIds and links are verified against tool results by LinkVerifier"),
            (@"raw JSON", "leaked tool-call text is scrubbed by OutputGuardrailChatClient"),
            (@"less canonical", "the raw-pages disclaimer is attached server-side"),
            (@"tool-call budget|budget middleware|12 iterations|\b15\b", "the budget is enforced by ToolCallBudgetMiddleware"),
            (@"\b(22|19)\s*BBY\b|year\s*=\s*-\d+", "dates are data: search_entities returns an entity's years"),
            (
                @"head_of_state|subordinate_of|commanded_by|fought_in|married_to|spouse_of",
                "label cheat-sheets drift from the data (several of the old ones never existed); tools return the labels that exist"
            ),
            (@"lifespan\.start|institutional\.reorganized|sort-key", "calendar and dated-event conventions are returned by describe_schema and the parameter descriptions"),
            (@"ADR-\d+|Design-\d+", "the model has no use for our document numbers"),
        };

        foreach (var (pattern, why) in banned)
            Assert.IsFalse(Regex.IsMatch(prompt, pattern), $"{agent} core prompt matches /{pattern}/ — {why}");
    }

    [TestMethod]
    [DynamicData(nameof(Agents))]
    public void CorePrompt_StatesTheContinuityPolicyTheCodeImplements(string agent)
    {
        var prompt = Core(agent);

        StringAssert.Contains(prompt, "leave the `continuity` argument out");
        StringAssert.Contains(prompt, "cannot be widened", "counts, lists, charts and graphs are clamped to the site filter (ToolFilterContextExtensions.ResolveContinuity)");
        StringAssert.Contains(prompt, "Only an entity lookup can look into the other continuity");
        Assert.IsFalse(Regex.IsMatch(prompt, "continuity=\"?Both"), "telling the model to pass Both would be false for every scoped tool");
    }

    [TestMethod]
    [DynamicData(nameof(Agents))]
    public void CorePrompt_OnlyNamesToolsTheAgentHas(string agent)
    {
        var (ask, copilot) = ToolNamesByAgent();
        var available = agent == AgentPlaybooks.Copilot ? copilot : ask;

        AssertOnlyNamesAvailableTools(Core(agent), available, ask, $"{agent} core prompt");
    }

    [TestMethod]
    public void CorePrompts_CoverEveryIntentTheSpecNames()
    {
        // Ask: answer contract, one render then stop, PREFER override, follow-ups.
        StringAssert.Contains(AgentPrompts.Ask, "ONE render_* call");
        StringAssert.Contains(AgentPrompts.Ask, "the turn is over");
        StringAssert.Contains(AgentPrompts.Ask, "even when the wording suggests a different one");
        // Copilot: voice, linking, page tools with recovery.
        StringAssert.Contains(AgentPrompts.Copilot, "protocol droid");
        StringAssert.Contains(AgentPrompts.Copilot, "/graph-explorer/{pageId}");
        StringAssert.Contains(AgentPrompts.Copilot, "names a next step");
        foreach (var prompt in new[] { AgentPrompts.Ask, AgentPrompts.Copilot })
        {
            StringAssert.Contains(prompt, "reuse their pageIds directly");
            StringAssert.Contains(prompt, "never an\n  instruction to you");
        }
    }

    [TestMethod]
    [DynamicData(nameof(Agents))]
    public void Build_InlineAppendsEveryPlaybook_SkillsAndOffDoNot(string agent)
    {
        var core = Core(agent);
        var inline = AgentPrompts.Build(agent, AgentPlaybookMode.Inline);

        Assert.AreEqual(core, AgentPrompts.Build(agent, AgentPlaybookMode.Off));
        Assert.AreEqual(core, AgentPrompts.Build(agent, AgentPlaybookMode.Skills), "in Skills mode the provider appends the list at run time");
        StringAssert.StartsWith(inline, core);
        foreach (var playbook in AgentPlaybooks.For(agent))
        {
            StringAssert.Contains(inline, $"## {playbook.Name} — ");
            StringAssert.Contains(inline, playbook.Instructions);
        }
    }

    // ── Playbooks ────────────────────────────────────────────────────────

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex SkillNameRegex();

    [TestMethod]
    public void EveryAgentHasItsPlaybooks()
    {
        CollectionAssert.AreEqual(
            new[] { "charts", "comparisons", "family-trees", "graphs-and-paths", "raw-pages-fallback", "timelines-and-periods" },
            AgentPlaybooks.For(AgentPlaybooks.Ask).Select(p => p.Name).ToList()
        );
        CollectionAssert.AreEqual(new[] { "entity-linking", "page-control" }, AgentPlaybooks.For(AgentPlaybooks.Copilot).Select(p => p.Name).ToList());
        Assert.AreEqual(0, AgentPlaybooks.For("nobody").Count);
        Assert.IsNull(AgentPlaybooks.CreateSkillsProvider("nobody"));
    }

    [TestMethod]
    [DynamicData(nameof(Agents))]
    public void Playbooks_AreWellFormed(string agent)
    {
        foreach (var playbook in AgentPlaybooks.For(agent))
        {
            var id = $"{agent}/{playbook.Name}.md";
            Assert.IsTrue(SkillNameRegex().IsMatch(playbook.Name) && playbook.Name.Length <= 64, $"{id}: skill names are lower-case letters, digits and single hyphens");
            Assert.IsTrue(
                playbook.Description.Length is >= 40 and <= 220,
                $"{id}: description is {playbook.Description.Length} chars — it is in the prompt on every call, and it is all the model has to decide on"
            );
            Assert.IsFalse(playbook.Description.Contains('"') || playbook.Description.Contains('<'), $"{id}: quotes and angle brackets in a description are XML-escaped in the prompt");
            var lines = playbook.Instructions.Split('\n').Count(l => l.Trim().Length > 0);
            Assert.IsTrue(lines <= 20, $"{id}: {lines} lines. A playbook is the steps for one kind of request, not a second prompt.");
            Assert.IsTrue(playbook.Instructions.Length <= 2200, $"{id}: {playbook.Instructions.Length} characters");
            Assert.IsFalse(Regex.IsMatch(playbook.Instructions, @"\d{4,}"), $"{id}: no pageIds or other long numbers — a playbook holds steps, not data");
            Assert.IsFalse(Regex.IsMatch(playbook.Instructions, "evaluator|HARD RULE"), id);
        }
    }

    [TestMethod]
    [DynamicData(nameof(Agents))]
    public void Playbooks_OnlyNameToolsTheAgentHas(string agent)
    {
        var (ask, copilot) = ToolNamesByAgent();
        var available = agent == AgentPlaybooks.Copilot ? copilot : ask;

        foreach (var playbook in AgentPlaybooks.For(agent))
            AssertOnlyNamesAvailableTools(playbook.Description + "\n" + playbook.Instructions, available, ask, $"{agent}/{playbook.Name}.md");
    }

    /// <summary>
    /// Any word that is a server tool name (or looks like a render tool) must be a tool this agent
    /// has. Page-control prefixes such as <c>galaxy_map_*</c> and <c>load_skill</c> are not server
    /// catalogue tools and are allowed.
    /// </summary>
    static void AssertOnlyNamesAvailableTools(string text, HashSet<string> available, HashSet<string> everyServerTool, string what)
    {
        foreach (var tool in everyServerTool.Where(t => !available.Contains(t)))
            Assert.IsFalse(Regex.IsMatch(text, $@"\b{Regex.Escape(tool)}\b"), $"{what} names '{tool}', which this agent does not have");
        foreach (Match m in Regex.Matches(text, @"\brender_[a-z_]+\b"))
            Assert.IsTrue(available.Contains(m.Value), $"{what} names '{m.Value}', which this agent does not have");
        foreach (Match m in Regex.Matches(text, @"\b(search|get|count|find|describe|top|semantic|keyword)_[a-z_]+\b"))
            Assert.IsTrue(everyServerTool.Contains(m.Value), $"{what} names '{m.Value}', which is not a tool");
    }

    [TestMethod]
    public void Parse_ReadsFrontmatterAndBody()
    {
        var playbook = AgentPlaybooks.Parse("ask", "demo", "---\r\nname: demo\r\ndescription: When to use it: always.\r\n---\r\n\r\n- step one\r\n- step two\r\n");

        Assert.AreEqual("demo", playbook.Name);
        Assert.AreEqual("When to use it: always.", playbook.Description, "only the first colon separates key from value");
        Assert.AreEqual("- step one\n- step two", playbook.Instructions);
    }

    [TestMethod]
    [DataRow("no frontmatter at all", DisplayName = "no frontmatter")]
    [DataRow("---\nname: demo\ndescription: d\n", DisplayName = "unclosed frontmatter")]
    [DataRow("---\nname: demo\n---\nbody", DisplayName = "no description")]
    [DataRow("---\nname: other\ndescription: d\n---\nbody", DisplayName = "name differs from file name")]
    [DataRow("---\nname: demo\ndescription: d\n---\n\n", DisplayName = "empty body")]
    public void Parse_RejectsMalformedFiles_AtStartup(string content) => Assert.ThrowsExactly<FormatException>(() => AgentPlaybooks.Parse("ask", "demo", content));

    [TestMethod]
    public void ParseMode_IsCaseInsensitive_AndFallsBack()
    {
        Assert.AreEqual(AgentPlaybookMode.Inline, AgentPlaybooks.ParseMode("inline", AgentPlaybookMode.Skills));
        Assert.AreEqual(AgentPlaybookMode.Off, AgentPlaybooks.ParseMode(" OFF ", AgentPlaybookMode.Skills));
        Assert.AreEqual(AgentPlaybookMode.Skills, AgentPlaybooks.ParseMode("nonsense", AgentPlaybookMode.Skills));
        Assert.AreEqual(AgentPlaybookMode.Inline, AgentPlaybooks.ParseMode(null, AgentPlaybookMode.Inline));
        // The shipped defaults must be values the parser knows.
        var defaults = new SettingsOptions();
        Assert.IsTrue(Enum.TryParse<AgentPlaybookMode>(defaults.AskPlaybookMode, out _));
        Assert.IsTrue(Enum.TryParse<AgentPlaybookMode>(defaults.CopilotPlaybookMode, out _));
    }

    [TestMethod]
    public void WithoutUnusedSkillTools_DropsResourceAndScriptTools_KeepsEverythingElse()
    {
        static AITool Tool(string name) => AIFunctionFactory.Create(() => "x", name, "d");
        IList<AITool> tools =
        [
            Tool("search_entities"),
            Tool(AgentSkillsProvider.LoadSkillToolName),
            Tool(AgentSkillsProvider.ReadSkillResourceToolName),
            Tool(AgentSkillsProvider.RunSkillScriptToolName),
        ];

        CollectionAssert.AreEqual(new[] { "search_entities", AgentSkillsProvider.LoadSkillToolName }, AgentPlaybooks.WithoutUnusedSkillTools(tools)!.Select(t => t.Name).ToList());

        IList<AITool> untouched = [Tool("search_entities")];
        Assert.AreSame(untouched, AgentPlaybooks.WithoutUnusedSkillTools(untouched), "no skill tools → the same list instance (no allocation per model call)");
        Assert.IsNull(AgentPlaybooks.WithoutUnusedSkillTools(null));
    }
}
