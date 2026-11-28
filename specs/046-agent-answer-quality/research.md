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

---

## Part 3: Track C results (2026-11-28)

Branch `feat/046-c-tools`. Decision record: [ADR-013](../../eng/adr/013-consolidated-agent-tool-surface.md). FR-3 (continuity everywhere), FR-4 (entity resolver) and FR-5 (tool surface) are built; the prompt rewrite (FR-6) is Track D.

### How this was measured
- **Schemas:** the same throwaway console app as Part 1 (serialise each `AIFunction`'s name + description + JSON schema, count with tiktoken `o200k_base`). Run on `origin/feat/agent-quality` it reproduced Part 1 exactly (Ask 22,632; Copilot 11,397), then it was pointed at `AgentToolCatalog.BuildAskTools` / `BuildCopilotTools`.
- **Resolver and tools:** read-only runs against `starwars-dev` (166,424 nodes, 594,615 edges). The resolver cases are now an Agent-tier test, `EntityResolverLiveTests` (54/54 passing).
- **End to end:** the 13 existing Agent-tier Ask tests on `gpt-6-luna`, effort `none`.

### Tool surface and tokens

| | Tools before | Tools after | Schema tokens before | Schema tokens after | Change |
|---|---|---|---|---|---|
| Ask (server tools, excl. MCP) | 51 | **23** | 22,632 | **7,976** | −64.8% |
| Copilot (server tools, excl. MCP / page / sp4) | 30 | **11** | 11,397 | **3,475** | −69.5% |

Fixed cost per model call (system prompt + tool schemas):

| | Before | After | Change |
|---|---|---|---|
| Ask | 4,152 + 22,632 = 26,784 | 3,894 + 7,976 = **11,870** | −55.7% |
| Copilot | 3,259 + 11,397 = 14,656 | 3,195 + 3,475 = **6,670** | −54.5% |

The spec's "prompt + tool schema tokens per call reduced ≥ 40%" is met before the prompt rewrite. The prompts shrank only because lines about removed tools and rules the tools now enforce were deleted.

### Final tool catalogue

| Tool | Ask | Copilot | Tokens | Purpose |
|---|---|---|---|---|
| `search_entities` | ✓ | ✓ | 329 | Resolve up to 8 names to ranked entities (pageId, type, continuity, years, one-line disambiguator) |
| `get_entity_details` | ✓ | ✓ | 241 | Properties, dated lifecycle (`timeline`) and per-label relationship counts for up to 20 pageIds |
| `get_relationships` | ✓ | ✓ | 666 | One entity's relationships: `direct` (by label or category), `lineage`, `network`, `path` |
| `find_entities_by_year` | ✓ | ✓ | 450 | Entities active in a year/range by dimension, or one dated lifecycle event |
| `get_galaxy_year` | ✓ | ✓ | 122 | Galaxy-map snapshot for a year (territory, events) |
| `semantic_search` | ✓ | ✓ | 213 | Article passages by meaning |
| `count_entities` | ✓ | ✓ | 500 | Count a type grouped by a property / relationship / type, optionally scoped to one entity's connections |
| `top_connected_entities` | ✓ | ✓ | 205 | Rank entities by edge count |
| `count_by_year_range` | ✓ | ✓ | 340 | Time series by start year or dated event |
| `describe_schema` | ✓ | ✓ | 331 | Types, properties, labels and their real type pairs, dated-event vocabulary, conventions |
| `keyword_search` | ✓ | ✓ | 78 | Full-text search over article text |
| `search_pages` | ✓ | | 436 | **Fallback** — raw infobox pages by title, field value or link |
| `get_page` | ✓ | | 172 | **Fallback** — raw infobox rows of one page |
| `render_table` | ✓ | | 339 | Browsable table of an infobox type |
| `render_data_table` | ✓ | | 240 | Table from supplied rows |
| `render_chart` | ✓ | | 620 | Chart from supplied numbers |
| `render_graph` | ✓ | | 481 | Relationship graph around an entity |
| `render_path` | ✓ | | 425 | Shortest-path chain |
| `render_family_tree` | ✓ | | 374 | Generation-aligned family tree of one Character |
| `render_timeline` | ✓ | | 617 | Browsable timeline of dated events |
| `render_infobox` | ✓ | | 274 | Infobox cards |
| `render_markdown` | ✓ | | 351 | Prose answer |
| `render_aurebesh` | ✓ | | 172 | Aurebesh text |

The ten render tools kept their signatures and descriptor JSON (wire contract with `Ask.razor`); only descriptions were tightened (8,141 → 3,893 tokens). The old → new mapping of the 34 removed tools is in ADR-013 section 1.

### FR-3: continuity everywhere
- One rule, `ToolFilterContextExtensions.ResolveContinuity` over `IToolFilterContext`: explicit Canon/Legends wins, explicit Both removes the filter, otherwise the ambient site filter, and an unrecognised value falls back to ambient rather than to "everything".
- Applied by every GraphRAG, KGAnalytics and DataExplorer tool, by `keyword_search`, and by the `render_graph` / `render_path` / `render_family_tree` descriptors (`AskGraphView` sends no continuity at all for a blank descriptor value, so a graph drawn under a Canon filter previously loaded Legends edges).
- Unit proof (`ToolkitContinuityTests`): every tool of both knowledge-graph toolkits is invoked through its real `AIFunction` against a recording query service — Canon ambient ⇒ every query Canon; explicit Legends and Both override; no ambient ⇒ no filter. A guard test fails if a new tool has no entry in that matrix. The MongoDB filter and pipeline builders are asserted directly.
- Empty-result policy: lookups may return the other continuity with an explicit note; lists may admit untagged (out-of-universe) entries, never the opposite continuity; **aggregations are never widened** — they state the filter and suggest what exists.

### FR-4: entity resolver
**What the data offers.** `kg.nodes` has no redirect titles: the page downloader requests `apfilterredir=nonredirects`. The only alias field on a node is the infobox title list (`properties.Titles`; `Aliases` / `Alternate name(s)` exist on a handful). Two findings shaped the design:

1. **`kg.edges.toName` is the link anchor text**, not the target's canonical name — 15% of a 20,000-edge sample differ from the node name. It is the graph's own record of what other pages call an entity: "Rebel Alliance" → *Alliance to Restore the Republic* (398 edges), "Leia Organa" → *Leia Skywalker Organa Solo* (142), "Darth Vader" → *Anakin Skywalker* (201), "Old Republic" → *Galactic Republic*. This stays inside `kg.*` (Principle VI).
2. **Infobox titles are sometimes the page title split over lines** ("Leia Organa" + "A Princess, A General, A Mentor" for one TV episode), so a title that is a substring of the page name is not treated as an alias.

**Ranking.** exact name › exact alias (infobox title, `/Legends` twin, or anchor text scored by usage) › exact without a leading title › exact with a parenthetical qualifier › prefix › all words › partial words; plus log-scaled edge degree, a type nudge, penalties for real-world media and "Unidentified …" placeholders, and Canon-first for Canon/Legends twins when unfiltered.

**Cost.** Three bounded candidate queries + anchor lookup + degree aggregation, in parallel: median ≈ 205 ms, max ≈ 360 ms per name over the 59 cases (the old regex: ≈ 40 ms, but it drove 36% of all tool calls). Names in one `search_entities` call resolve concurrently. Existing indexes are enough for the candidate queries (30–60 ms each); the anchor lookup is a ≈ 90 ms scan until index `ix_toName_ci` exists (migration `0020`, and `InfoboxGraphService`'s index set for rebuilds).

**The four known-bad lookups**

| Query | Before (alphabetical regex) | After |
|---|---|---|
| Yoda | Unidentified human Jedi (Yoda) | **Yoda** (exact) |
| Leia Organa | Leia Organa's sparring partner | **Leia Skywalker Organa Solo** (alias via anchor text; all-words + popularity without it) |
| Count Dooku | *(nothing)* | **Dooku** (anchor alias; exact-without-title without it) |
| Jedi Order | After Order 66: … | **Jedi Order** (exact) |

**Full verification run** (`[Canon]` = with a Canon site filter; "The Empire", "The Mandalorian" and "Skywalker" are genuinely ambiguous and shown for information):

| Query | Top candidate | Match | Popularity | 2nd candidate | ms |
|---|---|---|---|---|---|
| Yoda | **Yoda** | exact | 222 connections | Yoda/Legends | 268 |
| Leia Organa | **Leia Skywalker Organa Solo** | alias | 190 connections | Leia Organa Solo/Legends | 211 |
| Count Dooku | **Dooku** | alias | 254 connections | Dooku/Legends | 362 |
| Jedi Order | **Jedi Order** | exact | 5928 connections | New Jedi Order | 208 |
| Yoda [Canon] | **Yoda** | exact | 222 connections | Rescue of Yoda | 87 |
| Leia Organa [Canon] | **Leia Skywalker Organa Solo** | alias | 190 connections | Funeral of Leia Skywalker Organa Solo | 90 |
| Count Dooku [Canon] | **Dooku** | alias | 254 connections | Dooku Boot | 134 |
| Jedi Order [Canon] | **Jedi Order** | exact | 5928 connections | Secret mission to rebuild the Jedi Order | 92 |
| Luke Skywalker | **Luke Skywalker** | exact | 517 connections | Luke Skywalker/Legends | 204 |
| Anakin Skywalker | **Anakin Skywalker** | exact | 689 connections | Anakin Skywalker/Legends | 205 |
| Darth Vader | **Anakin Skywalker** | alias | 689 connections | Anakin Skywalker/Legends | 276 |
| Palpatine | **Darth Sidious** | alias | 290 connections | Palpatine/Legends | 211 |
| Emperor Palpatine | **Darth Sidious** | alias | 290 connections | Palpatine/Legends | 355 |
| Obi-Wan Kenobi | **Obi-Wan Kenobi** | exact | 422 connections | Obi-Wan Kenobi/Legends | 207 |
| obi wan kenobi | **Obi-Wan Kenobi** | exact | 422 connections | Obi-Wan Kenobi/Legends | 204 |
| Han Solo | **Han Solo** | exact | 333 connections | Han Solo/Legends | 210 |
| Padme Amidala | **Padmé Amidala** | exact | 144 connections | Padmé Amidala/Legends | 202 |
| Padmé | **Padmé Amidala** | prefix | 144 connections | Padmé Amidala's funeral | 200 |
| Ahsoka | **Ahsoka Tano** | prefix | 231 connections | Star Wars: Ahsoka | 207 |
| Ahsoka Tano | **Ahsoka Tano** | exact | 231 connections | Ahsoka Tano/Legends | 200 |
| Mace Windu | **Mace Windu** | exact | 180 connections | Mace Windu/Legends | 201 |
| General Grievous | **Grievous** | alias | 220 connections | Grievous/Legends | 347 |
| Darth Maul | **Maul** | alias | 83 connections | Darth Maul/Legends | 360 |
| Boba Fett | **Boba Fett** | exact | 161 connections | Boba Fett/Legends | 210 |
| Chewbacca | **Chewbacca** | exact | 169 connections | Chewbacca/Legends | 209 |
| C-3PO | **C-3PO** | exact | 117 connections | C-3PO/Legends | 219 |
| c3po | **C-3PO** | exact | 117 connections | C-3PO/Legends | 201 |
| R2-D2 | **R2-D2** | exact | 144 connections | R2-D2/Legends | 214 |
| Tatooine | **Tatooine** | exact | 2532 connections | Tatooine/Legends | 212 |
| Coruscant | **Coruscant** | exact | 3045 connections | Coruscant/Legends | 200 |
| Death Star | **Death Star** | exact | 45 connections | DS-1 Orbital Battle Station | 213 |
| Millennium Falcon | **Millennium Falcon** | exact | 126 connections | Millennium Falcon/Legends | 205 |
| Clone Wars | **Clone Wars** | exact | 1161 connections | Clone Wars/Legends | 162 |
| Galactic Empire | **Galactic Empire** | exact | 16423 connections | Galactic Empire/Legends | 215 |
| Galactic Republic | **Galactic Republic** | exact | 12173 connections | Galactic Republic/Legends | 205 |
| Rebel Alliance | **Alliance to Restore the Republic** | alias | 6578 connections | Alliance to Restore the Republic/Legends | 211 |
| Battle of Yavin | **Battle of Yavin** | exact | 153 connections | Battle of Yavin/Legends | 205 |
| Battle of Endor | **Battle of Endor** | exact | 211 connections | Battle of Endor/Legends | 204 |
| Jedi Order type=Organization | **Jedi Order** | exact | 5928 connections | New Jedi Order | 297 |
| Tatooine type=Planet | **Tatooine** | exact | 2532 connections | Tatooine/Legends | 90 |
| Mara Jade [Canon] | **Mara Jade Skywalker** | alias | 72 connections | Wedding of Luke Skywalker and Mara Jade | 288 |
| Luke | **Luke Skywalker** | alias | 517 connections | Luke Skywalker/Legends | 209 |
| Leia | **Leia Skywalker Organa Solo** | alias | 190 connections | Leia Organa Solo/Legends | 206 |
| Skywalker | **Sky-walker** | exact | 3 connections | Anakin Skywalker | 210 |
| Rebel Alliance [Canon] | **Alliance to Restore the Republic** | alias | 6578 connections | Rebel Alliance Navy | 89 |
| Princess Leia | **Leia Skywalker Organa Solo** | alias | 190 connections | Leia Organa Solo/Legends | 359 |
| Vader | **Anakin Skywalker** | alias | 689 connections | Anakin Skywalker/Legends | 154 |
| Old Republic | **Galactic Republic** | alias | 12173 connections | Galactic Republic/Legends | 214 |
| The Empire | **Empire (Rei'izu)** | alias | 40 connections | Yuuzhan Vong empire | 213 |
| Separatists | **Confederacy of Independent Systems** | alias | 3912 connections | Confederacy of Independent Systems/Legends | 210 |
| Jedi Council | **Jedi High Council** | alias | 213 connections | Jedi Council Chamber | 203 |
| Kylo Ren | **Ben Solo** | alias | 82 connections | Mission to Tatooine (Kylo Ren) | 204 |
| Rey | **Rey Skywalker** | alias | 76 connections | Del Rey | 207 |
| The Mandalorian | **Mandalorian** | alias | 283 connections | Din Djarin | 325 |
| Sheev Palpatine | **Darth Sidious** | alias | 290 connections | Unidentified individual 1 (Sheev Palpatine) | 201 |
| Qui-Gon Jinn | **Qui-Gon Jinn** | exact | 86 connections | Qui-Gon Jinn/Legends | 199 |
| Jabba the Hutt | **Jabba Desilijic Tiure** | alias | 126 connections | Jabba Desilijic Tiure/Legends | 201 |
| Grand Admiral Thrawn | **Mitth'raw'nuruodo** | alias | 169 connections | Mitth'raw'nuruodo/Legends | 347 |
| Battle of Hoth | **Battle of Hoth** | exact | 174 connections | Battle of Hoth/Legends | 206 |

Also verified: a wrong type guess still finds the entity and says why ("No Organization is named 'Jedi Order'; the exact match is a Religion"); "Planet" is mapped to `CelestialBody`; "Mara Jade" under a Canon filter returns the Legends entity with a note.

### FR-5: behaviour on real data
A smoke run of 44 representative calls through the shipped `AIFunction`s under a Canon filter raised no errors. It also surfaced facts the old descriptions and prompt had wrong:

- **`battle_in` does not exist.** The label linking battles to wars is `part_of_conflict` (5,697 edges). It was the worked example in three old descriptions.
- **`kg.labels.fromTypes/toTypes` records only the first type pair seen** (`member_of`: Character → Religion only), so "validate the label with describe_relationship_labels" could not work. `describe_schema` reads type pairs from `kg.edges`.
- **`member_of` vs `affiliated_with`:** `member_of` is Character → Religion (4,128 edges); organisations and governments use `affiliated_with` (94,069). `count_entities` scoped to the Galactic Empire by `member_of` returns the labels that do touch it (`has_affiliate (5654)`, …) instead of an empty chart.
- **Battle has no `Era` property** (its properties are `Outcome`, `forces1..4`, `casual1..4`, `civilian`); the prompt's canonical "battles per era" call always fell through to year buckets.
- **Shortest-path steps had names that contradicted their ids** on the half of the path discovered from the target (pre-existing in `FindConnectionsAsync`); fixed, and the label is now read in the direction of travel.
- `keyword_search` took 6.6 s on a cold call and returns image markdown in its excerpts — not changed here.

### End-to-end check (existing Agent-tier Ask tests, real model)
13/13 pass (two consecutive runs after the rubrics were updated to the new tool names; the first run was 11/13 — one stale rubric that demanded `get_relationship_types`, and one question answered with `render_timeline` alone until `find_entities_by_year` got its example line back). Tool calls per question: median 3, max 6. Input tokens per question: mean ≈ 48k (ADR-012's evals measured 90–106k). Typical chains: `count_entities → render_chart`; `search_entities → get_entity_details → render_graph`; `find_entities_by_year → render_data_table`; `search_entities → render_family_tree`. The fixture still differs from production (no budget middleware, no MCP, no guardrail), which is why two chains repeat a render call; Track B's fixture work covers that.

### Prompt lines changed (input for Track D)
Only lines that became false or named removed tools were edited; structure and tone are untouched.

**Ask (`AskAIAgent.Instructions`)**
- *MESSAGE METADATA → CONTINUITY:* now says every data tool applies the filter and that lookups broaden themselves with a `note`; the "retry with continuity=Both" instruction is gone.
- *DATA SOURCE PRIORITY → tool routing table:* rewritten to the 11 data tools. The "Family tree … (VISUAL) → render_graph" row was removed (it contradicted FAMILY-TREE ROUTING).
- *RAW PAGES:* the ten tool names became `search_pages`, `get_page`. The exact-sentence disclosure rule is unchanged.
- *VISUAL INTENT:* tool names updated; the graph precondition pair is now `search_entities`, `get_entity_details`.
- *AGGREGATION & CHART WORKFLOW:* canonical calls use `count_entities`; the ERA OVERRIDE and sparse-redirect paragraphs were deleted (there is no redirect any more).
- *GRAPH VISUALIZATION WORKFLOW:* step 2 is `get_entity_details` (`relationshipCounts`); "family tree of X" removed from the header line. The label cheat-sheets and layout table remain and still mention family trees for `[PREFER: graph]`.
- *MULTI-ENTITY RESEARCH:* "one search_entities per entity" became "all names in one call".
- *EFFICIENCY:* batching rule names the new tools; "call describe_relationship_labels once up front" was deleted; the anti-cascade rules now point at `suggestions` / `describe_schema`.
- *TEMPORAL FACETS:* "do NOT pass semantic='institutional'" and "RETRY WITHOUT SEMANTIC" were deleted (the tool falls back itself); LIFECYCLE LOCK names `get_entity_details` and lost the "evaluator checks the tool order" sentence.

**Copilot (`CopilotAgent.Instructions`)**
- Tool names updated throughout (`get_entity_details`, `get_relationships`).
- *CONTINUITY:* the list of eight tools became "every data tool"; lookups may return the other continuity with a note.
- *DATA SOURCE PRIORITY item 4 (RAW PAGES tools)* was removed — the Copilot never had them; its disclaimer sentence moved under KEYWORD SEARCH.
- *PAGE-CONTROL / sp4:* "one keyword_search to resolve the pageId" became `search_entities`; the nonexistent `search_wiki_pages` is gone.

**Client tool descriptions** (strings only): `WookieepediaArticleToolFactory`, `galaxy_map_navigate` and `timeline_select_event` named removed or nonexistent tools.

Still in the prompts and now redundant with tool behaviour (left for Track D): the per-domain label cheat-sheets (several of whose labels do not exist in the data), the Clone Wars dates, the two-calendar and temporal-facet explanations (`describe_schema` returns them), and the "Battles per era" fallback recipe.

### Follow-ups this track did not do
- **Real alias data in the ETL.** Capturing MediaWiki redirects (or lead-sentence bold names) into `kg.nodes.properties.Aliases` would make names such as "The Empire" resolve (today: *Empire (Rei'izu)* first, *Galactic Empire* third). The resolver already reads that property.
- **Precomputed `degree` on `kg.nodes`** would remove the query-time degree aggregation and make time-window lists exactly popularity-ranked (they rank a 400-row sample today).
- **Apply migration `0020`** (index only) to dev and prod through the normal migration run.
- UI search paths (`KnowledgeGraphQueryService.SearchAsync` / `BrowseAsync`, used by the Graph Explorer and Knowledge Graph pages) still sort alphabetically; switching them to the resolver is a UI-visible change that needs Principle IV validation.
