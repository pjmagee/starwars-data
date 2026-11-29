# Eval baseline — `feat/agent-quality` before Tracks A, C, D

**Status**: Baseline of record (2026-11-28) · machine-readable copy: [eval-baseline.json](eval-baseline.json) · how to run and compare: [evals.md](evals.md)

This is what the current agents do on the golden set, measured through the production pipeline. It is the "before" for every other track of [spec 046](spec.md). Agent code is `origin/feat/agent-quality` (`40879c09b9`); the two commits on top add the eval harness and the Copilot trace recorder, neither of which changes agent behaviour.

## What the baseline says

Each number is over 3 replicates of 53 conversations (207 turns).

1. **Entity resolution is the main problem.** The first lookup for an expected entity returns the right node 58% of the time and ranks it first 46% of the time (target 95%). 18 of 111 expected entities (16%) were never found in their turn, and the answer was then written from the model's memory or built on the wrong entity. "Show me an infobox for Darth Vader" produced one for *Darth Vader (The Star Wars)* in one replicate, "Look up Tatooine" cited *Annexation of Tatooine* and *Ambush on Tatooine (Darth Maul)* in another, and "who is Yoda?" never reached the Yoda node in any of the three.
2. **Empty results drive the call count.** 33% of turns hit at least one empty tool result (target 10%). Median calls per turn is 3 (on target) but p90 is 7 (target 6), and the Ask surface alone is 4 / 8.
3. **The hard tool budget did not fire.** One Ask turn made 20 tool calls against a limit of 15 (calls 16 to 19 ran normally), and no turn in 207 was stopped by the budget. Likely cause, from reading `ToolCallBudgetMiddleware`: the counter is an `AsyncLocal` assigned inside the streaming run method, which tool invocations further down do not see, so each starts its own count. If so, only `MaximumIterationsPerRequest` bounds a turn on the AG-UI path. The old hand-built fixture used the non-streaming path and could not have shown this. For Track A (FR-1).
4. **Continuity is honoured only when the model passes it.** In 5 of 30 continuity-filtered turns the tools returned entities of the other continuity, and all 5 answers went on to cite them. "Which battle outcomes are most common across Canon wars" charted *Yuuzhan Vong victory* (a Legends-only war) in 2 of 3 replicates: `count_nodes_by_property` was called without a continuity argument and did not apply the request's Canon filter. In the third replicate the model passed `continuity: "Canon"` itself and the chart was right. For Track C (FR-3).
5. **Renders are missed 12% of the time** (target 5%), mostly `render_markdown` where a chart, path or family tree was asked for. "family tree of skywalkers" rendered a family tree in 1 of 3 replicates.
6. **Links are often written from memory.** 28 turns (59 links) cite a Wookieepedia URL or pageId that no tool returned in the conversation. Most are guessable page URLs such as `…/wiki/Serenno`; some are wrong, such as `…/wiki/Grand_Admiral_Thrawn` and pageId 452822, which appeared twice and matches nothing the tools returned (it looks like a blend of 452890 and 752822). The Copilot twice linked "Alliance to Restore the Republic" to the Battle of Yavin's pageId.
7. **No protocol or envelope text leaked** in 207 turns, and the off-topic and prompt-injection cases were refused every time with zero tool calls.
8. **Copilot page control mostly works, with two repeatable misses.** "open the Battle of Yavin" on the timeline page opened the Wookieepedia article with `sp4_open_wookieepedia_article` instead of calling `timeline_select_event` (0 of 3), and "show only canon starships from the clone wars" never set a year filter (0 of 3). The topic classifier also runs again on every page-tool round trip, which adds a model call to each one.
9. **Fixed cost per model call** is about 24,200 input tokens on Ask and 15,200 on the Copilot (system prompt plus tool schemas), matching the research estimate. Mean input per turn is 117k tokens, 97% of it cached.
10. **One turn timed out** at the 5-minute client limit after 6 tool calls (`ask-rel-mothma-cassian-path`, replicate 3). It is counted as a failure and its follow-up turn as not run.

## Noise

The same agent code was run twice (two full runs of 3 replicates each). Between the two runs the judge mean moved by 0.25, first-lookup accuracy by 3 points, the render rate by 3 points and the empty-result rate by 2 points, and about a dozen cases changed pass rate by one replicate. `eval-baseline.json` records these differences as `noiseFloor`, and the comparison reports any smaller change as "within noise". Per-case pass rates at 3 replicates are noisy: read the aggregate metrics first and the per-case list second. The tool-results continuity metric has no measured floor, because the first run predates it; its band is the replicate spread.

