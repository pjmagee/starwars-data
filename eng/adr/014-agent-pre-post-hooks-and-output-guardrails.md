# ADR-014: Agent Pre/Post Hooks and Output Guardrails

**Status:** Accepted — 2026-11-28. Implemented on `feat/046-a-guardrails` (spec 046 Track A): `src/StarWarsData.Services/AI/Guardrails/`, wired in `AskAIAgent.Build()` / `CopilotAgent.Build()`.
**Date:** 2026-11-28
**Decision maker:** Patrick Magee
**Related:** [Spec 046 Agent answer quality](../../specs/046-agent-answer-quality/spec.md), [Spec 046 research](../../specs/046-agent-answer-quality/research.md), [ADR-002 AI Agent Toolkits](002-ai-agent-toolkits.md), [ADR-008 Agent Request-Scoped Filter Context](008-agent-request-scoped-filter-context.md), [ADR-012 Per-Surface OpenAI Model and Reasoning-Effort Policy](012-per-surface-openai-model-and-reasoning-effort-policy.md), [ADR-013 Consolidated Agent Tool Surface](013-consolidated-agent-tool-surface.md), [Design-041 SP-4 Page Control](../../specs/041-sp-4-page-control-agui-frontend-tools/spec.md)

## Context

`/ask` (`AskAIAgent`) and the Copilot sidebar (`CopilotAgent`) kept their correctness rules as prose in the system prompt: never show tool-call syntax, never invent a pageId, one pageId per entity, disclose raw-pages answers with an exact sentence, always finish with a render, never repeat an identical call. The spec 046 audit of 149 real turns shows prose does not hold: 112 identical repeated calls, 23 turns with no render, a turn that streamed raw `{"tool_uses":…}` / `multi_tool_use.parallel` to the user, and two disclaimer sentences that differ between the agents while the prompt claimed "the frontend keys off this string" (it never did).

Three facts about the runtime shaped the design:

