namespace StarWarsData.Models;

public class SettingsOptions
{
    public const string Settings = "Settings";

    /// <summary>
    /// Whether Hangfire recurring jobs and background server are enabled.
    /// Disable in dev to avoid duplicate jobs when sharing a database with production.
    /// </summary>
    public bool HangfireEnabled { get; set; } = true;

    /// <summary>
    /// The base URL for Wookieepedia API
    /// </summary>
    public string StarWarsBaseUrl { get; set; } = null!;

    public int PageNamespace { get; set; } = 0;

    public int PageStart { get; set; } = 1;

    public int PageLimit { get; set; } = 500;

    public bool FirstPageOnly { get; set; } = false;

    public string OpenAiKey { get; set; } = null!;

    /// <summary>
    /// Org-scoped OpenAI Admin API key (sk-admin-…) used by the Admin app's nightly
    /// spend sync to call <c>/v1/organization/costs</c>. Distinct from <see cref="OpenAiKey"/>
    /// (the project key used for inference) — admin keys are read-only billing scope and
    /// must never be shipped to ApiService or Frontend. Optional: when null/empty the
    /// nightly sync exits silently and the public /api/costs endpoint serves whatever
    /// data is already cached.
    /// </summary>
    public string? OpenAiAdminKey { get; set; }

    /// <summary>
    /// Chat model for the interactive agents (AskAI <c>/kernel/stream</c>, Copilot
    /// <c>/copilot/stream</c>, incl. the BYOK path), the ApiService default <c>IChatClient</c>
    /// (chat-title summarisation) and the Admin default <c>IChatClient</c> (SuggestionAgent).
    /// See ADR-012.
    /// </summary>
    public string OpenAiModel { get; set; } = "gpt-6-luna";

    // ── Per-surface model + reasoning-effort policy (ADR-012, issue #42) ──
    // Defaults chosen by the 2026-11-28 eval (ADR-012 amendment): gpt-6-luna everywhere;
    // interactive surfaces at effort "none" + Standard tier, offline surfaces at "medium" + Flex.
    // Reasoning-effort values: "none" | "low" | "medium" | "high" | "xhigh" (case-insensitive).
    // An explicit value — "none" included — is ALWAYS sent as reasoning.effort. Empty/null means
    // "model default": nothing is sent (`none` for the gpt-5.4 family, `medium` for gpt-6-luna,
    // gpt-6.1-terra and gpt-5.6). gpt-6.2-sol rejects "none". See ADR-012 (amended 2026-11-28).
    //
    // Service-tier values: "default" (Standard) | "flex" | "priority" (a.k.a. Fast) | "auto".
    // Empty/null = not sent, i.e. `auto` = the OpenAI project's configured default tier.

    /// <summary>Model for the topic-guardrail classifier (always the server key, never BYOK).</summary>
    public string ClassifierModel { get; set; } = "gpt-6-luna";

    /// <summary>
    /// OpenAI <c>service_tier</c> for the interactive surfaces: AskAI, Copilot (incl. BYOK), the
    /// topic-guardrail classifier and the ApiService default <c>IChatClient</c> (chat titles).
    /// <c>"default"</c> = Standard pricing; it is sent explicitly because the project default had
    /// been billing every request at Priority/Fast rates.
    /// </summary>
    public string? OpenAiServiceTier { get; set; } = "default";

    /// <summary>
    /// <c>service_tier</c> for Holocron enhancement + verifier calls (offline). <c>"flex"</c> bills at
    /// Batch rates (50% off Standard) on models that still offer it; <c>ServiceTierChatClient</c> falls
    /// back to <c>default</c> when Flex is unavailable (429/408) or not offered for the model (400).
    /// </summary>
    public string? HolocronServiceTier { get; set; } = "flex";

    /// <summary><c>service_tier</c> for character-timeline generation (Phase 6, offline). See <see cref="HolocronServiceTier"/>.</summary>
    public string? CharacterTimelineServiceTier { get; set; } = "flex";

