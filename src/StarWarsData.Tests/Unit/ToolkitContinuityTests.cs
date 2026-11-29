using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Models.Queries;
using StarWarsData.Services;
using StarWarsData.Services.AI.RequestContext;
using StarWarsData.Services.KnowledgeGraph;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Spec 046 FR-3 — "continuity everywhere". With Canon selected on the site, every agent tool
/// in every toolkit must query Canon only, without the model passing anything. An explicit
/// argument cannot widen that (ADR-013, amended 2026-11-28): only the two entity lookups may
/// look into another continuity, and every other tool keeps the site filter and says the
/// argument was ignored. These tests need no database: the knowledge-graph toolkits run
/// against a recording query service, the raw-pages toolkit against captured filters, and
/// the MongoDB filter/pipeline builders are asserted directly.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class ToolkitContinuityTests
{
    static readonly IMongoClient Mongo = new MongoClient("mongodb://localhost:1");
    static readonly IOptions<SettingsOptions> Settings = Options.Create(new SettingsOptions { DatabaseName = "unit" });
    static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    // ── The shared rule ──────────────────────────────────────────────────

    [TestMethod]
    [DataRow(null, ContinuitySource.Ambient)] // nothing passed → the site filter
    [DataRow("", ContinuitySource.Ambient)]
    [DataRow("Canon", ContinuitySource.Explicit)] // asking for what the site already shows
    [DataRow("nonsense", ContinuitySource.Ambient)] // a typo must not widen past the site filter
    public void ResolveContinuity_WithCanonAmbient_StaysCanon(string? argument, ContinuitySource source)
    {
        foreach (var use in new[] { ContinuityUse.Scoped, ContinuityUse.Lookup })
        {
            var scope = new FixedToolFilterContext(Continuity.Canon).ResolveContinuity(argument, use);
            Assert.AreEqual(Continuity.Canon, scope.Filter);
            Assert.AreEqual(source, scope.Source);
            Assert.AreEqual("Canon", scope.Arg);
            Assert.IsTrue(scope.SiteFiltered);
            Assert.IsNull(scope.PolicyNote, "nothing was ignored or widened, so there is nothing to report");
        }
    }

    [TestMethod]
    [DataRow("Both", "Both")]
    [DataRow("all", "Both")]
    [DataRow("Any", "Both")]
    [DataRow("Legends", "Legends")]
    [DataRow("legends", "Legends")]
    public void ResolveContinuity_ScopedTool_NeverLeavesTheSiteFilter(string argument, string reportedAs)
    {
        var scope = new FixedToolFilterContext(Continuity.Canon).ResolveContinuity(argument);

        Assert.AreEqual(Continuity.Canon, scope.Filter, "a count, list, search or render under a Canon site filter is Canon whatever the model passes");
        Assert.AreEqual(ContinuitySource.Ambient, scope.Source);
        Assert.AreEqual(reportedAs, scope.IgnoredArgument);
        StringAssert.Contains(scope.PolicyNote, $"continuity=\"{reportedAs}\" was ignored");
        StringAssert.Contains(scope.PolicyNote, "Canon only");
        Assert.AreEqual("kept " + scope.PolicyNote, scope.WithPolicyNote("kept"));
    }

    [TestMethod]
    [DataRow("Both", null)]
    [DataRow("Any", null)]
    [DataRow("Legends", Continuity.Legends)]
    public void ResolveContinuity_Lookup_MayLeaveTheSiteFilter_AndSaysSo(string argument, Continuity? expected)
    {
        var scope = new FixedToolFilterContext(Continuity.Canon).ResolveContinuity(argument, ContinuityUse.Lookup);

        Assert.AreEqual(expected, scope.Filter);
        Assert.AreEqual(ContinuitySource.Explicit, scope.Source);
        Assert.AreEqual(Continuity.Canon, scope.WidenedPast);
        Assert.IsNull(scope.IgnoredArgument);
        StringAssert.Contains(scope.PolicyNote, "site is filtered to Canon");
        StringAssert.Contains(scope.PolicyNote, "which continuity");
    }

    [TestMethod]
    public void ResolveContinuity_FilterHint_IsTruthfulAboutWhetherAnArgumentCouldHelp()
    {
        StringAssert.Contains(new FixedToolFilterContext(Continuity.Legends).ResolveContinuity(null).FilterHint, "site is filtered to Legends");
        StringAssert.Contains(FixedToolFilterContext.None.ResolveContinuity("Canon").FilterHint, "omit it to include every continuity");
        Assert.AreEqual("", FixedToolFilterContext.None.ResolveContinuity(null).FilterHint);
    }

    [TestMethod]
    public void ResolveContinuity_NoAmbient_MeansNoFilter()
    {
        Assert.IsNull(FixedToolFilterContext.None.ResolveContinuity(null).Filter);
        Assert.IsNull(((IToolFilterContext?)null).ResolveContinuity(null).Filter);
        Assert.IsNull(new FixedToolFilterContext(Continuity.Both).ResolveContinuity(null).Filter, "Both / Unknown are not filters");
        Assert.AreEqual(Continuity.Legends, FixedToolFilterContext.None.ResolveContinuity("Legends").Filter);
        Assert.IsNull(FixedToolFilterContext.None.ResolveContinuity("Both").Filter);
        Assert.IsNull(FixedToolFilterContext.None.ResolveContinuity("Legends").PolicyNote, "with no site filter an explicit argument simply applies");
        Assert.IsFalse(FixedToolFilterContext.None.ResolveContinuity("Legends").SiteFiltered);
    }

    [TestMethod]
    public void HttpToolFilterContext_ReadsTheRequestScopedContext()
    {
        var services = new ServiceCollection().AddScoped<CurrentRequestContext>().AddScoped<ICurrentRequestContext>(sp => sp.GetRequiredService<CurrentRequestContext>()).BuildServiceProvider();
        using var requestScope = services.CreateScope();
        requestScope.ServiceProvider.GetRequiredService<CurrentRequestContext>().Continuity = Continuity.Legends;
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { RequestServices = requestScope.ServiceProvider } };

        Assert.AreEqual(Continuity.Legends, new HttpToolFilterContext(accessor).ResolveContinuity(null).Filter);

        // HttpContextAccessor stores the context in a static AsyncLocal, so clear it to model
        // "no request in flight".
        accessor.HttpContext = null;
        Assert.IsNull(new HttpToolFilterContext(accessor).ResolveContinuity(null).Filter, "no HTTP request (background job) → no filter");
        Assert.IsNull(new HttpToolFilterContext(null).ResolveContinuity(null).Filter);
    }

    // ── GraphRAG + KGAnalytics: every tool, through a recording query service ──

    /// <summary>One representative call per knowledge-graph tool. A tool missing here fails <see cref="EveryKnowledgeGraphTool_IsCoveredByTheContinuityMatrix"/>.</summary>
    static readonly Dictionary<string, string[]> ToolCalls = new()
    {
        [ToolNames.GraphRAG.SearchEntities] = ["""{"names":["Yoda","Count Dooku"]}"""],
        [ToolNames.GraphRAG.GetEntityDetails] = ["""{"entityIds":[1,2]}"""],
        [ToolNames.GraphRAG.GetRelationships] =
        [
            """{"entityId":1}""",
            """{"entityId":1,"labels":["master_of"]}""",
            """{"entityId":1,"category":"family"}""",
            """{"entityId":1,"mode":"lineage","labels":["apprentice_of"]}""",
            """{"entityId":1,"mode":"network","maxDepth":2}""",
            """{"entityId":1,"mode":"path","targetEntityId":2}""",
        ],
        [ToolNames.GraphRAG.FindEntitiesByYear] =
        [
            """{"year":-19,"type":"Character","semantic":"lifespan"}""",
            """{"year":-19}""",
            """{"year":-20,"yearEnd":-4,"semantic":"institutional.reorganized"}""",
        ],
        [ToolNames.GraphRAG.SemanticSearch] = ["""{"query":"aftermath of Endor"}"""],
        [ToolNames.KGAnalytics.CountEntities] =
        [
            """{"groupBy":"Gender","entityType":"Character"}""",
            """{"groupBy":"species","entityType":"Character"}""",
            """{"groupBy":"type"}""",
            """{"groupBy":"species","entityType":"Character","scopeEntityId":7,"scopeLabel":"member_of"}""",
            """{"groupBy":"Gender","entityType":"Character","scopeEntityId":7,"scopeLabel":"member_of"}""",
        ],
        [ToolNames.KGAnalytics.TopConnectedEntities] = ["""{"entityType":"Character"}""", """{"entityType":"War","label":"part_of_conflict"}"""],
        [ToolNames.KGAnalytics.CountByYearRange] =
        [
            """{"startYear":-22,"endYear":-19,"entityType":"Battle"}""",
            """{"startYear":-22,"endYear":-19,"semantic":"lifespan.end"}""",
            """{"startYear":-22,"endYear":-19,"entityType":"Book","semantic":"publication"}""",
        ],
        [ToolNames.KGAnalytics.DescribeSchema] = ["{}", """{"entityType":"Battle"}""", """{"entityType":"Character","relatedType":"Organization"}""", """{"labels":["member_of"]}"""],
    };

    /// <summary>Tools that read a collection directly (no query service) — covered by their own tests below.</summary>
    static readonly string[] DirectCollectionTools = [ToolNames.GraphRAG.GetGalaxyYear];

    static (Dictionary<string, AIFunction> Tools, RecordingKg Kg, RecordingSearch Search) BuildKnowledgeGraphTools(Continuity? ambient, bool empty = false)
    {
        var kg = new RecordingKg { Empty = empty };
        var search = new RecordingSearch();
        var context = new FixedToolFilterContext(ambient);
        var tools = new GraphRAGToolkit(kg, search, Mongo, "unit", filterContext: context)
            .AsAIFunctions(Json)
            .Concat(new KGAnalyticsToolkit(kg, Mongo, "unit", context).AsAIFunctions(Json))
            .OfType<AIFunction>()
            .ToDictionary(t => t.Name);
        return (tools, kg, search);
    }

    static async Task<JsonElement> InvokeAsync(AIFunction tool, string argumentsJson, string? continuity = null)
    {
        var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(argumentsJson)!.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
        if (continuity is not null)
            arguments["continuity"] = JsonSerializer.SerializeToElement(continuity);
        var result = await tool.InvokeAsync(new AIFunctionArguments(arguments));
        return JsonSerializer.SerializeToElement(result, Json);
    }

    static IEnumerable<object[]> AllToolCalls => ToolCalls.SelectMany(kv => kv.Value.Select(args => new object[] { kv.Key, args }));

    [TestMethod]
    public void EveryKnowledgeGraphTool_IsCoveredByTheContinuityMatrix()
    {
        var (tools, _, _) = BuildKnowledgeGraphTools(Continuity.Canon);
        var uncovered = tools.Keys.Except(ToolCalls.Keys).Except(DirectCollectionTools).ToList();
        Assert.AreEqual(0, uncovered.Count, $"Add a ToolCalls entry (and so a continuity test) for: {string.Join(", ", uncovered)}");
    }

    [TestMethod]
    [DynamicData(nameof(AllToolCalls))]
    public async Task CanonAmbient_EveryQueryIsCanonOnly(string toolName, string argumentsJson)
    {
        var (tools, kg, search) = BuildKnowledgeGraphTools(Continuity.Canon);

        await InvokeAsync(tools[toolName], argumentsJson);

        var seen = kg.Continuities.Concat(search.Continuities).ToList();
        Assert.IsTrue(seen.Count > 0, $"{toolName} issued no continuity-scoped query");
        Assert.IsTrue(
            seen.All(c => c == "Canon"),
            $"{toolName} must exclude Legends under a Canon site filter; queried with: [{string.Join(", ", seen.Select(c => c ?? "none"))}] via {string.Join(", ", kg.Methods)}"
        );
    }

    /// <summary>The only tools whose explicit continuity argument may look past the site filter (owner decision, ADR-013 amendment).</summary>
    static readonly string[] LookupTools = [ToolNames.GraphRAG.SearchEntities, ToolNames.GraphRAG.GetEntityDetails];

    [TestMethod]
    [DynamicData(nameof(AllToolCalls))]
    public async Task ExplicitOtherContinuity_UnderACanonSiteFilter_OnlyLookupsFollowIt(string toolName, string argumentsJson)
    {
        foreach (var argument in new[] { "Legends", "Both" })
        {
            var (tools, kg, search) = BuildKnowledgeGraphTools(Continuity.Canon);

            var result = await InvokeAsync(tools[toolName], argumentsJson, continuity: argument);

            var seen = kg.Continuities.Concat(search.Continuities).ToList();
            Assert.IsTrue(seen.Count > 0);
            var note = result.TryGetProperty("note", out var n) ? n.GetString() ?? "" : "";
            if (LookupTools.Contains(toolName))
            {
                var expected = argument == "Both" ? null : "Legends";
                Assert.IsTrue(seen.All(c => c == expected), $"{toolName}: a lookup may be widened to {argument}; queried with [{string.Join(", ", seen.Select(c => c ?? "none"))}]");
                StringAssert.Contains(note, "site is filtered to Canon", $"{toolName}: a widened lookup must say so");
            }
            else
            {
                Assert.IsTrue(
                    seen.All(c => c == "Canon"),
                    $"{toolName}: continuity={argument} must NOT leave the Canon site filter; queried with [{string.Join(", ", seen.Select(c => c ?? "none"))}] via {string.Join(", ", kg.Methods)}"
                );
                StringAssert.Contains(note, $"continuity=\"{argument}\" was ignored", $"{toolName}: an ignored argument must be reported in the result");
            }
        }
    }

    [TestMethod]
    [DynamicData(nameof(AllToolCalls))]
    public async Task NoSiteFilter_ExplicitContinuity_StillNarrows(string toolName, string argumentsJson)
    {
        var (tools, kg, search) = BuildKnowledgeGraphTools(ambient: null);

        var result = await InvokeAsync(tools[toolName], argumentsJson, continuity: "Legends");

        var seen = kg.Continuities.Concat(search.Continuities).ToList();
        Assert.IsTrue(seen.Count > 0);
        Assert.IsTrue(seen.All(c => c == "Legends"), $"{toolName}: with the site showing both, an explicit Legends narrows; queried with [{string.Join(", ", seen.Select(c => c ?? "none"))}]");
        Assert.IsFalse(result.TryGetProperty("note", out var n) && (n.GetString() ?? "").Contains("was ignored"), "nothing was ignored");
    }

    [TestMethod]
    [DynamicData(nameof(AllToolCalls))]
    public async Task NoAmbientFilter_QueriesEveryContinuity(string toolName, string argumentsJson)
    {
        var (tools, kg, search) = BuildKnowledgeGraphTools(ambient: null);

        await InvokeAsync(tools[toolName], argumentsJson);

        Assert.IsTrue(kg.Continuities.Concat(search.Continuities).All(c => c is null), $"{toolName}: background jobs and unfiltered sessions must not be filtered");
    }

    // ── Self-recovery must respect the filter ────────────────────────────

    [TestMethod]
    [DataRow(ToolNames.KGAnalytics.CountEntities, """{"groupBy":"Gender","entityType":"Character"}""")]
    [DataRow(ToolNames.KGAnalytics.CountEntities, """{"groupBy":"species","entityType":"Character","linkedType":"Species"}""")]
    [DataRow(ToolNames.KGAnalytics.CountEntities, """{"groupBy":"species","entityType":"Character","scopeEntityId":7,"scopeLabel":"member_of"}""")]
    [DataRow(ToolNames.KGAnalytics.TopConnectedEntities, """{"entityType":"War","label":"no_such_label"}""")]
    [DataRow(ToolNames.KGAnalytics.CountByYearRange, """{"startYear":-22,"endYear":-19,"entityType":"Battle","semantic":"institutional.start"}""")]
    public async Task Aggregations_NeverWidenToAnotherContinuity_WhenEmpty(string toolName, string argumentsJson)
    {
        var (tools, kg, _) = BuildKnowledgeGraphTools(Continuity.Canon, empty: true);

        var result = await InvokeAsync(tools[toolName], argumentsJson);

        Assert.IsTrue(kg.Continuities.All(c => c == "Canon"), $"an empty count must not be retried in Legends; queried with [{string.Join(", ", kg.Continuities.Select(c => c ?? "none"))}]");
        Assert.IsTrue(result.TryGetProperty("note", out var note) && note.GetString()!.Length > 0, "an empty aggregation must explain itself");
    }

    [TestMethod]
    public async Task CountEntities_EmptyResult_SaysTheCanonFilterWasApplied_AndSuggestsRealNames()
    {
        var (tools, kg, _) = BuildKnowledgeGraphTools(Continuity.Canon, empty: true);
        kg.SourceTypeLabels = [("species", 10518), ("homeworld", 3220)];

        var result = await InvokeAsync(tools[ToolNames.KGAnalytics.CountEntities], """{"groupBy":"favourite_colour","entityType":"Character"}""");

        StringAssert.Contains(result.GetProperty("note").GetString(), "Canon continuity filter was applied (site setting)");
        Assert.IsFalse(result.GetProperty("note").GetString()!.Contains("pass continuity"), "under a site filter no argument can widen a count, so the note must not suggest one");
        Assert.IsFalse(result.GetProperty("note").GetString()!.Contains("instead of retrying"), "the note must not read as 'stop': a corrected call from `suggestions` is the right next step");
        StringAssert.Contains(result.GetProperty("note").GetString(), "`suggestions` lists what it does have");
        StringAssert.Contains(result.GetProperty("suggestions")[0].GetString(), "species (10518)");
    }

    [TestMethod]
    public async Task CountEntities_ContinuityBothUnderCanon_CountsCanon_AndTheResultSaysSo()
    {
        // The integration run's one continuity leak: a chart titled "(Canon)" built from
        // count_entities(continuity: "Both") under a Canon site filter counted Legends battles.
        var (tools, kg, _) = BuildKnowledgeGraphTools(Continuity.Canon);

        var result = await InvokeAsync(tools[ToolNames.KGAnalytics.CountEntities], """{"groupBy":"Outcome","entityType":"Battle"}""", continuity: "Both");

        Assert.IsTrue(kg.Continuities.All(c => c == "Canon"));
        Assert.IsTrue(result.GetProperty("rows").GetArrayLength() > 0, "the clamp returns the Canon counts, it does not refuse");
        StringAssert.Contains(result.GetProperty("note").GetString(), "Canon only");
    }

    // ── get_relationships path constraints ───────────────────────────────

    [TestMethod]
    public async Task PathMode_PassesLabelsAndViaTypeToTheQuery()
    {
        var (tools, kg, _) = BuildKnowledgeGraphTools(ambient: null);

        var result = await InvokeAsync(tools[ToolNames.GraphRAG.GetRelationships], """{"entityId":1,"mode":"path","targetEntityId":2,"viaType":"character","labels":["master_of"]}""");

        CollectionAssert.AreEqual(new[] { ("master_of", (string?)"Character") }, kg.PathConstraints, "the type name is canonicalised and the labels reach the query");
        Assert.IsTrue(result.GetProperty("connected").GetBoolean());
        Assert.IsTrue(result.GetProperty("constraintMet").GetBoolean());
    }

    [TestMethod]
    public async Task PathMode_UnmetConstraint_ReturnsTheUnconstrainedPath_MarkedAsSuch()
    {
        var (tools, kg, _) = BuildKnowledgeGraphTools(ambient: null);
        kg.PathOnlyWithoutConstraint = true;

        var result = await InvokeAsync(tools[ToolNames.GraphRAG.GetRelationships], """{"entityId":1,"mode":"path","targetEntityId":2,"viaType":"Character"}""");

        Assert.IsTrue(result.GetProperty("connected").GetBoolean());
        Assert.IsFalse(result.GetProperty("constraintMet").GetBoolean(), "the model must be able to tell the path does not meet the constraint");
        Assert.AreEqual(1, result.GetProperty("path").GetArrayLength());
        StringAssert.Contains(result.GetProperty("note").GetString(), "only Character-to-Character steps");
        StringAssert.Contains(result.GetProperty("note").GetString(), "UNCONSTRAINED");
        CollectionAssert.AreEqual(new[] { ("", (string?)"Character"), ("", (string?)null) }, kg.PathConstraints, "constrained first, then the unconstrained fallback");
    }

    [TestMethod]
    public async Task PathMode_Unconstrained_HasNoConstraintFlag()
    {
        var (tools, _, _) = BuildKnowledgeGraphTools(ambient: null);

        var result = await InvokeAsync(tools[ToolNames.GraphRAG.GetRelationships], """{"entityId":1,"mode":"path","targetEntityId":2}""");

        Assert.IsFalse(result.TryGetProperty("constraintMet", out _));
    }

    [TestMethod]
    public void PathConstraintFilter_RestrictsLabelsAndBothEndTypes()
    {
        Assert.IsNull(KnowledgeGraphQueryService.BuildPathConstraintFilter(null, null));
        Assert.IsNull(KnowledgeGraphQueryService.BuildPathConstraintFilter([], " "));

        var rendered = Render(KnowledgeGraphQueryService.BuildPathConstraintFilter(["apprentice_of"], "Character")!);

        Assert.AreEqual("Character", rendered["fromType"].AsString);
        Assert.AreEqual("Character", rendered["toType"].AsString, "both ends of every step must be of the type — that is what keeps a government out of a character path");
        var labels = rendered["label"]["$in"].AsBsonArray.Select(l => l.AsString).ToList();
        CollectionAssert.Contains(labels, "apprentice_of");
        CollectionAssert.Contains(labels, "master_of", "the reverse spelling of a label is the same relationship");
    }

    static BsonDocument Render(FilterDefinition<RelationshipEdge> filter) =>
        filter.Render(
            new RenderArgs<RelationshipEdge>(
                MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry.GetSerializer<RelationshipEdge>(),
                MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry
            )
        );

    // ── search_entities: a Family lists the people a tree can be rooted on ──

    [TestMethod]
    public async Task SearchEntities_FamilyMatch_ListsItsMembers_ScopedToTheFamilysContinuity()
    {
        var (tools, kg, _) = BuildKnowledgeGraphTools(ambient: null);
        kg.ResolveAsFamily = true;

        var result = await InvokeAsync(tools[ToolNames.GraphRAG.SearchEntities], """{"names":["Skywalkers"]}""");

        var lookup = result.GetProperty("results")[0];
        var family = lookup.GetProperty("matches")[0];
        Assert.AreEqual("Family", family.GetProperty("type").GetString());
        var members = family.GetProperty("members");
        Assert.AreEqual(2, members.GetArrayLength());
        Assert.AreEqual(452390, members[0].GetProperty("pageId").GetInt32(), "most central member first — the one to root a family tree on");
        Assert.AreEqual("Anakin Skywalker", members[0].GetProperty("name").GetString());
        StringAssert.Contains(lookup.GetProperty("note").GetString(), "is a Family, not a person");
        Assert.AreEqual(Continuity.Canon, kg.FamilyMemberScopes.Single(), "one Family page is linked from Canon and Legends characters; default to the family's own continuity");
        Assert.IsFalse(lookup.GetProperty("matches")[1].TryGetProperty("members", out _), "only the family carries members");
    }

    [TestMethod]
    public async Task SearchEntities_CharacterMatch_HasNoMembers()
    {
        var (tools, kg, _) = BuildKnowledgeGraphTools(ambient: null);

        var result = await InvokeAsync(tools[ToolNames.GraphRAG.SearchEntities], """{"names":["Yoda"]}""");

        Assert.IsFalse(result.GetProperty("results")[0].GetProperty("matches")[0].TryGetProperty("members", out _));
        Assert.AreEqual(0, kg.FamilyMemberScopes.Count, "no family, no member query");
    }

    [TestMethod]
    public async Task FindEntitiesByYear_Empty_AdmitsUnclassifiedMedia_NeverLegends()
    {
        var (tools, kg, _) = BuildKnowledgeGraphTools(Continuity.Canon, empty: true);
        kg.TimeResultsOnlyWhenUnclassifiedAllowed = true;

        var result = await InvokeAsync(tools[ToolNames.GraphRAG.FindEntitiesByYear], """{"year":2015,"type":"Book","semantic":"publication"}""");

        Assert.IsTrue(kg.Continuities.Where(c => c is not null).All(c => c == "Canon"), "broadening may add Unknown to Canon, never switch to Legends");
        Assert.IsTrue(kg.TimeCalls.Any(c => c.IncludeUnclassified && c.Continuity == Continuity.Canon));
        Assert.AreEqual(1, result.GetProperty("entities").GetArrayLength());
        StringAssert.Contains(result.GetProperty("note").GetString(), "no continuity tag");
    }

    [TestMethod]
    public async Task GetRelationships_NothingInCanon_BroadensWithAnExplicitNote()
    {
        var (tools, kg, _) = BuildKnowledgeGraphTools(Continuity.Canon, empty: true);
        kg.EdgesOnlyWithoutContinuity = true;

        var result = await InvokeAsync(tools[ToolNames.GraphRAG.GetRelationships], """{"entityId":1}""");

        Assert.AreEqual(1, result.GetProperty("total").GetInt32());
        StringAssert.Contains(result.GetProperty("note").GetString(), "no Canon relationships");
        StringAssert.Contains(result.GetProperty("note").GetString(), "other continuities");
    }

    [TestMethod]
    public async Task GetRelationships_OverNarrowLabelFilter_IsDropped_AndTheNoteSaysSo()
    {
        var (tools, kg, _) = BuildKnowledgeGraphTools(Continuity.Canon);
        kg.EdgesOnlyWithoutLabelFilter = true;

        var result = await InvokeAsync(tools[ToolNames.GraphRAG.GetRelationships], """{"entityId":1,"labels":["trained_by"]}""");

        Assert.AreEqual(1, result.GetProperty("total").GetInt32());
        StringAssert.Contains(result.GetProperty("note").GetString(), "No relationship matched the filter (trained_by)");
        Assert.IsTrue(result.TryGetProperty("labelCounts", out _), "the labels that do exist are returned");
        Assert.IsTrue(kg.Continuities.All(c => c == "Canon"), "dropping a label filter must not drop the continuity filter");
    }

    // ── get_galaxy_year (reads galaxy.years directly) ────────────────────

    [TestMethod]
    public void GalaxyYearEvents_AreFilteredToTheAmbientContinuity()
    {
        Assert.IsTrue(GraphRAGToolkit.PassesContinuity(Continuity.Canon, Continuity.Canon));
        Assert.IsTrue(GraphRAGToolkit.PassesContinuity(Continuity.Both, Continuity.Canon), "an event tagged Both belongs to either continuity");
        Assert.IsFalse(GraphRAGToolkit.PassesContinuity(Continuity.Legends, Continuity.Canon));
        Assert.IsFalse(GraphRAGToolkit.PassesContinuity(Continuity.Unknown, Continuity.Canon));
        Assert.IsTrue(GraphRAGToolkit.PassesContinuity(Continuity.Legends, null), "no filter → everything passes");
    }

    // ── Query-service builders (the MongoDB side of the same rule) ────────

    static string? ContinuityOf(BsonDocument match) => match.TryGetValue("continuity", out var value) ? (value.IsString ? value.AsString : value.ToJson()) : null;

    [TestMethod]
    public void QueryBuilders_CanonScope_PutsCanonInTheMatchStage()
    {
        var query = EntityResolver.Parse("Yoda");
        var matches = new Dictionary<string, BsonDocument>
        {
            ["resolver exact"] = EntityResolver.ExactFilter(query, null, Continuity.Canon, null),
            ["resolver prefix"] = EntityResolver.PrefixFilter(query, null, Continuity.Canon, null),
            ["resolver words"] = EntityResolver.AllWordsFilter(query, null, Continuity.Canon, null),
            ["time window (envelope)"] = KnowledgeGraphQueryService.BuildTimeWindowFilter("Character", -22, -19, null, Continuity.Canon, null),
            ["time window (dimension)"] = KnowledgeGraphQueryService.BuildTimeWindowFilter("Character", -22, -19, "lifespan", Continuity.Canon, null),
            ["label counts"] = KnowledgeGraphQueryService.BuildLabelCountPipeline("fromId", [1, 2], Continuity.Canon)[0]["$match"].AsBsonDocument,
            ["edge match"] = KnowledgeGraphQueryService.BuildEdgeMatch(["species"], KnowledgeGraphQueryService.EdgeSide.From, "Character", null, null, Continuity.Canon),
            ["property counts"] = KnowledgeGraphQueryService.BuildPropertyCountPipeline("Character", null, "Gender", Continuity.Canon, 20, 3)[0]["$match"].AsBsonDocument,
            ["temporal semantics"] = KnowledgeGraphQueryService.BuildTemporalSemanticsPipeline("Battle", Continuity.Canon)[0]["$match"].AsBsonDocument,
            ["rank"] = KnowledgeGraphQueryService.BuildRankPipeline(KnowledgeGraphQueryService.EdgeSide.To, "War", ["part_of_conflict"], Continuity.Canon)[0]["$match"].AsBsonDocument,
        };

        foreach (var (name, match) in matches)
            Assert.AreEqual("Canon", ContinuityOf(match), $"{name}: a Canon scope must be an equality on continuity so Legends rows never leave the database");
    }

    [TestMethod]
    public void QueryBuilders_NoScope_AddNoContinuityClause()
    {
        Assert.IsNull(ContinuityOf(KnowledgeGraphQueryService.BuildTimeWindowFilter("Character", -22, -19, "lifespan", null, null)));
        Assert.IsNull(ContinuityOf(KnowledgeGraphQueryService.BuildEdgeMatch(["species"], KnowledgeGraphQueryService.EdgeSide.From, "Character", null, null, null)));
        Assert.IsNull(ContinuityOf(KnowledgeGraphQueryService.BuildLabelCountPipeline("toId", [1], Continuity.Both)[0]["$match"].AsBsonDocument), "Both is not a filter");
    }

    [TestMethod]
    public void IncludeUnclassified_AddsUnknown_ButNeverTheOppositeContinuity()
    {
        var filter = KnowledgeGraphQueryService.BuildTimeWindowFilter("Book", 2015, 2015, "publication", Continuity.Canon, null, includeUnclassified: true);
        var allowed = filter["continuity"]["$in"].AsBsonArray.Select(v => v.AsString).ToList();
        CollectionAssert.AreEquivalent(new[] { "Canon", "Unknown" }, allowed);
        CollectionAssert.DoesNotContain(allowed, "Legends");
    }

    [TestMethod]
    public void TimeWindowFilter_DimensionSemantics()
    {
        // No dimension: plain envelope overlap.
        var envelope = KnowledgeGraphQueryService.BuildTimeWindowFilter("Government", -19, -19, null, null, null);
        Assert.AreEqual(-19, envelope["startYear"]["$lte"].AsInt32);
        Assert.AreEqual(2, envelope["$or"].AsBsonArray.Count);

        // Span dimension: facet in window, bounded overlap, or an open-ended start. Lifespan
        // open ends are bounded so ancient figures with no recorded death are not "alive".
        var lifespan = KnowledgeGraphQueryService.BuildTimeWindowFilter("Character", -19, -19, "lifespan", null, null);
        var alternatives = lifespan["$or"].AsBsonArray;
        Assert.AreEqual(3, alternatives.Count);
        var openEnded = alternatives[2]["$and"].AsBsonArray[1].AsBsonDocument;
        Assert.AreEqual(-19 - KnowledgeGraphQueryService.OpenEndedLifespanYears, openEnded["startYear"]["$gte"].AsInt32);
        Assert.IsTrue(openEnded["endYear"].IsBsonNull);

        // Point dimension: a book published in 1999 with no end year is NOT "published in 2015".
        var publication = KnowledgeGraphQueryService.BuildTimeWindowFilter("Book", 2015, 2015, "publication", null, null);
        Assert.AreEqual(2, publication["$or"].AsBsonArray.Count, "no open-ended alternative for point dimensions");
    }

    [TestMethod]
    public void AnchorAliasPipeline_MatchesTheNameAsTypedAndWithoutItsTitle()
    {
        var pipeline = KnowledgeGraphQueryService.BuildAnchorAliasPipeline(EntityResolver.Parse("Count Dooku"), 12);
        var names = pipeline[0]["$match"]["toName"]["$in"].AsBsonArray.Select(v => v.AsString).ToList();
        CollectionAssert.AreEqual(new[] { "count dooku", "dooku" }, names);
        Assert.AreEqual(CollationStrength.Primary, KnowledgeGraphQueryService.AnchorCollation.Strength, "anchor matching is case- and diacritic-insensitive via collation");
    }

    [TestMethod]
    [DataRow("Gender", true)]
    [DataRow("Hair color", true)]
    [DataRow("Affiliation(s)", true)]
    [DataRow("a.b", false)]
    [DataRow("$where", false)]
    [DataRow("", false)]
    public void PropertyNames_AreValidatedBeforeBecomingAFieldPath(string property, bool safe) => Assert.AreEqual(safe, KnowledgeGraphQueryService.IsSafePropertyName(property));

    [TestMethod]
    public void LabelVariants_CoverForwardAndReverseSpellings()
    {
        var variants = KnowledgeGraphQueryService.LabelVariants("master_of");
        CollectionAssert.Contains(variants.ToList(), "apprentice_of");
        Assert.AreEqual("made_up", KnowledgeGraphQueryService.ReverseOf("made_up"), "an unknown label is its own reverse");
        Assert.AreEqual(1, KnowledgeGraphQueryService.LabelVariants("made_up").Count);
    }

    // ── DataExplorer (raw pages) ─────────────────────────────────────────

    sealed class RecordingDataExplorer(IToolFilterContext context) : DataExplorerToolkit(Mongo, Settings, context)
    {
        public List<BsonDocument> TypeScopedMatches { get; } = [];

        protected override Task<List<BsonDocument>> FindPagesAsync(BsonDocument filter, BsonDocument projection, int limit)
        {
            if (filter.Contains(PageBsonFields.InfoboxTemplate))
                TypeScopedMatches.Add(filter);
            return Task.FromResult(new List<BsonDocument>());
        }

        protected override Task<List<BsonDocument>> AggregatePagesAsync(BsonDocument[] pipeline)
        {
            var match = pipeline[0]["$match"].AsBsonDocument;
            if (match.Contains(PageBsonFields.InfoboxTemplate))
                TypeScopedMatches.Add(match);
            return Task.FromResult(new List<BsonDocument>());
        }
    }

    static IEnumerable<object[]> PageSearches =>
        [
            ["""{"infoboxType":"Character","name":"Luke Skywalker"}"""],
            ["""{"infoboxType":"Character","label":"Homeworld","value":"Tatooine"}"""],
            ["""{"infoboxType":"Battle","linksTo":"https://starwars.fandom.com/wiki/Yavin_4"}"""],
            ["""{"infoboxType":"Battle","label":"Outcome"}"""],
            ["""{"infoboxType":"Battle"}"""],
        ];

    [TestMethod]
    [DynamicData(nameof(PageSearches))]
    public async Task SearchPages_CanonAmbient_EveryPageQueryIsCanonOnly(string argumentsJson)
    {
        var toolkit = new RecordingDataExplorer(new FixedToolFilterContext(Continuity.Canon));
        var searchPages = toolkit.AsAIFunctions(Json).OfType<AIFunction>().Single(t => t.Name == ToolNames.DataExplorer.SearchPages);

        await InvokeAsync(searchPages, argumentsJson);

        Assert.IsTrue(toolkit.TypeScopedMatches.Count > 0);
        Assert.IsTrue(toolkit.TypeScopedMatches.All(m => ContinuityOf(m) == "Canon"), "raw-page fallbacks must honour the Canon filter too");

        // The raw-pages fallback is not an entity lookup: under a site filter it is clamped like
        // every other scoped tool, and the result says the argument was ignored.
        foreach (var argument in new[] { "Legends", "Both" })
        {
            var clamped = new RecordingDataExplorer(new FixedToolFilterContext(Continuity.Canon));
            var result = await InvokeAsync(clamped.AsAIFunctions(Json).OfType<AIFunction>().Single(t => t.Name == ToolNames.DataExplorer.SearchPages), argumentsJson, continuity: argument);
            Assert.IsTrue(clamped.TypeScopedMatches.All(m => ContinuityOf(m) == "Canon"), $"continuity={argument} must not leave the Canon site filter");
            StringAssert.Contains(result.GetProperty("note").GetString(), $"continuity=\"{argument}\" was ignored");
        }

        // With no site filter the argument still narrows, or leaves everything in.
        var legends = new RecordingDataExplorer(FixedToolFilterContext.None);
        await InvokeAsync(legends.AsAIFunctions(Json).OfType<AIFunction>().Single(t => t.Name == ToolNames.DataExplorer.SearchPages), argumentsJson, continuity: "Legends");
        Assert.IsTrue(legends.TypeScopedMatches.All(m => ContinuityOf(m) == "Legends"), "no site filter → an explicit argument narrows");

        var both = new RecordingDataExplorer(FixedToolFilterContext.None);
        await InvokeAsync(both.AsAIFunctions(Json).OfType<AIFunction>().Single(t => t.Name == ToolNames.DataExplorer.SearchPages), argumentsJson, continuity: "Both");
        Assert.IsTrue(both.TypeScopedMatches.All(m => ContinuityOf(m) is null));
    }

    [TestMethod]
    public void PageSearchFilter_CombinesEveryCriterion()
    {
        var filter = DataExplorerToolkit.BuildSearchFilter("Character", "Luke Skywalker", "Homeworld", "Tatooine", "https://starwars.fandom.com/wiki/Tatooine", Continuity.Canon);

        Assert.AreEqual($"{Collections.TemplateUrlPrefix}Character", filter[PageBsonFields.InfoboxTemplate].AsString);
        Assert.AreEqual("Canon", filter[PageBsonFields.Continuity].AsString);
        Assert.AreEqual(3, filter["$and"].AsBsonArray.Count, "title words, field value and link are AND-ed");
        Assert.IsFalse(DataExplorerToolkit.BuildSearchFilter("Character", null, null, null, null, null).Contains("$and"));
        Assert.AreEqual("Legends", DataExplorerToolkit.BuildLabelsPipeline("Battle", Continuity.Legends, 10)[0]["$match"]["continuity"].AsString);
        Assert.AreEqual("Legends", DataExplorerToolkit.BuildValuesPipeline("Battle", "Outcome", Continuity.Legends, 10)[0]["$match"]["continuity"].AsString);
    }

    // ── keyword_search (raw.pages text index) ────────────────────────────

    [TestMethod]
    public void KeywordSearchFilters_HonourTheContinuityFilter()
    {
        var text = StarWarsWikiSearchProvider.BuildTextFilter("Order 66", Continuity.Canon);
        Assert.AreEqual("Order 66", text["$text"]["$search"].AsString);
        Assert.AreEqual("Canon", ContinuityOf(text));
        Assert.AreEqual("Canon", ContinuityOf(StarWarsWikiSearchProvider.BuildTitleFilter("Order 66", Continuity.Canon)));

        Assert.IsNull(ContinuityOf(StarWarsWikiSearchProvider.BuildTextFilter("Order 66", null)));
        Assert.IsNull(ContinuityOf(StarWarsWikiSearchProvider.BuildTitleFilter("Order 66", Continuity.Both)), "Both is not a filter");
    }

    // ── Render descriptors ───────────────────────────────────────────────

    [TestMethod]
    public void RenderGraphDescriptors_DefaultTheirContinuityFromTheSiteFilter()
    {
        var canon = new ComponentToolkit(new FixedToolFilterContext(Continuity.Canon));

        Assert.AreEqual("Canon", canon.RenderGraph(1, "Yoda", "t", ["master_of"]).Continuity, "AskGraphView sends no continuity for a blank value, so the descriptor must carry it");
        Assert.AreEqual("Canon", canon.RenderPath("t", 1, "A", 2, "B", []).Continuity);
        Assert.AreEqual("Canon", canon.RenderFamilyTree(1, "Anakin", "t", "summary").Continuity);
        Assert.IsNull(canon.RenderGraph(1, "Yoda", "t", ["master_of"]).Note, "nothing ignored, nothing to report");
        Assert.IsNull(new ComponentToolkit().RenderGraph(1, "Yoda", "t", ["master_of"]).Continuity, "no site filter → unchanged behaviour");
        Assert.AreEqual("Legends", new ComponentToolkit().RenderGraph(1, "Yoda", "t", ["master_of"], continuity: "Legends").Continuity, "no site filter → an explicit argument narrows");
    }

    [TestMethod]
    [DataRow("Both")]
    [DataRow("Legends")]
    public void RenderGraphDescriptors_NeverLeaveTheSiteFilter(string argument)
    {
        // A graph drawn under a Canon site filter must load Canon edges whatever the model passes
        // (the frontend sends the descriptor's continuity verbatim to the graph endpoint).
        var canon = new ComponentToolkit(new FixedToolFilterContext(Continuity.Canon));

        var graph = canon.RenderGraph(1, "Yoda", "t", ["master_of"], continuity: argument);
        var path = canon.RenderPath("t", 1, "A", 2, "B", [], continuity: argument);
        var tree = canon.RenderFamilyTree(1, "Anakin", "t", "summary", continuity: argument);

        foreach (var (continuity, note) in new[] { (graph.Continuity, graph.Note), (path.Continuity, path.Note), (tree.Continuity, tree.Note) })
        {
            Assert.AreEqual("Canon", continuity);
            StringAssert.Contains(note, $"continuity=\"{argument}\" was ignored");
        }
    }

    // ── Recording doubles ────────────────────────────────────────────────

    sealed class RecordingSearch() : SemanticSearchService(Mongo, Settings, null!, null!)
    {
        public List<string?> Continuities { get; } = [];

        public override Task<List<SearchHit>> SearchAsync(string query, string[]? types = null, Continuity? continuity = null, Realm? realm = null, int limit = 10, double minScore = 0)
        {
            Continuities.Add(continuity?.ToString());
            return Task.FromResult(
                new List<SearchHit>
                {
                    new()
                    {
                        PageId = 1,
                        Title = "Battle of Endor",
                        Text = "…",
                    },
                }
            );
        }
    }

    /// <summary>
    /// A <see cref="KnowledgeGraphQueryService"/> that never touches MongoDB: it records the
    /// continuity each agent-facing query was asked for and returns one plausible row (or
    /// nothing, when <see cref="Empty"/>) so both the happy path and the recovery path run.
    /// </summary>
    sealed class RecordingKg() : KnowledgeGraphQueryService(Mongo, Settings)
    {
        public bool Empty { get; init; }
        public bool TimeResultsOnlyWhenUnclassifiedAllowed { get; set; }
        public bool EdgesOnlyWithoutContinuity { get; set; }
        public bool EdgesOnlyWithoutLabelFilter { get; set; }
        public List<(string label, int count)> SourceTypeLabels { get; set; } = [];

        public List<string?> Continuities { get; } = [];
        public List<string> Methods { get; } = [];
        public List<(Continuity? Continuity, bool IncludeUnclassified)> TimeCalls { get; } = [];

        /// <summary>(labels joined by ",", nodeType) of every shortest-path query.</summary>
        public List<(string Labels, string? NodeType)> PathConstraints { get; } = [];

        /// <summary>The only path that exists violates any label / node-type constraint.</summary>
        public bool PathOnlyWithoutConstraint { get; set; }

        /// <summary>Resolve every name to a Family first, with a Character second.</summary>
        public bool ResolveAsFamily { get; set; }
        public List<Continuity?> FamilyMemberScopes { get; } = [];

        void Record(string method, string? continuity)
        {
            Methods.Add(method);
            Continuities.Add(continuity is "Canon" or "Legends" ? continuity : null);
        }

        void Record(string method, Continuity? continuity) => Record(method, continuity?.ToString());

        static readonly EntityCandidate Yoda = new(1, "Yoda", "Character", Continuity.Canon, Realm.Starwars, ["Yoda"], "https://starwars.fandom.com/wiki/Yoda", -896, 4);

        static RelationshipEdge Edge() =>
            new()
            {
                FromId = 1,
                FromName = "Yoda",
                FromType = "Character",
                ToId = 2,
                ToName = "Dooku",
                ToType = "Character",
                Label = "master_of",
                Weight = 1,
                Evidence = "Infobox field 'Apprentices'",
            };

        public override Task<List<string>> GetKnownTypesAsync(CancellationToken ct = default) =>
            Task.FromResult(new List<string> { "Character", "Battle", "War", "Book", "Organization", "Government", "Species" });

        public override Task<EntityResolution> ResolveEntitiesAsync(string query, string? type, Continuity? continuity, Realm? realm, int limit, CancellationToken ct = default)
        {
            Record(nameof(ResolveEntitiesAsync), continuity);
            IReadOnlyList<RankedEntity> candidates =
                Empty ? []
                : ResolveAsFamily ? [new RankedEntity(SkywalkerFamily, EntityMatchKind.ExactName, null, 123, 150), new RankedEntity(Yoda, EntityMatchKind.Partial, null, 222, 40)]
                : [new RankedEntity(Yoda, EntityMatchKind.ExactName, null, 222, 148)];
            return Task.FromResult(new EntityResolution(query, candidates, []));
        }

        static readonly EntityCandidate SkywalkerFamily = new(524426, "Skywalker family", "Family", Continuity.Canon, Realm.Starwars, [], "https://starwars.fandom.com/wiki/Skywalker_family");

        public override Task<List<FamilyMember>> GetFamilyMembersAsync(int familyPageId, Continuity? continuity, int limit, CancellationToken ct = default)
        {
            FamilyMemberScopes.Add(continuity);
            return Task.FromResult(new List<FamilyMember> { new(452390, "Anakin Skywalker", Continuity.Canon, 11), new(452217, "Luke Skywalker", Continuity.Canon, 6) });
        }

        public override Task<List<GraphNode>> GetEnrichedNodesAsync(IReadOnlyCollection<int> pageIds, CancellationToken ct = default) =>
            Task.FromResult(
                pageIds
                    .Select(id => new GraphNode
                    {
                        PageId = id,
                        Name = $"Entity {id}",
                        Type = "Character",
                        Continuity = Continuity.Canon,
                    })
                    .ToList()
            );

        public override Task<Dictionary<int, Dictionary<string, int>>> GetRelationshipLabelCountsAsync(IReadOnlyCollection<int> pageIds, Continuity? continuity, CancellationToken ct = default)
        {
            Record(nameof(GetRelationshipLabelCountsAsync), continuity);
            var result = new Dictionary<int, Dictionary<string, int>>();
            if (!Empty || (EdgesOnlyWithoutContinuity && continuity is null))
            {
                foreach (var id in pageIds)
                    result[id] = new Dictionary<string, int> { ["master_of"] = 12, ["member_of"] = 1 };
            }
            return Task.FromResult(result);
        }

        public override Task<List<RelationshipEdge>> GetAllEdgesForEntityAsync(int entityId, string? labelFilter, string? continuity, int limit, CancellationToken ct = default)
        {
            Record(nameof(GetAllEdgesForEntityAsync), continuity);
            var has =
                EdgesOnlyWithoutContinuity ? continuity is null
                : EdgesOnlyWithoutLabelFilter ? labelFilter is null
                : !Empty;
            return Task.FromResult(has ? new List<RelationshipEdge> { Edge() } : []);
        }

        public override Task<Dictionary<int, NodeBatchInfoDto>> GetNodePropertiesBatchAsync(List<int> pageIds, CancellationToken ct = default) =>
            Task.FromResult(pageIds.ToDictionary(id => id, id => new NodeBatchInfoDto($"https://starwars.fandom.com/wiki/{id}", $"Entity {id}", null)));

        public override Task<LineageResult> GetLineageAsync(int rootId, string label, string direction, int maxDepth, string? continuity, CancellationToken ct = default)
        {
            Record(nameof(GetLineageAsync), continuity);
            var chain = Empty
                ? new List<LineageStep>()
                :
                [
                    new LineageStep
                    {
                        Hop = 1,
                        FromId = 1,
                        FromName = "Yoda",
                        FromType = "Character",
                        ToId = 2,
                        ToName = "Garro",
                        ToType = "Character",
                        Label = label,
                    },
                ];
            return Task.FromResult(
                new LineageResult
                {
                    RootId = rootId,
                    RootName = "Yoda",
                    Label = label,
                    Direction = direction,
                    Chain = chain,
                }
            );
        }

        public override Task<RelationshipGraphResult> QueryGraphAsync(
            int pageId,
            string? labels,
            int maxDepth,
            string? continuity,
            bool onlyRoot = false,
            string? realm = null,
            int? yearFrom = null,
            int? yearTo = null,
            int maxNodes = 200,
            CancellationToken ct = default
        )
        {
            Record(nameof(QueryGraphAsync), continuity);
            return Task.FromResult(
                Empty
                    ? new RelationshipGraphResult { RootId = pageId, RootName = "Yoda" }
                    : new RelationshipGraphResult
                    {
                        RootId = pageId,
                        RootName = "Yoda",
                        Nodes =
                        [
                            new RelationshipGraphNode
                            {
                                Id = 1,
                                Name = "Yoda",
                                Type = "Character",
                            },
                            new RelationshipGraphNode
                            {
                                Id = 2,
                                Name = "Dooku",
                                Type = "Character",
                            },
                        ],
                        Edges =
                        [
                            new RelationshipGraphEdge
                            {
                                FromId = 1,
                                ToId = 2,
                                Label = "master_of",
                            },
                        ],
                    }
            );
        }

        public override Task<(bool connected, List<(int from, int to, string label, string evidence, string fromName, string fromType, string toName, string toType)> path)> FindConnectionsAsync(
            int entityId1,
            int entityId2,
            int maxHops,
            string? continuity,
            int? yearFrom = null,
            int? yearTo = null,
            IReadOnlyCollection<string>? labels = null,
            string? nodeType = null,
            CancellationToken ct = default
        )
        {
            Record(nameof(FindConnectionsAsync), continuity);
            PathConstraints.Add((labels is null ? "" : string.Join(",", labels), nodeType));
            var found = !Empty && !(PathOnlyWithoutConstraint && (labels is not null || nodeType is not null));
            List<(int from, int to, string label, string evidence, string fromName, string fromType, string toName, string toType)> path = found
                ? [(1, 2, "master_of", "Infobox field 'Apprentices'", "Yoda", "Character", "Dooku", "Character")]
                : [];
            return Task.FromResult((found, path));
        }

        public override Task<List<(int pageId, string name, string type, string semantic, int year, string text, string calendar)>> FindByLifecycleTransitionAsync(
            string semantic,
            int startYear,
            int endYear,
            string? entityType,
            string? continuity,
            int limit,
            CancellationToken ct = default
        )
        {
            Record(nameof(FindByLifecycleTransitionAsync), continuity);
            List<(int, string, string, string, int, string, string)> rows = Empty ? [] : [(5, "Galactic Republic", "Government", semantic, -19, "19 BBY, into the Galactic Empire", "galactic")];
            return Task.FromResult(rows);
        }

        public override Task<List<(string semantic, int count)>> GetTemporalSemanticsAsync(string? type, Continuity? continuity, CancellationToken ct = default)
        {
            Record(nameof(GetTemporalSemanticsAsync), continuity);
            return Task.FromResult(new List<(string, int)> { ("conflict.point", 1001) });
        }

        public override Task<(List<EntityCandidate> Entities, long Total)> FindEntitiesByTimeAsync(
            string? type,
            int rangeStart,
            int rangeEnd,
            string? dimension,
            Continuity? continuity,
            Realm? realm,
            int limit,
            bool includeUnclassified = false,
            int sample = 400,
            CancellationToken ct = default
        )
        {
            Record(nameof(FindEntitiesByTimeAsync), continuity);
            TimeCalls.Add((continuity, includeUnclassified));
            var has = TimeResultsOnlyWhenUnclassifiedAllowed ? includeUnclassified : !Empty;
            return Task.FromResult(has ? (new List<EntityCandidate> { Yoda }, 1L) : ([], 0L));
        }

        public override Task<List<(string type, int count)>> CountNodesByTypeAsync(string? continuity, int limit, CancellationToken ct = default)
        {
            Record(nameof(CountNodesByTypeAsync), continuity);
            return Task.FromResult(new List<(string, int)> { ("Character", 13974) });
        }

        public override Task<List<int>> GetLinkedEntityIdsAsync(int rootId, string label, string? linkedType, Continuity? continuity, int max = 5000, CancellationToken ct = default)
        {
            Record(nameof(GetLinkedEntityIdsAsync), continuity);
            return Task.FromResult(Empty ? new List<int>() : [10, 11, 12]);
        }

        public override Task<RelationshipCountResult> CountByRelationshipAsync(
            string? entityType,
            IReadOnlyCollection<int>? entityIds,
            string label,
            string? otherType,
            Continuity? continuity,
            int limit,
            CancellationToken ct = default
        )
        {
            Record(nameof(CountByRelationshipAsync), continuity);
            return Task.FromResult(new RelationshipCountResult(Empty ? [] : [new LinkedCount("Human", 451729, "Species", 5016)], label, EdgeSide.From));
        }

        public override Task<List<(string value, int count, List<NodeRefDto> sources)>> CountNodesByPropertyAsync(
            string entityType,
            string property,
            string? continuity,
            int limit,
            int maxSources,
            CancellationToken ct = default
        )
        {
            Record(nameof(CountNodesByPropertyAsync), continuity);
            List<(string, int, List<NodeRefDto>)> rows = Empty ? [] : [("Male", 852, [new NodeRefDto(1, "Yoda", null)])];
            return Task.FromResult(rows);
        }

        public override Task<List<(string value, int count, List<NodeRefDto> sources)>> CountPropertyForNodesAsync(
            IReadOnlyCollection<int> pageIds,
            string property,
            string? entityType,
            int limit,
            int maxSources,
            CancellationToken ct = default
        )
        {
            // No continuity parameter by design: the ids were already selected under the scope.
            Methods.Add(nameof(CountPropertyForNodesAsync));
            List<(string, int, List<NodeRefDto>)> rows = Empty ? [] : [("Male", 3, [])];
            return Task.FromResult(rows);
        }

        public override Task<List<(string label, int count)>> GetEdgeLabelsForSourceTypeAsync(string sourceType, string? continuity, CancellationToken ct = default)
        {
            Record(nameof(GetEdgeLabelsForSourceTypeAsync), continuity);
            return Task.FromResult(SourceTypeLabels.Count > 0 ? SourceTypeLabels : [("commanded_by", 2073)]);
        }

        public override Task<List<(string label, int count)>> GetEdgeLabelsForTargetTypeAsync(string targetType, Continuity? continuity, CancellationToken ct = default)
        {
            Record(nameof(GetEdgeLabelsForTargetTypeAsync), continuity);
            return Task.FromResult(new List<(string, int)> { ("part_of_conflict", 1154) });
        }

        public override Task<List<(string name, int id, string type, int degree)>> RankEntitiesByEdgesAsync(
            string? entityType,
            string? label,
            Continuity? continuity,
            int limit,
            CancellationToken ct = default
        )
        {
            Record(nameof(RankEntitiesByEdgesAsync), continuity);
            List<(string, int, string, int)> rows = Empty ? [] : [("Anakin Skywalker", 452390, "Character", 420)];
            return Task.FromResult(rows);
        }

        public override Task<List<(int year, int count)>> CountLifecycleTransitionsAsync(
            string semantic,
            int startYear,
            int endYear,
            int bucket,
            string? entityType,
            string? continuity,
            CancellationToken ct = default
        )
        {
            Record(nameof(CountLifecycleTransitionsAsync), continuity);
            return Task.FromResult(Empty ? new List<(int, int)>() : [(-19, 228)]);
        }

        public override Task<List<(int year, int count)>> CountByYearRangeAsync(
            string entityType,
            int startYear,
            int endYear,
            int bucket,
            string? continuity,
            string? semantic = null,
            CancellationToken ct = default
        )
        {
            Record(nameof(CountByYearRangeAsync), continuity);
            return Task.FromResult(Empty ? new List<(int, int)>() : [(-19, 12)]);
        }

        public override Task<List<(string label, int count)>> CountEdgesBetweenTypesAsync(string fromType, string toType, string? continuity, int limit, CancellationToken ct = default)
        {
            Record(nameof(CountEdgesBetweenTypesAsync), continuity);
            return Task.FromResult(new List<(string, int)> { ("affiliated_with", 4619) });
        }

        public override Task<List<(string label, string fromType, string toType, int count)>> GetLabelTypePairsAsync(
            IReadOnlyCollection<string> labels,
            Continuity? continuity,
            int perLabel = 6,
            CancellationToken ct = default
        )
        {
            Record(nameof(GetLabelTypePairsAsync), continuity);
            return Task.FromResult(new List<(string, string, string, int)> { ("member_of", "Character", "Religion", 1391) });
        }
    }
}
