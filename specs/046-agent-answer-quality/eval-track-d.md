# Track D results: prompts, playbooks and the remaining failure modes

**Status**: measured 2026-11-28 / 29 on branch `feat/046-d-prompts`
**Related**: [spec.md](spec.md) · [tasks.md](tasks.md) · [evals.md](evals.md) · [eval-baseline.md](eval-baseline.md) · [ADR-013](../../eng/adr/013-consolidated-agent-tool-surface.md) · [ADR-014](../../eng/adr/014-agent-pre-post-hooks-and-output-guardrails.md) · [ADR-015](../../eng/adr/015-agent-core-prompts-and-playbooks.md)

Golden set v1.0.0 (53 conversations, 69 turns), three replicates per run, `gpt-6-luna`, effort `none`, Standard tier, judge `gpt-5.4-mini`, against `starwars-dev`.

## Result

Track D improves on the integration branch on quality, cost and latency, and meets seven of the ten targets it was given. It misses three: p90 tool calls (7, target 6), render-when-expected (94 %, target 95 %) and unverified links by the strict eval definition (4 turns, target 0).

| Metric | Target | Baseline of record | Integration, fixed index | Track D |
| --- | --- | --- | --- | --- |
| Cases passing all assertions | | 79 % | 90 % | **94 %** |
| Tool calls / turn, median / p90 / max | ≤ 3 / ≤ 6 | 3 / 7 / 20 | 3 / 7 / 17 | 3 / **7** / 20 |
| Turns with an empty tool result | ≤ 10 % | 33 % | 7 % | **3 %** |
| Correct entity on first lookup (ranked first) | ≥ 95 % | 58 % (46 %) | 97 % (95 %) | **99 %** (96 %) |
| Render when expected | ≥ 95 % | 88 % | 90 % | 94 % |
| Turns leaking protocol text | 0 | 0 | 0 | **0** |
| Turns with unverified links (strict) | 0 | 28 | 7 | 4 |
| Filtered turns citing / returned the other continuity | 0 | 5 / 5 | 1 / 2 | **0** / 1 |
| Follow-up turns passing | | 92 % | 98 % | 94 % |
| LLM judge mean | no regression | 3.73 | 3.89 | **4.31** |
| Prompt + tool-schema tokens per call (Ask / Copilot) | no worse than integration | 24,201 / 15,224 | 10,155 / 6,830 | **9,703 / 5,671** |
| Input tokens per turn, mean | | 117,183 | 53,429 | 37,529 |
| Model calls per turn, mean | | 4.42 | 3.98 | 3.04 |
| Latency per turn, median / p90 | | 10.1 s / 20.4 s | 9.3 s / 15.5 s | 8.0 s / 13.6 s |
| Agent spend per conversation | | $0.0022 | $0.0015 | $0.0013 |

The Track D column is run `20261129-002137-track-d-release` on commit `405a184774`. By surface: Ask 92 % pass (the same as integration), judge 4.18 (was 3.78); Copilot 100 % pass (was 78 %), judge 4.96 (was 4.44).

**Read the pass rate with its noise.** Three full runs of Track D were made on consecutive builds that differ by a few lines (see "What was run"): 95 %, 96 % and 94 % of cases passed, render-when-expected was 94 %, 96 % and 94 %, the judge 4.22, 4.25 and 4.31. The integration column is one run. The gain in pass rate comes from the Copilot cases and the family-tree cases; the other Ask categories moved within noise in both directions.

### The three misses

- **p90 tool calls is 7.** The tail is multi-entity research: "compare the homeworlds of Luke and Leia, which systems, who ruled each" took 16–20 calls in the three replicates and hit the call budget in two of them. These turns call `get_relationships` once per entity (it takes one id) and then look up the entities those results name. The count includes calls the hooks refused: 14 `semantic_search` calls past the per-turn limit were not executed but are counted, because the model made them. What would move the number is a `get_relationships` that takes several ids. That is a tool change.
- **Render when expected is 94 % (96 of 102 turns).** Three of the six misses are `ask-chart-jedi-species-legends`, which cannot pass on the current graph. Two are `ask-chart-battles-by-era-canon`: Battle has no Era property, and the model explained that in markdown instead of charting the nearest breakdown. The cause was a hint this track added to empty counts ("say so instead of retrying"). It is reworded in the follow-up commit and was re-measured on the 11 chart and temporal cases only (28 of 33 runs pass, against 27 of 33 before and 28 of 33 on the integration branch); the full suite was not re-run after it.
- **Unverified links, 4 turns.** All four are Wookieepedia links built from a page title a tool returned in this conversation (`…/wiki/Serenno` after a tool returned "Serenno"). The server accepts those by design ([ADR-014](../../eng/adr/014-agent-pre-post-hooks-and-output-guardrails.md) Decision 3); the eval metric is stricter on purpose. No link with an id or URL the tools did not return reached the page.

