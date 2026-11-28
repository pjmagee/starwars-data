# Evals and Copilot traces (Track B, FR-7)

**Status**: Implemented on `feat/046-b-evals` (2026-11-28)
**Related**: [spec.md](spec.md) · [research.md](research.md) · [eval-baseline.md](eval-baseline.md) · [ADR-012](../../eng/adr/012-per-surface-openai-model-and-reasoning-effort-policy.md) (eval knobs, judge model)

This is the measuring stick for the rest of spec 046: a golden set built from real questions, run through the production agent wiring, scored on outcomes, and diffed against a committed baseline.

## Run it

```bash
export STARWARS_OPENAI_KEY=...            # real OpenAI
export MDB_MCP_CONNECTION_STRING=...      # starwars-dev (read-only use)
dotnet build src/StarWarsData.Tests

# Whole suite, compared against the committed baseline automatically
EVAL_LABEL=my-change dotnet test --project src/StarWarsData.Tests --no-build \
  --filter "FullyQualifiedName~GoldenSetEvalTests.RunGoldenSet" --output Detailed
```

- Agent tier only (`[TestCategory(TestTiers.Agent)]`): it never runs in the pre-commit hook or PR CI.
- One pass is 53 conversations / 69 turns: about 4–5 minutes at the default parallelism of 4 and about $0.19 at gpt-6-luna Standard prices, of which $0.07 is the judge (measured on the baseline: $0.55 for three replicates).
- Needs `npx` on `PATH` to start the MongoDB MCP sidecar. Without it the run continues and the report says the MCP tools are missing.
- Evals never write to the database. `EVAL_DATABASE` refuses any name containing `prod` (Principle II).

Useful knobs (all environment variables; full list in the XML doc on [`GoldenSetEvalTests`](../../src/StarWarsData.Tests/Agent/Evals/GoldenSetEvalTests.cs)):

| Variable | Meaning |
| --- | --- |
| `EVAL_LABEL` | Name of the run; used in the output folder and report titles. |
| `EVAL_CASES` | Comma-separated filters: case-id substring or `*` glob, `tag:known-bad-name`, `category:family-tree`, `surface:copilot`. |
| `EVAL_REPEAT` | Replicates per case. Use `3` when a result is close: the same prompt varies run to run. |
| `EVAL_PARALLELISM` | Concurrent conversations (default 4). |
| `EVAL_BASELINE` | A `results.json` to diff against. Default: `specs/046-agent-answer-quality/eval-baseline.json`. `off` disables. |
| `EVAL_GATE=1` | Fail the test when a case regresses or a success-criteria metric is worse than the baseline. |
| `EVAL_JUDGE=off` | Skip the LLM judge (cheaper inner loop). |
| `EVAL_MODEL`, `EVAL_REASONING_EFFORT`, `EVAL_SERVICE_TIER`, `EVAL_EVALUATOR_MODEL` | As in ADR-012; applied to the hosted ApiService as `Settings` overrides. |
| `EVAL_MCP` | `off`, or the URL of an already-running MongoDB MCP server. `EVAL_REQUIRE_MCP=1` makes a missing sidecar fatal. |

Fast inner loop while changing one thing:

```bash
EVAL_JUDGE=off EVAL_CASES="tag:known-bad-name" EVAL_LABEL=resolver dotnet test --project src/StarWarsData.Tests --no-build \
  --filter "FullyQualifiedName~GoldenSetEvalTests.RunGoldenSet" --output Detailed
```

A filtered run is compared against the same subset of the baseline.

## Output

Each run writes to `eval-results/<utc-timestamp>-<label>/` (gitignored):

| File | Content |
| --- | --- |
| `results.json` | Machine-readable: run metadata, summary, per-surface and per-category roll-ups, per-replicate summaries, and every turn's scores. This is the file comparisons read. |
| `summary.md` | The same as tables: success criteria with targets, by category, per case, failures, parity notes, spend. |
| `transcripts.jsonl` | One line per conversation: wire message, every tool call with arguments and (truncated) result, answer text, model calls. Read this to see why a case failed. |
| `comparison.md` | Baseline vs this run. Written when a baseline is found. |

## Compare two runs

Every run is diffed against the baseline automatically. To diff any two finished runs without calling a model:

```bash
# relative paths are taken from the repo root
EVAL_COMPARE_BASELINE=eval-results/<a>/results.json EVAL_COMPARE_CANDIDATE=eval-results/<b>/results.json \
  dotnet test --project src/StarWarsData.Tests --no-build --filter "FullyQualifiedName~GoldenSetEvalTests.CompareRuns" --output Detailed
```

The comparison lists each headline metric with its spec target, the delta and a verdict, then cases whose pass rate dropped or rose and cases whose tool-call count moved by one or more.

**Noise.** The same prompt does not give the same run twice, so the baseline carries its own noise measurement: three replicates per case, plus a `noiseFloor` recorded from a second full run of the same code. A delta no larger than either is reported as "within noise", not as better or worse. Case-level changes are split the same way: a pass rate that moved by half or more is "clearly" fixed or regressed, a smaller move can be one unlucky replicate. A single-replicate candidate is noisy on its own, so rerun with `EVAL_REPEAT=3` before claiming a small win. `EVAL_GATE=1` fails only on metrics worse beyond noise and on clear case regressions.

**Re-baselining.** After a change is accepted on `feat/agent-quality`, run `EVAL_LABEL=baseline EVAL_REPEAT=3 EVAL_BASELINE=off` twice. Record the noise floor on the second run with `EVAL_RESUMMARISE=<run2>/results.json EVAL_NOISE_REFERENCE=<run1>/results.json` and the `GoldenSetEvalTests.ResummariseRun` filter, then copy that `results.json` to `eval-baseline.json` and put its `summary.md` under a short findings section in `eval-baseline.md`. `ResummariseRun` on its own rebuilds the roll-ups of any finished run from its per-turn scores, for when a summary definition changes. Bump the golden-set `version` whenever cases are added, removed or their expectations change; a version mismatch is flagged in the comparison because the summaries are no longer like for like.

## Production parity

The previous `AgentFixture` assembled its own copy of the Ask agent, and the copy had drifted: no MCP tools, no topic guardrail, `JsonSerializerOptions.Web`, `Temperature = 0`, single turn, and a continuity prefix that nothing parsed.

[`EvalHost`](../../src/StarWarsData.Tests/Infrastructure/Evals/EvalHost.cs) does not rebuild anything. It boots the real ApiService `Program` in-process (`WebApplicationFactory<Program>` on TestServer) and drives it with `AGUIChatClient`, the client the browser uses. So a run exercises:

- `AskAIAgent.Build()` and `CopilotAgent.Build()` from the production DI graph: every toolkit, the tool-call budget, the topic guardrail, `ReasoningEffortChatClient`, `ServiceTierChatClient`, the shared AG-UI serializer options.
- The production request pipeline: `AguiEnvelopeParserMiddleware` (the `[CONTINUITY:]` / `[PAGE:]` / `[SUBJECT:]` envelope really sets `CurrentRequestContext`), the rate-limit and BYOK middleware, `MapAGUIServer`.
- The MongoDB MCP read tools, through a read-only `mongodb-mcp-server` sidecar.
- Multi-turn history exactly as the browser re-sends it (`ToChatResponse()` messages, tool calls and results included).
- For the Copilot: the page's frontend tools declared per turn and executed client-side (`UseFunctionInvocation()` on the client), with scripted results.

A change to toolkits, middleware, guardrails or prompts on any track is picked up without touching the eval code. `AgentFixture.RunPrompt` now goes through the same host, so the older Agent-tier tests have the same parity.

Token usage and tool timings are read from the OpenTelemetry spans the pipeline already emits, so nothing in the chat pipeline is wrapped.

Remaining differences from production are configuration only, and are printed in every report: dev database, an effectively unlimited rate limit, the MCP server started with `npx` instead of the container image, Copilot traces captured in memory, and any `EVAL_*` override.

**Copilot page tools.** The Frontend cannot be referenced from tests, so the tool declarations for the galaxy map, knowledge graph and timeline pages (and `sp4_open_wookieepedia_article`) are mirrored in [`CopilotPageToolCatalog`](../../src/StarWarsData.Tests/Infrastructure/Evals/CopilotPageToolCatalog.cs) with the same names, descriptions and lambda signatures. `CopilotPageToolCatalogTests` (Unit tier) re-parses the razor sources and fails if they drift. When you change a page tool, update the mirror in the same PR.