1. **AG-UI text is append-only.** `MapAGUIServer` turns assistant text into `TEXT_MESSAGE_CONTENT` deltas. A delta that has been sent cannot be replaced or withdrawn, so an output guardrail that reacts *after* forwarding text is useless.
2. **The existing per-run state was silently broken on streaming runs.** `ToolCallBudgetMiddleware` kept its counter in an `AsyncLocal` assigned once at the top of an async iterator. The runtime rolls an `AsyncLocal` change back when `MoveNextAsync` returns, and the next `MoveNextAsync` starts on the consumer's execution context, so the counter was gone after the first yielded update. On streaming runs — the only kind `/kernel/stream` and `/copilot/stream` serve — neither the hard tool-call limit nor the duplicate-render guard ever fired. A probe confirmed it: hard limit 2, five tool calls executed when streaming, two when not.
3. **The MongoDB MCP read tools were unscoped.** `find` / `aggregate` / `count` took `database` and `collection` from the model. A prompt injection could read `chat.sessions` (other users' conversations) or `chat.user_settings`. Real usage: 1 of 149 turns, and both calls failed because nothing tells the model the database name.

## Decision

Correctness rules that can be checked are enforced in code, at the layer where each one can be checked without ever sending unjudged output. Everything lives in `StarWarsData.Services.AI.Guardrails` and is driven by one per-agent policy object, `AgentGuardrailOptions` (`.Ask`, `.Copilot`).

### 1. One turn state, pinned across streaming yields

`AgentTurnState` holds everything one turn's hooks share: tool-call counters, evidence, the repeated-call cache, flags, bounded-retry tokens. It is ambient (`AgentTurnState.Current`) because the three hook layers (agent run, function invocation, chat client) are not handed a common object. Streaming middleware MUST enumerate its inner stream through `AgentTurnState.PinAsync`, which re-asserts the ambient value before every `MoveNextAsync`. A bare `AsyncLocal` assignment in an async iterator is a bug. All mutations are lock-protected, interlocked, or on concurrent collections, because `FunctionInvokingChatClient.AllowConcurrentInvocation` is on. `ToolCallBudgetMiddleware` now counts on this state, which is what makes its hard limit and duplicate-render guard real in production.

### 2. Three hook layers, in this order

```
ChatClientBuilder(byok)
  .UseFunctionInvocation(…)                 // tool loop
  .UseOutputGuardrails(options, logger)     // NEW — below the loop: sees each model iteration
  .Use(ReasoningEffortChatClient) …
AsAIAgent(…).AsBuilder()
  .UseAgentGuardrails(options, logger)      // NEW — run middleware (outermost) + tool hook (inside the budget)
  .UseToolCallBudget(…)
  .UseStarWarsTopicGuardrail(…)
```

Run middleware registered first is outermost; function middleware registered first is innermost. `UseAgentGuardrails` therefore goes before `UseToolCallBudget`: it opens the turn, and the budget counts a tool call before the hooks decide whether to serve it from cache.

### 3. Output guardrail: nothing is sent before it is judged

`OutputGuardrailChatClient` runs every model iteration's text through `AssistantTextGuard`, an incremental filter that returns only text that is final:

- **Streamed mode (Copilot — text is the answer).** Deltas are forwarded as they arrive. Only the undecidable tail is held: a possible marker prefix (a few characters) or a markdown link until its `)` closes.
- **Buffered mode (Ask — the answer travels in `render_*` calls).** The iteration's text is held until the iteration ends or issues a tool call. This costs nothing on the normal path, where the text is narration the page hides after a render.

**Protocol leak.** `ProtocolLeakDetector` recognises `multi_tool_use`, `to=functions.`, `functions.<registered tool>`, `<|…|>` tokens, `<tool_call>`-style tags, the JSON keys `"tool_uses"` / `"recipient_name"` / `"tool_calls"` / `"function_call"`, and a JSON object opening a line whose keys are all parameters of one registered tool. From the marker on, the iteration's text is dropped. If the iteration leaked and made no real tool call, the model is called **once more for the turn** with an ephemeral corrective system note (the model usually meant to call tools); the leaked text is not fed back, and the note never enters the conversation history. A second leak in the same turn is only scrubbed; if nothing at all is left to show, a fixed apology is emitted.

**Links.** `LinkVerifier` checks each markdown link against `ToolEvidence` — every integer, string and id↔name pair harvested from this turn's tool results and from the replayed history (which carries earlier turns' results and the `[SUBJECT: … #id]` envelope). A site link with an unseen page id, a Wookieepedia link whose title or URL was never returned, any other absolute URL not returned verbatim, and non-http schemes are reduced to their text. A `/graph-explorer/{id}` or `/knowledge-graph/nodes/{id}` link whose text is exactly another entity's name is repointed to that entity when the name is unambiguous, otherwise reduced to text. Descriptive link text is never treated as a mismatch.

**Render expected (Ask only).** When the final iteration is plain text but the turn must end with a render — an explicit `[PREFER: mode]`, visual wording ("chart", "graph", "timeline", …), or any data tool called this turn — one follow-up model call is made with only the `render_*` tools on offer and `ToolMode = RequireAny`. The plain text is withheld and shown only if the follow-up produces nothing. The follow-up is skipped when the tool-call budget has no room, and its render ends the tool loop (`FunctionInvocationContext.Terminate`), so the correction costs one model call, not two. A conversational turn (no tools, no mode, no visual wording) is left as plain text.

### 4. Agent hooks (`AgentGuardrailsMiddleware`)

