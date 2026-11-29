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

## Track D — FR-6 prompts and playbooks, plus the failure modes integration left open

Branch `feat/046-d-prompts` (from `feat/046-integration`). Decision records: [ADR-015](../../eng/adr/015-agent-core-prompts-and-playbooks.md) (prompts and playbooks), amendments to [ADR-013](../../eng/adr/013-consolidated-agent-tool-surface.md) (continuity clamp, tool additions) and [ADR-014](../../eng/adr/014-agent-pre-post-hooks-and-output-guardrails.md) (new hooks). How-to: [eng/docs/agent-prompts-and-playbooks.md](../../eng/docs/agent-prompts-and-playbooks.md). Results: [eval-track-d.md](eval-track-d.md).

Prompts and playbooks

- [x] D1 Core prompts rewritten in `AgentPrompts.cs` from shared sections (grounding, continuity, tool selection by intent, working with results incl. the follow-up rule) plus per-agent role, request tags and answer contract. Ask 237 → 69 lines (3,765 → 1,049 tokens), Copilot 247 → 80 lines (3,147 → 1,234 tokens).
- [x] D2 Deleted: everything a hook enforces (repeated calls, invented pageIds, one pageId per entity, finish with a render, raw JSON, the budget numbers), every data fact tools return (label cheat-sheets, Clone Wars dates, calendar and facet explanations, the battles-per-era recipe), and the evaluator-tuned lines. `AgentPromptAndPlaybookTests` keeps them out.
- [x] D3 Eight playbooks as embedded markdown files: Ask `charts`, `comparisons`, `family-trees`, `graphs-and-paths`, `raw-pages-fallback`, `timelines-and-periods`; Copilot `entity-linking`, `page-control`.
- [x] D4 Agent Skills wiring (`AgentSkillsProvider` through `ChatClientAgentOptions.AIContextProviders`, the three approvals disabled, unused resource / script tools hidden, own skills prompt) and an `Inline` mode that appends the playbooks to the prompt. `Settings.AskPlaybookMode` / `CopilotPlaybookMode`; `EVAL_PLAYBOOKS` to measure either.
- [x] D5 Skills versus inline measured on the golden set (three replicates each, judge on). Outcome and default: [eval-track-d.md](eval-track-d.md).

Hooks (ADR-014 amendment)

- [x] D6 A render that reached the page ends the Ask turn (`EndTurnAfterRender`): no model call after the answer, no markdown recap of a graph.
- [x] D7 One corrected call for a render the model can fix (`RenderArgumentException` → `tool_budget:render_rejected`).
- [x] D8 Playbook loads are outside the tool-call budget, are never link evidence, never make a render expected; a repeated load in a turn returns a pointer.
- [x] D9 Follow-up context note (`ConversationHints`): the entities and playbooks earlier turns resolved, appended after the new question.
- [x] D10 `semantic_search` limited to two calls per turn (`PerTurnCallLimits`).
- [x] D10a The tool loop's step cap ends with an answer: data calls are refused one step before the cap (`UseToolCallBudget(iterationLimit)`), found by the golden set as a turn with tool results and no reply.
- [x] D10b Empty-result streak: after three empty results from one tool in a turn, further calls to it are refused (`MaxEmptyResultsPerTool`).

Tools (ADR-013 amendment)

- [x] D11 Continuity clamp: under a Canon / Legends site filter only `search_entities` and `get_entity_details` may be widened by an argument (with a note); every other tool and every render descriptor keeps the site filter and reports the ignored argument. Hints that suggested `continuity="Both"` under a site filter were corrected.
- [x] D12 `render_chart` normalisation (`ChartNormalizer`): `labels` ↔ `xAxisLabels`, length mismatch, 15-category cap with "Other", corrective rejection when nothing can be drawn. `render_graph` rejects an empty label list.
- [x] D13 `get_relationships` path mode honours `labels` and the new `viaType`; an unmet constraint is reported (`constraintMet: false`), never dropped silently.
- [x] D14 Resolver: "Name (Alias)" queries, family queries ("Skywalkers", "Skywalker family", "House of Organa"), and a Family match lists its `members` for rooting a tree.
- [x] D15 Descriptions: `render_graph` takes a root of any type; `render_family_tree` says how to root a whole family.

Frontend

- [x] D16a `PageToolGuard`: a browser-side tool called with a missing or mistyped argument returns a corrective result instead of ending the Copilot turn in "Unexpected error" (found in the browser on `timeline_select_event`).
- [x] D16b Timeline page: `timeline_select_event` pages forward for an event that matches the filters but is not on the loaded pages, and its miss message says what is loaded and which two calls load the event; `timeline_set_eras` accepts an era name copied with its year range and lists the valid names when nothing matches.
- [x] D16 Page-control tools: every nullable parameter now has a default, so the schema no longer marks it required (`knowledge_graph_set_node_filters` and ten other lambdas, plus `sp4_open_wookieepedia_article`). `CopilotPageToolCatalogTests` fails on a nullable parameter without a default.

