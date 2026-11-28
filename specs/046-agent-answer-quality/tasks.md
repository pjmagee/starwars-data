# Tasks: Agent answer quality (spec 046)

One section per delivery track (see [spec.md](spec.md) → *Delivery tracks*). Each track owns its section.

## Track A — FR-1 hooks / output guardrails, FR-2 data-access safety

Branch `feat/046-a-guardrails`. Decision record: [ADR-014](../../eng/adr/014-agent-pre-post-hooks-and-output-guardrails.md). Code: `src/StarWarsData.Services/AI/Guardrails/`.

- [x] A1 Shared per-turn state (`AgentTurnState`), pinned across streaming yields (`PinAsync`); thread-safe counters.
- [x] A2 `ToolCallBudgetMiddleware` moved onto the turn state — fixes the hard limit and duplicate-render guard never firing on streaming runs (FR-1 "thread-safe budget accounting").
- [x] A3 Leaked tool-call / protocol text: `ProtocolLeakDetector` + `AssistantTextGuard` + `OutputGuardrailChatClient` (streamed hold-back for Copilot, buffered for Ask, one corrective retry per turn).
- [x] A4 Link / reference verification against tool results (`ToolEvidence`, `LinkVerifier`): answer text, `render_*` descriptor strings, `references`, `…EntityId` render arguments.
- [x] A5 Server-side raw-pages disclaimer — one canonical sentence, `RenderDescriptor.Disclaimer` + Ask page caption, trailing text for text answers.
- [x] A6 Render-expected check for Ask — one bounded follow-up with render tools only, budget-aware, render ends the loop.
- [x] A7 Repeated identical call suppression (cached result + note; parallel duplicates share one execution).
- [x] A8 Input pre-hooks: invisible/control character stripping, message cap, `[PREFER:]` + visual-intent hints, evidence seeding from history.
- [x] A9 Topic guardrail: fail-open kept and justified (ADR-014 §5), classifier timeout, every outcome recorded.
- [x] A10 Telemetry: `starwars.guardrail.events` counter (meter `StarWarsData.Agents`, registered in ServiceDefaults), span tags/events, structured logs.
- [x] A11 FR-2: Mongo MCP read tools off by default (`Settings.AgentMongoReadToolsEnabled`), only registrable through `GuardedMongoReadFunction` (server-injected database, collection allowlist, aggregation stage allowlist).
- [x] A12 Tests: `Unit/Guardrails/*` (text guard, link verifier, Mongo guard, scripted-model pipeline) + `AguiWireContractTests` section 7 (guardrails over the real AG-UI stream).
- [x] A13 Docs: ADR-014, CLAUDE.md Authoritative References row.
- [x] A14 Live validation against `starwars-dev` + gpt-6-luna (Ask raw-pages disclaimer caption in the browser; Copilot streamed answer with verified links).

Prompt prose removed because code now enforces it (Track D owns the rewrite):

- `AskAIAgent` — the "WHEN YOU FALL BACK TO PAGES, YOU MUST DISCLOSE IT … The frontend keys off this string" block (10 lines).
- `CopilotAgent` — data-source item "4. RAW PAGES tools — last resort only … append exactly …" (4 lines; it referred to tools Copilot does not have).

Left for Track D (still prose, now also enforced in code, safe to delete): "never repeat an identical call", "never invent a pageId", "ONE PAGEID PER ENTITY", "ALWAYS finish with a render tool", "Never reply with raw JSON".

Follow-ups outside Track A:

- ~~Track B: add eval metrics for `protocol_leak`, `link` / `reference` strips and `render_expected` follow-ups; the production-parity fixture should build its agent with `UseOutputGuardrails` + `UseAgentGuardrails`.~~ Done on integration: the eval host runs the real `Build()` methods, and every `starwars.guardrail.events` measurement is attributed to its turn (see *Integration* below).
- Track C: when tool result shapes change, `ToolEvidence` keeps working (shape-agnostic), but id↔name pairing relies on `…Id` / `…Name|Title` property stems — keep that convention.
- Infra: the MongoDB MCP sidecar still starts although no agent uses it by default; delete it if `AgentMongoReadToolsEnabled` stays off.

## Track B — FR-7 evals, fixture parity, Copilot traces

Branch `feat/046-b-evals`. How it works and how to run it: [evals.md](evals.md). Baseline of record: [eval-baseline.md](eval-baseline.md).

## Track C — FR-3 continuity, FR-4 entity resolver, FR-5 tool surface