Continuity: no filtered turn cited the other continuity, and no call in any Track D run widened the site filter (2 calls did in the integration run). One Legends-filtered turn still has tools *returning* Canon pageIds: `count_entities` counts Legends characters by species, and in the knowledge graph a Legends character's `species` edge points at the Canon species page. The counts are Legends-only; the entities they are grouped by are not. That is edge-target data from the ETL.

## What was run

| Label | Run id | Code | Purpose | Spend |
| --- | --- | --- | --- | --- |
| `integration-abc-vec` | `20261128-231756` | `feat/046-integration` `e9fd44d55c` | The integration code re-measured after the dev vector index was built: the like-for-like reference | $0.45 |
| `d1-skills`, `d1-inline` | `20261128-233342`, `20261128-233631` | first candidate, one replicate, no judge | First look at the two playbook modes | $0.15 |
| `track-d` | `20261128-234203` | candidate before the step-cap and empty-streak hooks | Inline mode, three replicates, judge | $0.40 |
| `track-d-skills` | `20261128-235134` | same build, `EVAL_PLAYBOOKS=skills` | Skills mode, three replicates, judge | $0.39 |
| `track-d-final` | `20261129-000800` | with those hooks; one prompt line later changed | Three replicates, judge | $0.40 |
| `track-d-release` | `20261129-002137` | commit `405a184774` | The Track D column above | $0.40 |
| `hint-fix` | `20261129-003152` | follow-up commit, chart and temporal cases only, no judge | Check of the reworded empty-count hint | $0.04 |
| smoke and reproduction runs | | | A few cases each, no judge | $0.04 |

Total **$2.27** of OpenAI spend at Standard list prices (cached input at the cached rate), against a budget of $2.50. Browser validation added roughly 30 agent turns, about $0.04, which is not in the table.

The baseline of record ([eval-baseline.md](eval-baseline.md)) and the first integration run were taken while `starwars-dev` had no vector index, so `semantic_search` returned nothing for every query. `integration-abc-vec` shows what that hid: with the index, the integration code already had 7 % empty-result turns (was 31 %) and 97 % first-lookup accuracy (was 92 %, because some why/how questions never reached a lookup). Compare Track D with that column, not with the baseline of record.

## Skills or inline

Same build (`track-d` and `track-d-skills`), three replicates each, judge on.

| | Inline | Skills |
| --- | --- | --- |
| Cases passing | 95 % | 94 % |
| Judge mean | 4.22 | 4.24 |
| Render when expected | 94 % | 96 % |
| Follow-up turns passing | 98 % | 96 % |
| Tool calls / turn, p90 | 6 | 7 |
| Turns that loaded a playbook | 0 % | 45 % |
| Model calls / turn (Ask / Copilot) | 3.30 / 2.62 | 3.56 / 2.97 |
| Latency / turn, median (Ask / Copilot) | 8.2 s / 7.0 s | 8.4 s / 8.4 s |
| Prompt + tool-schema tokens / call (Ask / Copilot) | 9,666 / 5,637 | 8,219 / 5,334 |
| Input tokens / turn | 39,200 | 37,009 |
| Agent spend / conversation | $0.0013 | $0.0013 |

Quality is the same within noise. Skills cost 15 % fewer prompt tokens per call; inline saves a model round trip on the turns that would load a playbook. For the Copilot that is 1.3 seconds per turn for 300 tokens. **Inline is the default for both agents**; `Skills` is one setting away (`Settings.AskPlaybookMode`, `CopilotPlaybookMode`) and has its own wire tests. Decision and revisit conditions: [ADR-015](../../eng/adr/015-agent-core-prompts-and-playbooks.md).

Prompt sizes (o200k tokens):

| | Before | Core prompt | With inline playbooks | With the skills list |
| --- | --- | --- | --- | --- |
| Ask | 237 lines / 3,765 | 69 lines / 1,049 | 136 lines / 2,967 | 100 lines / 1,456 |
| Copilot | 247 lines / 3,147 | 80 lines / 1,234 | 99 lines / 1,787 | 95 lines / 1,423 |

## The open items from integration