    /// <summary>
    /// <c>service_tier</c> for the Admin default <c>IChatClient</c> — the weekly Ask-suggestions job
    /// (<c>SuggestionAgent</c>, offline). See <see cref="HolocronServiceTier"/>.
    /// </summary>
    public string? SuggestionServiceTier { get; set; } = "flex";

    /// <summary>
    /// Embedding model used by article chunking (Phase 4) and semantic search queries.
    /// Changing this requires a full re-embed of <c>search.chunks</c> plus a vector-index rebuild.
    /// </summary>
    public string EmbeddingModel { get; set; } = "text-embedding-3-small";

    /// <summary>
    /// Vector length of <see cref="EmbeddingModel"/>. Used for the <c>chunks_vector_index</c>
    /// <c>numDimensions</c> and the zero-vector placeholder. It is NOT sent to OpenAI (the
    /// model's native size is used), so it must match the model: 1536 for
    /// <c>text-embedding-3-small</c>. Changing it requires a re-embed + index rebuild.
    /// </summary>
    public int EmbeddingDimensions { get; set; } = 1536;

    /// <summary>
    /// Name of the Atlas Vector Search index on <c>search.chunks.embedding</c> that every
    /// <c>$vectorSearch</c> uses (<c>SemanticSearchService</c>: <c>/search</c>, <c>semantic_search</c>,
    /// the map search and Holocron). It is also the default name <c>CreateVectorIndexAsync</c> builds.
    /// The index MUST exist: <c>$vectorSearch</c> on a missing index returns no rows, not an error.
    /// Switch indexes with zero downtime by building the new one under another name, then flipping
    /// this setting (spec 047 rollout). The published compose overrides it per host via
    /// <c>CHUNKS_VECTOR_INDEX</c>.
    /// </summary>
    public string ChunksVectorIndexName { get; set; } = "chunks_vector_index_bq";

    /// <summary>
    /// <c>quantization</c> of the vector field when <c>CreateVectorIndexAsync</c> builds an index:
    /// <c>none</c> (full float), <c>scalar</c> (int8, 4× less RAM) or <c>binary</c> (1 bit + rescore
    /// against the full vectors, ~30× less RAM). See <see cref="VectorIndexQuantization"/> and the
    /// spec 047 research. Changing it only affects indexes built afterwards.
    /// </summary>
    public string ChunksVectorIndexQuantization { get; set; } = VectorIndexQuantization.Binary;

    /// <summary>
    /// <c>$vectorSearch</c> <c>numCandidates</c> = <c>limit × this</c>. 40 holds recall@10 ≈ 0.98 with
    /// binary quantization (spec 047); 20 is enough for a float or scalar index.
    /// </summary>
    public int VectorNumCandidatesMultiplier { get; set; } = 40;

    /// <summary>
    /// How new chunk embeddings are stored: <c>float32</c> (packed BSON binData vector, subtype 9,
    /// 6 KB per 1536-d vector) or <c>double</c> (legacy array of doubles, ~20 KB). Readers accept both.
    /// See <see cref="EmbeddingStorageFormats"/>.
    /// </summary>
    public string EmbeddingStorageFormat { get; set; } = EmbeddingStorageFormats.Float32;

    /// <summary>
    /// Pages whose content the article-chunking job (Phase 4) loads from <c>raw.pages</c> at a time.
    /// The run plans from page ids and hashes only and never holds more than one batch of page
    /// content, so peak memory is about this many pages times the largest page (issue #71).
    /// </summary>
    public int ArticleChunkingPageBatchSize { get; set; } = 32;

    /// <summary>Pages of a batch the article-chunking job embeds and writes in parallel.</summary>
    public int ArticleChunkingConcurrency { get; set; } = 4;

