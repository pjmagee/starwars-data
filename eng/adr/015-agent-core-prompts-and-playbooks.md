# ADR-015: Agent Core Prompts and Playbooks

**Status:** Accepted — 2026-11-28; implemented on branch `feat/046-d-prompts` (spec 046 Track D), not yet on `main`. `src/StarWarsData.Services/AI/Agents/AgentPrompts.cs`, `src/StarWarsData.Services/AI/Agents/Skills/`.
**Date:** 2026-11-28
**Decision maker:** Patrick Magee + Claude
**Related:** [ADR-002 AI Agent Toolkits](002-ai-agent-toolkits.md), [ADR-012 Per-Surface OpenAI Model and Reasoning-Effort Policy](012-per-surface-openai-model-and-reasoning-effort-policy.md), [ADR-013 Consolidated Agent Tool Surface](013-consolidated-agent-tool-surface.md), [ADR-014 Agent Pre/Post Hooks and Output Guardrails](014-agent-pre-post-hooks-and-output-guardrails.md), [Design-046 Agent Answer Quality](../../specs/046-agent-answer-quality/spec.md), [Design-012 Ask Agent Prompt Redesign](../../specs/012-ask-agent-prompt-redesign/spec.md)

## Context

The Ask agent's system prompt was cut to about 55 lines in April 2026 ([Design-012](../../specs/012-ask-agent-prompt-redesign/spec.md)) and had grown back to 237 lines (3,765 tokens) by November; the Copilot's was 247 lines (3,147 tokens). Each fix had added a section. The [spec 046 audit](../../specs/046-agent-answer-quality/research.md) found the two prompts contradicting themselves (family trees routed to two renderers, "do not spend calls on discovery" next to "discovery is REQUIRED"), restating rules the model broke anyway (112 repeated calls, 23 turns with no render), carrying data facts that were wrong (label cheat-sheets naming labels that do not exist), duplicating each other with drift, and containing a line written for the evaluator.

By the time this ADR was written the other two halves of the fix existed: the tools return the data facts and recover from bad arguments ([ADR-013](013-consolidated-agent-tool-surface.md)), and the checkable rules are enforced in code ([ADR-014](014-agent-pre-post-hooks-and-output-guardrails.md)). What remained was to decide what a prompt is for, and how to keep per-request guidance from growing it again.

## Decision

**A prompt holds only what applies to every turn and cannot be enforced or returned by code. Guidance for one kind of request is a playbook. Both agents' prompts are assembled from shared sections.**

### 1. Core prompts (`AgentPrompts`)

`AgentPrompts.Ask` and `AgentPrompts.Copilot` are built from four shared sections — grounding, continuity, tool selection by intent, working with results (including the follow-up rule) — plus each agent's role, request tags and answer contract. A shared rule is written once.

Limits, enforced by `AgentPromptAndPlaybookTests`:

- At most 80 lines per core prompt (Ask 69, Copilot 80).
- No restatement of a rule a hook enforces: repeated calls, invented pageIds and links, one pageId per entity, finishing with a render, raw JSON, the disclaimer sentence, the budgets.
- No data facts: label or type vocabularies, dates, calendar and dated-event conventions.
- No line written for an evaluator, and no internal document numbers.
- Only tools the agent has.
- Continuity is described as the code behaves: every tool applies the site filter, nothing but an entity lookup can leave it.

### 2. Playbooks

A playbook is one markdown file under `AI/Agents/Skills/<agent>/` with `name` and `description` frontmatter and a body of at most 20 lines of steps. The files are embedded resources, loaded by `AgentPlaybooks`. Eight exist: Ask `charts`, `comparisons`, `family-trees`, `graphs-and-paths`, `raw-pages-fallback`, `timelines-and-periods`; Copilot `entity-linking`, `page-control`. How to add one: [eng/docs/agent-prompts-and-playbooks.md](../docs/agent-prompts-and-playbooks.md).

### 3. Delivery mode: a setting, default `Inline`

`Settings.AskPlaybookMode` / `CopilotPlaybookMode` take `Inline`, `Skills` or `Off`.

- **`Skills`** uses Microsoft Agent Framework Agent Skills: `AgentSkillsProvider` in `ChatClientAgentOptions.AIContextProviders`, with the three approvals disabled (an approval request cannot be answered over AG-UI), our own skills prompt, and the resource / script tools hidden because no playbook has any. The prompt lists each playbook's name and description; the model fetches one with `load_skill`.
- **`Inline`** appends every playbook to the system prompt.