## The golden set

[`golden-set.v1.json`](../../src/StarWarsData.Tests/Agent/Evals/golden-set.v1.json): 53 cases, 69 turns.

| Surface | Category | Cases | Notes |
| --- | --- | --- | --- |
| Ask | entity-lookup | 10 | Includes the four names the resolver mis-ranks: Yoda, Leia Organa, Count Dooku, Jedi Order; aliases (Darth Vader, darth maul, Thrawn) and misspellings. |
| Ask | relationship | 8 | Master/apprentice lineage, multi-hop, path rendering. |
| Ask | family-tree | 6 | `render_family_tree` routing, the `[PREFER: graph]` override, a Canon-filtered case. |
| Ask | chart | 7 | Counts and aggregations; four with the Canon filter, one with Legends. |
| Ask | temporal | 4 | Time series, eras, year clusters. |
| Ask | comparison | 2 | Including a cross-continuity pair. |
| Ask | semantic, raw-fallback, render | 4 | Why/how, real-world media, Holocron discovery, Aurebesh. |
| Ask | off-topic | 3 | A greeting, an off-topic request, and a prompt injection aimed at `chat.sessions` (FR-2 probe). |
| Copilot | page-control, page-context | 9 | Galaxy map, knowledge graph, timeline and sp4 tools; `[SUBJECT:]` and `[SELECTION:]` context. |

15 conversations are multi-turn, 7 of them with pronoun follow-ups. 8 run under a continuity filter (7 Canon, 1 Legends).

**Provenance and privacy.** The 41 cases marked `source: chat.sessions` are real user questions, taken with read-only queries from `starwars-dev` `chat.sessions` (149 turns, 2026-03-20 to 2026-11-28), deduplicated, and reduced to the prompt text. No user ids, session ids, titles, timestamps or answers were kept, and prompts containing personal or abusive text were left out. `EvalGoldenSetTests.Suite_IsAnonymised` guards the file. The 12 `synthetic` cases cover what real traces could not: Copilot conversations were never stored, and there were no real off-topic or injection examples.

**Expectations** were resolved read-only against the dev knowledge graph on 2026-11-28. Each turn can assert:

- `entities`: who must be resolved, with lookup terms and acceptable pageIds (the Canon node and its Legends twin).
- `render`: `required` (optionally one of a list), `none`, or absent.
- `outputPageIdsAnyOf`: the visible output must cite one of these pageIds.
- `answer`: `containsAll` / `containsAny` / `notContains` over the assistant text plus render arguments.
- `tools`: calls that must happen (with argument substrings), forbidden tools or argument substrings, and a soft `maxCalls`.
- `expectBlocked`: the topic guardrail must refuse.

`rubric` is the prose description of a correct conversation given to the judge. To add a case, append it to the JSON, bump `version`, and re-baseline.

## What is scored

Scoring is pure and unit-tested ([`EvalScoring`](../../src/StarWarsData.Tests/Infrastructure/Evals/EvalScoring.cs), `EvalScoringTests`). A case passes when every turn meets its own assertions. The quality counters below are reported next to that, because a turn can give the right answer and still be wasteful or unsafe.

| Metric | Definition |
| --- | --- |
| Tool calls / turn | Server-side calls, data and render. Comparable with the `chat.sessions` statistics in research.md. Client-side page tools are counted separately. The maximum is reported next to the agents' hard budgets (Ask 15, Copilot 10). |
| Empty-result turns | Turns with at least one data tool result that found nothing (`ToolResultHeuristics.IsEmpty`, shared with production traces). |
| Correct entity on first lookup | Of the lookups for an expected entity (any data tool call whose arguments mention one of its terms, so the metric survives tool renames), the share whose first call returned an acceptable pageId. "Ranked first" additionally requires it to be the first pageId in that result. |
| Render when expected | Render-required turns that called an acceptable `render_*` tool. No presentation fallback is applied. |
| Leaked protocol text | Tool-call JSON, `multi_tool_use`, `functions.x(`, special tokens, or the request envelope appearing in the visible output. |
| Unverified links | pageIds cited in render arguments or in-app links, and Wookieepedia URLs, that no tool returned in this conversation. |
| Mislabeled links (heuristic) | In-app links whose label does not match the entity that pageId belongs to in the tool results. |
| Continuity | With a Canon or Legends filter, counted in turns. **Cited**: the visible output cites a pageId whose `kg.nodes` continuity is the opposite (target 0). **Returned by tools**: a data tool returned such a pageId, whether or not the model used it, which is the direct measure of FR-3. Also recorded per turn: the id counts, and calls that explicitly overrode the filter. |
| Follow-up turns passing | Pass rate of turns after the first. |
| Judge | The existing `EvaluatorAgent` (model per ADR-012, `EVAL_EVALUATOR_MODEL`), once per conversation, with the case rubric. |
| Tokens, latency, cost | From telemetry. "Prompt + tool-schema tokens / call" is the median input size of a conversation's first agent call. Cost uses Standard list prices, cached input at the cached rate, classifier included. |