    /// <summary>
    /// The Admin dashboard warns when the newest chunk is older than this many days while pages
    /// are pending chunking (issue #71). 0 or less turns the warning off.
    /// </summary>
    public int ChunkingStaleWarningDays { get; set; } = 3;

    /// <summary>
    /// Minutes the Admin keeps the chunking-freshness check. Counting pending pages scans
    /// <c>raw.pages</c> (several seconds), so dashboards do not run it on every load.
    /// </summary>
    public int ChunkingFreshnessCacheMinutes { get; set; } = 10;

    /// <summary>Docs per batch for the Admin job that converts stored array embeddings to float32 binData.</summary>
    public int EmbeddingConversionBatchSize { get; set; } = 500;

    /// <summary>Pause between conversion batches, so mongot's change-stream re-ingest and the shared server keep up.</summary>
    public int EmbeddingConversionBatchDelayMs { get; set; } = 200;

    /// <summary>Default reasoning effort for the AskAI agent (<c>/kernel/stream</c>). Empty = model default (not sent); "none" is sent.</summary>
    public string? AskReasoningEffort { get; set; } = "none";

    /// <summary>Default reasoning effort for the Copilot agent (<c>/copilot/stream</c>). Empty = model default (not sent); "none" is sent.</summary>
    public string? CopilotReasoningEffort { get; set; } = "none";

    /// <summary>
    /// Reasoning effort for the topic-guardrail classifier. Never raised by a "Think harder"
    /// request. Empty = model default (not sent); "none" is sent.
    /// </summary>
    public string? ClassifierReasoningEffort { get; set; } = "none";

    /// <summary>Reasoning effort for Holocron enhancement + verifier calls. Empty = model default (not sent); "none" is sent.</summary>
    public string? HolocronReasoningEffort { get; set; } = "medium";

    /// <summary>Reasoning effort for character-timeline generation (Phase 6). Empty = model default (not sent); "none" is sent.</summary>
    public string? CharacterTimelineReasoningEffort { get; set; } = "medium";

    /// <summary>
    /// The effort the UI's "Think harder" toggle requests via the <c>[EFFORT: x]</c> envelope tag
    /// (advertised on <c>GET /api/ai/status</c> as <c>thinkHarderEffort</c>).
    /// </summary>
    public string ThinkHarderReasoningEffort { get; set; } = "high";

    /// <summary>
    /// Server-side ceiling for a per-request <c>[EFFORT: x]</c> elevation. A requested effort
    /// above this is clamped down to it. Only authenticated (incl. BYOK) requests may elevate;
    /// anonymous requests always run at the surface default.
    /// </summary>
    public string MaxRequestReasoningEffort { get; set; } = "high";

    /// <summary>
    /// Rate-limit units a "Think harder" (elevated-effort) request consumes against
    /// <see cref="RateLimitAuthenticated"/>. BYOK users and admins remain exempt.
    /// </summary>
    public int ThinkHarderRateLimitWeight { get; set; } = 2;

    /// <summary>
    /// Gives the Ask / Copilot agents the MongoDB MCP read tools (<c>find</c> / <c>aggregate</c> /
    /// <c>count</c>). Off by default (spec 046 FR-2): real usage was 1 of 149 turns, both calls
    /// failed, and the tools overlap the typed KG toolkits. When on, the tools are only ever
    /// registered through <c>GuardedMongoReadFunction</c> — database injected from
    /// <see cref="DatabaseName"/>, collection restricted to the public-corpus allowlist — never raw.
    /// </summary>
    public bool AgentMongoReadToolsEnabled { get; set; } = false;

    /// <summary>
    /// How the Ask agent receives its per-intent playbooks (spec 046 FR-6): <c>Inline</c> — all of
    /// them appended to the system prompt; <c>Skills</c> — on demand through Agent Skills
    /// (<c>load_skill</c>, one extra model round trip when a playbook is needed); <c>Off</c> — none.
    /// The default is the mode that measured best on the golden set
    /// (specs/046-agent-answer-quality/eval-track-d.md): same answer quality and cost in both,
    /// Inline about one model call and one second per turn cheaper. Re-measure before changing it.
    /// </summary>
    public string AskPlaybookMode { get; set; } = "Inline";

