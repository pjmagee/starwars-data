# Research: agent answer quality (2026-11-28)

Two independent investigations against origin/main `1cf7bfc80f`.

---

## Part 1: Audit of tools, prompts and real traces

### How this was measured
- **Tool schemas:** a throwaway console app serialised each `AIFunction` (name, description, JsonSchema) the way it is sent to the model, and counted tokens with tiktoken `o200k_base`.
- **Traces:** read-only queries against `starwars-dev` `chat.sessions`.

### Tool inventory

| Toolkit | Tools | Agents | Notes |
|---|---|---|---|
| GraphRAG (`GraphRAGToolkit.cs:703-718`) | 13 | both | `get_entity_relationships` is the largest at 2,765 description chars / 996 tokens |
| KGAnalytics (`KGAnalyticsToolkit.cs:603`) | 16 | both | `count_nodes_by_property` is 2,135 chars / 854 tokens |
| DataExplorer (`DataExplorerToolkit.cs:578`) | 11 | Ask only | 3,094 tokens |
| Render components (`ChartToolKit.cs:540`) | 10 | Ask only | **8,141 tokens**, the heaviest group; `render_graph` alone is 1,277 |
| `keyword_search` (`AgentToolCatalog.AddKeywordSearch`) | 1 | both | |
| MongoDB MCP `find` / `aggregate` / `count` (`AgentToolCatalog.AddMcpReadTools`) | 3 | both | ~350 tokens; schema **requires `database` + `collection`**, and nothing tells the model the database name |
| `sp4_open_wookieepedia_article` | 1 | Copilot | |
| Page-control tools | 0–15 | Copilot | galaxy map 15, knowledge graph 7, timeline 6, character timelines 6, family trees 3 |

**Totals:** Ask has 54 tools; Copilot has 34–49.

**Overlap:**
- 5 ways to find an entity: `search_entities`, `search_pages_by_name`, `keyword_search`, `semantic_search`, MCP `find`.
- 4 ways to get entity details.
- 6 ways to get neighbours / relationships.
- 11 label and schema discovery tools.
- 7 time-based tools.
- 7 aggregation tools, plus MCP.
- `render_table` vs `render_data_table`.

### Token footprint per model call

| Agent | System prompt | Tool declarations | Fixed cost per call |
|---|---|---|---|
| Ask | 4,152 tokens, 262 lines (`AskAIAgent.cs:136-400`) | 22,632 tokens + MCP | **≈ 27.1k tokens** |
| Copilot | 3,259 tokens, 253 lines (`CopilotAgent.cs:118-373`) | 11,397 tokens + MCP + sp4 | **≈ 15k tokens**, plus page tools |

- The ADR-012 evals show about 90–106k input tokens per question, i.e. roughly 3.5–4 model calls.
- `StarWarsWikiSearchProvider` subclasses `MessageAIContextProvider` but is never registered as one; it only supplies the `keyword_search` tool.
- The topic-guardrail classifier runs before every turn and blocks on its result (+1.4–1.6 s). **It fails open.**

### Routing and prompt problems

**Prompt size.** The Ask prompt has 16 all-caps sections and 47 imperative markers. Spec-012 cut it to about 55 lines on 2026-04-11; it re-grew to 263 lines, with each fix adding a section (`f614063fd9`, `fa30661fe9`, `f5f9f76583`, `9ae829a9a5`).

**Contradictions:**
1. **Family trees.** `:171-172`, `:264`, `:277-278` and `:285` route "family tree" to `render_graph`. `:252-258` says kinship questions go to `render_family_tree` and never to `render_graph`. The `get_entity_relationships` description also says "family tree" means `render_graph`.
2. **Discovery.** `:312-314` says don't spend calls on discovery. `:271-272` says `get_relationship_types` is REQUIRED. `:315-320` says always call `describe_relationship_labels` once.
3. **Sparse-data notes.** `:234-237` says ignore the sparse-redirect note. `:248-250` says follow it.
4. **Continuity.** `:146-149` claims every knowledge-graph tool applies continuity automatically. Only GraphRAG does (`ResolveContinuityArg`). **KGAnalytics (16 tools) and DataExplorer (11 tools) default to `null`, meaning all continuities, so Canon charts include Legends.**
5. **Copilot references things it can't use.** It mentions "RAW PAGES tools" it doesn't have and a nonexistent tool `search_wiki_pages` (`CopilotAgent.cs:347`, `WookieepediaArticleToolFactory.cs:19`). 12 descriptions it receives mention `render_*` tools it doesn't have.
6. **The disclaimer text differs** between Ask (`:206-209`) and Copilot (`:291`).
7. **Test vs prompt.** The test name `TemporalQueryTests.cs:41` contradicts the prompt (`:355`).
8. **Tuned to the evaluator.** `:367` says "the evaluator checks the tool order".