- **Pre (input).** Strip invisible and control characters from user messages (C0/C1, zero-width, bidi overrides, BOM, the Unicode tag block), cap the latest user message at `MaxUserMessageChars` (8,000), read `[PREFER:]` and visual intent into the turn, seed the evidence from the posted history.
- **Repeated identical call.** A non-render tool call whose name and canonical arguments (sorted keys, trimmed lower-case strings, nulls dropped) match an earlier call this turn returns `{ "note": …, "result": <cached> }` without executing. Identical calls in one parallel batch share one execution. Failed calls are not cached. The repeat still counts against the budget.
- **Render results.** Before a render runs, any `…EntityId` argument the tools never returned is rejected with a corrective result (and the render is released so the corrected call is not blocked as a duplicate). After it runs, unverified `references` entries are dropped and every string of the descriptor passes the link verifier.
- **Raw-pages disclaimer.** There is one sentence, `AgentGuardrailOptions.RawPagesDisclaimer`. When a raw-pages data tool (`RawPagesTools` — `search_pages` and `get_page` on the [ADR-013](013-consolidated-agent-tool-surface.md) surface) returned a non-empty result, the server attaches it: as `RenderDescriptor.Disclaimer` on the render descriptor (the Ask page shows a caption under the visualization), or appended in italics to a text answer, continuing the answer's message id. It is added once, and not at all if the answer already carries a disclosure. The wording states only what the server knows — raw infobox text contributed — not that "the knowledge graph had no match".
- **Short-circuit results** carry `"blocked": true`. The Ask page keeps them in the tool breadcrumb and does not build a visualization from them.

### 5. Topic guardrail stays fail-open, but visibly

When the classifier errors, times out (10 s) or returns something unparseable, the request is allowed through. The classifier is a scope and cost filter, not a security boundary: a request that slips past still meets the agent's instructions, a tool surface that can only read the Star Wars corpus, and the output guardrails. Failing closed would turn every classifier hiccup into a refusal for on-topic users. Every outcome is now recorded (`allowed`, `blocked`, `error_fail_open`, `timeout_fail_open`, `unparseable_fail_open`); previously a parse failure was silent.

### 6. MongoDB MCP read tools: off by default, never unguarded

The tools are removed from both agents' default tool list (`Settings.AgentMongoReadToolsEnabled = false`). The usage data does not justify three more tools on a surface spec 046 is trying to shrink. They can be re-enabled, but `AgentToolCatalog.AddMcpReadTools` only ever registers them wrapped in `GuardedMongoReadFunction`:

- `database` is removed from the schema the model sees and overwritten server-side with `Settings.DatabaseName`.
- `collection` must be on `MongoReadToolGuard.PublicCorpusCollections` (`raw.pages`, `kg.nodes`, `kg.edges`, `kg.labels`, `kg.nodes.enriched`, `kg.edges.enriched`, `galaxy.years`) or be a `timeline.<Type>` collection. `chat.*`, `admin.*`, `hangfire.*`, `genai.*`, `migrations`, pipeline ledgers and `search.chunks` are unreachable.
- Aggregation stages come from an **allowlist**, so `$out`, `$merge` and every diagnostic stage are rejected by construction. `$lookup`, `$graphLookup` and `$unionWith` may only name allowlisted collections; nested pipelines are validated recursively. `$where`, `$function` and `$accumulator` are rejected at any depth.
- Unknown arguments are dropped; `find` is capped at 50 documents and `aggregate` gets a trailing `$limit` of 200.

### 7. Telemetry

Every hook reports through `GuardrailTelemetry.Record`: the counter `starwars.guardrail.events` (meter `StarWarsData.Agents`; tags `guardrail`, `outcome`, `agent`), a `starwars.guardrail` span event plus the tag `starwars.guardrail.<name>` on the current activity, a structured log line, and per-turn tallies tagged at the end of the run (`starwars.guardrail.count.<name>.<outcome>`, `starwars.guardrail.tool_calls`). Guardrail names: `input`, `topic`, `protocol_leak`, `link`, `reference`, `render_entity`, `raw_pages_disclaimer`, `render_expected`, `repeat_call`, `tool_budget`, `mongo_read`.