    /// <summary>Same as <see cref="AskPlaybookMode"/>, for the Copilot sidebar agent.</summary>
    public string CopilotPlaybookMode { get; set; } = "Inline";

    /// <summary>
    /// Spec 048 research prototype: how the Ask agent uses the generated KG ontology
    /// (<c>kg.ontology</c>). <c>Off</c> (default, production behaviour); <c>Card</c> — a compact
    /// schema card appended to the system prompt; <c>Paths</c> — the <c>follow_path</c> tool, which
    /// walks a typed relation path from several entities in one call and checks each hop against
    /// the ontology; <c>CardAndPaths</c> — both. Measured in specs/048-kg-ontology/research.md.
    /// </summary>
    public string AgentOntologyMode { get; set; } = "Off";

    /// <summary>
    /// The model to use for character timeline generation (Phase 6). Was gpt-5.4 until the
    /// 2026-11-28 eval (ADR-012 amendment). The Admin <c>appsettings.json</c> also sets it.
    /// </summary>
    public string CharacterTimelineModel { get; set; } = "gpt-6-luna";

    // ── Holocron agent (Phase 2 — Design-018) ──

    /// <summary>
    /// Master switch for the Holocron daily pass. Default <c>true</c> — enabled.
    /// Set to <c>false</c> (prod: <c>HOLOCRON_ENABLED=false</c> in the host .env) to
    /// kill the billed LLM pass; <see cref="StarWarsData.Services.AI.Agents.HolocronAgent.RunDailyPassAsync"/>
    /// then returns immediately without scheduling LLM calls.
    /// </summary>
    public bool HolocronEnabled { get; set; } = true;

    /// <summary>
    /// The model Holocron enhancement + verifier calls are sent to (keyed <c>"holocron"</c>
    /// <c>IChatClient</c>) AND the value written to enrichment provenance (<c>ModelId</c>).
    /// Before ADR-012 this defaulted to <c>"gpt-5.4"</c> but was provenance-only — the calls
    /// actually went to gpt-5.4-mini, so historical <c>ModelId = "gpt-5.4"</c> records were
    /// really produced by gpt-5.4-mini. Migration 0019 rewrote them (marker: <c>modelIdCorrectedFrom</c>).
    /// Records created after 2026-11-28 carry <c>gpt-6-luna</c>.
    /// </summary>
    public string HolocronModel { get; set; } = "gpt-6-luna";

    /// <summary>Number of nodes to enhance per daily pass. Kept low while we observe behaviour on dev.</summary>
    public int HolocronNodesPerPass { get; set; } = 10;

    /// <summary>
    /// Max 1-hop neighbours included in the agent's context window per enhancement call.
    /// Halved for outgoing/incoming each. Set high enough to capture every Lifecycle-tagged
    /// edge for typical character-class nodes — Anakin v1.5.1 missed his
    /// <c>apprentice_of → Sidious</c> FillGap because Sidious was 9th by weight and the
    /// previous default of 10 (halfLimit=5) clipped it. 60 → halfLimit=30 covers Anakin's
    /// 35 outgoing edges in full while staying bounded for Sidious-class super-hubs.
    /// </summary>
    public int HolocronMaxNeighborsForContext { get; set; } = 60;

    /// <summary>
    /// Article-chunk budget split across three sources. The total = own + linking + vector
    /// is the number of chunk excerpts the agent sees per enhancement call. Tune to balance
    /// context richness against token cost.
    /// </summary>
    public int HolocronOwnPageChunks { get; set; } = 3;

    /// <summary>
    /// How many chunks to pull from pages that LINK TO the target node (top-K incoming-edge
    /// sources, filtered to chunks where the target's name appears). Surfaces what *other*
    /// pages say about the target.
    /// </summary>
    public int HolocronLinkingPageChunks { get; set; } = 5;