**Duplicated rules** between Ask and Copilot: continuity, KG → semantic → pages priority, disclaimer, batching, semantic search at most twice, no repeated identical calls, budgets, safety line.

**Data facts written into the prompt that tools could return instead:** label vocabulary per domain, "Era has fewer than 20 values", "Government entities lack institutional facets", Clone Wars dates, facet roles/calendars, member_of vs affiliated_with, "retry without semantic", "retry with continuity=Both".

**What code enforces:**
- Iteration caps: Ask 12, Copilot 8.
- `ToolCallBudgetMiddleware`: Ask warns at 10 and stops at 15; Copilot 6 and 10. It blocks a second call to the same render tool and turns render-tool exceptions into structured errors.
- The budget counter is not thread-safe under concurrent tool calls (`:108-110`).

**Prose-only rules** (nothing in code checks them):
- finish with a render
- the disclaimer text
- pageIds must be real
- continuity outside GraphRAG

### Evidence of failure

**Real traces.** `chat.sessions` holds 117 sessions and 149 turns (2026-03-20..11-28), all Ask; **Copilot conversations are not saved**.
- 843 tool calls: mean 5.66 per turn, median 4, p90 10. 32% of turns had 6+ calls; 7 turns had 15+.
- `search_entities` is 36% of all calls. The most common consecutive pair is `search_entities` → `search_entities` (203×), then `search_pages_by_name` ×2 (39) and `semantic_search` ×2 (37).
- 26% of turns hit at least one empty result: `search_entities` 28, `search_pages_by_name` 13, `count_property_for_related_entities` 10, `group_entities_by_connection` 7.
- Rules broken despite HARD RULEs: a raw-pages tool came first in 16 turns (11%); `semantic_search` was called more than twice in 8 turns; there were 112 identical repeated calls; 23 turns ended with no render.
- MongoDB MCP was used in 1 turn, and both of its `aggregate` calls errored.
- **On gpt-6-luna** (17 turns): mean 5.6 calls, max 15; 6/17 turns had no render; the same question took 4, 5, 5 and 11 calls on four runs. One turn spent 9 calls finding Leia, then **leaked raw `{"tool_uses":…}` / `multi_tool_use.parallel` text** to the user.

**Root cause of the lookup churn.** `KnowledgeGraphQueryService.cs:1590-1596` matches names with an unanchored regex, **sorts alphabetically**, then limits. There is no exact-match, alias or popularity ranking:
- "Yoda" returns "Unidentified human Jedi (Yoda)" first.
- "Leia Organa" returns "Leia Organa's sparring partner"; the canonical "Leia Skywalker Organa Solo" doesn't match.
- "Count Dooku" returns nothing.
- "Jedi Order" returns "After Order 66: …".
- In 23 of 265 non-empty results, an exact match was present but not ranked first.

**Evals.**
- 13 single-turn Ask tests; no Copilot evals.
- The fixture differs from production (`AgentFixture.cs:96-101,170-178`): no MCP, no guardrail, a different serializer, `Temperature=0`, single-turn, always "Both" continuity.
- The suite is saturated (13/13 passing, judge 4.7–4.8), so it can't distinguish a better design from a worse one.