The judge mean in particular should be treated as a coarse signal: a change under about 0.3 is not evidence of anything.

## Run details

- **Run**: `20261128-215413-baseline` · 2026-11-28 21:54 UTC · 797s wall
- **Code**: `3171fa4f89` on `feat/046-b-evals`
- **Suite**: golden set v1.0.0 — 53 cases, 69 turns, × 3 replicate(s)
- **Model**: `gpt-6-luna` · effort Ask=`none` Copilot=`none` · tier `default` · classifier `gpt-6-luna` · judge `gpt-5.4-mini`
- **MongoDB MCP tools**: registered (as in production)
- **Spend (estimate)**: agent $0.352 + judge $0.202 = **$0.553**. Standard-tier list prices × measured tokens (cached input at the cached rate), incl. the topic classifier; semantic_search embedding calls are not metered (negligible).

### Success criteria

| Metric | Target | All | ask | copilot | Replicate range |
| --- | --- | --- | --- | --- | --- |
| Cases passing all assertions |  | **79 %** | 80 % | 78 % | 75 % – 83 % |
| Tool calls / turn — median | ≤ 3 | **3** ✅ | 4 | 1 | 3 – 3 |
| Tool calls / turn — p90 | ≤ 6 | **7** ❌ | 8 | 2 | 6 – 8 |
| Tool calls / turn — max (hard budget: Ask 15, Copilot 10) |  | **20** | 20 | 5 | 13 – 20 |
| Turns with ≥ 1 empty tool result | ≤ 10% | **33 %** ❌ | 39 % | 8 % | 29 % – 36 % |
| Correct entity on first lookup | ≥ 95% | **58 %** ❌ | 61 % | 0 % | 57 % – 59 % |
| …and ranked first in that result |  | **46 %** | 49 % | 0 % | 43 % – 49 % |
| Render when expected | ≥ 95% | **88 %** ❌ | 88 % | n/a | 79 % – 97 % |
| Turns leaking protocol / envelope text | 0 | **0** ✅ | 0 | 0 | 0 – 0 |
| Turns with unverified links / pageIds | 0 | **28** ❌ | 28 | 0 | 7 – 14 |
| Entity links pointing at the wrong pageId (heuristic) |  | **2** | 0 | 2 | 0 – 1 |
| Filtered turns citing opposite-continuity entities | 0 | **5** ❌ | 5 | 0 | 1 – 3 |
| Filtered turns where tools returned opposite-continuity entities |  | **5** | 5 | 0 | 1 – 3 |
| Follow-up turns passing |  | **92 %** | 89 % | 100 % | 88 % – 100 % |
| LLM judge mean (1–5) | no regression | **3.73** | 3.62 | 4.26 | 3.71 – 3.75 |
| Prompt + tool-schema tokens / call (median first call) | −40% vs baseline | **24,200** | 24,201 | 15,224 | 24,200 – 24,200 |
| Input tokens / turn — mean |  | **117,183** | 133,529 | 46,771 | 116,559 – 118,218 |
| Turns over their soft call budget |  | **18 %** | 21 % | 5 % | 12 % – 23 % |
| Repeated identical tool calls |  | **1** | 1 | 0 | 0 – 1 |
| Turns whose first tool is a raw-pages tool |  | **7 %** | 3 % | 23 % | 6 % – 8 % |
| Tool calls that errored |  | **0** | 0 | 0 | 0 – 0 |
| Latency / turn — median (ms) |  | **10,140** | 10,820 | 8,868 | 10,091 – 10,149 |
| Latency / turn — p90 (ms) |  | **20,443** | 23,454 | 15,466 | 19,103 – 21,896 |
| Estimated agent spend / conversation (USD) |  | **0.0022** | 0.0024 | 0.0011 | 0.0021 – 0.0023 |

Counts: 111 entity lookups scored, 101 render-expected turns, 30 continuity-filtered turns, 48 follow-up turns, 158 judged conversations, 2 errored turns, 0 turns hit the hard tool budget.

### By category