Both were measured on the golden set, three replicates each with the judge, on the same candidate build (runs `track-d` and `track-d-skills`; the numbers for the committed code are in [eval-track-d.md](../../specs/046-agent-answer-quality/eval-track-d.md)):

| | Baseline (integration, fixed index) | Inline | Skills |
| --- | --- | --- | --- |
| Cases passing | 90 % | 95 % | 94 % |
| Judge mean | 3.89 | 4.22 | 4.24 |
| Render when expected | 90 % | 94 % | 96 % |
| Model calls / turn | 3.98 | 3.17 | 3.45 |
| Latency / turn, median (Ask / Copilot) | 10.1 s / 6.7 s | 8.2 s / 7.0 s | 8.4 s / 8.4 s |
| Prompt + schema tokens / call (Ask / Copilot) | 10,155 / 6,830 | 9,666 / 5,637 | 8,219 / 5,334 |
| Input tokens / turn | 53.4k | 39.2k | 37.0k |
| Agent spend / conversation | $0.0015 | $0.0013 | $0.0013 |

Answer quality is the same within run-to-run noise. Skills send about 15 % fewer prompt tokens per call; inline saves a model round trip on the 45 % of turns that would load a playbook, which is 0.3 calls and, for the Copilot, 1.3 seconds per turn. Spend is equal because the extra round trip re-sends the (cached) context. **Default: `Inline` for both agents.** `Skills` stays wired, tested (`AguiWireContractTests` section 8) and one setting away.

### 4. A prompt or playbook change is measured

Three replicates of the golden set against the last accepted run ([evals.md](../../specs/046-agent-answer-quality/evals.md)). One replicate cannot show a prompt change: the same prompt moves the pass rate by several points between runs.

## Alternatives considered

- **Keep one prompt and prune it.** Rejected: that is what Design-012 did, and it grew back. Without a place for per-request guidance and a line budget, every fix lands in the prompt.
- **Skills as the default (FR-6 as first written).** Not chosen: same quality, slower. It becomes the better choice when the playbooks outgrow what is reasonable to send on every call.
- **Skills for Ask, inline for the Copilot.** Considered; the Ask difference (0.26 model calls, 0.26 s median, against 1,450 tokens per call) is too small to justify two behaviours to reason about. The settings are separate, so this is still available.
- **File-based skills (`SKILL.md` directories discovered on disk).** Rejected: a runtime file dependency in every host (ApiService, tests, evals) for no gain; embedded files give the same authoring format.
- **No playbooks, core prompt only (`Off`).** Not measured as a candidate: the cases this track had to fix (family named as a family, constrained paths, chart argument contract, page-tool recovery) are exactly what the playbooks carry.
- **OpenAI tool search to defer tools.** Not attempted in this track; see ADR-013 "Revisit when".

## Consequences

- The fixed cost per model call is lower than before the track even with the playbooks inline: Ask about 9,700 tokens (was 10,155), Copilot about 5,670 (was 6,830). Core prompts alone are 1,049 and 1,234 tokens (were 3,765 and 3,147).
- In `Inline` mode the Ask system prompt the model receives is 136 lines: 69 of core prompt and 67 of playbooks. The 80-line limit applies to the core; playbooks are bounded per file.
- A rule now has one owner. Moving one from prose to a hook means deleting the prose in the same change; the banned-pattern test fails otherwise.
- Playbook text is prompt text: it is not reviewed by the compiler. The tests check form (length, tool names, no long numbers), not sense.
- `load_skill` exists only in `Skills` mode. The hooks and the eval harness treat it as "not a data call" in either mode (ADR-014 amendment).
- One of 159 conversations in the `Skills` run timed out at 300 s in a turn that began with a playbook load. A later inline run had the same stall in the same case, so it is not specific to skills; see "Timeouts" in eval-track-d.md.

## Revisit when

- The inline playbooks pass roughly 2,500 tokens for an agent, or a playbook needs a resource (a long reference table) — switch that agent to `Skills`.
- A core prompt needs more than 80 lines — first check which of hook, tool output or playbook the new text belongs in.
- The model or reasoning effort changes ([ADR-012](012-per-surface-openai-model-and-reasoning-effort-policy.md)) — re-run both modes; a model that reasons before acting may pay less for the extra round trip.
- Prompt caching stops covering the system prompt (pricing or provider change) — inline's per-call token cost becomes real money and `Skills` wins.