### Rules for future work

- A correctness rule that code can check goes in a hook, not in the prompt. Prompt prose for a rule a hook enforces is deleted.
- Per-turn state goes on `AgentTurnState`. Streaming middleware pins it with `PinAsync`.
- A hook that short-circuits a tool returns a JSON object with `"blocked": true` (never a bare string — Design-041).
- A corrective model call is bounded per turn through a token on `AgentTurnState` and never adds its note to the conversation.
- New agent-facing data access goes through an allowlist with server-injected scope. A model-supplied database or collection name is never trusted.
- New hooks report through `GuardrailTelemetry`.

## Alternatives considered

- **Keep the rules as prompt prose.** Rejected: the traces show the model breaks them (112 repeats, 23 missing renders, a protocol leak), and each fix so far grew the prompt.
- **Scrub the final text after the stream.** Rejected: AG-UI has already delivered the deltas; only a client-side rewrite could hide them, and the conversation history the client re-posts would still hold the leak.
- **Buffer all assistant text for both agents.** Rejected for Copilot: its answer *is* the text, and buffering would remove streaming. Chosen only for Ask, where text is not the answer channel.
- **Repair a leaked `tool_uses` blob into real function calls.** Rejected for now: fabricating call ids the provider never issued is provider-specific and risky with reasoning items. One corrective retry is provider-agnostic.
- **Fail the topic guardrail closed.** Rejected: see Decision 5.
- **Delete the MCP tools and the sidecar outright.** Deferred: removal from the default surface gets the safety and token benefit now; deleting the AppHost sidecar and the startup connect is a separate infrastructure change.
- **Keep the MCP tools on, guarded.** Rejected as the default: no observed use case, three more overlapping tools, and an aggregation validator is a security boundary that should not be load-bearing without a reason.
- **A deny-list of aggregation stages.** Rejected: MongoDB keeps adding stages; an allowlist fails safe.
- **`HttpContext.Items` for per-turn state.** Rejected: it ties the hooks to HTTP hosting, and the Agent-tier evals run agents with no request.
- **Typed id extraction per tool DTO for the evidence.** Rejected: Track C is reshaping the toolkits; a shape-agnostic JSON walk keeps verification working through that, at the cost of leniency (any integer seen counts as a seen id).

## Consequences

- The tool-call budget and duplicate-render guard now actually fire in production. Turns that previously ran past 15 tool calls or rendered the same tool twice are cut short; the Ask page handles the resulting `blocked` results.
- A budget stop must still leave the user with an answer (found by the golden set on the integrated branch: a turn that hit the limit ended with tool results and no reply, because `FunctionInvokingChatClient` makes no model call after `Terminate`). Past the hard limit, data calls are refused with a `blocked` result, the model gets one more iteration to answer, and render tools keep working (they are the Ask answer channel and read no data). Only a data call in a later iteration — the refusal was ignored — terminates the loop (`tool_budget:hard_limit_terminated`).
- Ask plain-text answers no longer stream token by token: they appear when the iteration ends, or are replaced by a render. Render-path turns are unchanged.
- Corrective calls add cost on the failure path only: at most one leak retry and one render follow-up per turn. The follow-up changes the tool list for that one call, so it misses the prompt cache.
- Evidence matching is lenient by design: a fabricated id survives if it collides with a number a tool returned. The verifier is built to never strip a real link.
- A legitimate external link the tools did not return is stripped. Agents can only link what they were shown.
- The raw-pages disclaimer appears whenever a raw-pages data tool returned data, including when it was only used to resolve a name. Tightening "contributed" needs tool-level provenance.
- `RenderDescriptor` is a new base class of every render descriptor (`disclaimer`); stored sessions without it deserialize unchanged.
- Leak detection can false-positive on an answer that legitimately shows a JSON object whose keys match one tool's parameters. Neither agent has a reason to emit raw JSON.
- The MCP sidecar still starts and connects even though no agent uses it by default.