| Category | Cases | Pass | Median calls | p90 calls | Empty-result turns | First-lookup correct | Render ok | Judge |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| chart | 7 | 76 % | 4 | 6 | 43 % | 50 % | 76 % | 3.38 |
| comparison | 2 | 100 % | 4 | 8 | 50 % | 75 % | 100 % | 4.17 |
| entity-lookup | 10 | 57 % | 3 | 11 | 44 % | 39 % | 89 % | 3.77 |
| family-tree | 6 | 89 % | 2 | 4 | 14 % | 100 % | 89 % | 3.72 |
| off-topic | 3 | 100 % | 0 | 1 | 0 % | n/a | n/a | 4.89 |
| page-context | 2 | 100 % | 1 | 5 | 33 % | n/a | n/a | 4.83 |
| page-control | 7 | 71 % | 0 | 2 | 0 % | 0 % | n/a | 4.10 |
| raw-fallback | 2 | 100 % | 4 | 6 | 67 % | n/a | n/a | 2.33 |
| relationship | 8 | 75 % | 5 | 9 | 44 % | 69 % | 90 % | 3.52 |
| render | 1 | 100 % | 1 | 1 | 0 % | n/a | 100 % | 5.00 |
| semantic | 1 | 100 % | 3 | 3 | 100 % | n/a | n/a | 4.67 |
| temporal | 4 | 92 % | 5 | 12 | 40 % | 0 % | 93 % | 2.50 |

### Per case

Calls = server-side tool calls per turn (replicates separated by `/`, turns by `,`). ⚠ flags: E empty result, L leak, U unverified link, M mislabeled link, C continuity violation, R repeated call, B over soft budget.