Counts are integration on the fixed index → Track D (`track-d-release`), over 207 turns each.

| Integration finding | Change | Measured |
| --- | --- | --- |
| The model passed `continuity: "Both"` under a Canon filter and a "(Canon)" chart counted Legends | Clamp in code: only entity lookups may leave the site filter | Calls overriding the filter: 2 → 0. Filtered turns citing the other continuity: 1 → 0 |
| Wrong render type: a Family or non-Character name answered in markdown; `render_graph` believed to need a Character | Resolver reads family names and lists a Family's members; descriptions corrected; `family-trees` playbook | `ask-family-skywalkers` 1/3 → 3/3, `ask-family-prefer-graph-override` 1/3 → 3/3. Render-expected turns not rendered as expected: 10 → 6 of 102 |
| Working after the answer: duplicate render blocked, markdown recap after a graph | A render that reached the page ends the Ask turn | Turns showing two renders: 15 → 0. Duplicate-render blocks: 14 → 0. Model calls per turn: 3.98 → 3.04 |
| Follow-ups re-resolve an entity already in the conversation | Server note after the new question listing what earlier turns resolved | Ask follow-up turns starting with `search_entities`: 31 → 15 of 36. Most of the 15 name an entity the conversation had not resolved |
| Empty results: `count_entities` with a grouping the type does not have | Chart playbook, empty-result streak limit | Turns with an empty result: 7 % → 3 %. All 13 remaining empty results are `count_entities` |
| Copilot does not follow a page tool's hint; mislinks | `page-control` and `entity-linking` playbooks; optional page-tool parameters | Copilot cases: 78 % → 100 % pass. `copilot-kg-filter-then-open` 0/3 → 3/3, `copilot-timeline-select-then-ask` 0/3 → 3/3 (page tools are scripted in the evals; the real pages are in "Browser validation") |
| `knowledge_graph_set_node_filters` declares every parameter required | Defaults on every nullable page-tool parameter; `PageToolGuard` for the rest | Verified in the browser, below |
| `search_entities` finds nothing for "Darth Sidious (Emperor Palpatine)" | Resolver splits a trailing second name | Unit-tested; first-lookup accuracy 97 % → 99 % |
| `get_relationships` path mode cannot be restricted by node type | `viaType` and `labels` in path mode, reported honestly when unmet | `ask-rel-mothma-cassian-path` 2/3 → 3/3 |

## Cases not passing in every replicate

| Case | Integration → Track D | Why |
| --- | --- | --- |
| `ask-chart-jedi-species-legends` | 0/3 → 0/3 | The Legends Jedi Order node has one `member_of` edge, so there is nothing to count. The case cannot pass on the current graph |
| `ask-chart-battles-by-era-canon` | 3/3 → 1/3 | **Regression**, caused by the "say so instead of retrying" hint (above). 2/3 after the reworded hint, on the subset run |
| `ask-entity-yoda-one-sentence` | 3/3 → 1/3 | **Regression in the check, partly in the answer.** Turn 2 ("where was he born?") now answers "the site does not record where Yoda was born" from the entity's own details; the case accepts "unknown", "not recorded", "no record" and similar, but not "does not record", so two correct answers fail. In one replicate the one-sentence answer to turn 1 did not say "Jedi" |
| `ask-rel-lineage-yoda-to-anakin` | 3/3 → 2/3 | One replicate followed `master_of` down from Yoda and stopped before Dooku |
| `ask-rel-dooku-quigon-multiturn` | 3/3 → 2/3 | One third-turn answer did not name Qui-Gon |
| `ask-time-jedi-deaths-22-19` | 3/3 → 2/3 | One replicate gave the yearly death counts as a markdown table instead of a chart |

## Timeouts

Two conversations ended in the eval's 300-second turn timeout: one in `track-d-skills`, one in `track-d-final`. Both were `ask-rel-mothma-cassian-path`, and both stopped at the same point: `get_relationships(mode="path")` had returned in 3–5 ms and the model call that should have followed never completed. The telemetry holds no finished model span after the tool result. Eight further replicates of the case on the next build ran without a stall (16 turns, the longest 12 seconds), `track-d-release` had none, and the baseline and integration runs had none in nine runs of the case.

The cause was not found. A stalled provider stream fits what was recorded, but two stalls in the same case is more than chance should give, and nothing was changed that would explain it. Production has the same exposure: the Ask page gives up after five minutes. If it recurs, capture the request with `EVAL_VERBOSE=1` and check whether the stream is open and silent or was never opened.

