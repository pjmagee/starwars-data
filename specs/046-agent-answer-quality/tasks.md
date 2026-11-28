# Tasks: Agent answer quality (spec 046)

One section per delivery track (see [spec.md](spec.md) → *Delivery tracks*). Each track owns its section.

## Track A — FR-1 hooks / output guardrails, FR-2 data-access safety

Branch `feat/046-a-guardrails`. Decision record: [ADR-013](../../eng/adr/013-agent-pre-post-hooks-and-output-guardrails.md). Code: `src/StarWarsData.Services/AI/Guardrails/`.

- [x] A1 Shared per-turn state (`AgentTurnState`), pinned across streaming yields (`PinAsync`); thread-safe counters.
- [x] A2 `ToolCallBudgetMiddleware` moved onto the turn state — fixes the hard limit and duplicate-render guard never firing on streaming runs (FR-1 "thread-safe budget accounting").
- [x] A3 Leaked tool-call / protocol text: `ProtocolLeakDetector` + `AssistantTextGuard` + `OutputGuardrailChatClient` (streamed hold-back for Copilot, buffered for Ask, one corrective retry per turn).
- [x] A4 Link / reference verification against tool results (`ToolEvidence`, `LinkVerifier`): answer text, `render_*` descriptor strings, `references`, `…EntityId` render arguments.
- [x] A5 Server-side raw-pages disclaimer — one canonical sentence, `RenderDescriptor.Disclaimer` + Ask page caption, trailing text for text answers.
- [x] A6 Render-expected check for Ask — one bounded follow-up with render tools only, budget-aware, render ends the loop.
- [x] A7 Repeated identical call suppression (cached result + note; parallel duplicates share one execution).
- [x] A8 Input pre-hooks: invisible/control character stripping, message cap, `[PREFER:]` + visual-intent hints, evidence seeding from history.
- [x] A9 Topic guardrail: fail-open kept and justified (ADR-013 §5), classifier timeout, every outcome recorded.
- [x] A10 Telemetry: `starwars.guardrail.events` counter (meter `StarWarsData.Agents`, registered in ServiceDefaults), span tags/events, structured logs.
- [x] A11 FR-2: Mongo MCP read tools off by default (`Settings.AgentMongoReadToolsEnabled`), only registrable through `GuardedMongoReadFunction` (server-injected database, collection allowlist, aggregation stage allowlist).
- [x] A12 Tests: `Unit/Guardrails/*` (text guard, link verifier, Mongo guard, scripted-model pipeline) + `AguiWireContractTests` section 7 (guardrails over the real AG-UI stream).
- [x] A13 Docs: ADR-013, CLAUDE.md Authoritative References row.
- [x] A14 Live validation against `starwars-dev` + gpt-6-luna (Ask raw-pages disclaimer caption in the browser; Copilot streamed answer with verified links).

Prompt prose removed because code now enforces it (Track D owns the rewrite):

- `AskAIAgent` — the "WHEN YOU FALL BACK TO PAGES, YOU MUST DISCLOSE IT … The frontend keys off this string" block (10 lines).
- `CopilotAgent` — data-source item "4. RAW PAGES tools — last resort only … append exactly …" (4 lines; it referred to tools Copilot does not have).

Left for Track D (still prose, now also enforced in code, safe to delete): "never repeat an identical call", "never invent a pageId", "ONE PAGEID PER ENTITY", "ALWAYS finish with a render tool", "Never reply with raw JSON".

Follow-ups outside Track A:

- Track B: add eval metrics for `protocol_leak`, `link` / `reference` strips and `render_expected` follow-ups (read from the `starwars.guardrail.*` tags or the turn summary log); the production-parity fixture should build its agent with `UseOutputGuardrails` + `UseAgentGuardrails`.
- Track C: when tool result shapes change, `ToolEvidence` keeps working (shape-agnostic), but id↔name pairing relies on `…Id` / `…Name|Title` property stems — keep that convention.
- Infra: the MongoDB MCP sidecar still starts although no agent uses it by default; delete it if `AgentMongoReadToolsEnabled` stays off.