**Security.** The MCP read tools are not limited to particular collections, so a prompt injection could read `chat.sessions` (other users' chats) or `admin.*`.

### Top weaknesses
1. **Weak retrieval tools that the prompt compensates for.** Fix: a resolver with ranked candidates, and self-recovering tools.
2. **A flat, overlapping 54-tool list (~27k tokens/call).** Fix: intent-named consolidation; fallback and discovery tools only after the knowledge graph comes back empty; remove the unguided MCP tools.
3. **Routing lives in one growing, contradictory prompt.** Fix: a short core prompt plus on-demand playbooks; agent-appropriate tool descriptions.
4. **Correctness rules written as prose.** Fix: ambient continuity in every toolkit; a server-side disclaimer; link verification; leak detection; a render-expected check.
5. **Evals that can't steer.** Fix: production-parity, multi-turn, outcome-scored evals built from real turns, plus Copilot cases and saved Copilot traces.

---

## Part 2: Microsoft Agent Framework 1.28 / M.E.AI 11 / OpenAI capabilities

Each item is marked **[V]** (verified from the package API, docs or an offline spike) or **[I]** (inference).

### HarnessAgent: do not adopt
`Microsoft.Agents.AI.Harness` 1.28.0 provides `HarnessAgent` ("a pre-configured AI agent that can be used for long running tasks") **[V]**.

- **Defaults on:** TodoProvider, AgentModeProvider (plan/execute), FileMemoryProvider (writes to `{cwd}/agent-file-memory/`), AgentSkillsProvider scanning the current directory, HostedWebSearchTool.
- **Opt-in:** file access, background sub-agents, compaction, LoopEvaluators. Many of these are `[Experimental("MAAI001")]`.
- It adds its own `DefaultInstructions` ("Avoid making more than 4 tool calls in a row without explaining…").
- It builds its own FunctionInvokingChatClient, exposing only `MaximumIterationsPerRequest`. **We would lose `AllowConcurrentInvocation` and `IncludeDetailedErrors`.**
- Its approval middleware would surface approval requests to our AG-UI frontend, which can't answer them.

### Useful pieces, all usable on a plain `ChatClientAgent`

**Agent Skills (stable)** **[V]**
- `AgentSkillsProvider` / `AgentSkillsProviderBuilder` (an `AIContextProvider`), with `AgentInlineSkill` (`.AddResource` / `.AddScript`), `AgentClassSkill<T>` and `AgentFileSkill` (SKILL.md files).
- Progressive disclosure: only `<available_skills>` (name + description) goes into the instructions; content loads via the `load_skill`, `read_skill_resource` and `run_skill_script` tools.
- **All three tools require approval by default.** For AG-UI, set `DisableLoadSkillApproval`, `DisableReadSkillResourceApproval` and `DisableRunSkillScriptApproval` to `true`.
- Wire it through `ChatClientAgentOptions.AIContextProviders`. `ChatClientAgent` merges provider tools into `ChatOptions` even with `UseProvidedChatClientAsIs` set **[V]**.

**Other providers** **[V]**
- `TodoProvider` / `AgentModeProvider`: stable, but they add tools.
- Compaction (`Microsoft.Agents.AI.Compaction.*`): MAAI001.
- `BackgroundAgentsProvider`: MAAI001.
- `AIAgent.AsAIFunction()` (sub-agent as a tool): stable.
- Workflows offer handoff, group chat and Magentic builders.

**Mixed frontend/backend tool calls** **[V]**
- `ChatClientAgentOptions.EnableInvocableFunctionBypassing` (MAAI001) handles mixed frontend/backend calls.
- With `UseProvidedChatClientAsIs`, add `.UseInvocableFunctionBypassing()` above `UseFunctionInvocation` instead.

**AG-UI session state** **[V]**
- `MapAGUIServer` keeps a session only if an `AgentSessionStore` is registered (otherwise `NoopAgentSessionStore`), so todo and mode state would reset every turn.

**OpenAI tool search** **[V]**
- Docs: https://developers.openai.com/api/docs/guides/tools-tool-search. "Only gpt-5.4 and later" in the Responses API.
- Tools can be deferred individually, in namespaces (fewer than 10 functions each), or per MCP server. Deferring "preserves the model's cache".
- M.E.AI 11: `HostedToolSearchTool` (MEAI001) with `DeferredTools`, `Namespace` and `NamespaceDescription`. The offline spike confirmed it emits `{"type":"tool_search"}` plus namespaces with `defer_loading:true`; tools that aren't deferred, including frontend declarations, stay top-level.
- **Not yet verified:** gpt-6-luna support, and whether namespaced function calls round-trip through FunctionInvokingChatClient and AG-UI.
- Tool-search items are raw `AIContent`, so they won't survive the AG-UI wire, and the model will search again each turn **[I]**.

**Function-calling guidance** **[V]**
- Source: https://developers.openai.com/api/docs/guides/function-calling. "Aim for fewer than 20 functions available at the start of a turn."
- `tool_choice: {"type":"allowed_tools",…}` restricts the callable set while keeping the cache.
- M.E.AI's `ChatToolMode` has no allowed-tools mode, so it would need `RawRepresentationFactory` **[I]**.

**Other hosted tools** **[V]**
- `HostedMcpServerTool` makes OpenAI call the MCP server directly. Our MCP server is internal, so **keep client-side `McpClientTool`**.
- `HostedFileSearchTool` duplicates our Mongo vector search.

**MCP C# SDK 2.4** **[V]**
- `ProtocolTool.Annotations.ReadOnlyHint` and `McpClientTool.WithName` / `WithDescription`.
- Prompts and resources APIs, and a sampling handler.
- No built-in tool filtering beyond what we already do.

**Experimental API warnings**
- MEAI001 and MAAI001 must be suppressed with targeted `#pragma` or `NoWarn`, because `TreatWarningsAsErrors` is on.
