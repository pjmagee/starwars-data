using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Services;
using StarWarsData.Services.AI;
using StarWarsData.Services.AI.Agents;
using StarWarsData.Services.AI.Agents.CharacterTimelines;
using StarWarsData.Services.KnowledgeGraph.Definitions;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Agent;

/// <summary>
/// Model comparison for the offline surfaces (issue #42 §C): Holocron enhancement and Phase 6
/// character timelines. Both run through eval-only DRY-RUN entry points that read
/// <c>starwars-dev</c> and call OpenAI but write NOTHING to MongoDB
/// (<see cref="HolocronAgent.DryRunNodeAsync"/>, <c>CharacterTimelineService.DryRunTimelineAsync</c>).
///
/// Model / effort / tier come from <c>EVAL_MODEL</c> / <c>EVAL_REASONING_EFFORT</c> /
/// <c>EVAL_SERVICE_TIER</c>. Outputs are written to <c>EVAL_OUTPUT_DIR</c> (when set) for manual
/// review; metrics go to <c>EVAL_METRICS_FILE</c>. Targets are overridable with
/// <c>EVAL_HOLOCRON_PAGE_IDS</c> / <c>EVAL_TIMELINE_PAGE_IDS</c> (comma-separated).
/// </summary>
[TestClass]
[TestCategory(TestTiers.Agent)]
[DoNotParallelize]
public class OfflineSurfaceEvalTests
{
    // All Canon: Rotta (Character), Ord Mantell (CelestialBody), Ghost (IndividualShip), BD-1 and R2-D2
    // (Droid), DL-44 heavy blaster pistol (Weapon), Chalmun's Spaceport Cantina (Structure), Cad Bane
    // (Character). The droids, weapon and cantina exercise the specific owned_by / used_by / based_at labels.
    static readonly int[] DefaultHolocronPages = [455591, 455596, 424062, 621217, 452923, 510065, 102777, 455192];

    // Rotta (Canon, 17 sources), Aach Een (Legends, 5 sources) — small enough to keep spend low.
    static readonly int[] DefaultTimelinePages = [455591, 28818];

    public TestContext TestContext { get; set; } = null!;

    [ClassInitialize]
    public static async Task ClassSetup(TestContext _) => await AgentFixture.EnsureInitializedAsync();

    static int[] PageIds(string env, int[] fallback) =>
        Environment.GetEnvironmentVariable(env) is { Length: > 0 } v ? v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray() : fallback;

    static readonly SettingsOptions Defaults = new();

    static IChatClient BuildSurfaceClient(EvalMetrics.UsageAccumulator usage, string? effort) =>
        new ChatClientBuilder(AgentFixture.OpenAiClient.GetResponsesClient().AsIChatClient(EvalMetrics.Model))
            .Use(c => new ReasoningEffortChatClient(c, effort))
            .Use(c => new ServiceTierChatClient(c, EvalMetrics.ServiceTier))
            .Use(usage.Middleware)
            .Build();

    static string? HolocronEffort => EvalMetrics.EffortFor(Defaults.HolocronReasoningEffort);
    static string? TimelineEffort => EvalMetrics.EffortFor(Defaults.CharacterTimelineReasoningEffort);

    static IOptions<SettingsOptions> Settings() => Options.Create(new SettingsOptions { DatabaseName = AgentFixture.DatabaseName, HolocronModel = EvalMetrics.Model });

    static void Dump(string name, object value)
    {
        if (Environment.GetEnvironmentVariable("EVAL_OUTPUT_DIR") is not { Length: > 0 } dir)
            return;
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"{name}-{EvalMetrics.Model}-{Environment.GetEnvironmentVariable("EVAL_REASONING_EFFORT") ?? "settings"}.json");
        File.WriteAllText(file, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
    }

    [TestMethod]
    public async Task Holocron_DryRun_ProducesValidProposals()
    {
        var settings = Settings();
        var embedder = AgentFixture.OpenAiClient.GetEmbeddingClient(settings.Value.EmbeddingModel).AsIEmbeddingGenerator();
        var semantic = new SemanticSearchService(AgentFixture.MongoClient, settings, embedder, NullLogger<SemanticSearchService>.Instance);

        var failures = new List<string>();
        foreach (var pageId in PageIds("EVAL_HOLOCRON_PAGE_IDS", DefaultHolocronPages))
        {
            var usage = new EvalMetrics.UsageAccumulator();
            var agent = new HolocronAgent(AgentFixture.MongoClient, settings, BuildSurfaceClient(usage, HolocronEffort), NullLogger<HolocronAgent>.Instance, semantic);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var (batch, wouldApply, evidenceFailures) = await agent.DryRunNodeAsync(pageId, TestContext.CancellationToken);
            var proposed = batch is null ? 0 : batch.NodeProposals.Count + batch.AnnotateEdges.Count + batch.FillGapEdges.Count + batch.AddEdges.Count;
            var addLabels = batch is null ? [] : await ClassifyAddEdgeLabelsAsync(batch.AddEdges, TestContext.CancellationToken);

            EvalMetrics.Record(
                new
                {
                    kind = "holocron",
                    test = nameof(Holocron_DryRun_ProducesValidProposals),
                    pageId,
                    model = EvalMetrics.Model,
                    effort = HolocronEffort ?? "",
                    tier = EvalMetrics.ServiceTier,
                    parsed = batch is not null,
                    proposed,
                    nodeProposals = batch?.NodeProposals.Count ?? 0,
                    annotate = batch?.AnnotateEdges.Count ?? 0,
                    fillGap = batch?.FillGapEdges.Count ?? 0,
                    add = batch?.AddEdges.Count ?? 0,
                    addLabels,
                    addUnknownLabel = addLabels.Count(l => !l.Known),
                    addOutOfRange = addLabels.Count(l => l.Known && !l.InRange),
                    addAffiliatedWith = addLabels.Count(l => l.Label == KgLabels.AffiliatedWith),
                    wouldApply,
                    evidenceFailures,
                    ms = sw.ElapsedMilliseconds,
                    usage = usage.ToRecord(),
                }
            );
            Dump(
                $"holocron-{pageId}",
                new
                {
                    pageId,
                    wouldApply,
                    evidenceFailures,
                    batch,
                }
            );

            if (usage.Errors > 0)
                failures.Add($"{pageId}: OpenAI error {usage.LastError}");
            else if (batch is null)
                failures.Add($"{pageId}: response did not parse against the holocron_proposals schema");
        }

        Assert.IsEmpty(failures, string.Join("\n", failures));
    }

