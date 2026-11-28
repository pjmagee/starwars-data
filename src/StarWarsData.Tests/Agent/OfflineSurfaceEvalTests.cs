using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StarWarsData.Models;
using StarWarsData.Services;
using StarWarsData.Services.AI;
using StarWarsData.Services.AI.Agents;
using StarWarsData.Services.AI.Agents.CharacterTimelines;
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
    // Rotta (Character, Canon), Ord Mantell (CelestialBody, Canon), Ghost (IndividualShip, Canon).
    static readonly int[] DefaultHolocronPages = [455591, 455596, 424062];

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