    /// <summary>
    /// How many vector-similar chunks to pull from across the corpus (excluding the target's
    /// own page). Surfaces tangentially-related passages the link graph might not catch.
    /// Requires <c>SemanticSearchService</c> to be registered in DI; degrades to 0 otherwise.
    /// </summary>
    public int HolocronVectorChunks { get; set; } = 5;

    /// <summary>Max length (chars) of a chunk excerpt included in the prompt before truncation.</summary>
    public int HolocronMaxChunkExcerptLength { get; set; } = 600;

    // ── Database ──
    // All app data + Hangfire live in one database.
    // Hangfire collections are namespaced via its Prefix option (default "hangfire").

    // ── Rate Limiting ──

    /// <summary>Rate limit for anonymous users (requests per window). 0 = unlimited.</summary>
    public int RateLimitAnonymous { get; set; } = 6;

    /// <summary>Rate limit for authenticated users without BYOK (requests per window). 0 = unlimited.</summary>
    public int RateLimitAuthenticated { get; set; } = 10;

    /// <summary>Rate limit sliding window duration in minutes.</summary>
    public int RateLimitWindowMinutes { get; set; } = 30;

    // ── Copilot traces (spec 046 FR-7) ──

    /// <summary>
    /// Persist one metadata-only trace per Copilot request to <c>chat.copilot_traces</c> (tool
    /// sequence, counts, page, timings, token usage). Never stores message text or a user id.
    /// </summary>
    public bool CopilotTracesEnabled { get; set; } = true;

    /// <summary>Days a Copilot trace is kept before the TTL index deletes it.</summary>
    public int CopilotTraceRetentionDays { get; set; } = 90;

    /// <summary>Single unified database for all collections (app data + Hangfire).</summary>
    /// <remarks>Defaults to dev — production overrides via appsettings or env var Settings__DatabaseName.</remarks>
    public string DatabaseName { get; set; } = "starwars-dev";

    // ── Keycloak Admin API (service account for GDPR user deletion) ──

    /// <summary>Base URL of the Keycloak server (e.g. "https://auth.magaoidh.pro").</summary>
    public string KeycloakBaseUrl { get; set; } = "https://auth.magaoidh.pro";

    /// <summary>Keycloak realm name.</summary>
    public string KeycloakRealm { get; set; } = "starwars-data";

    /// <summary>Client ID of the confidential service-account client.</summary>
    public string KeycloakAdminClientId { get; set; } = "starwars-api-admin";

    /// <summary>Client secret for the service-account client.</summary>
    public string KeycloakAdminClientSecret { get; set; } = null!;
}

/// <summary>
/// Central registry of all MongoDB collection names.
/// One place to see the full namespace layout.
/// </summary>
public static class Collections
{
    /// <summary>
    /// URL prefix for infobox template values stored in raw.pages.
    /// e.g. "https://starwars.fandom.com/wiki/Template:Character"
    /// </summary>
    public const string TemplateUrlPrefix = "https://starwars.fandom.com/wiki/Template:";

    // ── Raw pages ──
    public const string Pages = "raw.pages";
    public const string JobState = "raw.job_state";

    // ── Timeline events (one collection per infobox type) ──
    // Accessed via: db.GetCollection<TimelineEvent>($"timeline.{typeName}")
    public const string TimelinePrefix = "timeline.";

    // ── Knowledge graph ──
    public const string KgNodes = "kg.nodes";
    public const string KgEdges = "kg.edges";
    public const string KgCrawlState = "kg.crawl_state";
    public const string KgBatchJobs = "kg.batch_jobs";
    public const string KgLabels = "kg.labels";

    /// <summary>Generated application ontology, one document per build, newest wins (spec 048, research prototype).</summary>
    public const string KgOntology = "kg.ontology";

