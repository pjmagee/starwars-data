using System.Linq.Expressions;
using Hangfire;
using Hangfire.Common;
using Microsoft.AspNetCore.Mvc;
using StarWarsData.Services;
using StarWarsData.Services.AI.Agents;
using StarWarsData.Services.AI.Agents.CharacterTimelines;

namespace StarWarsData.Admin.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AdminController(
    ILogger<AdminController> logger,
    PageDownloader pageDownloader,
    GalaxyMapETLService galaxyMapETLService,
    InfoboxGraphService infoboxGraphService,
    JobToggleService jobToggleService
) : ControllerBase
{
    // === Hangfire enqueue guard ===

    /// <summary>
    /// Enqueues <paramref name="call"/> unless a job for the same service method is
    /// already processing / enqueued (and, when <paramref name="includeScheduled"/>,
    /// scheduled). Returns 409 with <paramref name="conflictError"/> on a duplicate,
    /// otherwise <c>200 { jobId }</c> or whatever <paramref name="onEnqueued"/> builds.
    /// </summary>
    IActionResult EnqueueGuarded<T>(Expression<Func<T, Task>> call, string conflictError, Func<string, IActionResult>? onEnqueued = null, bool includeScheduled = true)
    {
        var methodName = ((MethodCallExpression)call.Body).Method.Name;
        try
        {
            if (IsJobAlreadyActive(typeof(T), methodName, includeScheduled))
                return Conflict(new { error = conflictError });
            var jobId = BackgroundJob.Enqueue(call);
            return onEnqueued?.Invoke(jobId) ?? Ok(new { jobId });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    static bool Matches(Job? job, Type type, string methodName) => job?.Type == type && job.Method?.Name == methodName;

    bool IsJobAlreadyActive(Type type, string methodName, bool includeScheduled)
    {
        try
        {
            var monitoring = JobStorage.Current.GetMonitoringApi();
            return monitoring.ProcessingJobs(0, 100).Any(kv => Matches(kv.Value?.Job, type, methodName))
                || monitoring.Queues().Any(q => monitoring.EnqueuedJobs(q.Name, 0, 100).Any(kv => Matches(kv.Value?.Job, type, methodName)))
                || (includeScheduled && monitoring.ScheduledJobs(0, 100).Any(kv => Matches(kv.Value?.Job, type, methodName)));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to inspect existing jobs; proceeding with enqueue");
            return false;
        }
    }

    void DeleteScheduledJobs(Type type, string methodName)
    {
        try
        {
            foreach (var (id, scheduled) in JobStorage.Current.GetMonitoringApi().ScheduledJobs(0, 100))
                if (Matches(scheduled?.Job, type, methodName))
                    BackgroundJob.Delete(id);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to delete stale scheduled jobs for {Type}.{Method}", type.Name, methodName);
        }
    }

    // === Wiki download ===

    [HttpPost("download/page")]
    public async Task<ActionResult<string>> DownloadSinglePage([FromQuery] string title, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title))
            return BadRequest(new { error = "title query parameter is required" });
        try
        {
            await pageDownloader.DownloadAndSavePageAsync(title, cancellationToken);
            return Ok(new { message = $"Page '{title}' downloaded." });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to download page {Title}", title);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpPost("download/pages")]
    public IActionResult SyncWikiPages() => EnqueueGuarded<PageDownloader>(s => s.SyncToMongoDbAsync(CancellationToken.None), "Page download job already running");

    [HttpGet("templates")]
    public async Task<ActionResult<List<object>>> GetTemplates(CancellationToken cancellationToken)
    {
        var templates = await pageDownloader.GetTemplateCountsAsync(cancellationToken);
        return Ok(templates.Select(t => new { template = t.template, count = t.count }));
    }

    [HttpPost("download/pages/redownload-template")]
    public ActionResult<string> RedownloadByTemplate([FromQuery] string template)
    {
        if (string.IsNullOrWhiteSpace(template))
            return BadRequest(new { error = "template query parameter is required (e.g. 'Battle', 'Duel', 'Mission')" });

        var jobId = BackgroundJob.Enqueue<PageDownloader>(s => s.RedownloadByTemplateAsync(template, CancellationToken.None));
        return Ok(
            new
            {
                jobId,
                template,
                message = $"Redownload job started for template matching '{template}'",
            }
        );
    }

    [HttpPost("download/pages/reparse-infoboxes")]
    public ActionResult<string> ReparseInfoboxes([FromQuery] string? template = null)
    {
        var jobId = BackgroundJob.Enqueue<PageDownloader>(s => s.ReparseInfoboxesAsync(template, CancellationToken.None));
        return Ok(
            new
            {
                jobId,
                template = template ?? "(all)",
                message = $"Reparse job started{(template is not null ? $" for template matching '{template}'" : " for all pages with rawInfobox")}",
            }
        );
    }

    [HttpPost("download/pages/incremental")]
    public IActionResult IncrementalSyncPages() => EnqueueGuarded<PageDownloader>(s => s.IncrementalSyncAsync(CancellationToken.None), "Incremental sync job already running");

    [HttpGet("wiki-sync/recent")]
    public async Task<StarWarsData.Models.Entities.RecentSyncStatus> GetRecentWikiSync([FromQuery] int limit = 50, CancellationToken ct = default) =>
        await pageDownloader.GetRecentSyncStatusAsync(limit, ct);

    // === Prod → Dev raw data refresh (Design-033) ===

    /// <summary>
    /// Full-control prod→dev refresh. Pulls <c>raw.pages</c> backward from
    /// <c>starwars-prod</c> into the dev database via a server-side <c>$merge</c> (no
    /// document transits this process). Read-only against prod; the service refuses to
    /// run if the write target is <c>starwars-prod</c>.
    /// <para>
    /// <c>?since=N</c> ⇒ recent slice (pages changed in the last N days). <c>since</c>
    /// omitted ⇒ full mirror. <c>?wipe=true</c> empties dev's <c>raw.pages</c> first for
    /// a true mirror (removes upstream-deleted pages). Endpoint-only — the full-mirror /
    /// wipe path is deliberately kept off the one-click dashboard surface (Design-033
    /// Open Question 2). Rebuild dev's derived data afterward via Phase 5 → 3a → 4a.
    /// </para>
    /// </summary>
    [HttpPost("sync/prod-to-dev")]
    public IActionResult RefreshFromProd([FromQuery] int? since, [FromQuery] bool wipe = false) => EnqueueProdToDevRefresh(since, wipe);

    /// <summary>
    /// Dashboard one-click: the 14-day recent slice (the QA case). A dedicated clean
    /// route — Aspire's <c>WithHttpCommand</c> treats the whole command path literally
    /// and URL-encodes a <c>?</c>, so a query string can't be carried by the Aspire
    /// command. Full mirror / custom window / wipe stay on the query-param route above.
    /// </summary>
    [HttpPost("sync/prod-to-dev/recent")]
    public IActionResult RefreshFromProdRecent() => EnqueueProdToDevRefresh(14, wipe: false);

    IActionResult EnqueueProdToDevRefresh(int? since, bool wipe) =>
        EnqueueGuarded<ProdToDevSyncService>(
            s => s.RefreshRawPagesAsync(since, wipe, CancellationToken.None),
            "A prod→dev refresh is already running.",
            jobId =>
                Accepted(
                    new
                    {
                        jobId,
                        mode = since is null ? "full" : $"since-{since}d",
                        wipe,
                    }
                )
        );

    // === MongoDB views / indexes / embeddings ===

    [HttpPost("mongo/ensure-indexes")]
    public IActionResult EnqueueEnsureIndexes() => EnqueueGuarded<RecordService>(s => s.EnsureIndexesAsync(CancellationToken.None), "Index creation already running");

    [HttpPost("mongo/create-embeddings")]
    public IActionResult EnqueueCreateEmbeddings() => EnqueueGuarded<ArticleChunkingService>(s => s.ProcessAllAsync(CancellationToken.None), "Article chunking already running");

    [HttpPost("mongo/delete-pages")]
    public IActionResult EnqueueDeletePages() => EnqueueGuarded<RecordService>(s => s.DeletePagesCollections(CancellationToken.None), "Pages deletion already running");

    [HttpPost("mongo/delete-timeline-events")]
    public IActionResult EnqueueDeleteTimelineEvents() => EnqueueGuarded<RecordService>(s => s.DeleteTimelineCollections(CancellationToken.None), "Timeline events deletion already running");

    [HttpPost("mongo/create-template-views")]
    public IActionResult EnqueueCreateTemplateViews() => EnqueueGuarded<RecordService>(s => s.CreateTemplateViewsAsync(CancellationToken.None), "Template views creation already running");

    /// <summary>
    /// KG-backed timeline rebuild: reads <c>kg.nodes</c> (galactic + real-world temporal
    /// facets) and joins <c>raw.pages</c> for the display-side infobox properties. Emits
    /// rows tagged with <c>Calendar</c> so the Timeline page and the AI agent's
    /// <c>render_timeline</c> tool can filter by calendar mode.
    /// </summary>
    [HttpPost("mongo/create-timeline-events-from-kg")]
    public IActionResult EnqueueCreateTimelineEventsFromKg() => EnqueueGuarded<KgTimelineBuilderService>(s => s.BuildAsync(CancellationToken.None), "KG timeline events job already running");

    [HttpPost("mongo/create-index-embeddings")]
    public IActionResult EnqueueCreateVectorIndexes() => EnqueueGuarded<ArticleChunkingService>(s => s.CreateVectorIndexAsync(CancellationToken.None), "Vector index creation already running");

    /// <summary>
    /// Convert stored chunk embeddings from arrays of doubles to float32 binData (spec 047). Throttled,
    /// idempotent, resumes from its saved cursor; <paramref name="fromStart"/> restarts the walk.
    /// Progress: <c>GET api/ArticleChunks/embedding-conversion</c>.
    /// </summary>
    [HttpPost("mongo/convert-chunk-embeddings")]
    public IActionResult EnqueueConvertChunkEmbeddings([FromQuery] bool fromStart = false) =>
        EnqueueGuarded<ChunkEmbeddingConversionService>(s => s.ConvertAllAsync(fromStart, CancellationToken.None), "Embedding conversion already running");

    /// <summary>
    /// Recall gate for a vector index switch (spec 047): recall@10 and latency of
    /// <paramref name="candidate"/> (at the configured numCandidates) and <paramref name="baseline"/>
    /// (at limit × 20) against exact search on the baseline, over <paramref name="sample"/> sampled
    /// chunk embeddings. No OpenAI spend. Result: <c>GET api/ArticleChunks/vector-indexes/recall-check</c>.
    /// </summary>
    [HttpPost("mongo/vector-index-recall-check")]
    public IActionResult EnqueueVectorIndexRecallCheck([FromQuery] string candidate, [FromQuery] string baseline, [FromQuery] int sample = 40) =>
        string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(baseline)
            ? BadRequest(new { error = "candidate and baseline index names are required" })
            : EnqueueGuarded<VectorIndexRecallCheckService>(s => s.RunAsync(candidate, baseline, sample, CancellationToken.None), "Recall check already running");

    [HttpPost("mongo/ensure-chunk-indexes")]
    public IActionResult EnqueueEnsureChunkIndexes() => EnqueueGuarded<ArticleChunkingService>(s => s.EnsureIndexesAsync(CancellationToken.None), "Chunk index creation already running");

    [HttpPost("mongo/create-character-timelines")]
    public IActionResult EnqueueCreateCharacterTimelines() =>
        EnqueueGuarded<CharacterTimelineService>(s => s.GenerateAllTimelinesAsync(CancellationToken.None), "Character timeline generation already running");

    [HttpPost("mongo/ensure-all-indexes")]
    public ActionResult<string> EnqueueEnsureAllIndexes()
    {
        // Chain all index jobs sequentially via Hangfire continuations
        var pageIndexJob = BackgroundJob.Enqueue<RecordService>(s => s.EnsureIndexesAsync(CancellationToken.None));

        var chunkIndexJob = BackgroundJob.ContinueJobWith<ArticleChunkingService>(pageIndexJob, s => s.EnsureIndexesAsync(CancellationToken.None));

        var vectorIndexJob = BackgroundJob.ContinueJobWith<ArticleChunkingService>(chunkIndexJob, s => s.CreateVectorIndexAsync(CancellationToken.None));

        return Ok(
            new
            {
                jobs = new
                {
                    pageIndexJob,
                    chunkIndexJob,
                    vectorIndexJob,
                },
                message = "All index jobs queued (pages → chunks → vector search)",
            }
        );
    }

    // === Infobox Knowledge Graph ===

    [HttpPost("mongo/build-infobox-graph")]
    public async Task<ActionResult<string>> BuildInfoboxGraph(CancellationToken ct)
    {
        try
        {
            await infoboxGraphService.BuildGraphAsync(ct);
            return Ok(new { message = "Infobox knowledge graph built successfully." });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to build infobox graph");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    // === Territory Control ===

    [HttpPost("mongo/build-galaxy-map")]
    public async Task<ActionResult<string>> BuildGalaxyMap(CancellationToken ct)
    {
        try
        {
            await galaxyMapETLService.BuildGalaxyMapAsync(ct);
            return Ok(new { message = "Unified galaxy map built (territory + events)." });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to build galaxy map");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    // === Ask page suggestions ===

    [HttpPost("mongo/refresh-ask-suggestions")]
    public IActionResult EnqueueRefreshAskSuggestions() => EnqueueGuarded<SuggestionAgent>(s => s.GenerateAsync(CancellationToken.None), "Ask suggestions refresh already running");

    [HttpPost("openai/sync-spend")]
    public IActionResult EnqueueOpenAiSpendSync()
    {
        // Clear stale scheduled retries from prior failed attempts. Hangfire's default
        // AutomaticRetry queues 10 retries on exception, and the nightly cron means a
        // missed run is automatically retried within 24h — so accumulated retries are
        // just noise that would block the conflict guard below. Only true active work
        // (Processing/Enqueued) blocks a manual re-trigger.
        DeleteScheduledJobs(typeof(OpenAiSpendSyncService), nameof(OpenAiSpendSyncService.SyncAsync));
        return EnqueueGuarded<OpenAiSpendSyncService>(s => s.SyncAsync(CancellationToken.None), "OpenAI spend sync already running", includeScheduled: false);
    }

    // === Job Toggles (curl-ops convenience; the Dashboard uses JobToggleService directly) ===

    [HttpGet("jobs")]
    public async Task<List<StarWarsData.Models.Entities.JobToggle>> GetJobToggles(CancellationToken ct) => await jobToggleService.GetAllAsync(ct);

    [HttpPost("jobs/{jobId}/toggle")]
    public async Task<ActionResult> ToggleJob(string jobId, [FromQuery] bool enabled, CancellationToken ct)
    {
        await jobToggleService.SetEnabledAsync(jobId, enabled, ct);
        logger.LogInformation("Job {JobId} {State}", jobId, enabled ? "enabled" : "disabled");
        return Ok(new { jobId, enabled });
    }
}