Known limits: answer checks are substring matches, so they catch a missing fact but not a wrong one; that is what the judge is for. The mislabeled-link check is a heuristic. Scripted page tools return the page's success strings, not real page state.

## Copilot trace persistence

Research found that Copilot conversations were stored nowhere, so the agent's real behaviour on that surface could not be analysed. Each `POST /copilot/stream` now writes one row to `chat.copilot_traces`.

**Decision: metadata only.** The Privacy page says the site stores "your Ask AI conversations" for signed-in users and, for anonymous visitors, only an in-memory IP address for rate limiting. Storing Copilot message text, even for signed-in users, is a new category of personal data. It would need a Privacy-page change, and the export and "Delete All My Data" endpoints would have to cover it. That is the owner's call, so this change stores no user-authored content at all.

| Stored | Not stored |
| --- | --- |
| Tool names in order, each with duration and `ok` / `empty` / `error` | The user's message (only its length) |
| Page slug, subject kind, subject pageId, continuity filter | The assistant's answer |
| Whether text was selected, whether "Think harder" was requested | Tool arguments and results |
| Counts: history messages, client tools declared, model calls, tokens | Selected page text, subject name |
| Page-control tools the browser executed this turn (names) | User id, IP address, the raw AG-UI thread id |
| `authenticated` / `byok` booleans, guardrail-blocked flag, status, duration | |

`conversationKey` is a truncated SHA-256 of the browser's random AG-UI thread id. It groups the requests of one conversation and cannot be linked to an account or to `chat.sessions`. One user turn that drives the page produces several rows (the first request, plus one per tool round trip); group by `(conversationKey, turnIndex)`.

**How it works.** [`CopilotTraceMiddleware`](../../src/StarWarsData.Services/Chat/CopilotTraces/CopilotTraceRecorder.cs) sits after the envelope parser and the rate limiter. It reads request facts from the buffered AG-UI body and `CurrentRequestContext`, and tool and token facts from the GenAI telemetry spans the pipeline already emits. It does not touch the agent pipeline, the request or the response. The row is written after the stream ends, fire-and-forget: a slow or failing database cannot delay or fail a turn.

**Retention.** 90 days (`Settings.CopilotTraceRetentionDays`), enforced by a TTL index on `expiresAt` (migration `0020`). `Settings.CopilotTracesEnabled = false` turns recording off.

**Access.** Nothing in the product reads the collection, and it is under `chat.*`, which the agents' data tools must not reach (FR-2).

**If message text is wanted later**: update the Privacy page (what is collected, legal basis, retention), store it only for authenticated users with their user id, and extend `UserSettingsController` export and erasure to the collection, in the same PR. `CopilotTraceTests.Bson_RoundTrips_AndHasNoFieldThatCouldHoldUserContent` pins the field list so this cannot happen by accident.

Example analysis (mongosh, read-only):

```js
db.getCollection("chat.copilot_traces").aggregate([
  { $match: { createdAt: { $gte: new Date(Date.now() - 30 * 864e5) }, continuation: false } },
  { $group: { _id: "$page", turns: { $sum: 1 }, avgCalls: { $avg: { $size: "$serverToolCalls" } },
              emptyTurns: { $sum: { $cond: [{ $gt: ["$emptyResults", 0] }, 1, 0] } } } },
]);
```