    // ── Knowledge graph enrichments (Phase 2 — Holocron agent) ──
    // Append-only agent additions to the KG, joined into the *.enriched views at read time.
    // Phase 1 (InfoboxGraphService) NEVER touches these collections — separation of writers.
    // See specs/018-kg-enrichments-architecture/spec.md.
    public const string KgEnrichments = "kg.enrichments";
    public const string KgEdgeEnrichments = "kg.edge_enrichments";
    public const string KgEvents = "kg.events";

    // ── Holocron async pipeline (Design-020) ──
    // Job lifecycle + per-(node, chunk) processing ledger powering change-aware re-runs.
    // Same separation-of-writers rule — Phase 1 never touches these.
    public const string KgEnrichmentJobs = "kg.enrichment_jobs";
    public const string KgNodeProcessedChunks = "kg.node_processed_chunks";

    /// <summary>
    /// Per-proposal audit trail — one row per unique post-dedup proposal recorded by the
    /// Holocron pipeline, capturing every stage's verdict (consolidator pre-flight,
    /// verifier, apply) so we can answer "why was proposal X rejected?" without re-running.
    /// Lifts the silent-rejection black box that bit Anakin's v1.5.2 run (122 unique →
    /// 48 applied with no per-proposal record of why 74 were dropped).
    /// </summary>
    public const string KgHolocronAudits = "kg.holocron_audits";

    // ── Knowledge graph enriched read views ──
    // Mongo views that left-join the base collections with active enrichments.
    // Read-only — created via Mongo migration 0010, not by the AppHost.
    public const string KgNodesEnriched = "kg.nodes.enriched";
    public const string KgEdgesEnriched = "kg.edges.enriched";

    public const string SearchChunks = "search.chunks";

    // ── AI-generated content ──
    public const string GenaiCharacterTimelines = "genai.character_timelines";
    public const string GenaiCharacterCheckpoints = "genai.character_checkpoints";
    public const string GenaiCharacterProgress = "genai.character_progress";

    /// <summary>
    /// Workflow checkpoint store for the Holocron async pipeline. Same shape as
    /// <see cref="GenaiCharacterCheckpoints"/> — written by <c>MongoCheckpointStore</c>
    /// during a Holocron run, cleared on successful completion.
    /// </summary>
    public const string GenaiHolocronCheckpoints = "genai.holocron_checkpoints";

    /// <summary>
    /// Per-batch progress for <c>HolocronProposalExtractorExecutor</c>. Survives mid-extraction
    /// process restarts (e.g. an API redeploy mid-run) so the resumed run skips already-processed
    /// batches and accumulated proposals are preserved.
    /// </summary>
    public const string GenaiHolocronProgress = "genai.holocron_progress";

    // ── Chat ──
    public const string ChatSessions = "chat.sessions";
    public const string UserSettings = "chat.user_settings";

    /// <summary>
    /// Behavioural metadata for Copilot turns (tool sequence, counts, page, timings) — no user
    /// text and no user id. TTL-expired. See <c>CopilotTrace</c> and spec 046.
    /// </summary>
    public const string CopilotTraces = "chat.copilot_traces";

    // ── Unified galaxy map ──
    public const string GalaxyYears = "galaxy.years";

    // ── Admin ──
    public const string JobToggles = "admin.job_toggles";

    /// <summary>Resume cursors for long-running one-off data conversions (spec 047 embedding conversion).</summary>
    public const string MigrationState = "admin.migration_state";

    /// <summary>
    /// One document per UTC day, populated by the nightly OpenAI spend sync.
    /// Read-only at runtime — the public /api/costs endpoint reads from here.
    /// Keyed by ISO-8601 date string (e.g. "2026-04-27"); rolling 90-day window.
    /// </summary>
    public const string SpendDaily = "admin.spend_daily";

    // ── Dynamically generated Ask page suggestions ──
    public const string SuggestionsExamples = "suggestions.examples";
}