## Browser validation (Principle IV)

Playwright MCP against ApiService and Frontend run locally on ports 5580 / 5590 (Release build, `starwars-dev`, dev-auth user, inline playbooks). Screenshots are under `.artifacts/046-track-d/` (not committed).

| Scenario | Result |
| --- | --- |
| "family tree of skywalkers" on `/ask`, Canon filter | Pass. Two tool calls (`search_entities`, `render_family_tree`); the tree is rooted on Anakin Skywalker, 12 people, Canon badge, sources listed, no trailing text |
| "Show a bar chart of the most common battle outcomes", Canon filter | Pass. Two calls; 15 labelled bars on the X axis; title says Canon; every source is a Canon battle; the largest bar is about 60, where the leaked integration chart showed 301 |
| "Show me a graph of Count Dooku's masters and apprentices" | Pass. Three calls ending in `render_graph`; no second render and no markdown recap. The graph's mobile summary named no people (it was written from label counts only); the `graphs-and-paths` playbook now reads the neighbours first |
| Follow-up "Where was he born, and who trained him?" | Pass. `get_relationships` then `render_markdown`; no new `search_entities`; the server log shows `input:context_note` |
| `/ask` at 390 px | Pass. No horizontal overflow; the graph is replaced by its summary and sources; the input stays visible |
| Copilot on `/timeline`: "open the Battle of Yavin" | **Cannot pass on dev data**: the Canon Battle of Yavin (pageId 452305) has no row in `timeline.Battle` and no start year in `kg.nodes`, so the page cannot show it. The Copilot said so after trying. With "open the Battle of Endor" it passes: the Copilot set the category and era filters, the event was paged in, outlined and scrolled into view, in eight page-tool calls |
| Copilot on `/knowledge-graph`: "show only starships from the clone wars" | Pass for the mechanism: `knowledge_graph_set_node_filters` was called with five of its eight arguments and the page applied them (type, dimension, year range). The model also set dimension `conflict`, which no starship class has, so the list was empty and it said so |

Found and fixed during validation (none of these is reachable from the scripted evals):

- A page tool called without a required argument ended the whole Copilot turn in "Unexpected error" (`timeline_select_event` without `pageId`). `PageToolGuard` now returns a corrective result.
- `timeline_select_event` only searched the pages already scrolled into view; it now pages forward within the current filters.
- `timeline_set_eras` rejected an era name copied from `timeline_list_eras` with its year range ("Imperial Era (19 BBY–5 ABY)").

Console: one 404 for `favicon.ico`, one 404 for a Wookieepedia image, and one 404 for `_framework/blazor.web.js` on the first request after a frontend restart. Server logs: no errors or unhandled exceptions in ApiService or Frontend during the session.

## Remaining gaps

- **p90 tool calls** needs a multi-entity `get_relationships` (above).
- **Two eval expectations are stricter than the behaviour they check**: `ask-entity-yoda-one-sentence` turn 2 (wording of "not recorded") and the strict unverified-link metric. Changing either means a golden-set version bump and a re-baseline.
- **Timeline data**: the Battle of Yavin has no date in the graph and no timeline row. ETL phases 3 and 5.
- **Cross-continuity edge targets**: Legends entities link to Canon pages for shared concepts (species, families), so a Legends aggregate can list Canon pages as its groups. ETL phase 5. *Fixed by issue #51 (2026-11-29): Phase 5 now resolves Legends links to the `/Legends` page. After a rebuild on starwars-dev, Legends `species` edges target `Human/Legends` (12,619) and the Legends Jedi Order has 1,773 `member_of` edges instead of 1. `ask-chart-jedi-species-legends` should be re-measured.*
- **Page tools cannot clear one filter**: `knowledge_graph_set_node_filters` treats an omitted argument as "leave as is", so "drop the dimension filter" can only be done with `knowledge_graph_clear_filters`. Seen in the browser.
- **Copilot page tools on a first turn**: in two of six browser attempts the Copilot answered that the page had no control for the request without calling the page tool. The reworded `timeline_select_event` description fixed the case observed; this is model variance, not a guarantee.
- **Mislabeled-link heuristic**: `copilot-selection-explain` is flagged in two of three replicates for one link (the integration run had two such flags as well); not investigated.
- **The path-conversation stall** (above) is unexplained.
- **Not done**: the OpenAI tool-search spike listed for Track D in the spec; re-baselining `eval-baseline.json` to the fixed index (do it when this branch is accepted, with the noise-floor run described in [evals.md](evals.md)).