## Revisit when

- The eval suite (spec 046 Track B) reports leaked protocol text or unverified links above zero, or a false-positive scrub — tune `ProtocolLeakDetector` / `LinkVerifier` against the failing case.
- Render-expected follow-ups exceed roughly 10% of Ask turns after the Track C/D tool and prompt work — the cause is upstream and the follow-up is masking it.
- Microsoft.Agents.AI gives function and run middleware a shared per-run context object — replace the ambient `AgentTurnState` and `PinAsync`.
- AG-UI gains a text-replacement event that `AGUI.Client` honours — streamed-mode hold-back could be relaxed.
- A concrete question class appears that the typed toolkits cannot answer and guarded `aggregate` can — turn `AgentMongoReadToolsEnabled` on behind an eval; if none appears by the time the tool surface is consolidated, delete the MCP tools and the sidecar.
- Tools start returning explicit provenance (which collection each fact came from) — replace the tool-name heuristic for the raw-pages disclaimer.
- M.E.AI exposes an allowed-tools tool mode — use it for the render follow-up instead of swapping the tool list, to keep the prompt cache.

## Amendment — 2026-11-28: a render ends the turn, corrective render calls, playbook loads, follow-up context

Spec 046 Track D. Code: `AgentGuardrailsMiddleware`, `ToolCallBudgetMiddleware`, `ConversationHints`, `AgentGuardrailOptions`; tests `AgentGuardrailsPipelineTests` (sections h2–l) and `AguiWireContractTests` sections 8–9.

### Why

The integrated golden-set run left four behaviours that prose had not fixed: 13 turns rendered twice (a markdown recap after a graph) and 5–7 % had a second call to the same render tool blocked; a render with unusable arguments ended the turn with nothing on the page; 33 of 36 follow-up turns searched again for an entity whose pageId was already in the conversation; and `semantic_search` was re-queried up to six times in one turn. Agent Skills ([ADR-015](015-agent-core-prompts-and-playbooks.md)) also add a tool the hooks had to learn about.

### Change 1: a render that reached the page ends the turn (`EndTurnAfterRender`, Ask)

When a render tool produced a descriptor, the tool loop is terminated after that iteration. On the Ask page the render is the answer; the model call that followed it produced an empty reply or a redundant second render. Renders issued together in one step all run. A render that was rejected (unverified entity id, bad arguments) does not end the turn. This removes one model call from every Ask turn and makes "one render, then stop" a property of the pipeline. The earlier text in Decision 4 ("different render tools can be combined") now reads: in the same step.

### Change 2: one corrected call for a render the model can fix

A render tool that throws `RenderArgumentException` (a chart with no category names or no data, a graph with no labels) returns its message as a `blocked` result, is released from the duplicate-render guard, and the loop continues: the model gets ONE corrected call to that tool per turn (`tool_budget:render_rejected`). A second failure ends the turn as before. Other render exceptions keep the existing behaviour.

### Change 3: playbook loads are not data calls

