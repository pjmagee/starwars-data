# ADR-013: Consolidated Agent Tool Surface, Entity Resolver and Continuity Everywhere

**Status:** Accepted — 2026-11-28; implemented on branch `feat/046-c-tools` (spec 046 Track C), not yet on `main`. Toolkits in `src/StarWarsData.Services/AI/Toolkits/`, resolver in `src/StarWarsData.Services/KnowledgeGraph/EntityResolver.cs` + `KnowledgeGraphQueryService.Agent.cs`, filter rule in `src/StarWarsData.Services/AI/RequestContext/ToolFilterContext.cs`.
**Date:** 2026-11-28
**Decision maker:** Patrick Magee + Claude
**Related:** [ADR-002 AI Agent Toolkits](002-ai-agent-toolkits.md), [ADR-008 Agent Request-Scoped Filter Context](008-agent-request-scoped-filter-context.md), [ADR-012 Per-Surface OpenAI Model and Reasoning-Effort Policy](012-per-surface-openai-model-and-reasoning-effort-policy.md), [Design-046 Agent Answer Quality](../../specs/046-agent-answer-quality/spec.md), [Design-029 Continuity-aware Agent Tools](../../specs/029-agent-filter-context/spec.md)

## Context

The audit behind [spec 046](../../specs/046-agent-answer-quality/spec.md) ([research.md](../../specs/046-agent-answer-quality/research.md)) measured what [ADR-002](002-ai-agent-toolkits.md) had grown into:

- **51 server tools for Ask, 30 for the Copilot** (plus MongoDB MCP), costing 22,632 and 11,397 tokens of schema on *every* model call. There were 5 ways to find an entity, 4 to read one, 6 to walk relationships, 11 discovery tools and 7 + 7 time/aggregation tools.
- **Entity lookup was an unanchored regex sorted alphabetically.** "Yoda" returned "Unidentified human Jedi (Yoda)", "Leia Organa" returned "Leia Organa's sparring partner", "Count Dooku" returned nothing. `search_entities` was 36% of all tool calls in real traces, and `search_entities → search_entities` the most common consecutive pair.
- **Continuity was only applied by one toolkit.** [ADR-008](008-agent-request-scoped-filter-context.md) decided that tools default their continuity from the request context, but only `GraphRAGToolkit` did. The 16 analytics tools and 11 raw-page tools defaulted to "all continuities", so a chart drawn under a Canon filter counted Legends.
- **Descriptions carried routing and data facts**, contradicted each other and the prompt, and named tools the receiving agent did not have (the Copilot got 12 descriptions mentioning `render_*`; two descriptions named a tool, `search_wiki_pages`, that never existed).

ADR-002's framework decision (Microsoft Agent Framework, `AIFunctionFactory`, toolkit classes, descriptor-based rendering) is sound and stays. Its tool inventory, its staged "discover → retrieve → render" flow and several of its description conventions are what this ADR replaces.

## Decision

**Each agent gets one intent-named tool per job, every tool applies the site's continuity filter by default through one shared rule, entity lookup goes through one ranked resolver, and tools recover from bad arguments themselves and say what they did.**

### 1. The tool surface

Assembled in one place — `AgentToolCatalog.BuildAskTools` / `BuildCopilotTools` — so tests measure exactly what ships.