    /// <summary>One proposed add-edge label, checked against the declared label set the pre-flight uses.</summary>
    sealed record AddLabelCheck(string Label, string? TargetType, bool Known, bool InRange);

    /// <summary>
    /// Checks each add-edge label against <c>FieldSemantics.Relationships</c> (the set the Holocron
    /// pre-flight accepts) and the target node's type against that label's declared targets (the
    /// consolidator's type check). Measures whether the prompt steers the model to the current labels.
    /// </summary>
    static async Task<List<AddLabelCheck>> ClassifyAddEdgeLabelsAsync(IReadOnlyList<HolocronAgent.AddEdgeProposal> edges, CancellationToken ct)
    {
        if (edges.Count == 0)
            return [];
        var targets = InfoboxDefinitionRegistry
            .AllLabelDefinitions()
            .GroupBy(d => d.Label, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.SelectMany(d => d.ExpectedTargetTypes).ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        var ids = edges.Select(e => e.ToId).Distinct().ToList();
        var nodes = AgentFixture.MongoClient.GetDatabase(AgentFixture.DatabaseName).GetCollection<GraphNode>(Collections.KgNodes);
        var types = (await nodes.Find(Builders<GraphNode>.Filter.In(n => n.PageId, ids)).Project(n => new { n.PageId, n.Type }).ToListAsync(ct)).ToDictionary(n => n.PageId, n => n.Type);
        return edges
            .Select(e =>
            {
                var type = types.GetValueOrDefault(e.ToId);
                var known = targets.TryGetValue(e.Label, out var expected);
                var inRange = known && (expected!.Count == 0 || (type is not null && expected.Contains(type)));
                return new AddLabelCheck(e.Label, type, known, inRange);
            })
            .ToList();
    }

    [TestMethod]
    public async Task CharacterTimeline_DryRun_ProducesEvents()
    {
        var failures = new List<string>();
        foreach (var pageId in PageIds("EVAL_TIMELINE_PAGE_IDS", DefaultTimelinePages))
        {
            var usage = new EvalMetrics.UsageAccumulator();
            var service = new CharacterTimelineService(
                AgentFixture.MongoClient,
                Settings(),
                NullLogger<CharacterTimelineService>.Instance,
                new CharacterTimelineChatClient(BuildSurfaceClient(usage, TimelineEffort))
            );

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = await service.DryRunTimelineAsync(pageId, TestContext.CancellationToken);

            EvalMetrics.Record(
                new
                {
                    kind = "timeline",
                    test = nameof(CharacterTimeline_DryRun_ProducesEvents),
                    pageId,
                    character = result.CharacterTitle,
                    model = EvalMetrics.Model,
                    effort = TimelineEffort ?? "",
                    tier = EvalMetrics.ServiceTier,
                    sources = result.SourceCount,
                    events = result.Events.Count,
                    eventsWithYear = result.Events.Count(e => e.Year is not null),
                    batchFailures = result.BatchFailures,
                    workflowFailures = result.Failures.Count,
                    ms = sw.ElapsedMilliseconds,
                    usage = usage.ToRecord(),
                }
            );
            Dump(
                $"timeline-{pageId}",
                new
                {
                    result.CharacterTitle,
                    result.SourceCount,
                    result.BatchFailures,
                    result.Failures,
                    result.Events,
                }
            );

            if (usage.Errors > 0)
                failures.Add($"{pageId}: OpenAI error {usage.LastError}");
            else if (result.Failures.Count > 0 || result.BatchFailures > 0)
                failures.Add($"{pageId}: workflow failures {string.Join("; ", result.Failures)} batchFailures={result.BatchFailures}");
            else if (result.Events.Count == 0)
                failures.Add($"{pageId}: no events extracted");
        }

        Assert.IsEmpty(failures, string.Join("\n", failures));
    }
}
