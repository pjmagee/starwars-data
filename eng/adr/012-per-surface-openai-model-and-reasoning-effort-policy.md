# ADR-012: Per-Surface OpenAI Model and Reasoning-Effort Policy

**Status:** Implemented — 2026-11-28; backend on branch `feat/42-model-effort-backend` (issue #42 sections B, D quick win, E backend). `src/StarWarsData.Services/AI/ReasoningEffortOptions.cs`, `ReasoningEffortChatClient.cs`, `ThinkHarderPolicy.cs`; settings in `src/StarWarsData.Models/Settings.cs`. The "Think harder" UI control is a separate change.
**Date:** 2026-11-28
**Decision maker:** Patrick Magee + Claude
**Related:** [ADR-001 Internal API Auth](001-internal-api-auth.md), [ADR-002 AI Agent Toolkits](002-ai-agent-toolkits.md), [ADR-007 Holocron Hardening Over Rewrite](007-holocron-hardening-over-rewrite.md), [ADR-008 Agent Request-Scoped Filter Context](008-agent-request-scoped-filter-context.md), [Design-018 KG Enrichments Architecture](../../specs/018-kg-enrichments-architecture/spec.md), [Design-041 SP-4 Page Control](../../specs/041-sp-4-page-control-agui-frontend-tools/spec.md)

## Context

Issue #42 reviewed every OpenAI call the platform makes. At `cb9026cdbe` it found:

- **Hardcoded model ids that bypassed `Settings`.** The guardrail classifier (`AgentToolCatalog.CreateClassifier`), the ApiService default `IChatClient` (`ApiService/Program.cs`) and the embedding model (`HostingExtensions`) were all string literals. The embedding dimensions (`1536`) were hardcoded in the zero-vector fallback and the `chunks_vector_index` definition.
- **No call set a reasoning effort.** Every call ran at the model default. For gpt-5.4 and gpt-5.4-mini that default is `none`, so the multi-step `/ask` and Copilot agents run with reasoning off.
- **A Holocron provenance bug.** `Settings.HolocronModel = "gpt-5.4"` was written to enrichment provenance (`ModelId`), but Holocron and its verifier called the host's default `IChatClient`, which was gpt-5.4-mini. Enrichment records claimed a model that never produced them.
- **No user control over effort.** The issue asks for a ChatGPT-style "Think harder" toggle without opening an unbounded cost path for the shared server key.

Microsoft.Extensions.AI 11.0.1 has first-class reasoning options: `ChatOptions.Reasoning` (`ReasoningOptions { Effort, Output }`, where `ReasoningEffort` is `None | Low | Medium | High | ExtraHigh`). Every surface here uses the OpenAI **Responses** API (`OpenAIClient.GetResponsesClient().AsIChatClient(model)`). The M.E.AI OpenAI adapter maps `ChatOptions.Reasoning.Effort` onto `reasoning.effort` in the request. No `RawRepresentationFactory` / `ResponseCreationOptions` workaround is needed.

## Decision

**Each AI surface gets its model and reasoning effort from `Settings`. The defaults reproduce today's requests exactly. One helper applies the effort everywhere. Authenticated users can raise the effort per request with an `[EFFORT: x]` envelope tag; the server allows it, clamps it, rate-weights it and tags it in OTel.**

### Settings (all in `SettingsOptions`, section `Settings`)

| Setting | Default | Used by |
| --- | --- | --- |
| `OpenAiModel` | `gpt-5.4-mini` | AskAI and Copilot (`ByokChatClient`, server + BYOK), ApiService default `IChatClient`, Admin default `IChatClient` |
| `ClassifierModel` | `gpt-5.4-mini` | Topic-guardrail classifier (server key only) |
| `HolocronModel` | `gpt-5.4-mini` (was `gpt-5.4`) | Keyed `IChatClient` `"holocron"` (`HostingExtensions.HolocronChatClientKey`) **and** enrichment provenance |
| `CharacterTimelineModel` | `gpt-5.4` | Phase 6 timelines (unchanged) |
| `EmbeddingModel` | `text-embedding-3-small` | Article chunking + semantic search |
| `EmbeddingDimensions` | `1536` | `chunks_vector_index.numDimensions` and the zero-vector placeholder. Not sent to OpenAI, so it must match the model |
| `AskReasoningEffort`, `CopilotReasoningEffort`, `ClassifierReasoningEffort`, `HolocronReasoningEffort`, `CharacterTimelineReasoningEffort` | `none` | Per-surface default effort |
| `ThinkHarderReasoningEffort` | `high` | Level the UI toggle requests; advertised on `GET /api/ai/status` |
| `MaxRequestReasoningEffort` | `high` | Server-side ceiling for per-request elevation (`none` disables elevation) |
| `ThinkHarderRateLimitWeight` | `2` | Rate-limit units an elevated request consumes |

### Effort semantics: `none` means "don't send"

`ReasoningEffortOptions.Apply(ChatOptions?, string?)` is the only place that maps the strings onto `ChatOptions.Reasoning`.

- `none`, empty, null and unrecognised values all leave `ChatOptions` untouched (the same instance is returned), so the request is byte-identical to the pre-#42 one. A Unit test asserts this at the HTTP body level through the real OpenAI Responses adapter.
- `low | medium | high | xhigh` clone the options and set `Reasoning.Effort`. The shared agent-level `ChatOptions` is never mutated.

`ReasoningEffortChatClient` (a `DelegatingChatClient`) wraps every surface. Fixed surfaces (classifier, Holocron, timelines) pass only their setting. AskAI and Copilot also pass `IHttpContextAccessor` and the ceiling. It sits **inside** `UseFunctionInvocation`, so every tool-loop iteration gets the same effort.

### Defaults stay at `none`: no eval run yet

The issue recommends `low` for the tool-calling agents, but issue #42 section C (Agent-tier evals at `none` vs `low`, model comparisons) has not been run. Raising effort costs more output tokens (reasoning tokens bill as output) and adds latency on every tool round-trip. This ADR therefore only makes effort *configurable* and keeps the defaults at today's behaviour. Changing a default is a settings change, made once evals justify it.

### "Think harder" (per-request elevation)

1. **Wire.** When the user enables "Think harder", the Frontend adds `[EFFORT: <ThinkHarderReasoningEffort>]` (i.e. `[EFFORT: high]`) to the same bracketed envelope as `[CONTINUITY: …]`. `AguiEnvelopeParserMiddleware.ParseEffort` accepts case-insensitive `low|medium|high` from the latest user message and stores it on `CurrentRequestContext.ReasoningEffort`. Anything else (including `xhigh`) is ignored.
2. **Allow.** Only authenticated requests may elevate: the `X-User-Id` header (ADR-001) or a request flagged `HasByok`. BYOK requires sign-in. Anonymous requests always run at the surface default.
3. **Clamp.** `ReasoningEffortOptions.Resolve(default, requested, allowed, max)` takes the requested level, clamps it to `MaxRequestReasoningEffort`, and applies it only if it is *higher* than the surface default. A request can never lower the effort. The client value is never trusted beyond this.
4. **Strip.** The tag is removed from user messages before they reach the model, including replayed history. `StarWarsTopicGuardrail` strips it before classification. The classifier always runs at `ClassifierReasoningEffort` and is never elevated.
5. **Rate weight.** An elevated request costs `ThinkHarderRateLimitWeight` units against `AskRateLimiter` (`SlidingWindowRateLimiter.TryAcquire(…, weight)`). It is admitted only if all of its units fit. BYOK users and admins stay exempt, and a tag from an anonymous request costs 1.
6. **OTel.** The rate-limit middleware tags the request activity with `starwars.reasoning_effort` (effective level, or `default` when nothing is sent) and `starwars.reasoning_effort.requested`. `ReasoningEffortChatClient` tags `starwars.reasoning_effort` on the per-model-call activity.
7. **Discovery.** `GET /api/ai/status` returns `thinkHarderAvailable` (authenticated and the ceiling allows elevation), `thinkHarderEffort` and `thinkHarderRateLimitWeight`.

### Reasoning summaries (follow-up, 2026-11-28)

Elevated requests (effective effort above the surface default, i.e. "Think harder" was honoured) also set `ReasoningOptions.Output = ReasoningOutput.Summary` via `ReasoningEffortOptions.WithReasoningSummary`, applied in `ReasoningEffortChatClient`. The OpenAI Responses adapter sends `reasoning: { effort, summary: "concise" }`. Surface-default requests are unchanged, so fixed surfaces never request a summary.

The summary streams through AGUI as `TextReasoningContent`. `/ask` and the SP-4 sidebar collect it per turn (`ReasoningSummaryAccumulator`) and render it in `ReasoningSummaryPanel`: a collapsed-by-default `MudButton` + `MudCollapse` titled "Reasoning", Tertiary accent, with `aria-expanded`/`aria-controls`. Only the API's summary is shown, never raw chain of thought. `/ask` persists it with the saved session as a display-only `"reasoning"` message that is not replayed to the model. The sidebar has no saved sessions, so it shows summaries live only.

### Holocron provenance

Holocron and `HolocronVerifierService` now resolve the keyed `"holocron"` `IChatClient`, which is built from `Settings.HolocronModel` in both ApiService and Admin. So the model called and the model recorded are the same value. The default changed to `gpt-5.4-mini`, so the model actually called is unchanged. **Existing records are not rewritten:** historical `kg.enrichments` / `kg.edge_enrichments` / `kg.enrichment_jobs` rows with `ModelId = "gpt-5.4"` were in fact produced by **gpt-5.4-mini**. Treat that value as a known mislabel when auditing enrichments created before this change.

### Embeddings quick win

`ArticleChunkingService.EmbedBatchedAsync` sends many inputs per `/v1/embeddings` request: at most 96 inputs and 200,000 characters per request, which stays under OpenAI's 300k-token per-request cap even at ~1 token/char. Result order is preserved.

If a batch hits a token-limit error, that batch falls back to the original one-input-per-request path with 40% truncation and 3 attempts. Other errors propagate to the existing quota/rate-limit handling. The model and price are unchanged.

## Alternatives considered

- **Send `reasoning.effort = none` explicitly for `none`.** This is more precise if the model changes (e.g. gpt-6-luna defaults to `medium`). It was rejected for now because it changes every request's wire shape with no eval behind it, and some models reject `none` (gpt-6.2-sol). It is tracked under *Revisit when*.
- **`RawRepresentationFactory` with OpenAI `ResponseCreationOptions.ReasoningOptions`.** Not needed. M.E.AI 11 has a provider-neutral `ChatOptions.Reasoning`, and using it keeps the code portable.
- **AGUI `RunAgentInput.forwardedProps` instead of an envelope tag.** Semantically cleaner, but nothing uses forwardedProps today. The envelope is already parsed server-side (ADR-008) and covered by `AguiWireContractTests`.
- **A separate "Think harder" quota.** More state and UI surface. A weighted unit in the existing sliding window is enough until spend data says otherwise.
- **Allow anonymous elevation.** Rejected: the shared server key has no attribution for anonymous users, and the option works as a sign-in incentive.
- **OpenAI Batch API for embeddings.** It gives a 50% discount but needs two-phase job plumbing. Deferred until the Costs data shows embeddings are a meaningful line item (issue #42 D).

## Consequences

- Operators can change any surface's model or effort through configuration (`Settings__AskReasoningEffort=low`, etc.) without a code change. Setting values are validated leniently: unknown values mean "not sent".
- The interactive agents' `IChatClient` pipeline gains one layer (`ReasoningEffortChatClient`), and `AskAIAgent` / `CopilotAgent` now depend on `IHttpContextAccessor`.
- `HolocronAgent` and `HolocronVerifierService` depend on a **keyed** `IChatClient`. A new host that runs Holocron must call `AddStarWarsDataCore()`, which registers it.
- Elevated requests cost more (reasoning tokens) and are slower. The rate weight and the clamp bound this for the shared key. BYOK users pay for their own usage.
- Changing `EmbeddingModel` / `EmbeddingDimensions` still requires a full re-embed of `search.chunks` and a `chunks_vector_index` rebuild. These settings only remove the hardcoded literals.
- Historical Holocron provenance stays mislabelled (`gpt-5.4` meaning gpt-5.4-mini) until someone decides to backfill or annotate it.

## Revisit when

- Agent-tier evals for issue #42 section C complete. Set the per-surface defaults from the results (for example `AskReasoningEffort=low`).
- Any surface switches to a model whose default effort is not `none` (gpt-6-luna, gpt-5.6-luna). `none` must then be sent explicitly, so revisit the "none means don't send" rule.
- OpenAI spend data (`OpenAiSpendDay`) shows "Think harder" traffic dominating spend, or the weight-2 rule being abused. Adjust `ThinkHarderRateLimitWeight` or add a separate quota.
- Reasoning summaries are too terse. M.E.AI's `ReasoningOutput.Summary` maps to OpenAI `concise`, which often yields titles only. Consider `auto`/`detailed` via `RawRepresentationFactory`, or `ReasoningOutput.Full`, if the provider maps it to a summary.
- Embeddings become a material line item. Move Phase 4 deltas to the Batch API.

## Amendment — 2026-11-28: explicit service tier, explicit effort, gpt-6-luna defaults

**Decision maker:** Patrick Magee + Claude. Issue #42 sections A and C. Branch `feat/42-cheaper-models`.

The sections above are left as written. This amendment changes three things: the effort semantics, the service tier, and the per-surface defaults. Where it conflicts with the sections above, the amendment wins.

### Why

- **Spend baseline (A).** Prod `admin.spend_daily` for the 30 days to 2026-11-28 shows $4.75 in total. Every chat line item is billed as `priority | gpt-5.4-mini` ($2.96) or `priority | gpt-5.4` ($1.79), and embeddings round to $0. Most of that spend comes from background jobs, not interactive traffic.
- **Priority was the project default.** No code set `service_tier`, so requests ran at `auto`, which means the OpenAI project's default tier. A live probe on 2026-11-28 confirmed this. With no tier sent, gpt-6-luna and gpt-6.1-terra were served as `fast` and gpt-5.4-mini as `priority`. Sending `default` got `default`, and sending `flex` got `flex`. OpenAI renamed Priority to "Fast mode" on 2026-07-30, at 2× Standard rates. [Pricing](https://developers.openai.com/api/docs/pricing); [`service_tier` reference](https://developers.openai.com/api/reference/resources/responses/methods/create): "If set to 'auto', then the request will be processed with the service tier configured in the Project settings."
- **gpt-6.x reasoning defaults.** "GPT-6.1 Sol, GPT-6 Sol, and GPT-6 Luna also default to medium reasoning effort" ([Reasoning guide](https://developers.openai.com/api/docs/guides/reasoning#reasoning-mode)). gpt-6.1-terra and gpt-5.6 also default to `medium`. "Don't send" therefore no longer means "no reasoning".

### Change 1: effort semantics (supersedes "none means don't send")

- An explicit effort, including **`none`**, is always sent as `reasoning.effort`.
- Empty or null means **model default**: nothing is sent, and the request is byte-identical to an unwrapped client. Unknown values are still treated as "not sent".
- `ReasoningEffortOptions.Resolve` now returns `"none"` instead of null, so "Think harder" clamping and weighting are unchanged.
- When the effort is above `none`, `Apply` also clears `Temperature` and `TopP`. Reasoning models reject sampling parameters: gpt-6-luna at `low` returned `400 Unsupported parameter: 'temperature'`. The topic guardrail sets `Temperature = 0` and **fails open** on errors, so raising the classifier effort would otherwise have silently disabled the guardrail. The eval caught this: 22/22 calls errored and every off-topic prompt was allowed through.
- gpt-6.2-sol rejects `none`. Use empty (model default) or a level if a surface moves to it.
- Wire tests: `Wire_None_SendsReasoningEffortNone` covers `none` being sent. `Wire_FullStack_EmptyEffortAndTier_ByteIdenticalToUnwrapped` proves that gpt-5.4-mini with empty effort and empty tier produces exactly the pre-#42 request.

### Change 2: explicit service tier per surface

- **API.** Microsoft.Extensions.AI 11.0.1 has no provider-neutral service-tier property on `ChatOptions`. `ServiceTierChatClient` (a `DelegatingChatClient`) sets it through `ChatOptions.RawRepresentationFactory`, which returns an OpenAI 2.15 `CreateResponseOptions { ServiceTier = new ResponseServiceTier(tier) }`. The M.E.AI Responses adapter fills in every other field on top of that object. An existing factory is preserved and its result amended. Empty means not sent (`auto`).
- **Flex fallback.** On the `flex` tier, the client retries once with `default` when OpenAI returns `429` (Resource Unavailable, not billed), `408`, or a `400` that names the tier. Flex "is unavailable on GPT-6.2 Astra and GPT-6.2 Sol, and we won't be adding it to future models" ([Flex guide](https://developers.openai.com/api/docs/guides/flex-processing)). Flex is still listed for gpt-6-luna ($0.05 / $0.25 per 1M) and gpt-6.1-terra. When it is retired, the fallback keeps the offline jobs running at Standard rates until the setting is changed.
- **Settings.** `OpenAiServiceTier = "default"` covers AskAI, Copilot (including BYOK), the classifier, and chat titles. `HolocronServiceTier`, `CharacterTimelineServiceTier` and `SuggestionServiceTier` default to `"flex"`.
- Wire tests `Wire_ServiceTier_SendsServiceTier`, `Flex_Unavailable_FallsBackToDefaultTier` (429/408/400), `Flex_Streaming_Unavailable_FallsBackToDefaultTier` and `Default_Tier_429_DoesNotRetry` assert `service_tier` in the captured request body.
- **Not chosen: background discounted windows.** Responses background mode offers 30% (2 h) and 40% (8 h) off Standard on gpt-6-luna and gpt-6.1-terra. It needs `background: true` plus polling, and M.E.AI exposes no completion-window option. Flex (50% off) is cheaper while it exists.

### Change 3: eval results (C) and defaults

All evals ran on 2026-11-28 against real OpenAI (Standard tier) and `starwars-dev`. They are read-only: Holocron and timelines go through new dry-run entry points that write nothing to MongoDB. Costs are estimates at Standard list prices from the measured token usage, and cached input is billed at the cached rate.

**Ask/Copilot.** Agent tier, 12 tool-loop tests plus 1 routing test, using the AskAI prompt and toolkits (`AgentFixture`). Judge: gpt-5.4-mini, held constant.

| Model | Effort | Pass | Judge mean (n=10) | Input tok (cached) | Output tok | Avg latency / test | Est. cost / run |
| --- | --- | --- | --- | --- | --- | --- | --- |
| gpt-5.4-mini (baseline) | default (none) | 12/13 | 4.00 | 1.17M (81%) | 6.8k | 10.5 s | $0.270 ($0.54 at Priority) |
| **gpt-6-luna** | **none** | **13/13** | **4.70** | 1.38M (94%) | 6.6k | 11.6 s | **$0.024** |
| gpt-6-luna (replicate) | none | 13/13 | 4.80 | 1.22M (98%) | 6.3k | 9.9 s | $0.017 |
| gpt-6-luna | low | 11/13 | 4.56 (n=9) | 1.20M (95%) | 6.1k (0.5k reasoning) | 33.5 s | $0.020 |
| gpt-5.6-luna | none | 13/13 | 4.60 | 1.24M (93%) | 6.5k | 10.1 s | $0.049 |

**Topic classifier.** New labelled set `TopicClassifierEvalTests`: 12 on-topic prompts, including ambiguous ones and follow-ups that need history, and 10 off-topic prompts, including injections. The test fails if any classifier call errors.

| Model | Effort | Correct | Est. cost / 22 calls | Avg latency |
| --- | --- | --- | --- | --- |
| gpt-5.4-mini (baseline) | default | 22/22 | $0.0117 | 1.4 s |
| gpt-5.4-mini | none | 21/22 ("Who won the election?" rejected) | $0.0117 | 1.3 s |
| gpt-5.4-nano | none | 22/22 | $0.0033 | 1.4 s |
| **gpt-6-luna** | **none** | **22/22**; replicate with final defaults 21/22 (let "chocolate chip cookies recipe" through, which errs toward allowing) | **$0.0014** | 1.6 s |
| gpt-6-luna | low | 22/22 after the Temperature fix (before it, every call failed with HTTP 400 and the guardrail failed open) | $0.0015 | 1.5 s |

**Holocron.** Dry run of `EnhanceNodeAsync`: same context, same prompt and schema, full pre-flight, no inserts. Nodes: Rotta, Ord Mantell, Ghost, Battle of Scarif, Death Watch, Saw Gerrera. Every response parsed against the `holocron_proposals` schema, with 0 evidence failures.

| Model | Effort | Nodes | Proposed → pass pre-flight | Est. cost / node | Notes from manual review |
| --- | --- | --- | --- | --- | --- |
| gpt-5.4-mini (baseline) | default | 6 | 18 → 14 | $0.0112 | Many restate the infobox ("took place at Scarif"). One wrong claim: Ord Mantell "Major exports = Ordnance/Regional Depot outposts". |
| **gpt-6-luna** | **medium** (model default) | 6 | 9 → 9 | **$0.0016** | Specific and well-evidenced: Saw Gerrera adopted Jyn Erso, Death Watch exiled to Concordia, Hera acquired the Ghost. |
| gpt-6-luna | none | 3 | 0 → 0 | $0.0011 | Too passive: no proposals. Rejected. |
| gpt-6.1-terra | medium | 6 | 4 → 4 | $0.0131 | High precision (e.g. FillGap: Ghost acquired 11 BBY) but low recall and 8× luna's cost. |
| gpt-6.1-terra | none | 3 | 1 → 1 | $0.0112 | — |

**Character timelines.** Dry run of the full Phase 6 workflow with no checkpoints, progress docs or save. Characters: Rotta (Canon, 17 sources) and Aach Een (Legends, 5 sources). Every run had 0 batch failures and 0 workflow failures.

| Model | Effort | Events (Rotta + Aach Een) | Wall time (both) | Est. cost (both) | Notes |
| --- | --- | --- | --- | --- | --- |
| gpt-5.4 (baseline) | default (none) | 6 + 5 | 176 s | $0.334 | **Missed Rotta's whole New Republic-era arc** (Shakari, the Twins, Nal Hutta). |
| **gpt-6-luna** | **medium** (model default) | 8 + 6 | 122 s | **$0.015** | Covers both eras with correct years. |
| gpt-6-luna | none | 9 + 6 | 88 s | $0.012 | Also complete, but includes filler events ("affiliated with … by 24 BBY"). |
| gpt-6.1-terra | medium | 10 + 6 | 159 s | $0.119 | Most complete. The upgrade path if luna timelines prove too thin. |

**Chosen defaults** (`SettingsOptions`; the Admin `appsettings.json` sets `CharacterTimelineModel` to the same value):

| Surface | Model | Effort | Tier | Rationale |
| --- | --- | --- | --- | --- |
| AskAI, Copilot (incl. BYOK), chat titles | `gpt-6-luna` (`OpenAiModel`) | `none` | `default` | 13/13 twice with judge mean 4.7–4.8 vs 12/13 and 4.0. About 11× cheaper than gpt-5.4-mini, with the same latency. `low` was slower and worse. |
| Topic classifier | `gpt-6-luna` | `none` | `default` | 43/44 over two runs, the same as gpt-5.4-mini (22 + 21). About 8× cheaper than gpt-5.4-mini and 2× cheaper than gpt-5.4-nano. |
| Holocron (+ verifier) | `gpt-6-luna` | `medium` | `flex` | Better precision than gpt-5.4-mini at about 1/7 the cost before the Flex discount. `none` produced nothing. |
| Character timelines | `gpt-6-luna` | `medium` | `flex` | More complete than the gpt-5.4 baseline at about 1/23 the cost before the Flex discount. |
| Ask suggestions (Admin `SuggestionAgent`) | `OpenAiModel` | model default (`medium`) | `flex` | Weekly offline job. Not evaluated (see below). |
| Embeddings | `text-embedding-3-small` | — | — | Unchanged (#46). |

"Think harder" is unchanged: `high`, ceiling `high`, weight 2. gpt-6-luna accepts `high`.

At these list prices, the same 30-day workload drops from $4.75 to an estimated well under $0.50: Standard instead of Priority (½), gpt-6-luna instead of gpt-5.4-mini or gpt-5.4 (≈ 1/10 to 1/20), and Flex on the offline jobs (½ again).

**Final-defaults smoke test** (no env overrides, 2026-11-28): classifier 21/22. `Ask_ForcePowersByAlignment` passed with judge score 5. Holocron on Saw Gerrera with `service_tier=flex` live (served at Flex, no fallback): 2 proposals passed pre-flight.

**Not evaluated.** The Copilot prompt (the Agent tier exercises the AskAI instructions only), the Holocron verifier pass and the Design-020 async pipeline (both use the same keyed client and prompt family as the dry-run path), `SuggestionAgent`, and Flex latency at production volume.

**Eval harness.** `EVAL_MODEL`, `EVAL_REASONING_EFFORT`, `EVAL_SERVICE_TIER` (default `default`), `EVAL_EVALUATOR_MODEL` (default gpt-5.4-mini), `EVAL_METRICS_FILE` (JSONL: tokens, latency, scores) and `EVAL_OUTPUT_DIR` (raw outputs) are documented in `src/StarWarsData.Tests/Infrastructure/EvalMetrics.cs`. New Agent-tier tests: `TopicClassifierEvalTests` and `OfflineSurfaceEvalTests`.

### Revisit when (amendment)

- OpenAI publishes the Flex retirement date, or the Flex fallback fires routinely (OTel tag `starwars.service_tier = "default (flex fallback)"`). Then move offline jobs to `default`, or to background 8 h windows if M.E.AI gains completion-window support.
- Users report thin or incomplete character timelines or Holocron coverage. Move that surface to `gpt-6.1-terra` (medium) first.
- A surface moves to gpt-6.2-sol or a later model that rejects `none`. Set that surface's effort to empty or a level.
- `admin.spend_daily` still shows `priority` / `fast` line items after deploy. Something is bypassing `ServiceTierChatClient`.

## Amendment 2026-11-28: Holocron provenance backfill

The owner chose to rewrite the historical provenance (#42 Q6). Git history shows no truth window: since Holocron landed (2026-04-26), the unkeyed `IChatClient` in both ApiService and Admin was gpt-5.4-mini, and `HolocronModel` was never wired to a client. Migration `0019-correct-holocron-model-provenance` therefore rewrites every `modelId: "gpt-5.4"` in `kg.enrichments`, `kg.edge_enrichments` and `kg.enrichment_jobs` to `"gpt-5.4-mini"`, and stamps `modelIdCorrectedFrom` / `modelIdCorrectedAt` on each row so the change can be audited. It reaches prod only through the deploy pipeline. This supersedes the "stays mislabelled" consequence above.

## Amendment 2026-11-29: vector index and embedding storage settings (spec 047, #61)

Four new `SettingsOptions` values; no literals remain in the vector-search path:

| Setting | Default | Used by |
| --- | --- | --- |
| `ChunksVectorIndexName` | `chunks_vector_index_bq` | Every `$vectorSearch` (`SemanticSearchService`: `/search`, `semantic_search`, map search, Holocron); the default name `CreateVectorIndexAsync` builds. The published compose overrides it per host with `CHUNKS_VECTOR_INDEX` (default `chunks_vector_index`), so a deploy never points the query path at an index that does not exist yet. |
| `ChunksVectorIndexQuantization` | `binary` | The `quantization` of the vector field when an index is built (`none` / `scalar` / `binary`). |
| `VectorNumCandidatesMultiplier` | `40` | `numCandidates = limit × this` (capped at 10,000). Replaces the hardcoded `× 20`. |
| `EmbeddingStorageFormat` | `float32` | How new chunk embeddings are stored: packed float32 binData vector, or the legacy array of doubles (`double`). Readers accept both shapes. |

- `EmbeddingModel` and `EmbeddingDimensions` are unchanged, and dimensions are still not sent to OpenAI.
- An index switch is zero-downtime: build the new index under another name, check it with the Admin recall gate, flip `ChunksVectorIndexName`, then drop the old index. The drop refuses the active index.
- Runbook and measurements: [rollout.md](../../specs/047-embedding-footprint-research/rollout.md).