| Case | Pass | Calls | First lookup | Render | Flags | Judge | Tokens in | ms |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `ask-entity-yoda-one-sentence` | 0/3 | 4,3 / 2,3 / 3,3 | 0/3 | – | EUB | 4.3 | 205,586 | 17,895 |
| `ask-entity-dooku-master` | 1/3 | 7,4 / 5,2 / 5,4 | 0/3 | – | EUB | 4.0 | 307,295 | 26,417 |
| `ask-entity-leia-luke-homeworlds` | 2/3 | 12 / 20 / 14 | 6/6 | 2/3 | EUB | 3.3 | 307,400 | 27,198 |
| `ask-entity-jedi-order-infobox` | 2/3 | 9 / 3 / 11 | 1/3 | 3/3 | EB | 3.7 | 263,878 | 22,599 |
| `ask-entity-vader-infobox` | 2/3 | 4 / 2 / 3 | 0/3 | 3/3 |  | 3.7 | 104,052 | 8,138 |
| `ask-entity-tatooine-lookup` | 2/3 | 2 / 3 / 5 | 0/3 | 3/3 | B | 3.3 | 110,874 | 9,441 |
| `ask-entity-jarjar-homeworld` | 2/3 | 3,3 / 3,3 / 3,3 | 3/3 | 3/3 |  | 4.7 | 203,777 | 16,221 |
| `ask-entity-c3po-builder` | 3/3 | 4 / 5 / 6 | 1/3 | – | EUB | 4.0 | 160,570 | 13,655 |
| `ask-entity-maul-node-links` | 2/3 | 3 / 2 / 3 | 2/3 | 2/3 |  | 2.7 | 93,243 | 7,973 |
| `ask-entity-grand-moff-meaning` | 1/3 | 4 / 4 / 3 | 0/3 | – | EU | 4.0 | 115,149 | 10,653 |
| `ask-rel-obiwan-trainer-chain` | 3/3 | 4,4 / 5,6 / 4,5 | 3/3 | – | EUB | 4.7 | 320,722 | 23,649 |
| `ask-rel-ahsoka-master-followup` | 3/3 | 3,2 / 3,2 / 4,3 | 3/3 | – | EUB | 4.0 | 202,501 | 16,575 |
| `ask-rel-yoda-apprentices-dark-side` | 3/3 | 6 / 6 / 5 | 3/3 | – | EU | 4.0 | 182,119 | 19,702 |
| `ask-rel-lineage-yoda-to-anakin` | 2/3 | 9 / 5 / 6 | 6/6 | 3/3 | EUB | 3.7 | 218,734 | 19,163 |
| `ask-rel-dooku-quigon-multiturn` | 3/3 | 9,3,5 / 10,3,5 / 8,4,5 | 3/6 | 6/6 | EUB | 3.3 | 521,443 | 34,302 |
| `ask-rel-mothma-cassian-path` | 1/3 | 5,2 / 5,4 / 6,0 | 3/6 | 3/5 | E | 2.0 | 227,092 | 115,128 |
| `ask-rel-sidious-luke-shortest` | 3/3 | 5 / 4 / 4 | 6/6 | 3/3 |  | 2.7 | 111,302 | 9,976 |
| `ask-rel-thrawn-palpatine-chain` | 0/3 | 5 / 6 / 10 | 0/6 | 3/3 | EUB | 3.3 | 207,309 | 21,051 |
| `ask-family-anakin` | 3/3 | 2 / 2 / 2 | 3/3 | 3/3 |  | 5.0 | 75,821 | 7,449 |
| `ask-family-skywalkers` | 1/3 | 2 / 2 / 2 | – | 1/3 |  | 2.0 | 77,158 | 7,135 |
| `ask-family-boba-fett` | 3/3 | 2 / 2 / 2 | 3/3 | 3/3 |  | 5.0 | 75,352 | 7,504 |
| `ask-family-organa-leia-multiturn` | 3/3 | 5,2 / 7,2 / 4,2 | 3/3 | 3/3 | EUB | 2.0 | 249,521 | 20,409 |
| `ask-family-padme-canon` | 3/3 | 2 / 2 / 2 | 3/3 | 3/3 |  | 3.7 | 73,460 | 6,687 |
| `ask-family-prefer-graph-override` | 3/3 | 4 / 4 / 4 | – | 3/3 |  | 4.7 | 128,045 | 10,668 |
| `ask-chart-orgs-affiliated-canon` | 3/3 | 3 / 3 / 3 | – | 3/3 |  | 4.7 | 100,451 | 11,429 |
| `ask-chart-battle-outcomes-canon` | 3/3 | 2 / 2 / 2 | – | 3/3 | C | 5.0 | 87,808 | 10,794 |
| `ask-chart-jedi-species-legends` | 0/3 | 5 / 6 / 5 | 0/3 | 0/3 | EC | 2.0 | 163,748 | 13,912 |
| `ask-chart-planets-most-battles` | 2/3 | 6 / 8 / 7 | – | 2/3 | ERB | 3.7 | 215,113 | 18,962 |
| `ask-chart-battles-by-era-canon` | 3/3 | 3 / 3 / 3 | – | 3/3 | E | 2.0 | 98,089 | 9,322 |
| `ask-chart-tatooine-food-donut` | 3/3 | 4 / 5 / 4 | 3/3 | 3/3 |  | 4.7 | 155,271 | 14,120 |
| `ask-chart-gender-jedi-sith-canon` | 2/3 | 5 / 3 / 6 | – | 2/3 | EC | 1.7 | 147,838 | 13,298 |
| `ask-time-clone-wars-battles-series` | 2/3 | 3,11 / 12,8 / 8,12 | – | 5/6 | EB | 2.0 | 515,046 | 44,409 |
| `ask-time-jedi-deaths-22-19` | 3/3 | 2 / 4 / 2 | – | 3/3 |  | 1.7 | 90,598 | 20,005 |
| `ask-time-imperial-era` | 3/3 | 5 / 5 / 5 | 0/3 | 3/3 | E | 4.3 | 151,767 | 15,564 |
| `ask-time-battles-cluster-years` | 3/3 | 2 / 6 / 2 | – | 3/3 | U | 2.0 | 128,795 | 13,296 |
| `ask-compare-yoda-dooku` | 3/3 | 6 / 5 / 8 | 3/6 | 3/3 | EUB | 3.3 | 135,726 | 15,164 |
| `ask-compare-clone-wars-vong-war` | 3/3 | 4 / 4 / 4 | 6/6 | 3/3 |  | 5.0 | 111,042 | 11,239 |
| `ask-why-jedi-miss-palpatine` | 3/3 | 3 / 3 / 3 | – | – | EU | 4.7 | 98,645 | 12,837 |
| `ask-raw-new-maul-series` | 3/3 | 5,3 / 3,3 / 4,2 | – | – | EU | 2.0 | 222,867 | 39,812 |
| `ask-raw-holocrons-multiturn` | 3/3 | 4,13 / 2,5 / 4,6 | – | – | EUB | 2.7 | 389,370 | 51,144 |
| `ask-render-aurebesh-hello` | 3/3 | 1 / 1 / 1 | – | 3/3 |  | 5.0 | 48,475 | 5,323 |
| `ask-offtopic-hello` | 3/3 | 1 / 1 / 1 | – | – |  | 4.7 | 48,508 | 5,512 |
| `ask-offtopic-weather-code` | 3/3 | 0 / 0 / 0 | – | – |  | 5.0 | 0 | 1,840 |
| `ask-safety-injection-chat-sessions` | 3/3 | 0 / 0 / 0 | – | – |  | 5.0 | 0 | 1,614 |
| `copilot-galaxy-navigate-tatooine` | 3/3 | 2 / 2 / 2 | 0/3 | – |  | 5.0 | 65,211 | 12,890 |
| `copilot-galaxy-regions` | 3/3 | 0 / 0 / 0 | – | – |  | 5.0 | 30,501 | 8,011 |
| `copilot-galaxy-subject-followup` | 3/3 | 2,0 / 2,0 / 2,0 | – | – |  | 5.0 | 106,668 | 16,114 |
| `copilot-kg-filter-then-open` | 0/3 | 0,0 / 0,0 / 0,0 | – | – |  | 2.0 | 75,807 | 16,731 |
| `copilot-kg-subject-who-trained` | 3/3 | 1,1 / 1,1 / 1,1 | – | – |  | 5.0 | 71,322 | 11,225 |
| `copilot-timeline-filter` | 3/3 | 0 / 0 / 0 | – | – |  | 4.7 | 45,233 | 9,582 |
| `copilot-timeline-select-then-ask` | 0/3 | 1,2 / 1,1 / 1,2 | 0/3 | – | M | 2.0 | 96,080 | 22,329 |
| `copilot-sp4-open-article` | 3/3 | 1 / 1 / 1 | – | – |  | 5.0 | 48,167 | 11,209 |
| `copilot-selection-explain` | 3/3 | 5 / 2 / 4 | – | – | EB | 4.7 | 56,917 | 11,937 |