Branch `feat/046-c-tools`. Decision record: [ADR-013](../../eng/adr/013-consolidated-agent-tool-surface.md). Results and follow-ups: [research.md Part 3](research.md#part-3-track-c-results-2026-11-28).

## Integration — Tracks C, A, B on one branch

Branch `feat/046-integration` (from `feat/agent-quality`; merged in the order C, A, B).

- [x] I1 ADR number collision: the tool-surface ADR keeps 013, the guardrails ADR is renumbered to [ADR-014](../../eng/adr/014-agent-pre-post-hooks-and-output-guardrails.md); every cross-reference updated.
- [x] I2 Migration number collision: `0020-kg-edges-toname-alias-index` (Track C) keeps 0020, the Copilot traces collection becomes `0021-create-copilot-traces-collection`. Independent and idempotent. Neither is applied to `starwars-dev` yet.
- [x] I3 `AskAIAgent.Build()` / `CopilotAgent.Build()`: `AgentToolCatalog.BuildAskTools` / `BuildCopilotTools` (C) + guarded `AddMcpReadTools`, `UseOutputGuardrails`, `UseAgentGuardrails` (A). Prompts carry C's tool-name updates and A's disclaimer-prose deletions.
- [x] I4 Raw-pages disclaimer follows the consolidated surface: `search_pages` / `get_page`; an empty `search_pages` result (`pages: []` plus discovery lists) is not "data".
- [x] I5 `ToolResultHeuristics.IsEmpty` (shared by Copilot traces and the evals) reads the consolidated result shapes by their row list and unwraps the repeated-call wrapper.
- [x] I6 Eval scoring: an entity is judged on its own group of a multi-name `search_entities` result; a server-blocked render is not a render; visible output is the descriptor a render tool returned (what the page shows after the hooks), not the model's arguments.
- [x] I7 Guardrail interventions are collected per turn from the `starwars.guardrail.events` counter and reported in `summary.md` / `results.json`.
- [x] I8 Eval host: MongoDB MCP read tools follow `Settings.AgentMongoReadToolsEnabled` (off, as in production); `EVAL_MONGO_READ_TOOLS=1` opts in.
- [x] I9 Bug found by the golden set and fixed: a turn that hit the hard tool-call budget ended with no answer at all. The budget now refuses further data calls, lets the model answer in one more iteration, and never blocks the answer render (ADR-014 Consequences).

Measured on the golden set (3 replicates, gpt-6-luna, run `20261128-222825-integration-abc`, code `78b406d7ef`, before I9) against the baseline of record:

| Metric | Target | Baseline | Integration |
| --- | --- | --- | --- |
| Cases passing all assertions | | 79 % | 87 % |
| Tool calls / turn, median / p90 | ≤ 3 / ≤ 6 | 3 / 7 | 3 / 6 |
| Turns with an empty tool result | ≤ 10 % | 33 % | 35 % |
| Correct entity on first lookup (ranked first) | ≥ 95 % | 58 % (46 %) | 93 % (90 %) |
| Render when expected | ≥ 95 % | 88 % | 88 % |
| Turns leaking protocol text | 0 | 0 | 0 |
| Turns with unverified links (strict) | 0 | 28 | 13, all built from a title the tools returned; 0 otherwise |
| Filtered turns citing / returned the other continuity | 0 | 5 / 5 | 0 / 0 |
| LLM judge mean | no regression | 3.73 | 4.08 |
| Prompt + tool-schema tokens per call (Ask / Copilot) | −40 % | 24,201 / 15,224 | 10,155 / 6,830 (−58 % / −55 %) |
| Agent spend per conversation | | $0.0022 | $0.0014 |

Open after integration, for Track D unless noted:

- Empty-result turns did not move (35 %): the model still probes with `semantic_search` / `keyword_search` and over-narrow `get_relationships` / `count_entities` arguments.
- Render when expected did not move (88 %): the misses are now the wrong render type, not a missing render. A name that resolves to a Family or to a non-Character page makes the model answer "the renderer needs a Character root" in `render_markdown` (`ask-family-skywalkers`, and `ask-family-prefer-graph-override`, which regressed from 3/3 to 0/3 because the model now believes `render_graph` needs a Character root too).
- The model keeps working after a successful render in about 4 % of turns (second render blocked by the duplicate-render guard, or a redundant `render_markdown` after a graph or family tree).
- Follow-up turns re-resolve an entity whose pageId is already in the conversation.
- Copilot on `/timeline`: `timeline_select_event` is now chosen (2 of 3; was 0 of 3), but on the real page the event is often outside the loaded slice and the Copilot does not follow the tool's hint to load it.
- Not prompt work: `knowledge_graph_set_node_filters` declares every parameter as required, so a call that omits one fails the whole Copilot turn (Frontend); the Legends Jedi Order node has one `member_of` edge, so `ask-chart-jedi-species-legends` cannot pass on the current graph (KG data); `get_relationships` path mode cannot be restricted by node type (tool).
