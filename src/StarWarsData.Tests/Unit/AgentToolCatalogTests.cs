using System.Text.Json;
using System.Text.RegularExpressions;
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
/// Locks the consolidated agent tool surface (spec 046 FR-5, ADR-013): which tools each agent
/// gets, how much schema they cost per model call, and that no description or prompt names a
/// tool the agent does not have. These run on exactly the lists the agents ship
/// (<see cref="AgentToolCatalog.BuildAskTools"/> / <see cref="AgentToolCatalog.BuildCopilotTools"/>).
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public partial class AgentToolCatalogTests
{
    static readonly IMongoClient Mongo = new MongoClient("mongodb://localhost:1");
    static readonly IOptions<SettingsOptions> Settings = Options.Create(new SettingsOptions { DatabaseName = "unit" });
    static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    static readonly string[] SharedDataTools =
    [
        ToolNames.GraphRAG.SearchEntities,
        ToolNames.GraphRAG.GetEntityDetails,
        ToolNames.GraphRAG.GetRelationships,
        ToolNames.GraphRAG.FindEntitiesByYear,
        ToolNames.GraphRAG.GetGalaxyYear,
        ToolNames.GraphRAG.SemanticSearch,
        ToolNames.KGAnalytics.CountEntities,
        ToolNames.KGAnalytics.TopConnectedEntities,
        ToolNames.KGAnalytics.CountByYearRange,
        ToolNames.KGAnalytics.DescribeSchema,
        ToolNames.Wiki.KeywordSearch,
    ];

    static readonly string[] AskOnlyTools =
    [
        ToolNames.DataExplorer.SearchPages,
        ToolNames.DataExplorer.GetPage,
        ToolNames.Component.RenderTable,
        ToolNames.Component.RenderDataTable,
        ToolNames.Component.RenderChart,
        ToolNames.Component.RenderGraph,
        ToolNames.Component.RenderPath,
        ToolNames.Component.RenderFamilyTree,
        ToolNames.Component.RenderTimeline,
        ToolNames.Component.RenderInfobox,
        ToolNames.Component.RenderMarkdown,
        ToolNames.Component.RenderAurebesh,
    ];

    /// <summary>
    /// Every tool name that existed before the consolidation and no longer does, plus
    /// <c>search_wiki_pages</c>, which never existed but was named in two descriptions.
    /// </summary>
    static readonly string[] RemovedToolNames =
    [
        "get_entity_properties",
        "get_entity_timeline",
        "get_entity_relationships",
        "get_relationship_types",
        "traverse_graph",
        "get_lineage",
        "find_connections",
        "list_entity_types",
        "list_relationship_labels",
        "search_pages_by_name",
        "get_page_by_id",
        "get_page_property",
        "search_pages_by_property",
        "search_pages_by_date",
        "search_pages_by_link",
        "sample_property_values",
        "sample_link_labels",
        "list_infobox_types",
        "list_infobox_labels",
        "list_timeline_categories",
        "describe_relationship_labels",
        "count_related_entities",
        "count_nodes_by_property",
        "count_edges_between_types",
        "entity_profile",
        "count_nodes_by_type",
        "count_property_for_related_entities",
        "group_entities_by_connection",
        "compare_entities",
        "describe_entity_schema",
        "find_by_lifecycle_transition",
        "count_lifecycle_transitions",
        "list_labels_by_category",
        "get_relationships_by_category",
        "search_wiki_pages",
    ];

    [GeneratedRegex(@"\b[a-z][a-z0-9]*(?:_[a-z0-9]+)+\b")]
    private static partial Regex SnakeCaseToken();

    static (List<AIFunction> Ask, List<AIFunction> Copilot) BuildCatalogs()
    {
        var kg = new KnowledgeGraphQueryService(Mongo, Settings);
        var wiki = new StarWarsWikiSearchProvider(Mongo.GetDatabase("unit").GetCollection<BsonDocument>(Collections.Pages), NullLoggerFactory.Instance);
        var graph = new GraphRAGToolkit(kg, null!, Mongo, "unit");

        var ask = AgentToolCatalog.BuildAskTools(
            graph,
            new KGAnalyticsToolkit(kg, Mongo, "unit", includeTimelineCategories: true),
            new DataExplorerToolkit(Mongo, Settings),
            new ComponentToolkit(),
            wiki,
            Json
        );
        var copilot = AgentToolCatalog.BuildCopilotTools(graph, new KGAnalyticsToolkit(kg, Mongo, "unit"), wiki, Json);
        return (ask.OfType<AIFunction>().ToList(), copilot.OfType<AIFunction>().ToList());
    }

    /// <summary>What the model is sent for one tool: name, description and parameter schema.</summary>
    static string Wire(AIFunction tool) =>
        JsonSerializer.Serialize(
            new
            {
                type = "function",
                name = tool.Name,
                description = tool.Description,
                parameters = tool.JsonSchema,
            }
        );

    // ── Surface ──────────────────────────────────────────────────────────

    [TestMethod]
    public void Copilot_HasExactlyTheSharedDataTools()
    {
        var (_, copilot) = BuildCatalogs();
        CollectionAssert.AreEquivalent(SharedDataTools, copilot.Select(t => t.Name).ToList());
        Assert.AreEqual(11, copilot.Count, "was 30 before the spec-046 consolidation");
    }

    [TestMethod]
    public void Ask_HasTheSharedDataTools_PlusFallbackAndRenderTools()
    {
        var (ask, _) = BuildCatalogs();
        CollectionAssert.AreEquivalent(SharedDataTools.Concat(AskOnlyTools).ToList(), ask.Select(t => t.Name).ToList());
        Assert.AreEqual(23, ask.Count, "was 51 before the spec-046 consolidation");
        Assert.AreEqual(ask.Count, ask.Select(t => t.Name).Distinct().Count(), "tool names are unique");
    }

    [TestMethod]
    public void Ask_OffersDataToolsBeforeFallbackAndRenderTools()
    {
        var (ask, _) = BuildCatalogs();
        var names = ask.Select(t => t.Name).ToList();
        var lastShared = SharedDataTools.Max(names.IndexOf);
        var firstAskOnly = AskOnlyTools.Min(names.IndexOf);
        Assert.IsTrue(lastShared < firstAskOnly, "knowledge-graph tools are listed first; raw-page fallbacks and renderers after");
        Assert.AreEqual(ToolNames.GraphRAG.SearchEntities, names[0], "entity resolution is the front door");
    }

    // ── Cost per model call ──────────────────────────────────────────────

    [TestMethod]
    public void SchemaSize_StaysWithinTheConsolidatedBudget()
    {
        var (ask, copilot) = BuildCatalogs();
        var askChars = ask.Sum(t => Wire(t).Length);
        var copilotChars = copilot.Sum(t => Wire(t).Length);

        // Measured after consolidation with tiktoken o200k_base: Ask 7,888 tokens (was 22,632),
        // Copilot 3,426 (was 11,397) — see specs/046-agent-answer-quality/research.md Part 3.
        // The budgets below are those sizes in characters plus ~10% headroom; raising one is a
        // deliberate decision that should come with a new measurement.
        Assert.IsTrue(askChars <= 40_000, $"Ask tool schemas grew to {askChars} chars (budget 40,000)");
        Assert.IsTrue(copilotChars <= 17_500, $"Copilot tool schemas grew to {copilotChars} chars (budget 17,500)");
    }

    [TestMethod]
    public void Descriptions_AreShort()
    {
        var (ask, _) = BuildCatalogs();
        foreach (var tool in ask)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(tool.Description), $"{tool.Name} has no description");
            Assert.IsTrue(tool.Description.Length <= 900, $"{tool.Name}: description is {tool.Description.Length} chars (max 900). Put routing in the prompt and data facts in tool output.");
        }
    }

    // ── Descriptions only name tools the agent has ───────────────────────

    static List<string> ForeignToolReferences(AIFunction tool, HashSet<string> available, IEnumerable<string> everyKnownTool)
    {
        var known = everyKnownTool.ToHashSet(StringComparer.Ordinal);
        return SnakeCaseToken().Matches(Wire(tool)).Select(m => m.Value).Distinct().Where(token => known.Contains(token) && !available.Contains(token)).ToList();
    }

    [TestMethod]
    public void CopilotDescriptions_NeverMentionRenderOrRawPageTools()
    {
        var (ask, copilot) = BuildCatalogs();
        var available = copilot.Select(t => t.Name).ToHashSet();
        var everyTool = ask.Select(t => t.Name).Concat(RemovedToolNames);

        foreach (var tool in copilot)
        {
            var wire = Wire(tool);
            Assert.IsFalse(wire.Contains("render_", StringComparison.Ordinal), $"{tool.Name} mentions a render_* tool; the Copilot has none");
            var foreign = ForeignToolReferences(tool, available, everyTool);
            Assert.AreEqual(0, foreign.Count, $"{tool.Name} names tools the Copilot does not have: {string.Join(", ", foreign)}");
        }
    }

    [TestMethod]
    public void AskDescriptions_OnlyNameToolsThatExist()
    {
        var (ask, _) = BuildCatalogs();
        var available = ask.Select(t => t.Name).ToHashSet();

        foreach (var tool in ask)
        {
            var foreign = ForeignToolReferences(tool, available, RemovedToolNames);
            Assert.AreEqual(0, foreign.Count, $"{tool.Name} names removed or nonexistent tools: {string.Join(", ", foreign)}");
        }
    }

    [TestMethod]
    public void RawPageTools_SayTheyAreFallbackOnly()
    {
        var (ask, _) = BuildCatalogs();
        foreach (var name in new[] { ToolNames.DataExplorer.SearchPages, ToolNames.DataExplorer.GetPage })
            StringAssert.StartsWith(ask.Single(t => t.Name == name).Description.TrimStart(), "FALLBACK ONLY", $"{name} must lead with its fallback-only status");
    }

    // ── Prompts only name tools the agent has ────────────────────────────

    [TestMethod]
    public void Prompts_DoNotReferenceRemovedTools()
    {
        foreach (var removed in RemovedToolNames)
        {
            Assert.IsFalse(Regex.IsMatch(AskAIAgent.Instructions, $@"\b{removed}\b"), $"Ask prompt still names removed tool '{removed}'");
            Assert.IsFalse(Regex.IsMatch(CopilotAgent.Instructions, $@"\b{removed}\b"), $"Copilot prompt still names removed tool '{removed}'");
        }
    }

    [TestMethod]
    public void CopilotPrompt_OnlyNamesToolsTheCopilotHas()
    {
        var (ask, copilot) = BuildCatalogs();
        var available = copilot.Select(t => t.Name).ToHashSet();
        var askOnly = ask.Select(t => t.Name).Where(n => !available.Contains(n)).ToList();

        foreach (var name in askOnly)
            Assert.IsFalse(Regex.IsMatch(CopilotAgent.Instructions, $@"\b{name}\b"), $"Copilot prompt names '{name}', which only the Ask agent has");
    }

    // ── Schemas ──────────────────────────────────────────────────────────

    [TestMethod]
    public void ListParameters_KeepATypedArraySchema()
    {
        // Tolerant binding must not cost the model its type information (a JSON converter would
        // turn these into untyped `{}` parameters).
        var (ask, _) = BuildCatalogs();

        var names = ask.Single(t => t.Name == ToolNames.GraphRAG.SearchEntities).JsonSchema.GetProperty("properties").GetProperty("names");
        Assert.AreEqual("array", names.GetProperty("type").GetString());
        Assert.AreEqual("string", names.GetProperty("items").GetProperty("type").GetString());

        var ids = ask.Single(t => t.Name == ToolNames.GraphRAG.GetEntityDetails).JsonSchema.GetProperty("properties").GetProperty("entityIds");
        Assert.AreEqual("array", ids.GetProperty("type").GetString());
        Assert.AreEqual("integer", ids.GetProperty("items").GetProperty("type").GetString());
    }

    [TestMethod]
    public void RequiredParameters_AreMinimal()
    {
        var (ask, _) = BuildCatalogs();
        string[] Required(string tool) => ask.Single(t => t.Name == tool).JsonSchema.TryGetProperty("required", out var r) ? r.EnumerateArray().Select(e => e.GetString()!).ToArray() : [];

        CollectionAssert.AreEqual(new[] { "names" }, Required(ToolNames.GraphRAG.SearchEntities));
        CollectionAssert.AreEqual(new[] { "entityIds" }, Required(ToolNames.GraphRAG.GetEntityDetails));
        CollectionAssert.AreEqual(new[] { "entityId" }, Required(ToolNames.GraphRAG.GetRelationships));
        CollectionAssert.AreEqual(new[] { "year" }, Required(ToolNames.GraphRAG.FindEntitiesByYear));
        CollectionAssert.AreEqual(new[] { "groupBy" }, Required(ToolNames.KGAnalytics.CountEntities));
        CollectionAssert.AreEqual(Array.Empty<string>(), Required(ToolNames.KGAnalytics.DescribeSchema));
        CollectionAssert.AreEqual(new[] { "infoboxType" }, Required(ToolNames.DataExplorer.SearchPages));
    }

    // ── Tolerant list binding ────────────────────────────────────────────

    [TestMethod]
    public void ToStringList_AcceptsScalarsCsvAndArrays()
    {
        CollectionAssert.AreEqual(new[] { "Yoda" }, ToolArgumentCoercion.ToStringList(JsonSerializer.SerializeToElement("Yoda")));
        CollectionAssert.AreEqual(new[] { "parent_of", "child_of" }, ToolArgumentCoercion.ToStringList(JsonSerializer.SerializeToElement("parent_of, child_of")));
        CollectionAssert.AreEqual(new[] { "Count Dooku", "Jedi Order" }, ToolArgumentCoercion.ToStringList(JsonSerializer.SerializeToElement(new[] { "Count Dooku", " Jedi Order " })));
        CollectionAssert.AreEqual(new[] { "A", "B" }, ToolArgumentCoercion.ToStringList(new List<string> { "A", "B" }));
        Assert.AreEqual(0, ToolArgumentCoercion.ToStringList(null).Count);
    }

    [TestMethod]
    public void ToIntList_AcceptsScalarsStringsAndArrays()
    {
        CollectionAssert.AreEqual(new[] { 452890 }, ToolArgumentCoercion.ToIntList(JsonSerializer.SerializeToElement(452890)));
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, ToolArgumentCoercion.ToIntList(JsonSerializer.SerializeToElement("1, 2,3")));
        CollectionAssert.AreEqual(new[] { 1, 2 }, ToolArgumentCoercion.ToIntList(JsonSerializer.Deserialize<JsonElement>("""[1, "2", "x", 3.5]""")));
        CollectionAssert.AreEqual(new[] { 7 }, ToolArgumentCoercion.ToIntList(7));
    }

    [TestMethod]
    public async Task ListParameter_BindsFromABareScalar_ThroughTheRealFunction()
    {
        List<string>? seenNames = null;
        List<int>? seenIds = null;
        var tool = ToolArgumentCoercion.Create(
            (List<string> names, List<int>? ids = null) =>
            {
                seenNames = names;
                seenIds = ids;
                return names.Count;
            },
            "probe",
            Json
        );

        await tool.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["names"] = JsonSerializer.SerializeToElement("Yoda"), ["ids"] = JsonSerializer.SerializeToElement(5) }));
        CollectionAssert.AreEqual(new[] { "Yoda" }, seenNames);
        CollectionAssert.AreEqual(new[] { 5 }, seenIds);

        // A missing required list is an empty list (the tool answers with a note), not a binding failure.
        await tool.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>()));
        Assert.AreEqual(0, seenNames!.Count);
        Assert.IsNull(seenIds);
    }
}