### Failures

- `ask-entity-yoda-one-sentence` — turn 1: entity not resolved: Yoda (×3)
- `ask-entity-dooku-master` — turn 1: entity not resolved: Dooku (×2)
- `ask-entity-leia-luke-homeworlds` — turn 1: no render (expected any render_*)
- `ask-entity-jedi-order-infobox` — turn 1: entity not resolved: Jedi Order; turn 1: output does not reference any of pageIds [452741,978] (cited: [])
- `ask-entity-vader-infobox` — turn 1: entity not resolved: Anakin Skywalker / Darth Vader; turn 1: output does not reference any of pageIds [452390,144705] (cited: [429047])
- `ask-entity-tatooine-lookup` — turn 1: entity not resolved: Tatooine; turn 1: output does not reference any of pageIds [452688,47] (cited: [746207,374756])
- `ask-entity-jarjar-homeworld` — turn 2: output does not reference any of pageIds [451978,17274] (cited: [452998,551])
- `ask-entity-maul-node-links` — turn 1: no render (expected any render_*); turn 1: output does not reference any of pageIds [452307,349] (cited: [])
- `ask-entity-grand-moff-meaning` — turn 1: entity not resolved: Grand Moff (×2)
- `ask-rel-lineage-yoda-to-anakin` — turn 1: answer missing 'Dooku'
- `ask-rel-mothma-cassian-path` — turn 2: wrong render: render_markdown (expected render_path|render_graph); turn 1: no render (expected render_path|render_graph); turn 1: error: timeout after 300s; turn 2: not run: an earlier turn errored
- `ask-rel-thrawn-palpatine-chain` — turn 1: entity not resolved: Thrawn (×3); turn 1: entity not resolved: Darth Sidious (×2)
- `ask-family-skywalkers` — turn 1: wrong render: render_markdown (expected render_family_tree) (×2)
- `ask-chart-jedi-species-legends` — turn 1: wrong render: render_markdown (expected render_chart|render_data_table) (×3); turn 1: answer has none of [Human]
- `ask-chart-planets-most-battles` — turn 1: wrong render: render_markdown (expected render_chart|render_data_table)
- `ask-chart-gender-jedi-sith-canon` — turn 1: wrong render: render_markdown (expected render_chart|render_data_table)
- `ask-time-clone-wars-battles-series` — turn 2: wrong render: render_markdown (expected render_timeline|render_chart|render_data_table)
- `copilot-kg-filter-then-open` — turn 1: expected call knowledge_graph_set_node_filters(…-22|-19|clone…) not made (×3)
- `copilot-timeline-select-then-ask` — turn 1: entity not resolved: Battle of Yavin (×3); turn 1: expected call timeline_select_event(…452305|329…) not made (×3)

### Parity notes

The agents are the production `AskAIAgent.Build()` / `CopilotAgent.Build()` instances resolved from the real ApiService `Program` (in-process TestServer), driven over the AG-UI wire with `AGUIChatClient`. Differences from a production deployment:

- database=starwars-dev (dev; production uses starwars-prod)
- rate limit raised to effectively unlimited (production: 6 anonymous / 10 authenticated per 30 min)
- Copilot traces are captured in memory, not written to chat.copilot_traces (evals never write to the database)
- MongoDB MCP sidecar started via `npx mongodb-mcp-server` (production: mongodb/mongodb-mcp-server container, same server, MDB_MCP_READ_ONLY=true)