| Tool | Agents | Purpose | Replaces |
| --- | --- | --- | --- |
| `search_entities` | both | Resolve names (up to 8 per call) to ranked entities with type, continuity and a one-line disambiguator | `search_entities` (old ranking) |
| `get_entity_details` | both | Properties, dated lifecycle and per-label relationship counts for up to 20 pageIds | `get_entity_properties`, `get_entity_timeline`, `get_relationship_types`, `entity_profile`, `compare_entities` |
| `get_relationships` | both | One entity's relationships: `direct` (optionally by label or category), `lineage`, `network`, `path` | `get_entity_relationships`, `get_relationships_by_category`, `get_lineage`, `traverse_graph`, `find_connections` |
| `find_entities_by_year` | both | Entities active in a year/range by dimension, or one dated lifecycle event | `find_entities_by_year`, `find_by_lifecycle_transition` |
| `get_galaxy_year` | both | Galaxy-map snapshot for one year | unchanged |
| `semantic_search` | both | Article passages by meaning | unchanged |
| `keyword_search` | both | Full-text search over article text | unchanged |
| `count_entities` | both | Count a type grouped by a property, a relationship or type; optionally scoped to one entity's connections | `count_nodes_by_property`, `group_entities_by_connection`, `count_related_entities`, `count_property_for_related_entities`, `count_nodes_by_type` |
| `top_connected_entities` | both | Rank entities by edge count (both directions) | `top_connected_entities` (outgoing only) |
| `count_by_year_range` | both | Time series by start year or by a dated event | `count_by_year_range`, `count_lifecycle_transitions` |
| `describe_schema` | both | Types, properties, labels (with real type pairs), dated-event vocabulary, conventions | `list_entity_types`, `list_relationship_labels`, `describe_relationship_labels`, `describe_entity_schema`, `list_labels_by_category`, `count_edges_between_types`, `list_timeline_categories` |
| `search_pages` | Ask | **Fallback**: raw infobox pages by title, field value or link | `search_pages_by_name` / `_by_property` / `_by_date` / `_by_link`, `sample_property_values`, `sample_link_labels`, `list_infobox_types`, `list_infobox_labels` |
| `get_page` | Ask | **Fallback**: raw infobox rows of one page | `get_page_by_id`, `get_page_property` |
| `render_table`, `render_data_table`, `render_chart`, `render_graph`, `render_path`, `render_family_tree`, `render_timeline`, `render_infobox`, `render_markdown`, `render_aurebesh` | Ask | UI descriptors — signatures and descriptor JSON unchanged (wire contract with `Ask.razor`); descriptions tightened | unchanged |

Ask: **23 tools, 7,976 schema tokens** (was 51 / 22,632, −65%). Copilot: **11 tools, 3,475** (was 30 / 11,397, −70%). Client-side page-control and `sp4_*` tools, and the MongoDB MCP tools (spec 046 Track A, [ADR-014](014-agent-pre-post-hooks-and-output-guardrails.md)), are outside this decision.

`ToolNames.cs` stays the single source of tool names.

### 2. Continuity everywhere — one rule

`IToolFilterContext` (`HttpToolFilterContext` in production, `FixedToolFilterContext` in tests/jobs) exposes the ambient continuity and realm. Every toolkit — GraphRAG, KGAnalytics, DataExplorer and the graph render descriptors — resolves its `continuity` argument through `ToolFilterContextExtensions.ResolveContinuity`:

