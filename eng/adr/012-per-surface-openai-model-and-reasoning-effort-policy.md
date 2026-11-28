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
