# Feature Specification: Agent answer quality — tools, prompts, hooks, guardrails

**Feature Branch**: `feat/agent-quality`
**Created**: 2026-11-28
**Status**: In Progress
**Related**: [ADR-013](../../eng/adr/013-consolidated-agent-tool-surface.md), [ADR-014](../../eng/adr/014-agent-pre-post-hooks-and-output-guardrails.md), [ADR-015](../../eng/adr/015-agent-core-prompts-and-playbooks.md), [ADR-002](../../eng/adr/002-ai-agent-toolkits.md), [ADR-008](../../eng/adr/008-agent-request-scoped-filter-context.md), [ADR-012](../../eng/adr/012-per-surface-openai-model-and-reasoning-effort-policy.md), [specs/012](../012-ask-agent-prompt-redesign/spec.md), [specs/041](../041-sp-4-page-control-agui-frontend-tools/spec.md), [specs/043](../043-sp4-global-tool-family/spec.md)
**Evidence**: [research.md](research.md) — audit of origin/main `1cf7bfc80f` (tools, prompts, 149 real turns) + Microsoft Agent Framework 1.28 harness/skills/tool-search research.

## Problem

`/ask` (AskAIAgent) and the SP-4 Copilot (CopilotAgent) answer through a flat list of 54 / 34–49 overlapping tools, steered by a 263-line system prompt (4.2k tokens + 22.6k tokens of tool schemas per model call) that contradicts itself and keeps re-growing. Real traces show weak entity resolution driving lookup churn (36% of calls), empty-result loops (26% of turns), raw-pages-first routing despite HARD RULEs, missing renders (35% of recent turns), leaked tool-call JSON reaching users, and correctness rules (continuity filter, disclaimer, real pageIds) that exist only as prose. The MongoDB MCP read tools are unscoped (any collection, incl. other users' `chat.sessions`). The Agent-tier evals are saturated and cannot steer improvement.

## Decision (from research)

**No migration to `HarnessAgent`** (Microsoft.Agents.AI.Harness 1.28): its defaults (disk file-memory, web search, approval middleware, own FunctionInvokingChatClient without `AllowConcurrentInvocation`/`IncludeDetailedErrors`) conflict with our AG-UI hosting. Adopt individual MAF/M.E.AI capabilities instead, on the existing `ChatClientAgent`s: Agent Skills (`AgentSkillsProvider`, approvals disabled) for on-demand playbooks; OpenAI tool search (`HostedToolSearchTool`, MEAI001) only after a live gpt-6-luna spike; code-enforced pre/post hooks and output guardrails instead of prose.

## User stories

1. **Correct entity, first time** — "Who trained Count Dooku?" resolves Dooku on the first lookup (exact/alias/redirect/popularity ranking), not after retries.
2. **Filter honoured** — with Canon selected, every count/chart/table excludes Legends regardless of which toolkit answered.
3. **Clean, verified answers** — users never see tool-call JSON, made-up pageIds/links, or a raw-pages answer without the disclaimer; render-type questions end with a render.
4. **Safe data access** — the agent cannot read collections outside an explicit allowlist (never `chat.*`, `admin.*`, `hangfire.*`, user data).
5. **Measurable** — a production-parity eval suite (Ask + Copilot, multi-turn) built from real turns gates every change.

## Requirements

- **FR-1 Guardrails/hooks (code-enforced)**: pre-hooks (input normalisation, envelope/filters into request context, intent hints) and post-response hooks: leaked tool-call/protocol text detection + safe retry or scrub; reference/link verification against pageIds actually returned by tools this turn; server-side raw-pages disclaimer; render-expected check; repeated-identical-call suppression; thread-safe budget accounting. Failures are logged with OTel tags.
- **FR-2 Data-access safety**: MongoDB MCP tools removed or restricted to an explicit read-only collection allowlist with the database injected server-side (model cannot choose db/collection outside the allowlist).
- **FR-3 Continuity everywhere**: every KG/page toolkit applies the ambient `CurrentRequestContext` continuity/realm by default (explicit override still possible); prompt claim becomes true.
- **FR-4 Entity resolution**: one resolver (exact name > alias/redirect > title-without-qualifier > popularity/degree) returning ranked candidates with type + continuity; `search_entities` and friends use it.
- **FR-5 Tool surface**: consolidate overlapping tools to an intent-named set (~15–20 per agent); self-recovering tools (drop over-narrow filters, broaden continuity, suggest labels) that report what they did; descriptions short, non-contradictory, agent-appropriate (no `render_*` mentions to Copilot; no nonexistent tools).
- **FR-6 Prompt**: short core prompt (target ≤ 80 lines) per agent; per-intent playbooks as Agent Skills loaded on demand; no data facts that tools can return; no evaluator-tuned lines.
- **FR-7 Evals**: Agent-tier suite from real `chat.sessions` turns (read-only, anonymised) + Copilot cases (page-control, multi-turn), production-parity fixture (same tools, middleware, serializer, guardrail), outcome metrics (entity correctness, calls/turn, empty-result rate, render-when-expected, continuity respected, leak-free, follow-up resolution). Copilot traces persisted for future analysis.

## Success criteria (measured on the new eval suite vs baseline)

How to run the suite and compare a change with the baseline: [evals.md](evals.md). Baseline numbers: [eval-baseline.md](eval-baseline.md).

- Median tool calls/turn ≤ 3; p90 ≤ 6. Empty-result turns ≤ 10%.
- Correct entity on first lookup ≥ 95% on the resolution set.
- Render-when-expected ≥ 95%; leaked protocol text = 0; unverified links = 0.
- Continuity violations = 0 on Canon/Legends-filtered cases.
- No regression in judge score; Copilot page-control cases pass.
- Prompt + tool schema tokens per call reduced ≥ 40%.

## Delivery tracks

| Track | Scope | Depends on |
|---|---|---|
| A | FR-1, FR-2 (hooks, guardrails, MCP safety) | — |
| B | FR-7 (evals, fixture parity, Copilot traces) — **done**: [evals.md](evals.md), baseline in [eval-baseline.md](eval-baseline.md) | — |
| C | FR-3, FR-4, FR-5 (toolkits, resolver, consolidation, descriptions) — **built on `feat/046-c-tools`**: results in [research.md Part 3](research.md#part-3-track-c-results-2026-11-28), decision in [ADR-013](../../eng/adr/013-consolidated-agent-tool-surface.md) | — |
| D | FR-6 (prompts, skills, optional tool search spike) — **built on `feat/046-d-prompts`**: tasks in [tasks.md](tasks.md#track-d--fr-6-prompts-and-playbooks-plus-the-failure-modes-integration-left-open), results in [eval-track-d.md](eval-track-d.md), decisions in [ADR-015](../../eng/adr/015-agent-core-prompts-and-playbooks.md) and the 2026-11-28 amendments to ADR-013 / ADR-014. The tool-search spike was not run. | C, B |