1. explicit `Canon` / `Legends` wins;
2. explicit `Both` / `All` / `Any` means "no filter" and also overrides the ambient filter;
3. no argument, or an unrecognised one, falls back to the ambient site filter (a typo must not widen past the user's filter);
4. no ambient filter means no filter.

Queries in `KnowledgeGraphQueryService.Agent.cs` take the resolved value and turn it into a clause in exactly one function (`ApplyContinuity`); every filter and pipeline is produced by an `internal static Build*` function so the rule is unit-tested without a database. Lookups by pageId are not continuity-filtered (the id is already a specific entity); their relationship summaries are.

### 3. One ranked entity resolver

`KnowledgeGraphQueryService.ResolveEntitiesAsync` fetches bounded candidate sets (exact, prefix, all-words — the exact rung in its own query so a broad name can never crowd out the true match) and `EntityResolver` ranks them:

> exact name › exact alias › exact without a leading title ("Count Dooku" → Dooku) › exact with a parenthetical qualifier › prefix › all words › partial words

blended with popularity (edge degree, log-scaled), a small type-relevance nudge, a penalty for real-world media and placeholder pages, and Canon-first for Canon/Legends twins when no filter is active. Matching is case-, diacritic- and punctuation-insensitive.

**Alias sources.** The page downloader skips wiki redirects, so `kg.nodes` has no redirect titles. Two sources inside `kg.*` (Principle VI) are used instead: the infobox title list on the node, and **link anchor text** — `kg.edges.toName` holds the text other pages used when linking to an entity ("Rebel Alliance" on 398 edges into *Alliance to Restore the Republic*; "Leia Organa" on 142 into *Leia Skywalker Organa Solo*). Anchor usage is scored by how often it occurs. The lookup is an equality on `toName` under collation `{ locale: "en", strength: 1, alternate: "shifted" }` (`KnowledgeGraphQueryService.AnchorCollation`), served by index `ix_toName_ci` — created by migration `0020` and by `InfoboxGraphService`'s authoritative `kg.edges` index set. Without the index the query is a ~90 ms scan and still correct.

### 4. Tools recover themselves and report it

A tool that would return nothing because of an over-narrow argument retries the sensible wider form and says so in `note`; when it cannot, it returns what *does* exist. Fixed policy:

| Situation | Behaviour |
| --- | --- |
| Unknown / wrong type on a lookup | Everyday words are mapped ("Planet" → `CelestialBody`); a typed search with no exact hit also reports an exact hit of another type ("the Jedi Order is a Religion") |
| Label or category filter matches nothing | Return the unfiltered relationships plus `labelCounts` |
| `semantic` dimension matches nothing | Fall back to overall start/end years |
| Edge direction / property-vs-relationship | Discovered, not asked: `count_entities` tries the label in both stored directions and under its reverse spelling, and treats link-bearing infobox fields ("Species") as relationships; `groupedBy` reports what ran |
| Lineage label stored in the other direction | Walk the reverse-named label against its stored direction |
| **Lookup** finds nothing in the active continuity | Return the other continuity's result **with an explicit note** so the answer can say "this is from Legends" |
| **List** finds nothing in the active continuity | Admit entries with no continuity tag (out-of-universe media) and say so; never the opposite continuity |
| **Aggregation** finds nothing in the active continuity | Never widened. The note states the filter that applied and `suggestions` list the labels/properties/events that exist |

### 5. Description rules (amends ADR-002 "Documentation conventions for tools")

- **Short.** At most 900 characters, enforced by `AgentToolCatalogTests`. Say what the tool does, its modes, and one or two argument examples.
- **No cross-agent references.** A description sent to an agent may only name tools that agent has. The shared data tools never mention `render_*` or raw-page tools; render and fallback tools (Ask-only) may name data tools.
- **No routing essays, no "call X first" chains, no prompt-style imperatives.** Routing belongs to the prompt (spec 046 Track D); preconditions are removed by design (e.g. the labels a graph needs come back from `get_entity_details`).
- **No data facts.** Label vocabularies, type names, dated-event roles, value counts and conventions are returned by `describe_schema` and by empty-result `suggestions`, read from the data.
- **Examples must be real.** Label and type names in descriptions are checked against `starwars-dev` (the old `battle_in` example never existed; the label is `part_of_conflict`).
- Raw-page tools lead with `FALLBACK ONLY`.
- List parameters keep a typed array schema; tolerance for a bare scalar or CSV is applied at binding (`ToolArgumentCoercion`, via `AIFunctionFactoryOptions.ConfigureParameterBinding`), not with JSON converters, which would erase the type from the schema.

## Alternatives considered

- **Keep the tool list and defer most of it with OpenAI tool search (`HostedToolSearchTool`).** Rejected for now: experimental (MEAI001), not yet verified on `gpt-6-luna`, tool-search items do not survive the AG-UI wire, and it would hide the overlap rather than remove it. Consolidation is a prerequisite either way; the spike stays with Track D.
- **Split into sub-agents (analyst + renderer).** Rejected: adds a model hop per question and a second prompt to maintain; 23 and 11 tools fit one agent.
- **Rename every tool to a fresh scheme.** Rejected: names that were already intent-named (`search_entities`, `find_entities_by_year`, `semantic_search`, `count_by_year_range`, `top_connected_entities`) are kept so traces, evals and prompts stay comparable.
- **Fetch aliases from `raw.pages` (infobox link anchors, article lead) at query time.** Rejected: violates Principle VI. Anchor text already exists in `kg.edges.toName`.
- **A text index or a pre-normalised search-key field on `kg.nodes`.** Not needed: the candidate queries run in 30–60 ms on the existing indexes; the only new index is the anchor-alias one.
- **Auto-broaden aggregations to both continuities when empty.** Rejected: it would make "Canon selected ⇒ no Legends in counts" false again, which is the bug FR-3 exists to fix.

## Consequences

- Per model call the fixed cost (prompt + tool schemas) drops from ≈26.8k to ≈11.9k tokens for Ask and from ≈14.7k to ≈6.7k for the Copilot, before the prompt rewrite. On the existing Agent-tier tests the median is 3 tool calls per question and ≈48k input tokens per question (ADR-012 measured 90–106k).
- Adding a capability now means adding a *mode or argument* to an existing tool, or justifying a new tool against the budget asserted in `AgentToolCatalogTests` (Ask ≤ 40,000 schema characters, Copilot ≤ 17,500).
- `get_relationships` and `count_entities` carry more optional parameters than the tools they replace. That is the trade: fewer choices between tools, more arguments within one.
- Tool results are one shape per tool with optional sections (`[JsonIgnore(WhenWritingNull)]`) and a `note`. Anything parsing old result shapes (none in the Frontend — it consumes only `render_*` descriptors) would break.
- Trace continuity: `chat.sessions` rows before this change name the removed tools. Analyses spanning the change must map old names to the table in section 1.
- The resolver costs ~200 ms per name (three candidate queries, an anchor lookup and a degree aggregation) against ~40 ms for the old regex. It replaces whole model round-trips, and names are resolved in parallel within one call.
- Popularity is computed at query time from `kg.edges`. Time-window lists are ranked by degree over at most 400 matches, so for very large result sets the order is a popularity ranking of a sample; the result says so.
- Agent-facing `KnowledgeGraphQueryService` methods are `virtual` so toolkit tests can substitute a recording double.
- Prompts still describe routing in prose; lines naming removed tools were corrected, but the rewrite to a short core prompt is Track D.

## Revisit when

- The ETL stores real alias data (MediaWiki redirects, or lead-sentence bold names) on `kg.nodes` — the resolver already reads `properties.Aliases`; the anchor-text source can then be down-weighted.
- A precomputed `degree` lands on `kg.nodes` — drop the query-time degree aggregation and rank time-window lists exactly.
- `HostedToolSearchTool` is verified on the production model and round-trips through AG-UI — re-evaluate deferring the render tools.
- The Ask surface needs to exceed ~25 tools or 40,000 schema characters — split by agent before growing the list.
- The frontend starts sending `[REALM:]` — realm is resolved by the same context but only the resolver, time-window and semantic-search queries apply it today.

## Amendment — 2026-11-28: the site's continuity filter is a hard bound, except for entity lookups

Spec 046 Track D. Code: `ToolFilterContextExtensions.ResolveContinuity(explicitArg, ContinuityUse)` in `src/StarWarsData.Services/AI/RequestContext/ToolFilterContext.cs`; tests `ToolkitContinuityTests`.

### Why

Section 2 let an explicit `continuity: "Both"` override the site filter on every tool. The integration run on the golden set showed what that costs: the model passes `continuity` on about 80 % of data calls (it mirrors the `[CONTINUITY: …]` tag), and in 1 of 30 filtered turns it passed `"Both"` to `count_entities` under a Canon filter. The chart was titled "(Canon)" and counted Legends battles. The prompt already said not to pass the argument. A rule the user can see broken on a chart must not depend on the model.

### Change 1: rule 2 of section 2 is replaced (owner decision)

When the site is filtered to Canon or Legends:

| Tool | An argument that asks for more than the site filter (`Both`, or the other continuity) |
| --- | --- |
| `search_entities`, `get_entity_details` (`ContinuityUse.Lookup`) | Honoured. The result carries a note: the site is filtered, the lookup was widened at the model's request, say which continuity each result is from. |
| Everything else (`ContinuityUse.Scoped`, the default): `count_entities`, `count_by_year_range`, `top_connected_entities`, `describe_schema`, `get_relationships`, `find_entities_by_year`, `semantic_search`, `search_pages`, and the `render_graph` / `render_path` / `render_family_tree` descriptors | **Ignored.** The call runs with the site filter, and the result (for a render, the descriptor's `note`) says the argument was ignored and that the result is that continuity only. |

With no site filter, an explicit `Canon` / `Legends` still narrows and `Both` means no filter, as before. An unrecognised value still falls back to the site filter. Asking for the continuity the site already shows is not reported.

`Scoped` is the default of `ResolveContinuity`, so a new tool is clamped unless it opts in to `Lookup`. A lookup is the one place widening is harmless: it returns named entities with their continuity, and the answer can label them. An aggregate cannot be labelled after the fact.

Tool-initiated recovery from section 4 is unchanged: a lookup that finds nothing in the active continuity may still return the other one with a note; an aggregation is still never widened.

### Change 2: the hints tell the truth

Empty-result notes used to end with `pass continuity="Both" to count every continuity`. Under a site filter that is now false, so the note says the filter is a site setting and that the model should say so rather than retry (`ContinuityScope.FilterHint`, `KGAnalyticsToolkit.ContinuitySuffix`). The `continuity` parameter description differs between the two lookups and the scoped tools for the same reason.

Each ignored or widened argument is recorded as guardrail event `continuity:clamped` / `continuity:lookup_widened` ([ADR-014](014-agent-pre-post-hooks-and-output-guardrails.md) telemetry), so the eval suite and dashboards can count them.

### Change 3: smaller additions to the surface (no new tools)

- **`get_relationships` path mode takes `labels` and `viaType`.** `viaType: "Character"` allows only steps whose two ends are both of that type, which is how "a path through people only" is expressed. Before, `labels` was silently ignored in path mode and the model was handed the same unconstrained path twice. A constraint that cannot be met is not dropped silently: the result carries `constraintMet: false`, the unconstrained path, and a note naming what it passes through.
- **`search_entities` lists a Family's `members`.** The family-tree renderer is rooted on a Character, and the model used to answer "a Family cannot be drawn". A Family match now carries its people, most central first (`KnowledgeGraphQueryService.GetFamilyMembersAsync`, the same ranking the `/family-trees` page uses to pick its focal person).
- **Resolver readings.** "Darth Sidious (Emperor Palpatine)" is read as two names for one entity when the text as written is not itself a page name (`EntityResolver.SplitAlias`). "Skywalkers", "the Skywalker family", "House of Organa" prefer the Family entity (`EntityResolver.ReadAsFamily`); a bare plural only wins when nothing in-universe is exactly named that.
- **`render_chart` repairs its arguments** (`ChartNormalizer`): category names sent in the wrong parameter are moved (`labels` ↔ `xAxisLabels`), mismatched lengths are cut to the shorter, and more than 15 unordered categories become the 14 largest plus "Other". A chart with no category names or no data, and a `render_graph` with no labels, are rejected with the exact fix (`RenderArgumentException`); the model gets one corrected call (ADR-014 amendment).
- **Description corrections.** `render_graph` takes a root of any entity type; `render_family_tree` says how to root a whole family.

Schema budget after these changes: Ask 23 tools, Copilot 11 tools, unchanged; descriptions stay within the 900-character rule.

### Revisit when (amendment)

- A real question class needs a cross-continuity aggregate under a site filter (for example "Canon versus Legends battle counts" asked with Canon selected) — add an explicit, separately named mode rather than letting `continuity` widen again.
- `continuity:clamped` stays above a few percent of calls after the prompt rewrite — the model is still mirroring the tag, and removing the parameter from the scoped tools' schemas becomes the cheaper fix.