`load_skill` (and the other Agent Skills tools) return instructions. They are not counted against the tool-call budget and never refused by it, they do not make a render "expected", their text is never added to `ToolEvidence` (neither when returned nor when replayed in a later turn's history), and a second load of the same skill in a turn is answered with a pointer instead of the text (`repeat_call:skill_already_loaded`). Each load is recorded as `skill:loaded`.

### Change 4: follow-up turns are told what is already resolved

`ConversationHints` reads the turns before the latest user message: the top match of every `search_entities` lookup, the entities `get_entity_details` returned, the root entities of earlier renders and the playbooks already loaded. `PrepareTurn` appends one system note after the new question listing them (at most 12 entities) and saying to use those pageIds directly. The note is built only from earlier tool results, is never stored in the conversation, and is skipped on a first turn (`input:context_note`). `AgentGuardrailOptions.CarryConversationContext` turns it off.

### Change 5: per-tool call limit

`AgentGuardrailOptions.PerTurnCallLimits` (default `semantic_search: 2`). A call past the limit is not executed and returns a `blocked` result telling the model to answer from what it has (`tool_budget:per_tool_limit`). It is for tools where another call cannot add information; it is not a general budget.

### Change 6: the step cap ends with an answer, and an empty-result streak ends the guessing

Both found by the golden set on this branch, in the same case: a model that made one `count_entities` guess per step reached the tool loop's step cap (`MaximumIterationsPerRequest`, Ask 12) before the call budget (15). The loop simply stopped and the page showed nothing.

- **Step cap.** `UseToolCallBudget(…, iterationLimit)` is given the loop's cap (one constant per agent, `MaxToolLoopIterations`). Data calls are refused from the step before the last ("This turn is out of steps… answer now"), so the last step is the answer; render tools are never refused (`tool_budget:iteration_limit`). It is the hard-limit rule from the Consequences section, triggered by steps instead of calls.
- **Empty-result streak.** `AgentGuardrailOptions.MaxEmptyResultsPerTool` (default 3). Once a tool has returned three empty results in a turn (`ToolResultHeuristics.IsEmpty`, the same test the traces and evals use), further calls to it are not run and return a `blocked` result telling the model to answer and say what the data does not record (`tool_budget:empty_streak`). An empty result already lists what exists (ADR-013 section 4), so a fourth guess is not information.

### Change 7: browser-side tools survive bad arguments (`PageToolGuard`, Frontend)

Not a server hook, but the same rule applied to the Copilot's page-control and `sp4_*` tools. A call with a missing or mistyped argument made argument binding throw inside the client-side tool loop; after a few bare "Error: Function failed." results the exception escaped and the turn ended in "Unexpected error". `CopilotSidebar` now wraps every browser-side tool in `PageToolGuard`: an argument failure becomes an ordinary tool result that names the tool's parameters, required and optional, and the model corrects the call. An exception thrown by the page action itself still propagates. Separately, every nullable page-tool parameter now has a default, so the schema no longer lists it as required (`CopilotPageToolCatalogTests.PageTools_NullableParametersAreOptional`).

### New telemetry names

Guardrails `skill` (`loaded`) and `continuity` (`clamped`, `lookup_widened` — see the [ADR-013](013-consolidated-agent-tool-surface.md) amendment); outcomes `tool_budget:render_rejected`, `tool_budget:per_tool_limit`, `tool_budget:iteration_limit`, `tool_budget:empty_streak`, `repeat_call:skill_already_loaded`, `input:context_note`.

### Consequences (amendment)

- An Ask answer that needs two visuals must issue both render calls in one step; a second render in a later step no longer happens. The prompt says so.
- The conversation the browser re-posts after an Ask turn ends with a tool result, not an assistant message. This was already the case after a render follow-up or a blocked duplicate render.
- The follow-up note costs a few dozen tokens per follow-up turn and sits after the cached prefix, so it does not disturb the prompt cache.
- The context note lists what a name resolved TO. If the first lookup resolved the wrong entity, the note repeats that; the user naming the entity again still triggers a new search.
- The empty-result streak closes a tool for the rest of the turn even if the next guess would have worked. Three informed attempts is the budget; the refusal says to answer with what is known.

### Revisit when (amendment)

- A page other than Ask gets render tools — decide per agent whether a render ends the turn.
- `tool_budget:render_rejected` exceeds a few percent of render calls — the tool description is not carrying the argument contract, fix it there.
- Follow-up turns still start with `search_entities` for a listed entity in more than about 10 % of cases — move the resolved ids into the AG-UI state instead of a note.
- `tool_budget:empty_streak` or `tool_budget:iteration_limit` fire on more than a few percent of turns — the tools' empty-result suggestions are not leading the model to a working call; fix the suggestion, not the limit.

