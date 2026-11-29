# Agent prompts and playbooks

How the Ask agent and the Copilot are instructed, where each kind of instruction lives, and how to change one. Decision record: [ADR-015](../adr/015-agent-core-prompts-and-playbooks.md). Related: [ADR-013](../adr/013-consolidated-agent-tool-surface.md) (tools), [ADR-014](../adr/014-agent-pre-post-hooks-and-output-guardrails.md) (hooks), [spec 046](../../specs/046-agent-answer-quality/spec.md).

## Where things live

| What | Where | Sent to the model |
| --- | --- | --- |
| Core prompt, both agents | `src/StarWarsData.Services/AI/Agents/AgentPrompts.cs` | Every model call |
| Playbooks (one markdown file each) | `src/StarWarsData.Services/AI/Agents/Skills/<agent>/<name>.md` | Depends on the mode, see below |
| Playbook loader, skills provider | `src/StarWarsData.Services/AI/Agents/Skills/AgentPlaybooks.cs` | |
| Mode per agent | `Settings.AskPlaybookMode`, `Settings.CopilotPlaybookMode` (`Inline`, `Skills`, `Off`) | |
| Tool descriptions | The `[Description]` attributes in `src/StarWarsData.Services/AI/Toolkits/` | Every model call |
| Rules enforced in code | `src/StarWarsData.Services/AI/Guardrails/` | Never (that is the point) |

`AgentPrompts.Ask` and `AgentPrompts.Copilot` are assembled from shared sections (`Grounding`, `Continuity`, `ToolSelection`, `WorkingWithResults`) plus each agent's own role, request tags and answer contract. Edit a shared section once and both agents change.

## Which place does a new instruction belong in?

Ask these in order and stop at the first yes.

1. **Can code check it?** Then it is a hook, not prose ([ADR-014](../adr/014-agent-pre-post-hooks-and-output-guardrails.md)). Already enforced: repeated identical calls, unverified pageIds and links, the raw-pages disclaimer, a render ending the Ask turn, leaked tool-call text, the tool-call and step budgets, the `semantic_search` re-query limit, the limit on empty-result guesses, the continuity filter, and reuse of pageIds on follow-up turns (a server note lists them).
2. **Is it a fact about the data?** A label name, a type, a date, which property a type has. Then a tool returns it (`describe_schema`, a result's `suggestions` / `labelCounts` / `note`), and the prompt must not repeat it. Facts in prompts go stale; several labels in the old prompt never existed.
3. **Is it about one tool's arguments?** Then it goes in that tool's description (at most 900 characters, [ADR-013](../adr/013-consolidated-agent-tool-surface.md) section 5).
4. **Does it apply to one kind of request only?** Charts, family trees, paths, page control. Then it is a playbook.
5. **Does it apply to every turn of the agent?** Then, and only then, it is a line in the core prompt.

Never add a line because an eval case or the judge wanted it. If a case fails, find which of the five above is wrong.

`AgentPromptAndPlaybookTests` (Unit tier) enforces the limits: 80 lines per core prompt, a list of banned restatements, and that a prompt or playbook only names tools its agent has.

## Playbooks

A playbook is the steps for one kind of request. The file is the whole definition:

```markdown
---
name: family-trees
description: Family trees, ancestry and kinship of a person or of a whole family (the Skywalkers): who to root the tree on, and when a graph is the right render.
---
- A family tree is render_family_tree rooted on ONE Character: …
```

- `name` must equal the file name: lower-case letters, digits, single hyphens.
- `description` says **when** to use it, in one line of 40–220 characters, without double quotes or angle brackets. In `Skills` mode it is all the model sees before it decides to load the playbook, so write the user's wording into it ("the Skywalkers", "how many per …").
- The body is at most 20 lines. Steps and decisions, no data: no pageIds, no label lists, no dates. Name only tools the agent has.

### Adding one

1. Create `Skills/ask/<name>.md` or `Skills/copilot/<name>.md`. The files are embedded resources (`AI/Agents/Skills/**/*.md` in `StarWarsData.Services.csproj`), so nothing else needs registering.
2. Add the name to the expected list in `AgentPromptAndPlaybookTests.EveryAgentHasItsPlaybooks`.
3. Run the Unit tier, then the golden set for the affected category ([evals.md](../../specs/046-agent-answer-quality/evals.md)): `EVAL_CASES="category:family-tree" EVAL_JUDGE=off …`.

### The two delivery modes

| | `Inline` | `Skills` |
| --- | --- | --- |
| How | `AgentPrompts.Build` appends every playbook to the system prompt | `AgentSkillsProvider` (Microsoft Agent Framework) lists name + description; the model calls `load_skill(skillName)` |
| Cost | More prompt tokens on every call | One extra model round trip on turns that load a playbook |
| Follow-up turns | Nothing to do | The loaded playbook is in the replayed history; the follow-up note says not to load it again |

Which mode is the default, and the measurement behind it, is in [ADR-015](../adr/015-agent-core-prompts-and-playbooks.md) and [eval-track-d.md](../../specs/046-agent-answer-quality/eval-track-d.md). To compare the modes on a change: `EVAL_PLAYBOOKS=skills` / `inline` / `off` (or `EVAL_ASK_PLAYBOOKS`, `EVAL_COPILOT_PLAYBOOKS` for one agent).

### What the skills wiring must keep

These are what make Agent Skills work behind AG-UI. `AguiWireContractTests` section 8 and `AgentGuardrailsPipelineTests` section i fail if one is lost.

- **Approvals off.** `DisableLoadSkillApproval`, `DisableReadSkillResourceApproval` and `DisableRunSkillScriptApproval` are all `true`. An approval request ends the response and waits for an answer the browser cannot give.
- **Only `load_skill` is offered.** The provider always adds `read_skill_resource` and `run_skill_script`; no playbook has a resource or script, so `UseAgentPlaybookTools()` removes those two before the tool loop. Remove that filter (`AgentPlaybooks.WithoutUnusedSkillTools`) when a playbook gains one.
- **Our own skills prompt.** `AgentPlaybooks.SkillsPromptTemplate` replaces the framework default, which explains resources and scripts.
- **Not a data call.** `AgentGuardrailOptions.IsSkillTool`: skill loads are outside the tool-call budget, are never link evidence, and do not make a render expected.

## Changing the core prompt

1. Edit the section in `AgentPrompts.cs`. Keep lines under about 100 characters.
2. Run the Unit tier. `AgentPromptAndPlaybookTests` fails on a prompt over 80 lines, on banned restatements, and on a tool name the agent does not have.
3. Run the golden set with three replicates and compare with the last accepted run. One replicate is not enough to see a prompt change: the same prompt varies by several points between runs.