Environment and measurement

- [x] D17 `chunks_vector_index` created on `starwars-dev` through `ArticleChunkingService.CreateVectorIndexAsync` (READY, 808,042 chunks); migrations `0020` and `0021` applied to `starwars-dev` with `utils/migrate-dev.js`. `starwars-prod` was only read (its index definition, for comparison).
- [x] D18 Eval harness: playbook loads are scored apart from data and render calls (`skillLoads`), model calls per turn is reported, `EVAL_PLAYBOOKS` knobs.
- [x] D19 Runs, three replicates each: `integration-abc-vec` (integration code on the fixed index), `track-d` and `track-d-skills` (inline against skills), `track-d-final`, and `track-d-release` on the committed code. A reworded empty-count hint landed after the last full run and was checked on the chart and temporal cases only.
- [x] D20 Principle IV validation in the browser (Playwright MCP): results in [eval-track-d.md](eval-track-d.md).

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
- [x] I10 Bug found by the golden set and fixed: `ToolResultHeuristics.IsEmpty` counted a result that carried data plus a recovery note ("No relationships labelled x; returned all of them") as empty. Row lists and totals now decide before the note.

Measured on the golden set (3 replicates, gpt-6-luna, run `20261128-224842-integration-abc`, code `d7a35c786e`) against the baseline of record. A first run on `78b406d7ef`, before I9 and I10, agrees within noise.

| Metric | Target | Baseline | Integration |
| --- | --- | --- | --- |
| Cases passing all assertions | | 79 % | 88 % |
| Tool calls / turn, median / p90 / max | ≤ 3 / ≤ 6 | 3 / 7 / 20 | 3 / 7 / 14 |
| Turns with an empty tool result | ≤ 10 % | 33 % | 31 % (7 % when `semantic_search` is left out; see below) |
| Correct entity on first lookup (ranked first) | ≥ 95 % | 58 % (46 %) | 92 % (89 %) |
| Render when expected | ≥ 95 % | 88 % | 89 % (every miss is a wrong render type; no turn ended without a render) |
| Turns leaking protocol text | 0 | 0 | 0 |
| Turns with unverified links (strict) | 0 | 28 | 9, all built from a page title the tools returned; 0 otherwise |
| Filtered turns citing / returned the other continuity | 0 | 5 / 5 | 1 / 2 |
| Follow-up turns passing | | 92 % | 94 % |
| LLM judge mean | no regression | 3.73 | 3.99 |
| Prompt + tool-schema tokens per call (Ask / Copilot) | −40 % | 24,201 / 15,224 | 10,155 / 6,830 (−58 % / −55 %) |
| Input tokens per turn, mean | | 117,183 | 51,053 |
| Agent spend per conversation | | $0.0022 | $0.0014 |

Open after integration, for Track D unless noted:

- **Continuity override.** In 1 of 30 filtered turns the model passed `continuity: "Both"` under a Canon filter, and the chart, titled "(Canon)", counted Legends battles. The prompt already says not to pass continuity; the model passes it on 80 % of data calls anyway. Explicit `Both` overriding the site filter is ADR-013's rule, so closing this in code (honour `Both` under an active filter only when the user asked for a cross-continuity answer) is a Track A / C decision.
- **Render type.** 11 of 102 render-expected turns rendered the wrong type. A name that resolves to a Family or to a non-Character page makes the model answer "the renderer needs a Character root" in `render_markdown` (`ask-family-skywalkers` 0/3; `ask-family-prefer-graph-override` regressed from 3/3 to 1/3 because the model now believes `render_graph` needs a Character root too).
- **Working after the answer.** In 5 % of turns a second call to the same render tool is blocked by the duplicate-render guard, and 13 turns show two renders (a redundant `render_markdown` after a graph or family tree whose descriptor, by design, carries no nodes).
- **Follow-ups re-resolve.** 33 of 36 Ask follow-up turns start with `search_entities` for an entity whose pageId is already in the conversation.
- **Empty results.** 63 of 86 empty results are `semantic_search` on a dev database with no vector index ([evals.md](evals.md), environment limit). Of the rest, 18 are `count_entities` with a grouping that does not exist for the type (for example Battle by Era).
- **Copilot.** On `/timeline`, `timeline_select_event` is chosen in 2 of 3 runs (was 0 of 3), but on the real page the event is often outside the loaded slice and the Copilot does not follow the tool's hint to load it. Two Copilot answers again linked "Alliance to Restore the Republic" to the Battle of Yavin's pageId.
- Not prompt work: `knowledge_graph_set_node_filters` declares every parameter as required, so a call that omits one fails the whole Copilot turn (Frontend; 1 of 6 runs); the Legends Jedi Order node has one `member_of` edge, so `ask-chart-jedi-species-legends` cannot pass on the current graph (KG data); `get_relationships` path mode cannot be restricted by node type (tool); `search_entities` finds nothing for "Darth Sidious (Emperor Palpatine)" because the parenthetical is not split off (resolver).
